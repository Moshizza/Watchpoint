using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Which rules and procedures start an automation (spec ALM §12, §14); the host connects it to AUT.</summary>
public interface IAlarmAutomationUses
{
    /// <summary>The rules and procedures that start an automation, those that are off included: an override can switch a rule on.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="draft">The draft: rules and procedures count as they will be after it.</param>
    /// <returns>Them, with what each gives.</returns>
    IReadOnlyList<AlarmAutomationUse> UsesOf(AutomationId automation, IDraftView draft);
}

/// <summary>A rule or procedure that starts an automation.</summary>
/// <param name="By">The rule or procedure.</param>
/// <param name="Parameters">What it gives.</param>
/// <param name="ByHand">Whether an operator starts it, in a procedure; else an action of a rule does.</param>
public sealed record AlarmAutomationUse(ObjectUse By, JsonElement? Parameters, bool ByHand);
