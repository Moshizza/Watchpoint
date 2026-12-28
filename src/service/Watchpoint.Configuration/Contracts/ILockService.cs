using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Contracts;

/// <summary>A soft lock on a large configuration object: one user edits it at a time (spec CFG §9).</summary>
/// <param name="Id">The lock id (what renew and release name).</param>
/// <param name="Ref">The locked object.</param>
/// <param name="User">The user who holds it.</param>
/// <param name="AcquiredAt">When it was taken.</param>
/// <param name="ExpiresAt">When it ends unless renewed.</param>
public sealed record SoftLock(Guid Id, ConfigObjectRef Ref, UserId User, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);

/// <summary>What happened to a soft lock.</summary>
public enum SoftLockChangeKind
{
    /// <summary>Taken.</summary>
    Acquired,

    /// <summary>Extended by its holder.</summary>
    Renewed,

    /// <summary>Given back by its holder.</summary>
    Released,

    /// <summary>Taken away by an administrator.</summary>
    Broken,

    /// <summary>Ran out without being renewed.</summary>
    Expired,
}

/// <summary>A change of a soft lock, as the live topic <c>config</c> broadcasts it.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Lock">The lock (its state before a release, break or expiry).</param>
/// <param name="By">The administrator who broke it, for <see cref="SoftLockChangeKind.Broken"/>.</param>
/// <param name="Reason">The reason given, for <see cref="SoftLockChangeKind.Broken"/>.</param>
public sealed record SoftLockChange(SoftLockChangeKind Kind, SoftLock Lock, UserId? By, string? Reason);

/// <summary>
/// Soft locks (spec CFG §9), only for object types with <see cref="IConfigurableObjectType.SupportsSoftLock"/>. A lock does not
/// stop anyone from viewing the object; it stops edits in drafts by other users (<c>config.lock.held_by</c>).
/// </summary>
public interface ILockService
{
    /// <summary>Takes the lock of an object for <c>Configuration:SoftLockDuration</c> (30 min). The holder taking it again gets it under a new id, with its start; the old id is gone.</summary>
    /// <param name="obj">The object.</param>
    /// <param name="user">The user (needs the edit permission of the type).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock; <c>config.lock.not_supported</c>, <c>config.lock.held_by</c> (args <c>user</c>, <c>since</c>) or <c>common.forbidden</c>.</returns>
    Task<Result<SoftLock>> AcquireAsync(ConfigObjectRef obj, UserId user, CancellationToken ct);

    /// <summary>Extends a lock that has not expired.</summary>
    /// <param name="lockId">The lock.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock with its new expiry, or <c>config.lock.not_found</c> when it expired, was released, broken or taken again by its holder.</returns>
    Task<Result<SoftLock>> RenewAsync(Guid lockId, CancellationToken ct);

    /// <summary>Gives a lock back; nothing happens when it is gone already.</summary>
    /// <param name="lockId">The lock.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when there was no such lock.</returns>
    Task<bool> ReleaseAsync(Guid lockId, CancellationToken ct);

    /// <summary>Gets the lock of an object, if one is held and not expired.</summary>
    /// <param name="obj">The object.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock, or <see langword="null"/>.</returns>
    Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct);

    /// <summary>Gets a lock by id (to check who holds the lock a client renews or releases).</summary>
    /// <param name="lockId">The lock.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock; <see langword="null"/> when expired, released or broken.</returns>
    Task<SoftLock?> FindAsync(Guid lockId, CancellationToken ct);

    /// <summary>Takes a lock away from its holder (permission <c>config.locks.break</c>, with a reason).</summary>
    /// <param name="obj">The object.</param>
    /// <param name="admin">The administrator.</param>
    /// <param name="reason">Why (required).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success; <c>common.forbidden</c>, <c>common.value.required</c> (no reason) or <c>config.lock.not_found</c>.</returns>
    Task<Result> BreakAsync(ConfigObjectRef obj, UserId admin, string reason, CancellationToken ct);
}

/// <summary>Where lock changes go: the live topic <c>config</c> (API, T1.20) registers one; without it changes are not broadcast.</summary>
public interface ISoftLockNotifier
{
    /// <summary>Broadcasts a change. Must not throw.</summary>
    /// <param name="change">The change.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask NotifyAsync(SoftLockChange change, CancellationToken ct);
}

/// <summary>Where soft locks are kept (<c>wp_config.locks</c>, one per object).</summary>
public interface ISoftLockStore
{
    /// <summary>Gets the lock of an object, expired or not.</summary>
    /// <param name="obj">The object.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock, or <see langword="null"/>.</returns>
    Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct);

    /// <summary>Gets a lock by id, expired or not.</summary>
    /// <param name="lockId">The lock.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lock, or <see langword="null"/>.</returns>
    Task<SoftLock?> FindAsync(Guid lockId, CancellationToken ct);

    /// <summary>Stores a lock if the object has no lock, or replaces <paramref name="replaces"/> if it is still the stored one (compare and swap).</summary>
    /// <param name="softLock">The new lock.</param>
    /// <param name="replaces">The lock id the caller saw, or <see langword="null"/> when it saw none.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when someone else changed the object's lock meanwhile.</returns>
    Task<bool> TrySetAsync(SoftLock softLock, Guid? replaces, CancellationToken ct);

    /// <summary>Removes a lock.</summary>
    /// <param name="lockId">The lock.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when it was not there.</returns>
    Task<bool> RemoveAsync(Guid lockId, CancellationToken ct);
}
