using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Identity.Internal.Tokens;

/// <summary>Manages refresh token generation, hashing (SHA-256), rotation, and reuse detection (spec IDN §6.3).</summary>
internal sealed class RefreshTokenStore : IDisposable
{
    /// <summary>How long after its rotation a token sent again by the same client counts as a request of the same moment: it gets nothing and ends nothing (spec IDN §6.3).</summary>
    internal static readonly TimeSpan SameMoment = TimeSpan.FromSeconds(10);

    private readonly IDbContextFactory<IdentityDbContext> _dbFactory;
    private readonly SessionRegistry _sessionRegistry;
    private readonly TimeProvider _clock;
    private readonly RefreshTokenOptions _options;
    private readonly ILogger<RefreshTokenStore>? _logger;
    private readonly IdentityAuditor? _auditor;

    // One rotation at a time per presented token in this process; the rotated_at concurrency token covers other nodes.
    private readonly SemaphoreSlim[] _rotationLocks = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1))];

    public RefreshTokenStore(
        IDbContextFactory<IdentityDbContext> dbFactory,
        SessionRegistry sessionRegistry,
        TimeProvider clock,
        RefreshTokenOptions? options = null,
        ILogger<RefreshTokenStore>? logger = null,
        IdentityAuditor? auditor = null)
    {
        _logger = logger;
        _auditor = auditor;
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _sessionRegistry = sessionRegistry ?? throw new ArgumentNullException(nameof(sessionRegistry));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = options ?? new RefreshTokenOptions(
            IdleLifetime: TimeSpan.FromHours(12),
            WebMaxSessionLength: TimeSpan.FromHours(12),
            DesktopMaxSessionLength: TimeSpan.FromDays(7),
            MobileMaxSessionLength: TimeSpan.FromDays(30));
    }

    /// <summary>Creates and persists an initial refresh token for a newly created session.</summary>
    public async Task<(string RefreshToken, DateTimeOffset ExpiresAt)> CreateRefreshTokenAsync(Session session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Base64UrlEncode(tokenBytes);
        var hash = ComputeHash(token);

        var now = _clock.GetUtcNow();
        var expiresAt = CalculateExpiration(now, session);

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            TokenHash = hash,
            SessionId = session.Id,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return (token, expiresAt);
    }

    /// <summary>Rotates an existing refresh token, issuing a new one and detecting reuse (spec IDN §6.3).</summary>
    public Task<Result<(string NewToken, DateTimeOffset NewExpiresAt, Session Session, bool Repeated)>> RotateRefreshTokenAsync(
        string presentedToken,
        ClientContext client,
        CancellationToken ct) =>
        RotateRefreshTokenAsync(presentedToken, client, null, ct);

    /// <summary>
    /// Rotates an existing refresh token. The token is validated and claimed first (one refresh at a time per token;
    /// an already rotated token is a reuse), then <paramref name="admit"/> decides (user and admission checks), and
    /// the token is rotated only when it allows: a refusal leaves the token as it was (spec IDN §6.3).
    /// <c>Repeated</c> says that the token of before was taken again, because the answer with its successor was lost.
    /// </summary>
    public async Task<Result<(string NewToken, DateTimeOffset NewExpiresAt, Session Session, bool Repeated)>> RotateRefreshTokenAsync(
        string presentedToken,
        ClientContext client,
        Func<Session, CancellationToken, Task<Result>>? admit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(presentedToken))
        {
            return IdentityErrors.RefreshInvalid();
        }

        var presentedHash = ComputeHash(presentedToken);

        // Two refreshes with the same token must not both rotate it (that would fork the token family and hide a
        // theft): the second one sees rotated_at set (spec IDN §6.3).
        var gate = _rotationLocks[(int)((uint)string.GetHashCode(presentedHash, StringComparison.Ordinal) % (uint)_rotationLocks.Length)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RotateCoreAsync(presentedHash, client, admit, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Result<(string NewToken, DateTimeOffset NewExpiresAt, Session Session, bool Repeated)>> RotateCoreAsync(
        string presentedHash,
        ClientContext client,
        Func<Session, CancellationToken, Task<Result>>? admit,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();

        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // The token and its successor in one statement: read one after the other, a refresh of another node in between would look like a reuse.
        var found = await db.RefreshTokens.AsTracking().Where(r => r.TokenHash == presentedHash)
            .LeftJoin(db.RefreshTokens.AsTracking(), r => r.ReplacedByHash, n => n.TokenHash, (r, n) => new { Token = r, Successor = n })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (found is null)
        {
            return IdentityErrors.RefreshInvalid();
        }

        var tokenEntity = found.Token;

        // Reuse detection: already rotated token presented -> revoke the whole session. Not so for the client of the session
        // when another request was first a moment ago, or when the answer with the successor was lost.
        RefreshTokenEntity? lost = null;
        if (tokenEntity.RotatedAt is { } rotatedAt)
        {
            if (!await IsOpenSessionOfAsync(db, tokenEntity.SessionId, client, ct).ConfigureAwait(false))
            {
                return await ReuseDetectedAsync(tokenEntity.SessionId, client).ConfigureAwait(false);
            }

            // The tabs of a browser share one cookie, so there the new token may even have been used by then.
            lost = found.Successor is { RotatedAt: null } unused ? unused : null;
            if (now - rotatedAt <= SameMoment && (lost is not null || (client.Kind == ClientKind.Web && tokenEntity.ReplacedByHash is not null)))
            {
                return IdentityErrors.RefreshSuperseded();
            }

            if (lost is null || now > tokenEntity.ExpiresAt)
            {
                return await ReuseDetectedAsync(tokenEntity.SessionId, client).ConfigureAwait(false);
            }
        }

        // Check token expiration
        if (now > tokenEntity.ExpiresAt)
        {
            return IdentityErrors.RefreshInvalid();
        }

        // Check session exists and is not revoked
        var sessionResult = await _sessionRegistry.GetAsync(tokenEntity.SessionId, ct).ConfigureAwait(false);
        if (!sessionResult.TryGetValue(out var session, out var sessionError))
        {
            return sessionError;
        }

        // Also in the table: another node may have revoked it a moment ago, and a refresh would continue the session.
        if (session.RevokedAt is not null || _sessionRegistry.IsRevoked(session.Id) ||
            await db.Sessions.AnyAsync(s => s.Id == tokenEntity.SessionId && s.RevokedAt != null, ct).ConfigureAwait(false))
        {
            return IdentityErrors.TokenRevoked();
        }

        // Check binding: same ClientInstanceId and ClientKind
        if (!string.Equals(session.ClientInstanceId, client.ClientInstanceId, StringComparison.Ordinal) ||
            session.ClientKind != client.Kind)
        {
            return IdentityErrors.RefreshInvalid();
        }

        // Check absolute session expiration
        if (now > session.ExpiresAt)
        {
            return IdentityErrors.RefreshInvalid();
        }

        // The token is valid and held by this refresh: now the caller's checks, before anything is written.
        if (admit is not null)
        {
            var admitted = await admit(session, ct).ConfigureAwait(false);
            if (!admitted.IsSuccess)
            {
                return admitted.Error;
            }
        }

        // Generate new token
        var newTokenBytes = RandomNumberGenerator.GetBytes(32);
        var newToken = Base64UrlEncode(newTokenBytes);
        var newHash = ComputeHash(newToken);
        var newExpiresAt = CalculateExpiration(now, session);

        // The successor that nobody used ends with the same write. It has no replacement, so it is never a token of before:
        // presented later, it is a reuse. Its rotated_at also decides between two nodes, and against its own use.
        if (lost is not null)
        {
            lost.RotatedAt = now;
        }

        // Mark old token rotated and link to replacement
        tokenEntity.RotatedAt = now;
        tokenEntity.ReplacedByHash = newHash;

        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            TokenHash = newHash,
            SessionId = session.Id,
            CreatedAt = now,
            ExpiresAt = newExpiresAt,
        });

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Error.Code.Value == "storage.concurrency.conflict")
        {
            // rotated_at is a concurrency token: another request rotated the token, or its successor, between the read and the write.
            return IdentityErrors.RefreshSuperseded();
        }

        return (newToken, newExpiresAt, session, lost is not null);
    }

    /// <summary>Whether the session is alive and belongs to this client: same instance and same kind.</summary>
    private async Task<bool> IsOpenSessionOfAsync(IdentityDbContext db, SessionId id, ClientContext client, CancellationToken ct) =>
        (await _sessionRegistry.GetAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var session, out _)
        && session.ClientKind == client.Kind
        && string.Equals(session.ClientInstanceId, client.ClientInstanceId, StringComparison.Ordinal)
        && session.RevokedAt is null && !_sessionRegistry.IsRevoked(id)
        && !await db.Sessions.AnyAsync(s => s.Id == id && s.RevokedAt != null, ct).ConfigureAwait(false);

    private async Task<Error> ReuseDetectedAsync(SessionId sessionId, ClientContext client)
    {
        // The same token presented again and again is one entry: who has it needs no account to send it.
        await _sessionRegistry.EndAsync(sessionId, "Refresh token reuse detected",
            ended => _auditor?.SessionEndedAsync("identity.tokenTheftDetected", IdentityAuditOutcome.Failure, IdentityAuditSeverity.Sensitive, null, ended, client.Kind.ToString(),
                client.RemoteIp?.ToString()) ?? ValueTask.CompletedTask, CancellationToken.None).ConfigureAwait(false);
        if (_logger is not null)
        {
            IdentityLog.RefreshTokenReuse(_logger, sessionId.ToString());
        }

        return IdentityErrors.RefreshReused();
    }

    public DateTimeOffset CalculateSessionExpiresAt(DateTimeOffset createdAt, ClientKind clientKind, SessionPolicy? userPolicy)
    {
        var maxSession = userPolicy?.MaxSessionLength > TimeSpan.Zero
            ? userPolicy.MaxSessionLength
            : clientKind switch
            {
                ClientKind.Web => _options.WebMaxSessionLength,
                ClientKind.Desktop => _options.DesktopMaxSessionLength,
                ClientKind.Mobile => _options.MobileMaxSessionLength,
                _ => _options.DesktopMaxSessionLength,
            };

        return createdAt + maxSession;
    }

    // Sliding idle lifetime, never beyond the absolute end of the session (which includes the user's policy).
    private DateTimeOffset CalculateExpiration(DateTimeOffset now, Session session)
    {
        var sliding = now + _options.IdleLifetime;
        return sliding < session.ExpiresAt ? sliding : session.ExpiresAt;
    }

    private static string ComputeHash(string token)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(bytes);
    }

    private static string Base64UrlEncode(byte[] input)
    {
        var base64 = Convert.ToBase64String(input);
        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public void Dispose()
    {
        foreach (var gate in _rotationLocks)
        {
            gate.Dispose();
        }
    }
}
