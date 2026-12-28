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
