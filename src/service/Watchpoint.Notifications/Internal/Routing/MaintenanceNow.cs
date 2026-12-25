using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>The maintenance in force (spec MNT §5): the strictest mode of the active periods that cover a device or a location.</summary>
internal static class MaintenanceNow
{
    /// <summary>Gets the mode.</summary>
    /// <param name="maintenance">The active periods.</param>
    /// <param name="device">The device.</param>
    /// <param name="location">The location.</param>
    /// <returns>The mode, or <see langword="null"/> when none covers them.</returns>
    public static MaintenanceNotificationMode? Of(IMaintenanceStatus? maintenance, DeviceId? device, LocationId? location)
    {
        if (maintenance is null || maintenance.Active.Count == 0)
        {
            return null;
        }

        var covered = maintenance.Active.Where(p => p.IsActive && (p.Scope.WholeSite
            || (device is { } d && maintenance.IsDeviceSuspended(d))
            || (location is { } l && maintenance.IsLocationSuspended(l))));
        MaintenanceNotificationMode? strictest = null;
        foreach (var period in covered)
        {
            strictest = (strictest, period.Notifications) switch
            {
                (_, MaintenanceNotificationMode.Suppress) => MaintenanceNotificationMode.Suppress,
                (MaintenanceNotificationMode.Suppress, _) => MaintenanceNotificationMode.Suppress,
                (_, MaintenanceNotificationMode.CriticalOnly) => MaintenanceNotificationMode.CriticalOnly,
                (null, var m) => m,
                (var s, _) => s,
            };
        }

        return strictest;
    }
}
