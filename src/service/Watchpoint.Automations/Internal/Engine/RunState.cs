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
internal sealed record RunState(AutomationRunId Id, AutomationId Automation, long Version, IReadOnlyList<AutomationId> Chain, DateTimeOffset StartedAt,
    IReadOnlyDictionary<string, WpValue> Trigger, IReadOnlyDictionary<string, WpValue> Vars, IReadOnlyDictionary<string, WpValue> Results, string? Next, bool UnderWay = false,
    int Steps = 0, RunStatus Status = RunStatus.Running, string? Error = null, string? Message = null)
{
    /// <summary>The state after something happened: the same live, after a restart and on another node.</summary>
    /// <param name="happened">What happened.</param>
    /// <returns>The state.</returns>
    /// <exception cref="InvalidOperationException">It does not follow from this state.</exception>
    public RunState After(RunEvent happened)
    {
        if (Status != RunStatus.Running)
        {
            throw new InvalidOperationException($"Run {Id.Value} has ended.");
        }

        switch (happened)
        {
            case RunEvent.StepStarted s when s.Step == Next && !UnderWay:
                return this with { UnderWay = true, Steps = Steps + 1 };
            case RunEvent.StepCompleted s when s.Step == Next:
                return this with
                {
                    Next = s.Next,
                    Steps = UnderWay ? Steps : Steps + 1,
                    UnderWay = false,
                    Vars = s.Vars.Count == 0 ? Vars : Merged(Vars, s.Vars),
                    Results = s.Results.Count == 0 ? Results : Merged(Results, s.Results.ToDictionary(r => $"{s.Step}.{r.Key}", r => r.Value)),
                };
            case RunEvent.Finished f:
                return this with { Status = f.Status, Error = f.Error, Message = f.Message, UnderWay = false };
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
    internal sealed record StepStarted(string Step) : RunEvent;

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
    internal sealed record Finished(RunStatus Status, string? Error = null, string? Message = null, string? Step = null) : RunEvent;
}
