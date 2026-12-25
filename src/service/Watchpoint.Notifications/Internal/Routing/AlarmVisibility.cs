using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Notifications.Internal.Routing;

/// <summary>
/// The console's visibility rule applied to notifications (spec NOT §4 step 4): a user receives an alarm notification only if
/// <c>alarms.view</c> covers the alarm's source (its device, else the system) with its priority. What is no alarm needs the device or the place.
/// </summary>
/// <param name="rights">The rights evaluator.</param>
internal sealed class AlarmVisibility(IRightsEvaluator rights)
{
    public const string ViewPermission = "alarms.view";

    public bool CanSee(UserId user, NotificationContext context, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        var view = PermissionCode.FromTrusted(ViewPermission);
        AuthorizationTarget place = context.DeviceId is { } device ? new AuthorizationTarget.Device(device)
            : context is { AlarmPriority: null, LocationId: { } location } ? new AuthorizationTarget.Location(location)
            : new AuthorizationTarget.System();
        var decision = rights.Authorize(user, view, place, now);
        return context.AlarmPriority is { } priority ? decision.Allows(priority) : decision.Allowed;
    }
}
