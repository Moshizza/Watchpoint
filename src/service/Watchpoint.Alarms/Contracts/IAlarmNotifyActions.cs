using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// The <c>Notify</c> actions of the alarm rules (spec ALM §14). The notifications module, which alone knows what is in them, asks before an object
/// goes that one of them names.
/// </summary>
public interface IAlarmNotifyActions
{
    /// <summary>Gets the actions as they are once a draft is published, those of rules that are switched off included. Reads memory.</summary>
    /// <param name="draft">The entries of the draft; empty for the rules in force.</param>
    /// <returns>The actions.</returns>
    IReadOnlyList<AlarmNotifyAction> List(IReadOnlyCollection<DraftEntry> draft);
}

/// <summary>A <c>Notify</c> action of an alarm rule.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Name">The name of the rule.</param>
/// <param name="Parameters">The parameters of the action.</param>
public sealed record AlarmNotifyAction(AlarmRuleId Rule, string Name, JsonElement Parameters);
