using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>EF Core persistence of grants and groups (<c>wp_rights</c>, spec RGT §11).</summary>
internal sealed class EfRightsPersistence(IDbContextFactory<RightsDbContext> factory) : IRightsPersistence
{
    public async Task<long> RevisionAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Revisions.Select(r => r.Value).SingleAsync(ct).ConfigureAwait(false);
    }

    public async Task<long> RaiseAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        await RaiseAsync(db, ct).ConfigureAwait(false);
        return await db.Revisions.Select(r => r.Value).SingleAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RightGrant>> LoadGrantsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return [.. (await db.Grants.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).Select(Grant)];
    }

    public async Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await BeginAsync(db, ct).ConfigureAwait(false);
        await WriteGrantsAsync(db, user, grants, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(basedOn);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await BeginAsync(db, ct).ConfigureAwait(false);
        var users = basedOn.Keys.Select(u => u.Value).ToArray();
        var stored = (await db.Grants.AsNoTracking().Where(g => users.Contains(g.UserId)).ToListAsync(ct).ConfigureAwait(false)).Select(Grant).ToLookup(g => g.User);
        if (basedOn.Any(b => GrantsObjectType.VersionOf([.. stored[b.Key]]) != GrantsObjectType.VersionOf(b.Value)))
        {
            throw new StorageException(StorageErrors.ConcurrencyConflict("grants"));
        }

        await WriteGrantsAsync(db, user, grants, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        await WriteGrantsAsync(db, user, grants, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UserGroup>> LoadGroupsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var groups = await db.UserGroups.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var members = (await db.UserGroupMembers.AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).ToLookup(m => m.GroupId);
        return [.. groups.Select(g => new UserGroup(UserGroupId.From(g.Id), RightsJson.Name(g.Name), g.Description,
            [.. members[g.Id].Select(m => UserId.From(m.UserId))], [.. RightsJson.Guids(g.Managers).Select(UserId.From)], g.Version))];
    }

    public async Task SaveGroupAsync(UserGroup group, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await BeginAsync(db, ct).ConfigureAwait(false);
        await WriteGroupAsync(db, group, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveGroupsAsync(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        foreach (var id in deleted)
        {
            await DeleteGroupAsync(db, id, ct).ConfigureAwait(false);
        }

        foreach (var group in groups)
        {
            await WriteGroupAsync(db, group, ct).ConfigureAwait(false);
        }
    }

    private static RightGrant Grant(GrantRecord r) => new(RightGrantId.From(r.Id), UserId.From(r.UserId), PermissionCode.FromTrusted(r.Permission),
        RightsJson.Scope(r.Scope), r.ScheduleCalendar, RightsJson.Constraints(r.Constraints), RightsJson.Source(r.Source), r.CreatedAt, UserId.From(r.CreatedBy));

    /// <summary>Begins a write: raising the revision first keeps the writes of all nodes one after the other.</summary>
    private static async Task<IDbContextTransaction> BeginAsync(RightsDbContext db, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            await RaiseAsync(db, ct).ConfigureAwait(false);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Task<int> RaiseAsync(RightsDbContext db, CancellationToken ct) =>
        db.Revisions.ExecuteUpdateAsync(s => s.SetProperty(r => r.Value, r => r.Value + 1), ct);

    private static async Task WriteGroupAsync(RightsDbContext db, UserGroup group, CancellationToken ct)
    {
        var row = await db.UserGroups.AsTracking().FirstOrDefaultAsync(g => g.Id == group.Id.Value, ct).ConfigureAwait(false); // the contexts default to no tracking
        if (group.Version != (row?.Version ?? 0) + 1)
        {
            throw new StorageException(StorageErrors.ConcurrencyConflict("userGroup"));
        }

        if (row is null)
        {
            row = new UserGroupRecord { Id = group.Id.Value };
            db.UserGroups.Add(row);
        }

        row.Name = RightsJson.Name(group.Name);
        row.Description = group.Description;
        row.Managers = RightsJson.Guids(group.Managers.Select(m => m.Value));
        row.Version = group.Version;
        db.UserGroupMembers.RemoveRange(db.UserGroupMembers.Where(m => m.GroupId == group.Id.Value));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.UserGroupMembers.AddRange(group.Members.Select(m => new UserGroupMemberRecord { GroupId = group.Id.Value, UserId = m.Value }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteGroupAsync(UserGroupId id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await BeginAsync(db, ct).ConfigureAwait(false);
        await DeleteGroupAsync(db, id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task DeleteGroupAsync(RightsDbContext db, UserGroupId id, CancellationToken ct)
    {
        await db.UserGroupMembers.Where(m => m.GroupId == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.UserGroups.Where(g => g.Id == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredOperation>> LoadOperationsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.CopyOperations.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r =>
        {
            var (applied, given, failures) = CopyJson.Applied(r.Applied);
            return new StoredOperation(new Contracts.RightsCopy.CopyOperation(r.Id, CopyJson.Request(r.Request), UserId.From(r.Actor), r.At, r.ConfigVersion, applied,
                r.UndoneBy, r.UndoOf, r.AwaitingDraft is { } d ? DraftId.From(d) : null, failures), given);
        })];
    }

    public async Task SaveOperationAsync(StoredOperation operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var op = operation.Operation;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var tx = await BeginAsync(db, ct).ConfigureAwait(false);
        var row = await db.CopyOperations.AsTracking().FirstOrDefaultAsync(o => o.Id == op.Id, ct).ConfigureAwait(false); // the contexts default to no tracking
        if (row is null)
        {
            row = new CopyOperationRecord { Id = op.Id };
            db.CopyOperations.Add(row);
        }

        row.Request = CopyJson.Request(op.Request);
        row.Actor = op.Actor.Value;
        row.At = op.At;
        row.ConfigVersion = op.ConfigVersion;
        row.Applied = CopyJson.Applied(operation);
        row.UndoneBy = op.UndoneBy;
        row.UndoOf = op.UndoOf;
        row.AwaitingDraft = op.AwaitingDraft?.Value;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteGrantsAsync(RightsDbContext db, UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        var old = await db.Grants.Where(g => g.UserId == user.Value).ToListAsync(ct).ConfigureAwait(false);
        db.Grants.RemoveRange(old);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.Grants.AddRange(grants.Select(g => new GrantRecord
        {
            Id = g.Id.Value,
            UserId = user.Value,
            Permission = g.Permission.Value,
            Scope = RightsJson.Scope(g.Scope),
            ScheduleCalendar = g.ScheduleCalendar,
            Constraints = RightsJson.Constraints(g.Constraints),
            Source = RightsJson.Source(g.Source),
            IdentityHash = GrantIdentity.Hash(g),
            CreatedAt = g.CreatedAt,
            CreatedBy = g.CreatedBy.Value,
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
