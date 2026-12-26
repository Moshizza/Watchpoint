using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;

namespace Watchpoint.Integrations.Tests.Support;

/// <summary>Access tokens of the API tests: valid while the test holds them.</summary>
internal sealed class FakeTokens : ITokenService
{
    private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

    public string Issue(bool admin, ClientKind kind, UserId? user = null)
    {
        var token = "tok-" + Guid.NewGuid().ToString("N");
        var now = TestTime.Start;
        lock (_issued)
        {
            _issued[token] = new AccessTokenClaims(user ?? UserId.New(), SessionId.New(), kind, null, admin, "en", "urn:test", "watchpoint", now, now.AddMinutes(10), token);
        }

        return token;
    }

    public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

    public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt)
    {
        lock (_issued)
        {
            return Task.FromResult(_issued.TryGetValue(jwt, out var claims) ? Result.Success(claims) : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
        }
    }
}

/// <summary>Sessions of the API tests: never revoked.</summary>
internal sealed class FakeSessions : ISessionRegistry
{
    public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

    public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

    public bool IsRevoked(SessionId id) => false;

    public void Touch(SessionId id)
    {
    }
}

/// <summary>Keeps the audit records it is given.</summary>
internal sealed class RecordingAuditSink : IAuditSink
{
    private readonly List<AuditRecord> _records = [];

    public IReadOnlyList<AuditRecord> Records
    {
        get
        {
            lock (_records)
            {
                return [.. _records];
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether nothing can be written any more: the queue is full and so is the disk.</summary>
    public bool Fails { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Fails)
        {
            throw new IOException("no space left");
        }

        lock (_records)
        {
            _records.Add(record);
        }

        return ValueTask.CompletedTask;
    }
}
