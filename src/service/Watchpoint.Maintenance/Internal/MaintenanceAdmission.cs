using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>Refuses operation-side sign-in and refresh while a site-wide maintenance period is active (spec MNT §5.2).</summary>
internal sealed class MaintenanceAdmission(IMaintenanceStatus status, IUserDirectory users, IRightsEvaluator rights, TimeProvider clock)
    : ISessionAdmission
{
    private const string OperateDuringMaintenance = "operate.duringMaintenance";

    private readonly IMaintenanceStatus _status = status ?? throw new ArgumentNullException(nameof(status));
    private readonly IUserDirectory _users = users ?? throw new ArgumentNullException(nameof(users));
    private readonly IRightsEvaluator _rights = rights ?? throw new ArgumentNullException(nameof(rights));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    // After RGT's permission/seat checks, before LIC (spec IDN §sign-in step 6).
    public int Order => 100;

    public ValueTask<Result> AdmitAsync(User user, ClientContext client, AdmissionPhase phase, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(client);

        if (!_status.IsSiteWide || client.EffectiveSide != SessionSide.Operation)
        {
            return ValueTask.FromResult(Result.Success());
        }

        var now = _clock.GetUtcNow();
        if (user.Administrator || _rights.HasPermission(user.Id, PermissionCode.FromTrusted(OperateDuringMaintenance), now))
        {
            return ValueTask.FromResult(Result.Success());
        }

        var active = _status.Active.FirstOrDefault(p => p.Scope.WholeSite);
        if (active is null)
        {
            return ValueTask.FromResult(Result.Success());
        }

        var startedBy = _users.Get(active.StartedBy).TryGetValue(out var starter, out _) ? starter.DisplayName : active.StartedBy.ToString();
        return ValueTask.FromResult<Result>(MaintenanceErrors.Active(startedBy, active.Reason, active.ExpectedEnd));
    }
}
