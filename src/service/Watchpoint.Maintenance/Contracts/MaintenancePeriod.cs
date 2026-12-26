using Watchpoint.Kernel.Ids;

namespace Watchpoint.Maintenance.Contracts;

/// <summary>A maintenance period, active or ended (spec MNT §4).</summary>
/// <param name="Id">The period id.</param>
/// <param name="Scope">The scope.</param>
/// <param name="Reason">Why operation is suspended.</param>
/// <param name="StartedBy">Who started it.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="ExpectedEnd">When it is expected to end.</param>
/// <param name="AutoEnd">Whether it ends itself at <paramref name="ExpectedEnd"/>.</param>
/// <param name="Notifications">The notification mode while active.</param>
/// <param name="PauseNonSafetyAutomations">Whether non-safety automations should pause (read by AUT, M8).</param>
/// <param name="NotifyGroup">The group reminded alongside the initiator.</param>
/// <param name="EndedAt">When it ended, or <see langword="null"/> while active.</param>
/// <param name="EndedBy">Who ended it, or <see langword="null"/> for the system.</param>
/// <param name="EndReason">Why it ended, or <see langword="null"/> while active.</param>
/// <param name="Version">The optimistic concurrency version.</param>
public sealed record MaintenancePeriod(
    Guid Id,
    MaintenanceScope Scope,
    string Reason,
    UserId StartedBy,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpectedEnd,
    bool AutoEnd,
    MaintenanceNotificationMode Notifications,
    bool PauseNonSafetyAutomations,
    UserGroupId? NotifyGroup,
    DateTimeOffset? EndedAt,
    UserId? EndedBy,
    MaintenanceEndReason? EndReason,
    long Version)
{
    /// <summary>Gets whether the period is still active.</summary>
    public bool IsActive => EndedAt is null;
}

/// <summary>Request to start a maintenance period (spec MNT §4, §5.1).</summary>
/// <param name="Scope">The scope.</param>
/// <param name="Reason">Why operation is suspended; at least 5 characters.</param>
/// <param name="ExpectedEnd">When it is expected to end; (now + 5 min, now + 30 days].</param>
/// <param name="AutoEnd">Whether it ends itself at <paramref name="ExpectedEnd"/>.</param>
/// <param name="Notifications">The notification mode while active.</param>
/// <param name="PauseNonSafetyAutomations">Whether non-safety automations should pause.</param>
/// <param name="NotifyGroup">The group reminded alongside the initiator.</param>
/// <param name="ImpactConfirmationToken">The token returned by <see cref="IMaintenanceService.PreviewImpactAsync"/> for the same actor and scope.</param>
public sealed record StartMaintenanceRequest(
    MaintenanceScope Scope,
    string Reason,
    DateTimeOffset ExpectedEnd,
    bool AutoEnd = true,
    MaintenanceNotificationMode Notifications = MaintenanceNotificationMode.Continue,
    bool PauseNonSafetyAutomations = false,
    UserGroupId? NotifyGroup = null,
    string ImpactConfirmationToken = "");

/// <summary>A user affected by a prospective or active maintenance period (spec MNT §4).</summary>
/// <param name="UserId">The user.</param>
/// <param name="DisplayName">A display name for the confirmation dialog.</param>
public sealed record ImpactedUser(UserId UserId, string DisplayName);

/// <summary>The impact of starting a maintenance period over a scope (spec MNT §4, §5.1).</summary>
/// <param name="OperationSessionsToClose">How many active operation sessions would be closed.</param>
/// <param name="UsersLockedOut">Users who would lose operation access.</param>
/// <param name="UsersKeepingAccess">Users who would keep access (administrators, holders of <c>operate.duringMaintenance</c> or <c>config.maintenance</c>).</param>
/// <param name="DevicesAffected">How many devices fall under the scope.</param>
/// <param name="OpenAlarmsAffected">How many open alarms are on devices under the scope.</param>
/// <param name="StillRunning">Localisation keys describing what keeps running (events, history, alarms…).</param>
/// <param name="ConfirmationToken">The token to pass back to <see cref="IMaintenanceService.StartAsync"/>, valid 10 minutes.</param>
public sealed record MaintenanceImpact(
    int OperationSessionsToClose,
    IReadOnlyList<ImpactedUser> UsersLockedOut,
    IReadOnlyList<ImpactedUser> UsersKeepingAccess,
    int DevicesAffected,
    int OpenAlarmsAffected,
    IReadOnlyList<string> StillRunning,
    string ConfirmationToken);
