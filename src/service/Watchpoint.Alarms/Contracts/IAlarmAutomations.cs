using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Contracts;

/// <summary>The automations that alarms and procedures start (spec ALM §12, §14); the host connects it to AUT.</summary>
public interface IAlarmAutomations
{
    /// <summary>Whether an automation can be started with these values.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="parameters">What it is given.</param>
    /// <param name="byHand">Whether an operator starts it, in a procedure; else an action of a rule does.</param>
    /// <returns>Success, or why not; what is wrong with the values has the path of the value.</returns>
    Result Check(AutomationId automation, JsonElement? parameters, bool byHand);

    /// <summary>Whether a user may start an automation.</summary>
    /// <param name="user">The user.</param>
    /// <param name="automation">The automation.</param>
    /// <returns>Whether they may.</returns>
    bool May(UserId user, AutomationId automation);

    /// <summary>Whether whoever has it started needs a fresh proof.</summary>
    /// <param name="automation">The automation.</param>
    /// <returns>Whether they do.</returns>
    bool NeedsProof(AutomationId automation);

    /// <summary>Starts an automation; the same start again, also on another node, starts nothing.</summary>
    /// <param name="start">The start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success when it was asked for.</returns>
    Task<Result> StartAsync(AlarmAutomationStart start, CancellationToken ct);
}

/// <summary>An automation that an action of a rule starts.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Parameters">What it is given.</param>
/// <param name="Identity">The identity of the actions (spec ALM §15).</param>
/// <param name="Alarm">The alarm.</param>
/// <param name="RuleKey">The key of its rule.</param>
/// <param name="On">The change of the alarm.</param>
/// <param name="Action">Which action of the rule it is.</param>
/// <param name="At">When the alarm changed.</param>
/// <param name="Cause">The run of an automation that changed the alarm.</param>
public sealed record AlarmAutomationStart(AutomationId Automation, JsonElement? Parameters, UserId Identity, AlarmId Alarm, string RuleKey, AlarmActionOn On, int Action, DateTimeOffset At,
    AutomationRunId? Cause);
