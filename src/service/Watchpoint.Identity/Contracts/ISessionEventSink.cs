using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Contracts;

/// <summary>Told about the revocations made on this node, at once; the other nodes read them from the database (spec IDN §6.2).</summary>
public interface ISessionEventSink
{
    /// <summary>Handles a revocation.</summary>
    /// <param name="sessionId">The session identifier.</param>
    /// <param name="userId">The user identifier.</param>
    /// <param name="reason">The revocation reason.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask PublishSessionRevokedAsync(SessionId sessionId, UserId userId, string reason, CancellationToken ct);
}
