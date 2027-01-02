using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Sessions;

/// <summary>In-memory and DbContext-backed session registry (spec IDN §6.3).</summary>
internal sealed class SessionRegistry : ISessionRegistry, IDisposable
{
    /// <summary>How often a node of a cluster reads what the others changed.</summary>
    public static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(2);

    /// <summary>How far a read goes back before the last one: rows committed later than the time they carry.</summary>
    public static readonly TimeSpan ReadOverlap = TimeSpan.FromMinutes(5);

    /// <summary>After this time without a read a node cannot vouch for a session any more (<see cref="MayMissRevocations"/>).</summary>
    public static readonly TimeSpan UnconfirmedAfter = TimeSpan.FromSeconds(60);

    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly ISessionEventSink? _eventSink;
    private readonly TimeProvider _clock;
    private readonly ILogger<SessionRegistry>? _logger;

    // Fast in-memory lookup of active sessions
    private readonly ConcurrentDictionary<SessionId, Session> _activeSessions = new();

    // Fast in-memory set of revoked session IDs (O(1) checks per request, spec IDN §6.2)
    private readonly ConcurrentDictionary<SessionId, DateTimeOffset> _revokedSessions = new();

    // Throttling for Touch: last persisted instant per session
    private readonly ConcurrentDictionary<SessionId, DateTimeOffset> _lastPersistedTouch = new();

    // Serialises the database part of revocations, so that one session is revoked (and published) once.
    private readonly SemaphoreSlim _revokeGate = new(1, 1);

    // One read of the table at a time; guards _readUntil.
    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly IDatabaseClock? _databaseClock;
    private readonly IWorkOwnership? _ownership;
    private DateTimeOffset _readUntil;
    private long _lastRead;
    private volatile bool _loaded;
    private int _additions;

    public SessionRegistry(
        IDbContextFactory<IdentityDbContext> dbFactory,
        TimeProvider clock,
        ISessionEventSink? eventSink = null,
        ILogger<SessionRegistry>? logger = null,
        IWorkOwnership? ownership = null,
        IDatabaseClock? databaseClock = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _eventSink = eventSink;
        _logger = logger;
        _ownership = ownership;
        _databaseClock = databaseClock;
    }

    /// <summary>Registers an active session newly created by authentication.</summary>
    public async Task RegisterNewSessionAsync(Session session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);

        await LoadAsync(ct).ConfigureAwait(false);
        _activeSessions[session.Id] = session;
        Added();

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Sessions.Add(new SessionEntity
        {
            Id = session.Id,
            UserId = session.UserId,
            ClientKind = session.ClientKind.ToString(),
            ClientInstanceId = session.ClientInstanceId,
            WorkstationId = session.WorkstationId,
            RemoteIp = session.RemoteIp,
            UserAgent = session.UserAgent,
            AppVersion = session.AppVersion,
            CreatedAt = session.CreatedAt,
            LastActivityAt = session.LastActivityAt,
            ExpiresAt = session.ExpiresAt,
            RevokedAt = session.RevokedAt,
            RevokedReason = session.RevokedReason,
            WorkstationVerified = session.WorkstationVerified,
            WorkstationName = session.WorkstationName,
            Side = session.Side.ToString(),
            ChangedAt = await DatabaseNowAsync(db, ct).ConfigureAwait(false),
        });

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether the sessions of the database are in memory.</summary>
    public bool IsLoaded => _loaded;

    /// <summary>Whether other nodes create and revoke sessions too: then the table has to be read again and again.</summary>
    public bool HasOtherNodes => _ownership is { IsClustered: true };

    /// <inheritdoc />
    public bool MayMissRevocations => HasOtherNodes && (!_loaded || _clock.GetElapsedTime(Interlocked.Read(ref _lastRead)) > UnconfirmedAfter);

    /// <summary>
    /// Loads the sessions that have not ended from the database, once: after a restart the revocation set and the active list
    /// would otherwise be empty, so a revoked session's access token would be accepted again and concurrent-session limits and
    /// <see cref="RevokeWhereAsync"/> would miss sessions (spec IDN §6.2, §6.3). Asynchronously: Watchpoint's data sources refuse
    /// to open a connection synchronously (#272).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task LoadAsync(CancellationToken ct) => _loaded ? Task.CompletedTask : ReadAsync(ct);

    /// <summary>
    /// Reads what changed in the table since the last read: the sessions created and revoked by the other nodes (spec IDN §6.2).
    /// The first read takes every session that has not ended. Each read starts <see cref="ReadOverlap"/> before the last one that
    /// succeeded, by the clock of the database, so nothing is missed after failed reads, however many.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReadAsync(CancellationToken ct)
    {
        await _reading.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // From the start of the read: what is revoked while it runs may be missing.
            var started = _clock.GetTimestamp();
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var now = await DatabaseNowAsync(db, ct).ConfigureAwait(false);
            var rows = db.Sessions.AsNoTracking();
            if (_loaded)
            {
                var since = (_readUntil < now ? _readUntil : now) - ReadOverlap;
                rows = rows.Where(s => s.ChangedAt >= since);
            }
            else
            {
                rows = rows.Where(s => s.ExpiresAt > now);
            }

            foreach (var row in await rows.ToListAsync(ct).ConfigureAwait(false))
            {
                Apply(Map(row));
            }

            _readUntil = now;
            Interlocked.Exchange(ref _lastRead, started);
            _loaded = true;
        }
        finally
        {
            _reading.Release();
        }
    }

    private Task<DateTimeOffset> DatabaseNowAsync(IdentityDbContext db, CancellationToken ct) =>
        _databaseClock is null ? Task.FromResult(_clock.GetUtcNow()) : _databaseClock.NowAsync(db, ct);

    // Fails closed: until the revocations are in memory no session is answered for, neither as valid nor as revoked. The node
    // refuses requests until then (HST §6.1).
    private void EnsureLoaded()
    {
        if (!_loaded)
        {
            throw new InvalidOperationException("The sessions are not loaded yet: they are read after the start-up task that loads them (IDN §6.3).");
        }
    }

    // Only adds: a session this node created, touched or revoked meanwhile is newer in memory than the row read, and a
    // revocation is never taken back.
    private void Apply(Session row)
    {
        if (_activeSessions.TryAdd(row.Id, row))
        {
            Added();
        }

        if (row.RevokedAt is { } revokedAt)
        {
            _revokedSessions.TryAdd(row.Id, revokedAt);
            MarkRevoked(row.Id, revokedAt, row.RevokedReason);
        }
    }

    private void MarkRevoked(SessionId id, DateTimeOffset at, string? reason)
    {
        while (_activeSessions.TryGetValue(id, out var current) && current.RevokedAt is null &&
               !_activeSessions.TryUpdate(id, current with { RevokedAt = at, RevokedReason = reason }, current))
        {
        }
    }

    private void Added()
    {
        if (Interlocked.Increment(ref _additions) % 256 == 0)
        {
            Prune();
        }
    }

    // Forgets sessions that ended more than a day ago, so the in-memory sets do not grow for ever.
    private void Prune()
    {
        var limit = _clock.GetUtcNow() - TimeSpan.FromDays(1);
        foreach (var session in _activeSessions.Values)
        {
            if (session.ExpiresAt < limit)
            {
                _activeSessions.TryRemove(session.Id, out _);
                _revokedSessions.TryRemove(session.Id, out _);
                _lastPersistedTouch.TryRemove(session.Id, out _);
            }
        }
    }

    private static Session Map(SessionEntity entity)
    {
        if (!Enum.TryParse<ClientKind>(entity.ClientKind, out var clientKind))
        {
            clientKind = ClientKind.Desktop;
        }

        // Sessions older than the column have no side: they count as operation sessions, as before.
        _ = Enum.TryParse<SessionSide>(entity.Side, out var side);

        return new Session(
            entity.Id,
            entity.UserId,
            clientKind,
            entity.ClientInstanceId,
            entity.WorkstationId,
            entity.RemoteIp,
            entity.UserAgent,
            entity.AppVersion,
            entity.CreatedAt,
            entity.LastActivityAt,
            entity.ExpiresAt,
            entity.RevokedAt,
            entity.RevokedReason,
            entity.WorkstationVerified,
            side,
            entity.WorkstationName);
    }

    public IReadOnlyList<Session> ListActive(SessionQuery query)
    {
        EnsureLoaded();
        var now = _clock.GetUtcNow();
        var result = new List<Session>();

        foreach (var session in _activeSessions.Values)
        {
            if (session.RevokedAt is not null || IsRevoked(session.Id) || session.ExpiresAt <= now)
            {
                continue;
            }

            if (query.UserId is { } uid && session.UserId != uid)
            {
                continue;
            }

            if (query.ClientKind is { } ck && session.ClientKind != ck)
            {
                continue;
            }

            result.Add(session);
        }

        return result;
    }

    public async Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct)
    {
        EnsureLoaded();
        if (_activeSessions.TryGetValue(id, out var session))
        {
            return session;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var entity = await db.Sessions.FindAsync([id], ct).ConfigureAwait(false);
        if (entity is null)
        {
            return Error.NotFound("identity.session.not_found", ("sessionId", id.ToString()));
        }

        // Never replace a newer in-memory value (e.g. one revoked meanwhile) by the row just read.
        var loaded = _activeSessions.GetOrAdd(id, Map(entity));
        if (loaded.RevokedAt is not null)
        {
            _revokedSessions.TryAdd(id, loaded.RevokedAt.Value);
        }

        return loaded;
    }

    public async Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct)
    {
        await EndAsync(id, reason, null, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Revokes a session; only the call that really ended it writes that down.</summary>
    /// <param name="id">The session.</param>
    /// <param name="reason">Why.</param>
    /// <param name="record">Writes it down, before anybody else is told.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>When it is done.</returns>
    public async Task EndAsync(SessionId id, string reason, Func<Session, ValueTask>? record, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();

        // In memory first: the session is refused from this instant, whatever happens to the database write.
        _revokedSessions.TryAdd(id, now);
        MarkRevoked(id, now, reason);

        Session? revoked = null;
        await _revokeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var entity = await db.Sessions.AsTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);

            // Revoking twice keeps the first instant and reason and is published once.
            if (entity is not null && entity.RevokedAt is null)
            {
                entity.RevokedAt = now;
                entity.RevokedReason = reason;
                entity.ChangedAt = await DatabaseNowAsync(db, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                revoked = Map(entity);
            }
        }
        finally
        {
            _revokeGate.Release();
        }

        if (revoked is not null)
        {
            if (_logger is not null)
            {
                IdentityLog.SessionRevoked(_logger, id.ToString(), reason);
            }

            if (record is not null)
            {
                await record(revoked).ConfigureAwait(false);
            }

            if (_eventSink is not null)
            {
                await _eventSink.PublishSessionRevokedAsync(id, revoked.UserId, reason, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(false);
        var sessionsToRevoke = _activeSessions.Values
            .Where(s => s.UserId == user && s.RevokedAt is null && !IsRevoked(s.Id))
            .Select(s => s.Id)
            .ToList();

        // Also check DB for sessions
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var dbSessions = await db.Sessions
            .Where(s => s.UserId == user && s.RevokedAt == null)
            .Select(s => s.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var sid in dbSessions)
        {
            if (!sessionsToRevoke.Contains(sid))
            {
                sessionsToRevoke.Add(sid);
            }
        }

        var count = 0;
        foreach (var sid in sessionsToRevoke)
        {
            await RevokeAsync(sid, reason, actor, ct).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    public async Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        // Also the sessions that another node created a moment ago.
        await (HasOtherNodes ? ReadAsync(ct) : LoadAsync(ct)).ConfigureAwait(false);
        var sessionsToRevoke = _activeSessions.Values
            .Where(s => s.RevokedAt is null && !IsRevoked(s.Id) && predicate(s))
            .Select(s => s.Id)
            .ToList();

        var count = 0;
        foreach (var sid in sessionsToRevoke)
        {
            await RevokeAsync(sid, reason, null, ct).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    public bool IsRevoked(SessionId id)
    {
        EnsureLoaded();
        return _revokedSessions.ContainsKey(id);
    }

    public void Touch(SessionId id)
    {
        var now = _clock.GetUtcNow();

        // Compare-and-swap: a plain write could put back a copy read before a concurrent revocation.
        while (_activeSessions.TryGetValue(id, out var session) &&
               !_activeSessions.TryUpdate(id, session with { LastActivityAt = now }, session))
        {
        }

        if (_lastPersistedTouch.TryGetValue(id, out var last) && (now - last) < TimeSpan.FromSeconds(60))
        {
            return;
        }

        _lastPersistedTouch[id] = now;

        _ = Task.Run(async () =>
        {
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);
                var entity = await db.Sessions.AsTracking().FirstOrDefaultAsync(s => s.Id == id).ConfigureAwait(false);
                if (entity is not null)
                {
                    entity.LastActivityAt = now;
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // Throttled background persist failure is non-fatal
            }
        });
    }

    public void Dispose()
    {
        _revokeGate.Dispose();
        _reading.Dispose();
    }
}
