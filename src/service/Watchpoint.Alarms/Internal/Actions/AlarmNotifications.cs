using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>
/// The notifications a transition asks for, inside its record (spec ALM §14.1): everything that was decided when the alarm changed. The rule may be
/// changed or gone, the alarm closed and the maintenance over when the record is read.
/// </summary>
/// <param name="Alarm">The alarm after the transition, without what no message says.</param>
/// <param name="Items">The notifications.</param>
/// <param name="Policy">What <see cref="IAlarmNotificationHook.PolicyNow"/> said.</param>
internal sealed record AlarmNotifications(Alarm Alarm, IReadOnlyList<AlarmNotificationItem> Items, string? Policy)
{
    /// <summary>The index of the notification of an escalation step; actions have theirs.</summary>
    public const int StepIndex = 0xFFF;

    /// <summary>The notifications of a transition.</summary>
    /// <param name="transition">The transition.</param>
    /// <param name="rule">The rule in force.</param>
    /// <param name="hook">Says the policy.</param>
    /// <returns>The notifications, or <see langword="null"/> for none.</returns>
    public static JsonElement? Of(AlarmTransition transition, AlarmRule? rule, IAlarmNotificationHook? hook)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (rule is null || AlarmActionRunner.On(transition.Kind) is not { } on)
        {
            return null;
        }

        var items = new List<AlarmNotificationItem>();
        if (on == AlarmActionOn.Escalated && transition.Detail?.TryGetValue("step", out var s) == true && s is int step && step < rule.Escalation.Count
            && rule.Escalation[step].NotifyGroups is { Count: > 0 } groups)
        {
            items.Add(new AlarmNotificationItem(null, null, groups));
        }

        for (var i = 0; i < rule.Actions.Count; i++)
        {
            if (rule.Actions[i] is { Kind: AlarmActionKind.Notify } action && action.On == on)
            {
                items.Add(new AlarmNotificationItem(i, action.Parameters, []));
            }
        }

        if (items.Count == 0)
        {
            return null;
        }

        var alarm = transition.Alarm with { ProcedureAnswers = new Dictionary<string, ProcedureAnswer>(), LinkedCameras = [], Audience = AlarmAudience.Everyone };
        return JsonSerializer.SerializeToElement(new AlarmNotifications(alarm, items, hook?.PolicyNow(alarm.Source.Device)), AlarmJson.Info<AlarmNotifications>());
    }
}

/// <summary>One notification of a transition.</summary>
/// <param name="Action">The index of the <c>Notify</c> action; <see langword="null"/> for the groups of an escalation step.</param>
/// <param name="Parameters">The parameters of the action.</param>
/// <param name="Groups">The groups of the step.</param>
internal sealed record AlarmNotificationItem(int? Action, JsonElement? Parameters, IReadOnlyList<UserGroupId> Groups);
