using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>How a run stands or ended (spec AUT §7.1).</summary>
internal enum RunStatus
{
    /// <summary>It is running.</summary>
    Running,

    /// <summary>It came to its end.</summary>
    Succeeded,

    /// <summary>A step failed, or the flow said so.</summary>
    Failed,

    /// <summary>Somebody or a newer run ended it.</summary>
    Cancelled,

    /// <summary>It took longer than allowed.</summary>
    TimedOut,
}

/// <summary>The command or group a step sent, once the command service took it.</summary>
/// <param name="Id">The command, or the group.</param>
/// <param name="Group">Whether it is a group.</param>
/// <param name="Count">The devices.</param>
internal sealed record SentCommand(CommandId Id, bool Group, int Count);

/// <summary>The step under way: from where to look for what it did.</summary>
/// <param name="At">When it was started.</param>
/// <param name="Log">What <c>WP_LOG</c> had been read up to by then: the records of the step come after it.</param>
/// <param name="System">Where <c>WP_SYS</c> ended then, for a step that can send a group.</param>
/// <param name="Record">The record that started it: tells the engine that wrote it from another one.</param>
internal sealed record StepUnderWay(DateTimeOffset At, long Log, long System, Guid Record);

/// <summary>A run (spec AUT §7.1): everything needed to go on with it, on this node or another one.</summary>
/// <param name="Id">The run.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Version">The version it started with and stays on.</param>
/// <param name="Chain">The automations whose commands led here, the first one first.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Vars">The variables.</param>
/// <param name="Results">The results of the command steps, by <c>step.count</c>.</param>
/// <param name="Next">The next step, or the one under way; <see langword="null"/>: none is left.</param>
/// <param name="UnderWay">Whether <paramref name="Next"/> has been started: its effect may have happened.</param>
/// <param name="Steps">The steps begun so far; numbers them, also over a restart.</param>
/// <param name="Status">How it stands.</param>
/// <param name="Error">Why it did not succeed: a code.</param>
/// <param name="Message">What the flow says at its end.</param>
/// <param name="RequestedAt">When the reason for the run happened.</param>
/// <param name="Key">The value runs of the automation are told apart by.</param>
/// <param name="Current">The step under way.</param>
/// <param name="Sent">What the step under way sent.</param>
internal sealed record RunState(AutomationRunId Id, AutomationId Automation, long Version, IReadOnlyList<AutomationId> Chain, DateTimeOffset StartedAt,
    IReadOnlyDictionary<string, WpValue> Trigger, IReadOnlyDictionary<string, WpValue> Vars, IReadOnlyDictionary<string, WpValue> Results, string? Next, bool UnderWay = false,
    int Steps = 0, RunStatus Status = RunStatus.Running, string? Error = null, string? Message = null,
    DateTimeOffset RequestedAt = default, string? Key = null, StepUnderWay? Current = null, SentCommand? Sent = null)
{
    /// <summary>The state after something happened: the same live, after a restart and on another node.</summary>
    /// <param name="happened">What happened.</param>
    /// <param name="at">When.</param>
    /// <param name="record">The record that says so.</param>
    /// <returns>The state.</returns>
    /// <exception cref="InvalidOperationException">It does not follow from this state.</exception>
    public RunState After(RunEvent happened, DateTimeOffset at = default, Guid record = default)
    {
        if (Status != RunStatus.Running)
        {
            throw new InvalidOperationException($"Run {Id.Value} has ended.");
        }

        switch (happened)
        {
            case RunEvent.StepStarted s when s.Step == Next && !UnderWay:
                return this with { UnderWay = true, Steps = Steps + 1, Current = new StepUnderWay(at, s.Log, s.System, record), Sent = null };
            case RunEvent.CommandSent s when UnderWay && Sent is null:
                return this with { Sent = s.Command };
            case RunEvent.StepCompleted s when s.Step == Next:
                return this with
                {
                    Next = s.Next,
                    Steps = UnderWay ? Steps : Steps + 1,
                    UnderWay = false,
                    Current = null,
                    Sent = null,
                    Vars = s.Vars.Count == 0 ? Vars : Merged(Vars, s.Vars),
                    Results = s.Results.Count == 0 ? Results : Merged(Results, s.Results.ToDictionary(r => $"{s.Step}.{r.Key}", r => r.Value)),
                };
            case RunEvent.Finished f:
                return this with { Status = f.Status, Error = f.Error, Message = f.Message, UnderWay = false, Current = null };
            default:
                throw new InvalidOperationException($"{happened.GetType().Name} does not follow in run {Id.Value} at step {Next}.");
        }
    }

    private static Dictionary<string, WpValue> Merged(IReadOnlyDictionary<string, WpValue> old, IReadOnlyDictionary<string, WpValue> changed)
    {
        var merged = new Dictionary<string, WpValue>(old, StringComparer.Ordinal);
        foreach (var (name, value) in changed)
        {
            merged[name] = value;
        }

        return merged;
    }
}

/// <summary>Something that happened in a run; each one is a record of the log.</summary>
internal abstract record RunEvent
{
    private static readonly IReadOnlyDictionary<string, WpValue> _none = new Dictionary<string, WpValue>();

    private RunEvent()
    {
    }

    /// <summary>A step is about to have an effect.</summary>
    /// <param name="Step">The step.</param>
    /// <param name="Log">What <c>WP_LOG</c> was read up to.</param>
    /// <param name="System">Where <c>WP_SYS</c> ended.</param>
    internal sealed record StepStarted(string Step, long Log = 0, long System = 0) : RunEvent;

    /// <summary>The command service took what the step under way sent.</summary>
    /// <param name="Command">The command.</param>
    internal sealed record CommandSent(SentCommand Command) : RunEvent;

    /// <summary>A step is done.</summary>
    /// <param name="Step">The step.</param>
    /// <param name="Next">The step after it; <see langword="null"/>: none.</param>
    /// <param name="Branch">The branch it took.</param>
    /// <param name="Error">Why it failed, when the flow goes on all the same.</param>
    internal sealed record StepCompleted(string Step, string? Next, string? Branch = null, string? Error = null) : RunEvent
    {
        /// <summary>Gets the variables it changed.</summary>
        public IReadOnlyDictionary<string, WpValue> Vars { get; init; } = _none;

        /// <summary>Gets what it counted.</summary>
        public IReadOnlyDictionary<string, WpValue> Results { get; init; } = _none;
    }

    /// <summary>The run ended.</summary>
    /// <param name="Status">How.</param>
    /// <param name="Error">Why it did not succeed.</param>
    /// <param name="Message">What the flow says.</param>
    /// <param name="Step">The step it ended at.</param>
    /// <param name="Personal">Whether the message can hold personal data.</param>
    internal sealed record Finished(RunStatus Status, string? Error = null, string? Message = null, string? Step = null, bool Personal = false) : RunEvent;
}
