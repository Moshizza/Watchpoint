using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Licensing.Tests.Internal.UsageCalculation;

/// <summary>Minimal <see cref="ISessionRegistry"/> fake: only <see cref="ListActive"/> is used by <c>UsageCalculator</c>.</summary>
internal sealed class FakeSessionRegistry : ISessionRegistry
{
    public List<Session> Active { get; } = [];

    public IReadOnlyList<Session> ListActive(SessionQuery query) => Active;

    public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

    public bool IsRevoked(SessionId id) => false;

    public void Touch(SessionId id)
    {
    }

    public static Session Make(ClientKind kind, string clientInstanceId, UserId? userId = null) => new(
        SessionId.New(), userId ?? UserId.New(), kind, clientInstanceId, WorkstationId: null, RemoteIp: null, UserAgent: null, AppVersion: null,
        CreatedAt: DateTimeOffset.UtcNow, LastActivityAt: DateTimeOffset.UtcNow, ExpiresAt: DateTimeOffset.UtcNow.AddHours(1), RevokedAt: null, RevokedReason: null);
}
