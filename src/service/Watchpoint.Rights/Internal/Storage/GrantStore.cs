using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>Holds the grants of all users in memory, loaded once at start and written through to persistence.</summary>
internal sealed class GrantStore(IRightsPersistence persistence) : IGrantStore
{
    private readonly ConcurrentDictionary<UserId, IReadOnlyList<RightGrant>> _byUser = new();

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

    public async Task ReplaceAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grants);
        await persistence.SaveGrantsAsync(user, grants, ct).ConfigureAwait(false);
        _byUser[user] = grants;
        Changed?.Invoke(this, new GrantsChangedEventArgs([user]));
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
}
