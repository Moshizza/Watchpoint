using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.Locks;

/// <summary>
/// Soft locks (spec CFG §9). The store holds one lock per object; every change is a compare and swap on the lock the caller saw,
/// so two users taking a free lock at once give one holder. Expiry is noticed when the lock is next read (no timer): the lock is
/// removed and the change broadcast then. The holder taking a lock again gets another id: what an earlier window of theirs still
/// sends about the old one does nothing.
/// </summary>
internal sealed class SoftLockService(
    ISoftLockStore store,
    IConfigObjectTypeRegistry types,
    IConfigurationAuthorizer authorizer,
    ConfigurationSettings settings,
    TimeProvider time,
    ISoftLockNotifier? notifier = null,
    ILogger<SoftLockService>? logger = null,
    IConfigAudit? audit = null) : ILockService
{
    /// <summary>The permission to break someone else's lock.</summary>
    public static readonly PermissionCode BreakPermission = PermissionCode.FromTrusted("config.locks.break");

    private readonly ILogger _logger = logger ?? NullLogger<SoftLockService>.Instance;

    public async Task<Result<SoftLock>> AcquireAsync(ConfigObjectRef obj, UserId user, CancellationToken ct)
    {
        if (types.Find(obj.Type) is not { } type || !type.SupportsSoftLock)
        {
            return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.LockNotSupported, ("type", obj.Type));
        }

        var permission = type.PermissionFor(ConfigAccess.Edit);
        if (!await authorizer.IsAllowedAsync(user, permission, obj, ct).ConfigureAwait(false))
        {
            return ConfigurationErrors.Forbidden(permission.Value);
        }

        // A lost race means someone changed the lock between our read and our write: read again (bounded, it settles at once).
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var current = await GetAsync(obj, ct).ConfigureAwait(false);
            if (current is not null && current.User != user)
            {
                return HeldBy(current);
            }

            var now = time.GetUtcNow();
            var next = current is null
                ? new SoftLock(Guid.CreateVersion7(), obj, user, now, now + settings.SoftLockDuration)
                : current with { Id = Guid.CreateVersion7(), ExpiresAt = now + settings.SoftLockDuration };
            if (await store.TrySetAsync(next, current?.Id, ct).ConfigureAwait(false))
            {
                await NotifyAsync(new SoftLockChange(current is null ? SoftLockChangeKind.Acquired : SoftLockChangeKind.Renewed, next, null, null), ct).ConfigureAwait(false);
                return next;
            }
        }

        return await GetAsync(obj, ct).ConfigureAwait(false) is { } holder && holder.User != user
            ? HeldBy(holder)
            : Error.Create(ErrorKind.Conflict, CommonErrorCodes.VersionConflict.Value, ("type", obj.Type), ("id", obj.Id));
    }

    public async Task<Result<SoftLock>> RenewAsync(Guid lockId, CancellationToken ct)
    {
        var current = await LiveAsync(await store.FindAsync(lockId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        if (current is null)
        {
            return NotFound(lockId);
        }

        var next = current with { ExpiresAt = time.GetUtcNow() + settings.SoftLockDuration };
        if (!await store.TrySetAsync(next, current.Id, ct).ConfigureAwait(false))
        {
            return NotFound(lockId);
        }

        await NotifyAsync(new SoftLockChange(SoftLockChangeKind.Renewed, next, null, null), ct).ConfigureAwait(false);
        return next;
    }

    public async Task<bool> ReleaseAsync(Guid lockId, CancellationToken ct)
    {
        if (await store.FindAsync(lockId, ct).ConfigureAwait(false) is not { } current || !await store.RemoveAsync(lockId, ct).ConfigureAwait(false))
        {
            return false;
        }

        await NotifyAsync(new SoftLockChange(SoftLockChangeKind.Released, current, null, null), ct).ConfigureAwait(false);
        return true;
    }

    public async Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct) =>
        await LiveAsync(await store.GetAsync(obj, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<SoftLock?> FindAsync(Guid lockId, CancellationToken ct) =>
        await LiveAsync(await store.FindAsync(lockId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<Result> BreakAsync(ConfigObjectRef obj, UserId admin, string reason, CancellationToken ct)
    {
        if (!await authorizer.IsAllowedAsync(admin, BreakPermission, obj, ct).ConfigureAwait(false))
        {
            return ConfigurationErrors.Forbidden(BreakPermission.Value);
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueRequired.Value, ("field", "reason"));
        }

        if (await GetAsync(obj, ct).ConfigureAwait(false) is not { } current || !await store.RemoveAsync(current.Id, ct).ConfigureAwait(false))
        {
            return Error.Create(ErrorKind.NotFound, ConfigurationErrors.LockNotFound, ("type", obj.Type), ("id", obj.Id));
        }

        ConfigurationLog.LockBroken(_logger, obj.Type, obj.Id, current.User.Value, admin.Value, reason);
        await audit.RecordAsync(_logger, "config.lockBroken", obj.Id, a => a.LockBrokenAsync(current, admin, reason, CancellationToken.None)).ConfigureAwait(false);
        await NotifyAsync(new SoftLockChange(SoftLockChangeKind.Broken, current, admin, reason), ct).ConfigureAwait(false);
        return Result.Success();
    }

    private static Error HeldBy(SoftLock holder) =>
        Error.Create(ErrorKind.Conflict, ConfigurationErrors.LockHeldBy, ("user", holder.User.Value), ("since", holder.AcquiredAt));

    private static Error NotFound(Guid lockId) => Error.Create(ErrorKind.NotFound, ConfigurationErrors.LockNotFound, ("lockId", lockId));

    /// <summary>The lock if it has not run out; an expired one is removed (and the expiry broadcast).</summary>
    private async Task<SoftLock?> LiveAsync(SoftLock? stored, CancellationToken ct)
    {
        if (stored is null || stored.ExpiresAt > time.GetUtcNow())
        {
            return stored;
        }

        if (await store.RemoveAsync(stored.Id, ct).ConfigureAwait(false))
        {
            await NotifyAsync(new SoftLockChange(SoftLockChangeKind.Expired, stored, null, null), ct).ConfigureAwait(false);
        }

        return null;
    }

    private async ValueTask NotifyAsync(SoftLockChange change, CancellationToken ct)
    {
        if (notifier is not null)
        {
            await notifier.NotifyAsync(change, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Soft locks in memory (tests, and a single node without the configuration database).</summary>
internal sealed class InMemorySoftLockStore : ISoftLockStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ConfigObjectRef, SoftLock> _locks = [];

    public Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_locks.GetValueOrDefault(obj));
        }
    }

    public Task<SoftLock?> FindAsync(Guid lockId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_locks.Values.FirstOrDefault(l => l.Id == lockId));
        }
    }

    public Task<bool> TrySetAsync(SoftLock softLock, Guid? replaces, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(softLock);
        lock (_gate)
        {
            var current = _locks.GetValueOrDefault(softLock.Ref);
            if (current?.Id != replaces)
            {
                return Task.FromResult(false);
            }

            _locks[softLock.Ref] = softLock;
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveAsync(Guid lockId, CancellationToken ct)
    {
        lock (_gate)
        {
            var current = _locks.Values.FirstOrDefault(l => l.Id == lockId);
            return Task.FromResult(current is not null && _locks.Remove(current.Ref));
        }
    }
}
