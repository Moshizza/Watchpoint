using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>Holds the grants of all users in memory, loaded once at start and written through to persistence.</summary>
internal sealed class GrantStore(IRightsPersistence persistence) : IGrantStore, IDisposable
{
    private readonly ConcurrentDictionary<UserId, IReadOnlyList<RightGrant>> _byUser = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public event EventHandler<GrantsChangedEventArgs>? Changed;

    public async Task LoadAsync(CancellationToken ct)
    {
        _byUser.Clear();
        foreach (var group in (await persistence.LoadGrantsAsync(ct).ConfigureAwait(false)).GroupBy(g => g.User))
        {
            _byUser[group.Key] = [.. group];
        }
    }

    public IReadOnlyList<RightGrant> GetGrants(UserId user) => _byUser.TryGetValue(user, out var g) ? g : [];

    public IReadOnlyCollection<UserId> GetUsers() => [.. _byUser.Keys];

    /// <summary>The users with grants, with their grants.</summary>
    /// <returns>The grants by user.</returns>
    public IReadOnlyList<(UserId User, IReadOnlyList<RightGrant> Grants)> All() => [.. _byUser.Where(g => g.Value.Count > 0).Select(g => (g.Key, g.Value))];

    /// <summary>Holds the direct writes back until the lease is disposed: a publish keeps it from its prepare to its complete or abort (CFG §7.1).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<IDisposable> LockAsync(CancellationToken ct) => WriteLease.EnterAsync(_gate, ct);

    public async Task ReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);
        using (await LockAsync(ct).ConfigureAwait(false))
        {
            await persistence.SaveGrantsAsync(user, grants, ct).ConfigureAwait(false);
            _byUser[user] = grants;
        }

        Changed?.Invoke(this, new GrantsChangedEventArgs([user]));
    }

    public async Task<bool> TryReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, IReadOnlyDictionary<UserId, IReadOnlyList<RightGrant>> basedOn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(basedOn);
        using (await LockAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await persistence.SaveGrantsAsync(user, grants, basedOn, ct).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Error.Code.Value == StorageErrors.ConcurrencyConflictCode)
            {
                await ReloadAllAsync(ct).ConfigureAwait(false);
                return false;
            }

            _byUser[user] = grants;
        }

        Changed?.Invoke(this, new GrantsChangedEventArgs([user]));
        return true;
    }

    /// <summary>Sets grants already persisted (configuration publish, after the commit) and raises <see cref="Changed"/>.</summary>
    /// <param name="changes">The new grants per user.</param>
    public void SetCommitted(IReadOnlyList<(UserId User, IReadOnlyList<RightGrant> Grants)> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        foreach (var (user, grants) in changes)
        {
            _byUser[user] = grants;
        }

        if (changes.Count > 0)
        {
            Changed?.Invoke(this, new GrantsChangedEventArgs([.. changes.Select(c => c.User).Distinct()]));
        }
    }

    /// <summary>Reloads the grants of some users from persistence.</summary>
    /// <param name="users">The users.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReloadAsync(IReadOnlyCollection<UserId> users, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(users);
        var all = (await persistence.LoadGrantsAsync(ct).ConfigureAwait(false)).ToLookup(g => g.User);
        SetCommitted([.. users.Select(u => (u, (IReadOnlyList<RightGrant>)[.. all[u]]))]);
    }

    /// <summary>Reads all grants again and raises <see cref="Changed"/> for the users whose grants differ. The caller holds the lease.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReloadAllAsync(CancellationToken ct)
    {
        var stored = (await persistence.LoadGrantsAsync(ct).ConfigureAwait(false)).ToLookup(g => g.User);
        var changes = new List<(UserId User, IReadOnlyList<RightGrant> Grants)>();
        foreach (var user in stored.Select(g => g.Key).Union(_byUser.Keys))
        {
            IReadOnlyList<RightGrant> now = [.. stored[user]];
            if (GrantsObjectType.VersionOf(now) != GrantsObjectType.VersionOf(GetGrants(user)))
            {
                changes.Add((user, now));
            }
        }

        SetCommitted(changes);
    }

    public void Dispose() => _gate.Dispose();
}
