using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Automations.Contracts;

/// <summary>
/// Who starts automations from other modules: the rules and procedures of the alarms (spec AUT §7.8). Asked when an automation is published, so that whoever changes it learns
/// of those it would no longer fit. The host connects it.
/// </summary>
public interface IAutomationStarters
{
    /// <summary>Who starts an automation.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="draft">The draft it belongs to: rules and procedures count as they will be after it.</param>
    /// <returns>Them, with what each gives; one that starts it in two ways is there twice.</returns>
    IReadOnlyList<AutomationStarter> StartersOf(AutomationId automation, IDraftView draft);
}

/// <summary>Something that starts an automation.</summary>
/// <param name="By">The rule or procedure.</param>
/// <param name="Parameters">What it gives.</param>
/// <param name="ByHand">Whether an operator starts it, in a procedure (trigger <c>manual</c>), else the system does (trigger <c>called</c>).</param>
public sealed record AutomationStarter(ObjectUse By, JsonElement? Parameters, bool ByHand);
