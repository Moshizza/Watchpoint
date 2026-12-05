using Microsoft.EntityFrameworkCore;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Storage;

/// <summary>
/// Soft locks in <c>wp_config.locks</c> (spec CFG §9, §11), shared by the nodes of the site. One row per object (unique
/// <c>type, object_id</c>); a change replaces the row only if it is still the one the caller saw.
/// </summary>
internal sealed class PostgresSoftLockStore(IDbContextFactory<ConfigDbContext> factory) : ISoftLockStore
{
    public async Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Locks.AsNoTracking().FirstOrDefaultAsync(l => l.Type == obj.Type && l.ObjectId == obj.Id, ct).ConfigureAwait(false);
        return row is null ? null : Lock(row);
    }

    public async Task<SoftLock?> FindAsync(Guid lockId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Locks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == lockId, ct).ConfigureAwait(false);
        return row is null ? null : Lock(row);
    }

    public async Task<bool> TrySetAsync(SoftLock softLock, Guid? replaces, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(softLock);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (replaces is { } previous)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (await db.Locks.Where(l => l.Id == previous).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 0)
            {
                return false;
            }

            db.Locks.Add(Row(softLock));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }

        try
        {
            db.Locks.Add(Row(softLock));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException)
        {
            // The unique (type, object_id) index: someone took the lock meanwhile.
            return false;
        }
    }

    public async Task<bool> RemoveAsync(Guid lockId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Locks.Where(l => l.Id == lockId).ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;
    }

    private static LockRow Row(SoftLock l) => new()
    {
        Id = l.Id,
        Type = l.Ref.Type,
        ObjectId = l.Ref.Id,
        UserId = l.User.Value,
        AcquiredAt = l.AcquiredAt,
        ExpiresAt = l.ExpiresAt,
    };

    private static SoftLock Lock(LockRow r) => new(r.Id, new ConfigObjectRef(r.Type, r.ObjectId), UserId.From(r.UserId), r.AcquiredAt, r.ExpiresAt);
}
