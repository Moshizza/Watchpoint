using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Contracts;

/// <summary>Starts automations for other modules (spec AUT §7.8), and says beforehand whether it could.</summary>
public interface IAutomationStarts
{
    /// <summary>Whether an automation can be started with these values.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="parameters">What it is given.</param>
    /// <param name="byHand">Whether a person starts it (trigger <c>manual</c>), else the system does (trigger <c>called</c>).</param>
    /// <param name="draft">The draft it belongs to: automations count as they will be after it.</param>
    /// <returns>Success, or why not; what is wrong with the values has the path of the value.</returns>
    Result Check(AutomationId automation, JsonElement? parameters, bool byHand, IDraftView? draft = null);

    /// <summary>Whether a user may start an automation: the right for its whole place.</summary>
    /// <param name="user">The user.</param>
    /// <param name="automation">The automation.</param>
    /// <param name="draft">The draft it belongs to: automations count as they will be after it.</param>
    /// <returns>Whether they may; not one that is gone.</returns>
    bool May(UserId user, AutomationId automation, IDraftView? draft = null);

    /// <summary>Whether starting it, or having it started, needs a fresh proof: it or anything it starts can do something critical (spec AUT §5.1, §5.2).</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="draft">The draft it belongs to: automations count as they will be after it.</param>
    /// <returns>Whether it does.</returns>
    bool NeedsProof(AutomationId automation, IDraftView? draft = null);

    /// <summary>Finds an automation that a user sees or may start.</summary>
    /// <param name="user">The user.</param>
    /// <param name="keyOrId">Its key, or its id.</param>
    /// <returns>The automation; <see langword="null"/> when there is none that they may know of.</returns>
    AutomationId? Find(UserId user, string keyOrId);

    /// <summary>Asks for a run. Whether it runs is decided a moment later by the rules of every start, and is in the list of runs.</summary>
    /// <param name="start">The start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The run when it was asked for, now or before; else why it cannot be started.</returns>
    Task<Result<AutomationRunId>> StartAsync(AutomationStart start, CancellationToken ct);

    /// <summary>Waits until it is decided whether a run begins, or until it has ended.</summary>
    /// <param name="run">The run, asked for a moment ago.</param>
    /// <param name="untilEnded">Whether to wait for its end.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What became of it; <see langword="null"/> when that cannot be told: the log of the runs was replaced.</returns>
    Task<AutomationOutcome?> WaitAsync(AutomationRunId run, bool untilEnded, CancellationToken ct);
}

/// <summary>What became of a start.</summary>
/// <param name="Started">Whether the run began or waits for its turn; not one that the rules for starts refused.</param>
/// <param name="Error">Why it did not begin, or why it did not succeed.</param>
public sealed record AutomationOutcome(bool Started, string? Error);

/// <summary>A start of an automation by an alarm or a script.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Parameters">What it is given.</param>
/// <param name="Identity">Who has it started: they need the right.</param>
/// <param name="Reason">What asks for it: the same reason at the same time starts it once.</param>
/// <param name="At">When the reason happened.</param>
/// <param name="Caller">The key of the alarm rule, or <c>script.</c> and the key of the script.</param>
/// <param name="Alarm">The alarm; <see langword="null"/> when a script starts it.</param>
/// <param name="Cause">The run that led to it, if one did: for the rule against loops.</param>
public sealed record AutomationStart(AutomationId Automation, JsonElement? Parameters, UserId Identity, string Reason, DateTimeOffset At, string Caller, AlarmId? Alarm, AutomationRunId? Cause)
{
    /// <summary>Gets the script that led to it, or starts it itself when there is no alarm (spec SCR §7).</summary>
    public ScriptCause? Script { get; init; }
}
