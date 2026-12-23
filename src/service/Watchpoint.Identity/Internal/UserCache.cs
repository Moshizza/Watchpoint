using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Internal;

/// <summary>
/// The users of the directory in memory, so that the synchronous reads of <see cref="IUserDirectory"/> (<c>Get</c>,
/// <c>FindByLogin</c>, <c>Query</c>) never open a database connection: Watchpoint opens connections asynchronously only
/// (STO), and a synchronous open failed whenever the pool had to open a new physical connection (#272).
/// Loaded and refreshed asynchronously (<see cref="UserCacheRefresher"/>); local writes update it at once; a refresh picks
/// up the writes of other nodes.
/// </summary>
internal sealed class UserCache : IDisposable
{
    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly Lock _gate = new();

    private readonly SemaphoreSlim _refreshing = new(1, 1);

    // Local writes since the start of a refresh: it may have read the rows before them. The higher row version wins.
    private readonly Dictionary<UserId, (long At, Entry Entry)> _written = [];

    // The row version each deleted user was deleted at: a write or a read from before the deletion never brings the user back. Only a
    // published configuration that restores the account does (IDN §4.1), with a higher version.
    private readonly Dictionary<UserId, long> _deleted = [];
    private long _sequence;
    private Snapshot? _snapshot;
    private int _refreshRequested;

    public UserCache(IDbContextFactory<IdentityDbContext> dbFactory)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    /// <summary>Raised when a read missed after the first load: a refresh should run soon (another node may have written).</summary>
    public event Action? RefreshRequested;

    /// <summary>The users not deleted, or <see langword="null"/> until the first load completed.</summary>
    public Snapshot? Current => Volatile.Read(ref _snapshot);

    /// <summary>The users not deleted.</summary>
    /// <exception cref="InvalidOperationException">The first load has not completed.</exception>
    public Snapshot Loaded => Current
        ?? throw new InvalidOperationException("The users are not loaded yet: they are read after the start-up task that loads them (IDN §4).");

    /// <inheritdoc />
    public void Dispose() => _refreshing.Dispose();

    /// <summary>
    /// Records a user just written by this node (deleted users leave the cache). Two writers can arrive here in the other order
    /// than they saved: an older row version never replaces a newer one, nor a deletion.
    /// </summary>
    /// <param name="entity">The saved row.</param>
    public void Put(UserEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        lock (_gate)
        {
            if (entity.DeletedAt is not null)
            {
                Deleted(entity.Id, entity.RowVersion);
                _written.Remove(entity.Id);
                _snapshot = _snapshot?.Without(entity.Id);
                return;
            }

            var known = _snapshot?.ById.GetValueOrDefault(entity.Id) ?? _written.GetValueOrDefault(entity.Id).Entry;
            if (IsDeleted(entity.Id, entity.RowVersion) || known?.User.Version > entity.RowVersion)
            {
                return;
            }

            var entry = Entry.Of(entity);
            _written[entity.Id] = (++_sequence, entry);
            _snapshot = _snapshot?.With(entry);
        }
    }

    /// <summary>Asks for a refresh after a miss (at most one pending request).</summary>
    public void RequestRefresh()
    {
        if (Current is not null && Interlocked.Exchange(ref _refreshRequested, 1) == 0)
        {
            RefreshRequested?.Invoke();
        }
    }

    /// <summary>Reads every user not deleted and replaces the cache, keeping what this node wrote meanwhile.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The users added, changed or removed compared to the previous cache (none on the first load).</returns>
    public async Task<IReadOnlyList<UserChangedEventArgs>> RefreshAsync(CancellationToken ct)
    {
        // One at a time: a read that started earlier never replaces the result of a later one.
        await _refreshing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RefreshCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    private async Task<IReadOnlyList<UserChangedEventArgs>> RefreshCoreAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _refreshRequested, 0);
        long start;
        lock (_gate)
        {
            start = _sequence;
        }

        List<UserEntity> rows;
        Dictionary<UserId, long> deleted;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            rows = await db.Users.AsNoTracking().Where(u => u.DeletedAt == null).ToListAsync(ct).ConfigureAwait(false);
            deleted = await db.Users.AsNoTracking().Where(u => u.DeletedAt != null).Select(u => new { u.Id, u.RowVersion }).ToDictionaryAsync(u => u.Id, u => u.RowVersion, ct)
                .ConfigureAwait(false);
        }

        var loaded = rows.Select(Entry.Of).ToDictionary(e => e.User.Id);
        lock (_gate)
        {
            var previous = _snapshot;
            foreach (var (id, version) in deleted)
            {
                Deleted(id, version);
            }

            var byId = loaded.Where(u => !IsDeleted(u.Key, u.Value.User.Version)).ToImmutableDictionary().ToBuilder();

            // What this node wrote during the read stays, unless the read found a newer version or this node created the user
            // before the read and the row is gone.
            foreach (var (id, (at, local)) in _written)
            {
                if (byId.TryGetValue(id, out var read) ? local.User.Version > read.User.Version : at > start && !IsDeleted(id, local.User.Version))
                {
                    byId[id] = local;
                }
            }

            var next = new Snapshot(byId.ToImmutable());
            _snapshot = next;
            foreach (var id in _written.Where(w => w.Value.At <= start).Select(w => w.Key).ToList())
            {
                _written.Remove(id);
            }

            if (previous is null)
            {
                return [];
            }

            foreach (var (id, gone) in previous.ById.Where(u => !next.ById.ContainsKey(u.Key)))
            {
                Deleted(id, gone.User.Version);
            }

            return Differences(previous, next);
        }
    }

    private void Deleted(UserId id, long version) => _deleted[id] = Math.Max(version, _deleted.GetValueOrDefault(id));

    private bool IsDeleted(UserId id, long version) => _deleted.TryGetValue(id, out var at) && version <= at;

    private static List<UserChangedEventArgs> Differences(Snapshot before, Snapshot after)
    {
        var changes = new List<UserChangedEventArgs>();
        foreach (var (id, entry) in after.ById)
        {
            if (!before.ById.TryGetValue(id, out var old))
            {
                changes.Add(new UserChangedEventArgs(id, "Created"));
            }
            else if (old.User.Version != entry.User.Version)
            {
                changes.Add(new UserChangedEventArgs(id, "Updated"));
            }
        }

        changes.AddRange(before.ById.Keys.Where(id => !after.ById.ContainsKey(id)).Select(id => new UserChangedEventArgs(id, "Deleted")));
        return changes;
    }

    /// <summary>A user with its normalized login (the search and ordering key).</summary>
    /// <param name="User">The user.</param>
    /// <param name="LoginNorm">The normalized login.</param>
    internal sealed record Entry(User User, string LoginNorm)
    {
        public static Entry Of(UserEntity entity) => new(UserDirectory.MapToUser(entity), entity.LoginNorm);
    }

    /// <summary>An immutable view of the users not deleted.</summary>
    /// <param name="ById">The users by id.</param>
    internal sealed record Snapshot(ImmutableDictionary<UserId, Entry> ById)
    {
        private ImmutableDictionary<string, UserId>? _byLogin;

        /// <summary>The users by normalized login.</summary>
        public ImmutableDictionary<string, UserId> ByLogin =>
            _byLogin ??= ById.Values.ToImmutableDictionary(e => e.LoginNorm, e => e.User.Id, StringComparer.Ordinal);

        public Snapshot With(Entry entry) => new(ById.SetItem(entry.User.Id, entry));

        public Snapshot Without(UserId id) => new(ById.Remove(id));
    }
}
