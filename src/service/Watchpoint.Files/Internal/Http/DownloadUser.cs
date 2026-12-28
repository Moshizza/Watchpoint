using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Files.Internal.Http;

/// <summary>Who a download ticket was given to: only who they are and from where, nothing of the request that asked.</summary>
/// <param name="UserId">The user.</param>
/// <param name="SessionId">Their session.</param>
/// <param name="ClientKind">The kind of their client.</param>
/// <param name="WorkstationId">The workstation that signed them in.</param>
internal sealed record DownloadHolder(UserId UserId, SessionId SessionId, ClientKind ClientKind, string? WorkstationId);

/// <summary>The holder of a ticket when they use it. Whether they are enabled or an administrator is asked for now, never kept from the time of the ticket.</summary>
internal sealed class DownloadUser(DownloadHolder holder, IUserDirectory users, IPermissionEvaluator evaluator, TimeProvider time) : ICurrentUser
{
    private readonly User? _now = users.Get(holder.UserId).TryGetValue(out var found, out _) && found.Enabled && !(found.ValidFrom > time.GetUtcNow()) && !(found.ValidUntil <= time.GetUtcNow())
        ? found
        : null;

    public bool IsAuthenticated => _now is not null;

    public UserId UserId => holder.UserId;

    public SessionId SessionId => holder.SessionId;

    public ClientKind ClientKind => holder.ClientKind;

    public string? WorkstationId => holder.WorkstationId;

    public bool IsAdministrator => _now?.Administrator == true;

    public string Language => _now?.Language ?? "en";

    public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) =>
        IsAuthenticated ? evaluator.HasPermissionAsync(this, permission, ct) : ValueTask.FromResult(false);

    public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => evaluator.GetVisibleScopeAsync(this, permission, ct);
}

/// <summary>Who holds a ticket, as they are now. Only a download with a ticket asks for this service: a host without users serves the others.</summary>
internal sealed class DownloadUsers(IUserDirectory users, ISessionRegistry sessions, IPermissionEvaluator evaluator, TimeProvider time)
{
    /// <summary>The holder, or <see langword="null"/> when their session has ended or they may not sign in any more.</summary>
    /// <param name="holder">Who the ticket was given to.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ICurrentUser?> FindAsync(DownloadHolder holder, CancellationToken ct)
    {
        var user = new DownloadUser(holder, users, evaluator, time);
        var session = await sessions.GetAsync(holder.SessionId, ct).ConfigureAwait(false);
        return user.IsAuthenticated && !sessions.IsRevoked(holder.SessionId) && session.TryGetValue(out var found, out _) && found.RevokedAt is null
            && found.ExpiresAt > time.GetUtcNow()
            ? user
            : null;
    }
}
