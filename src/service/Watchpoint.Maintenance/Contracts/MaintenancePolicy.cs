using Watchpoint.Kernel.Ids;

namespace Watchpoint.Maintenance.Contracts;

/// <summary>
/// Site-wide defaults for maintenance periods (spec MNT §8). Bound from the <c>Maintenance</c> configuration section; a live,
/// editable <c>system.maintenancePolicy</c> CFG document is deferred until configuration supports a singleton settings
/// document (no module has one yet; DEP's <c>system.backup</c> has the same open point).
/// </summary>
/// <param name="DefaultNotificationMode">The default notification mode offered when starting a period.</param>
/// <param name="DefaultAutoEnd">The default auto-end offered when starting a period.</param>
/// <param name="ReminderOffsets">Offsets before <c>ExpectedEnd</c> at which a reminder is sent.</param>
/// <param name="MaxDuration">The maximum span between now and <c>ExpectedEnd</c> allowed when starting or extending.</param>
/// <param name="DefaultNotifyGroup">The group reminded by default, or <see langword="null"/>.</param>
public sealed record MaintenancePolicy(
    MaintenanceNotificationMode DefaultNotificationMode,
    bool DefaultAutoEnd,
    IReadOnlyList<TimeSpan> ReminderOffsets,
    TimeSpan MaxDuration,
    UserGroupId? DefaultNotifyGroup)
{
    /// <summary>The shortest span allowed between now and <c>ExpectedEnd</c>.</summary>
    public static TimeSpan MinDuration { get; } = TimeSpan.FromMinutes(5);

    /// <summary>The spec's documented defaults (MNT §8).</summary>
    public static MaintenancePolicy Default { get; } = new(
        DefaultNotificationMode: MaintenanceNotificationMode.Continue,
        DefaultAutoEnd: true,
        ReminderOffsets: [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(5)],
        MaxDuration: TimeSpan.FromDays(30),
        DefaultNotifyGroup: null);
}
