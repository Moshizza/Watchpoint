using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>
/// Active session record (spec IDN §6.3). <paramref name="WorkstationVerified"/>: the desktop workstation proved its
/// certificate (spec IDN §12). <paramref name="Side"/>: which UI the session was signed into (spec MNT §5.1, §5.2),
/// copied from <see cref="ClientContext.EffectiveSide"/> at sign-in. <paramref name="WorkstationName"/>: the name the client gave its
/// workstation, not verified; <see langword="null"/> for a workstation that proved itself (its name comes from its enrolment).
/// </summary>
public sealed record Session(
    SessionId Id,
    UserId UserId,
    ClientKind ClientKind,
    string ClientInstanceId,
    string? WorkstationId,
    string? RemoteIp,
    string? UserAgent,
    string? AppVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    bool WorkstationVerified = false,
    SessionSide Side = SessionSide.Operation,
    string? WorkstationName = null);

/// <summary>Query filters for active sessions.</summary>
/// <param name="UserId">Optional user id filter.</param>
/// <param name="ClientKind">Optional client kind filter.</param>
public sealed record SessionQuery(UserId? UserId = null, ClientKind? ClientKind = null);

/// <summary>Registry and manager for active client sessions (spec IDN §6.3).</summary>
public interface ISessionRegistry
{
    /// <summary>Lists active sessions matching the query.</summary>
    /// <param name="query">Filter query.</param>
    /// <returns>Active sessions.</returns>
    IReadOnlyList<Session> ListActive(SessionQuery query);

    /// <summary>
    /// Gets a session by id: from memory, or else from the database (a session this node does not know, e.g. created by
    /// another node). A revoked or expired session is returned as such: the caller checks, <see cref="IsRevoked"/> included.
    /// </summary>
    /// <param name="id">The session id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The session, or <c>identity.session.not_found</c>. A failed read throws.</returns>
    Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct);

    /// <summary>Revokes a specific session.</summary>
    /// <param name="id">The session id.</param>
    /// <param name="reason">The revocation reason.</param>
    /// <param name="actor">The actor performing revocation, or null for system.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success or error.</returns>
    Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct);

    /// <summary>Revokes all sessions belonging to a user.</summary>
    /// <param name="user">The user identifier.</param>
    /// <param name="reason">The revocation reason.</param>
    /// <param name="actor">The actor performing revocation, or null for system.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The count of revoked sessions.</returns>
    Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct);

    /// <summary>Revokes sessions matching an arbitrary predicate.</summary>
    /// <param name="predicate">Filter predicate.</param>
    /// <param name="reason">Revocation reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The count of revoked sessions.</returns>
    Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct);

    /// <summary>Checks whether a session has been revoked.</summary>
    /// <param name="id">The session id.</param>
    /// <returns>True if revoked.</returns>
    bool IsRevoked(SessionId id);

    /// <summary>
    /// Gets a value indicating whether this node cannot vouch for a session: other nodes revoke sessions too, and it has not been
    /// able to read their revocations for longer than a minute. <see cref="IsRevoked"/> then answers from what was read last
    /// (spec IDN §6.2). Never on a single node.
    /// </summary>
    bool MayMissRevocations => false;

    /// <summary>Touches session activity; throttled to persist at most every 60s.</summary>
    /// <param name="id">The session id.</param>
    void Touch(SessionId id);
}
