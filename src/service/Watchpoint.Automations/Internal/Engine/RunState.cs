using System.Text.Json.Serialization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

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
/// <param name="Number">Its number in the run.</param>
/// <param name="At">When it was started.</param>
/// <param name="Log">What <c>WP_LOG</c> had been read up to by then: the records of the step come after it.</param>
/// <param name="System">Where <c>WP_SYS</c> ended then, for a step that can send a group.</param>
/// <param name="Until">When a step that waits stops waiting.</param>
/// <param name="Record">The record that started it: tells the engine that wrote it from another one.</param>
internal sealed record StepUnderWay(int Number, DateTimeOffset At, long Log, long System, DateTimeOffset? Until, Guid Record)
{
    /// <summary>Gets what it asks people.</summary>
    public Question? Question { get; init; }

    /// <summary>Gets the first answer.</summary>
    public GivenAnswer? Answer { get; init; }
}

/// <summary>What somebody answered.</summary>
/// <param name="By">Who.</param>
/// <param name="Name">Their name.</param>
/// <param name="Text">The answer.</param>
internal sealed record GivenAnswer(UserId By, string Name, string Text);

/// <summary>Where a run is in one of its flows (spec AUT §7.1): a run has several while a step holds flows that are under way.</summary>
/// <param name="Next">The next step, or the one under way; <see langword="null"/>: the flow came to its end.</param>
/// <param name="Parent">The flow of the step that holds this one; <see langword="null"/> for the flow of the automation.</param>
/// <param name="Round">How many times it has begun.</param>
/// <param name="Current">The step under way: its effect may have happened.</param>
/// <param name="Sent">What the step under way sent.</param>
internal sealed record Strand(string? Next, string? Parent = null, int Round = 1, StepUnderWay? Current = null, SentCommand? Sent = null);

/// <summary>Why a run does not go on for the moment. A step under way comes to its end; none begins.</summary>
/// <param name="Since">Since when.</param>
/// <param name="By">Who holds it; <see langword="null"/>: maintenance.</param>
internal sealed record RunHold(DateTimeOffset Since, UserId? By);

/// <summary>A run (spec AUT §7.1): everything needed to go on with it, on this node or another one.</summary>
/// <param name="Id">The run.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Version">The version it started with and stays on.</param>
/// <param name="Chain">The automations whose commands led here, the first one first.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Vars">The variables.</param>
/// <param name="Results">The results of the command steps, by <c>step.count</c>.</param>
/// <param name="Strands">Where it is in its flows, by the key of the flow.</param>
/// <param name="Steps">The steps begun so far; numbers them, also over a restart.</param>
/// <param name="Status">How it stands.</param>
/// <param name="Error">Why it did not succeed: a code.</param>
/// <param name="Message">What the flow says at its end.</param>
/// <param name="RequestedAt">When the reason for the run happened.</param>
/// <param name="Key">The value runs of the automation are told apart by.</param>
/// <param name="Holds">Why it does not go on: somebody, maintenance, or both.</param>
/// <param name="HeldFor">How long it was held before; that time does not count for its longest duration.</param>
/// <param name="Script">The script that led to it: what the run does carries it on, so that a ring of scripts and automations ends (spec SCR §8).</param>
internal sealed record RunState(AutomationRunId Id, AutomationId Automation, long Version, IReadOnlyList<AutomationId> Chain, DateTimeOffset StartedAt,
    IReadOnlyDictionary<string, WpValue> Trigger, IReadOnlyDictionary<string, WpValue> Vars, IReadOnlyDictionary<string, WpValue> Results, IReadOnlyDictionary<string, Strand> Strands,
    int Steps = 0, RunStatus Status = RunStatus.Running, string? Error = null, string? Message = null, DateTimeOffset RequestedAt = default, string? Key = null,
    IReadOnlyList<RunHold>? Holds = null, TimeSpan HeldFor = default, ScriptCause? Script = null)
{
    /// <summary>The flows of a run that begins.</summary>
    /// <param name="first">The first step.</param>
    /// <returns>The strands.</returns>
    public static IReadOnlyDictionary<string, Strand> At(string? first) => new Dictionary<string, Strand>(StringComparer.Ordinal) { [string.Empty] = new(first) };

    /// <summary>Gets a value indicating whether it is held.</summary>
    [JsonIgnore]
    public bool IsHeld => Holds is { Count: > 0 };

    /// <summary>Gets since when it is held.</summary>
    [JsonIgnore]
    public DateTimeOffset? HeldSince => IsHeld ? Holds!.Min(h => h.Since) : null;

    /// <summary>Gets the steps the run is at, in all of its flows; a step that holds flows under way counts with theirs.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Places => [.. Strands.OrderBy(s => s.Key, StringComparer.Ordinal).Where(s => s.Value.Next is not null && !Strands.Values.Any(c => c.Parent == s.Key))
        .Select(s => s.Value.Next!)];

    /// <summary>How long it has run, without the time it was held.</summary>
    /// <param name="now">The time.</param>
    /// <returns>The duration.</returns>
    public TimeSpan RanFor(DateTimeOffset now) => (HeldSince ?? now) - StartedAt - HeldFor;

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
            case RunEvent.StepStarted s when s.Number == Steps + 1 && Strands.GetValueOrDefault(s.Strand) is { Current: null } strand && strand.Next == s.Step:
                var opened = new Dictionary<string, Strand>(Strands, StringComparer.Ordinal)
                {
                    [s.Strand] = strand with { Current = new StepUnderWay(s.Number, at, s.Log, s.System, s.Until, record) { Question = s.Question }, Sent = null },
                };
                foreach (var (key, first) in s.Opens)
                {
                    opened[key] = new Strand(first, s.Strand);
                }

                return this with { Steps = s.Number, Strands = opened };
            case RunEvent.CommandSent s when Strands.FirstOrDefault(x => x.Value.Current?.Number == s.Number) is { Value: { Sent: null } strand } sent:
                return With(sent.Key, strand with { Sent = s.Command });
            case RunEvent.TaskAnswered s when Strands.FirstOrDefault(x => x.Value.Current?.Number == s.Number) is { Value.Current: { Question: not null, Answer: null } current } asks:
                return With(asks.Key, asks.Value with { Current = current with { Answer = s.Answer } });
            case RunEvent.RoundStarted s when Strands.GetValueOrDefault(s.Strand) is { Next: null, Current: null, Parent: not null } strand && s.Round == strand.Round + 1:
                return With(s.Strand, strand with { Next = s.First, Round = s.Round });
            case RunEvent.StepCompleted s when Strands.GetValueOrDefault(s.Strand) is { } strand && strand.Next == s.Step && s.Number == (strand.Current?.Number ?? Steps + 1)
                && (strand.Current?.Answer is null || s.Results.TryGetValue("answered", out var answered) && answered.AsBool()):
                // An answer that came just before the time was over counts: the engine looks again.
                var strands = strand.Current is null || !Strands.Values.Any(x => x.Parent == s.Strand) ? new Dictionary<string, Strand>(Strands, StringComparer.Ordinal) : Without(s.Strand);
                strands[s.Strand] = strand with { Next = s.Next, Current = null, Sent = null };
                return this with
                {
                    Strands = strands,
                    Steps = Math.Max(Steps, s.Number),
                    Vars = s.Vars.Count == 0 ? Vars : Merged(Vars, s.Vars),
                    Results = s.Results.Count == 0 ? Results : Merged(Results, s.Results.ToDictionary(r => $"{s.Cause ?? s.Step}.{r.Key}", r => r.Value)),
                };
            case RunEvent.Held h when Holds?.Any(x => x.By is null == h.By is null) != true:
                return this with { Holds = [.. Holds ?? [], new RunHold(at, h.By)] };
            case RunEvent.Resumed r when Holds?.Any(x => x.By is null == r.ByMaintenance) == true:
                var left = Holds.Where(x => x.By is null != r.ByMaintenance).ToList();

                // The time counts from the first hold to the end of the last one.
                return left.Count > 0 ? this with { Holds = [.. left.Select(l => l with { Since = HeldSince!.Value < l.Since ? HeldSince.Value : l.Since })] }
                    : this with { Holds = null, HeldFor = HeldFor + (at - HeldSince!.Value) };
            case RunEvent.Finished f when f.Error != Contracts.AutomationErrors.StepNotAnswered || !Strands.Values.Any(s => s.Next == f.Step && s.Current?.Answer is not null):
                return this with { Status = f.Status, Error = f.Error, Message = f.Message };
            default:
                throw new InvalidOperationException($"{happened.GetType().Name} does not follow in run {Id.Value} at step {string.Join(", ", Places)}.");
        }
    }

    /// <summary>The flows below a flow, however deep.</summary>
    /// <param name="key">The flow.</param>
    /// <returns>Their keys.</returns>
    public IEnumerable<string> Below(string key) => Strands.Where(s => s.Value.Parent == key).SelectMany(s => Below(s.Key).Append(s.Key));

    private RunState With(string key, Strand strand) => this with { Strands = new Dictionary<string, Strand>(Strands, StringComparer.Ordinal) { [key] = strand } };

    private Dictionary<string, Strand> Without(string key)
    {
        var gone = Below(key).ToHashSet(StringComparer.Ordinal);
        return Strands.Where(s => !gone.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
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

/// <summary>A step that ended because the one around it did.</summary>
/// <param name="Number">Its number in the run.</param>
/// <param name="Error">Why: a code.</param>
internal sealed record StoppedStep(int Number, string Error);

/// <summary>Something that happened in a run; each one is a record of the log.</summary>
internal abstract record RunEvent
{
    private static readonly IReadOnlyDictionary<string, WpValue> _none = new Dictionary<string, WpValue>();

    private RunEvent()
    {
    }

    /// <summary>A step is about to have an effect, or to wait.</summary>
    /// <param name="Strand">The flow it is in.</param>
    /// <param name="Number">Its number in the run.</param>
    /// <param name="Step">The step.</param>
    /// <param name="Log">What <c>WP_LOG</c> was read up to.</param>
    /// <param name="System">Where <c>WP_SYS</c> ended.</param>
    /// <param name="Until">When a step that waits stops waiting.</param>
    internal sealed record StepStarted(string Strand, int Number, string Step, long Log = 0, long System = 0, DateTimeOffset? Until = null) : RunEvent
    {
        /// <summary>Gets the first steps of the flows it holds, by the key of the flow.</summary>
        public IReadOnlyDictionary<string, string> Opens { get; init; } = new Dictionary<string, string>();

        /// <summary>Gets what it asks people.</summary>
        public Question? Question { get; init; }
    }

    /// <summary>Somebody answered what a step asks.</summary>
    /// <param name="Number">The number of the step.</param>
    /// <param name="Answer">The answer.</param>
    internal sealed record TaskAnswered(int Number, GivenAnswer Answer) : RunEvent;

    /// <summary>The command service took what a step under way sent.</summary>
    /// <param name="Number">The number of the step.</param>
    /// <param name="Command">The command.</param>
    internal sealed record CommandSent(int Number, SentCommand Command) : RunEvent;

    /// <summary>A flow begins once more.</summary>
    /// <param name="Strand">The flow.</param>
    /// <param name="Round">Which time it is.</param>
    /// <param name="First">Its first step.</param>
    internal sealed record RoundStarted(string Strand, int Round, string First) : RunEvent;

    /// <summary>A step is done.</summary>
    /// <param name="Strand">The flow it is in.</param>
    /// <param name="Number">Its number in the run.</param>
    /// <param name="Step">The step.</param>
    /// <param name="Next">The step after it; <see langword="null"/>: none.</param>
    /// <param name="Branch">The branch it took.</param>
    /// <param name="Error">Why it failed, when the flow goes on all the same.</param>
    internal sealed record StepCompleted(string Strand, int Number, string Step, string? Next, string? Branch = null, string? Error = null) : RunEvent
    {
        /// <summary>Gets the variables it changed.</summary>
        public IReadOnlyDictionary<string, WpValue> Vars { get; init; } = _none;

        /// <summary>Gets what it counted.</summary>
        public IReadOnlyDictionary<string, WpValue> Results { get; init; } = _none;

        /// <summary>Gets the steps in the flows it holds that end with it.</summary>
        public IReadOnlyList<StoppedStep> Stopped { get; init; } = [];

        /// <summary>Gets the step in the flows it holds that failed.</summary>
        public string? Cause { get; init; }
    }

    /// <summary>The run is held.</summary>
    /// <param name="By">Who holds it; <see langword="null"/>: maintenance.</param>
    internal sealed record Held(UserId? By) : RunEvent;

    /// <summary>The run goes on.</summary>
    /// <param name="ByMaintenance">Whether maintenance held it; else somebody did.</param>
    internal sealed record Resumed(bool ByMaintenance) : RunEvent;

    /// <summary>The run ended.</summary>
    /// <param name="Status">How.</param>
    /// <param name="Error">Why it did not succeed.</param>
    /// <param name="Message">What the flow says.</param>
    /// <param name="Step">The step it ended at.</param>
    /// <param name="Personal">Whether the message can hold personal data.</param>
    internal sealed record Finished(RunStatus Status, string? Error = null, string? Message = null, string? Step = null, bool Personal = false) : RunEvent;
}
