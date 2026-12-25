using System.Text.Json;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>A notification ALM asks for: an escalation step (ALM §11) or a <c>Notify</c> action (ALM §14).</summary>
/// <param name="Alarm">The alarm after the transition.</param>
/// <param name="Reason">Why: <c>escalated</c> or <c>action</c>.</param>
/// <param name="UserGroups">The user groups to notify.</param>
/// <param name="EscalationLevel">The escalation level reached, for <c>escalated</c>.</param>
/// <param name="Parameters">The action parameters (channels, recipients, template), for <c>action</c>.</param>
/// <param name="On">The transition that triggered the action, for <c>action</c>.</param>
/// <param name="At">When the alarm changed, for <c>action</c>: tells two transitions of the same kind apart.</param>
public sealed record AlarmNotification(Alarm Alarm, string Reason, IReadOnlyList<UserGroupId> UserGroups, int? EscalationLevel = null, JsonElement? Parameters = null,
    AlarmActionOn? On = null, DateTimeOffset? At = null);

/// <summary>
/// The notification hook (spec ALM §11, §14): NOT implements it in M5; until then the default implementation logs. Called on the alarm's
/// partition: an implementation queues the delivery and returns at once, and never throws.
/// </summary>
public interface IAlarmNotificationHook
{
    /// <summary>Asks for a notification.</summary>
    /// <param name="notification">The notification.</param>
    void Notify(AlarmNotification notification);
}
