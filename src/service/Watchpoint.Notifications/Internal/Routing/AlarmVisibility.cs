using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// The console's visibility rule applied to notifications (spec NOT §4 step 4): a user receives an alarm notification only if
/// <c>alarms.view</c> covers the alarm's source (device scope; system alarms need an unrestricted scope or the system-alarms flag) and its
/// priority (the viewer's priority range).
/// </summary>
/// <param name="rights">The rights evaluator.</param>
/// <param name="viewers">The viewer facts (priority range); absent: unrestricted.</param>
internal sealed class AlarmVisibility(IRightsEvaluator rights, IAlarmViewerDirectory? viewers)
{
    public const string ViewPermission = "alarms.view";

    public bool CanSee(UserId user, NotificationContext context, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scope = rights.GetVisibleScope(user, PermissionCode.FromTrusted(ViewPermission), now);
        var viewer = viewers?.Viewer(user) ?? AlarmViewer.Unrestricted;
        var source = context.DeviceId is { } device ? scope.Everything || scope.ContainsDevice(device) : scope.Everything || viewer.SystemAlarms;
        if (!source && context.DeviceId is null && context.LocationId is { } location)
        {
            source = scope.ContainsLocation(location);
        }

        var priority = context.AlarmPriority is not { } p || (p >= viewer.MinPriority && p <= viewer.MaxPriority);
        return source && priority;
    }
}
