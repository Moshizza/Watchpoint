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
internal sealed class UserCache
{
    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly Lock _gate = new();

    // Local writes (null entry: deleted) since the start of a refresh win over what that refresh read (it may predate them).
    private readonly Dictionary<UserId, (long At, Entry? Entry)> _written = [];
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

    /// <summary>Records a user just written by this node (deleted users leave the cache).</summary>
    /// <param name="entity">The saved row.</param>
    public void Put(UserEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        lock (_gate)
        {
            var entry = entity.DeletedAt is null ? Entry.Of(entity) : null;
            _written[entity.Id] = (++_sequence, entry);
            if (_snapshot is { } current)
            {
                _snapshot = entry is not null ? current.With(entry) : current.Without(entity.Id);
            }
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
        Interlocked.Exchange(ref _refreshRequested, 0);
        long start;
        lock (_gate)
        {
            start = _sequence;
        }

        List<UserEntity> rows;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            rows = await db.Users.AsNoTracking().Where(u => u.DeletedAt == null).ToListAsync(ct).ConfigureAwait(false);
        }

        var loaded = rows.Select(Entry.Of).ToDictionary(e => e.User.Id);
        lock (_gate)
        {
            var previous = _snapshot;
            var byId = loaded.ToImmutableDictionary().ToBuilder();

            // What this node wrote during the read stays as written (including users it created or deleted).
            foreach (var (id, (at, local)) in _written)
            {
                if (at <= start)
                {
                    continue;
                }

                if (local is null)
                {
                    byId.Remove(id);
                }
                else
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

            return previous is null ? [] : Differences(previous, next);
        }
    }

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
