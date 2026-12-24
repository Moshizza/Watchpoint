using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>Persistence port of the rights module (tables of spec RGT §11).</summary>
internal interface IRightsPersistence
{
    /// <summary>The revision: every write of this schema raises it in its own transaction.</summary>
    Task<long> RevisionAsync(CancellationToken ct);

    /// <summary>Raises the revision in the caller's transaction, which then holds every other writer back until it ends.</summary>
    /// <returns>The new revision.</returns>
    Task<long> RaiseAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct);

    Task<IReadOnlyList<RightGrant>> LoadGrantsAsync(CancellationToken ct);

    Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct);

    /// <summary>
    /// Writes the grants of a user if the stored grants of the users in <paramref name="basedOn"/> are still those; otherwise throws
    /// <c>storage.concurrency.conflict</c>.
    /// </summary>
    Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct);

    /// <summary>Writes the grants of a user in a transaction of the configuration database owned by the caller (CFG publish).</summary>
    Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct);

    Task<IReadOnlyList<UserGroup>> LoadGroupsAsync(CancellationToken ct);

    /// <summary>Writes a group. A version that does not follow the stored one throws <c>storage.concurrency.conflict</c>: another node changed the group.</summary>
    Task SaveGroupAsync(UserGroup group, CancellationToken ct);

    Task DeleteGroupAsync(UserGroupId id, CancellationToken ct);

    /// <summary>Writes and deletes groups in a transaction of the configuration database owned by the caller (CFG publish).</summary>
    Task SaveGroupsAsync(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct);

    Task<IReadOnlyList<StoredOperation>> LoadOperationsAsync(CancellationToken ct);

    Task SaveOperationAsync(StoredOperation operation, CancellationToken ct);
}

/// <summary>Non-persistent implementation (tests, single-process use).</summary>
internal sealed class InMemoryRightsPersistence : IRightsPersistence
{
    private readonly Dictionary<UserId, IReadOnlyList<RightGrant>> _grants = [];
    private readonly Dictionary<UserGroupId, UserGroup> _groups = [];
    private readonly Dictionary<Guid, StoredOperation> _operations = [];
    private long _revision;

    /// <summary>What reading the revision fails with (tests of an unreachable database).</summary>
    public Exception? Failure { get; set; }

    public Task<long> RevisionAsync(CancellationToken ct) => Failure is { } failure ? Task.FromException<long>(failure) : Task.FromResult(_revision);

    public Task<long> RaiseAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, CancellationToken ct) => Task.FromResult(++_revision);

    public Task<IReadOnlyList<RightGrant>> LoadGrantsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RightGrant>>([.. _grants.Values.SelectMany(x => x)]);

    public Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        _grants[user] = grants;
        _revision++;
        return Task.CompletedTask;
    }

    public Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct) =>
        basedOn.All(b => GrantsObjectType.VersionOf(_grants.GetValueOrDefault(b.Key) ?? []) == GrantsObjectType.VersionOf(b.Value))
            ? SaveGrantsAsync(user, grants, ct)
            : Task.FromException(new StorageException(StorageErrors.ConcurrencyConflict("grants")));

    public Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct) => SaveGrantsAsync(user, grants, ct);

    public Task<IReadOnlyList<UserGroup>> LoadGroupsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UserGroup>>([.. _groups.Values]);

    public Task SaveGroupAsync(UserGroup group, CancellationToken ct)
    {
        _groups[group.Id] = group;
        _revision++;
        return Task.CompletedTask;
    }

    public Task DeleteGroupAsync(UserGroupId id, CancellationToken ct)
    {
        _groups.Remove(id);
        _revision++;
        return Task.CompletedTask;
    }

    public Task SaveGroupsAsync(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        foreach (var group in groups)
        {
            _groups[group.Id] = group;
        }

        foreach (var id in deleted)
        {
            _groups.Remove(id);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredOperation>> LoadOperationsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<StoredOperation>>([.. _operations.Values]);

    public Task SaveOperationAsync(StoredOperation operation, CancellationToken ct)
    {
        _operations[operation.Operation.Id] = operation;
        _revision++;
        return Task.CompletedTask;
    }
}
