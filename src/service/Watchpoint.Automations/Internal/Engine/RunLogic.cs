using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>What a run does next in one of its flows.</summary>
internal abstract record RunMove
{
    private RunMove()
    {
    }

    /// <summary>Something that has no effect outside the run.</summary>
    /// <param name="Event">What happens.</param>
    /// <param name="Begins">Whether a step begins with it; else one ends.</param>
    internal sealed record Happens(RunEvent Event, bool Begins = false) : RunMove;

    /// <summary>A command to send, after the start of the step is recorded.</summary>
    /// <param name="Strand">The flow the step is in.</param>
    /// <param name="Step">The step.</param>
    /// <param name="Request">
    /// The command; <see langword="null"/> for a step under way whose target can no longer be made, because another flow changed a value: what was sent is waited for
    /// all the same.
    /// </param>
    internal sealed record Sends(string Strand, Step.Command Step, CommandRequest? Request) : RunMove;

    /// <summary>Something else to do outside of the run, after the start of the step is recorded.</summary>
    /// <param name="Strand">The flow the step is in.</param>
    /// <param name="Step">The step.</param>
    /// <param name="Effects">What to do, one after the other.</param>
    /// <param name="Error">Why it cannot be done.</param>
    internal sealed record Acts(string Strand, Step.Effect Step, IReadOnlyList<EffectRequest> Effects, string? Error) : RunMove;

    /// <summary>Nothing, until a time or a change.</summary>
    /// <param name="Until">When to look again at the latest.</param>
    /// <param name="Looks">Whether a condition can come true before.</param>
    internal sealed record Waits(DateTimeOffset Until, bool Looks) : RunMove;

    /// <summary>A step would begin, but the run is held.</summary>
    /// <param name="Strand">The flow.</param>
    internal sealed record Stands(string Strand) : RunMove;
}

/// <summary>One request to what is outside of the automations.</summary>
internal abstract record EffectRequest
{
    private EffectRequest()
    {
    }

    /// <summary>Raises an alarm.</summary>
    /// <param name="Alarm">The alarm.</param>
    internal sealed record Raise(AlarmToRaise Alarm) : EffectRequest;

    /// <summary>Changes an alarm.</summary>
    /// <param name="What">The change.</param>
    internal sealed record Change(AlarmToChange What) : EffectRequest;

    /// <summary>Starts another automation; the engine does it itself, in the log of the runs.</summary>
    /// <param name="Automation">The automation.</param>
    /// <param name="Parameters">What it is given.</param>
    /// <param name="Waits">Whether its end is waited for.</param>
    /// <param name="Timeout">How long.</param>
    internal sealed record Start(AutomationId Automation, JsonElement Parameters, bool Waits, TimeSpan Timeout) : EffectRequest;

    /// <summary>Sends a message.</summary>
    /// <param name="Message">The message.</param>
    internal sealed record Send(MessageToSend Message) : EffectRequest;

    /// <summary>Something to do with cameras; the engine finds them, and does nothing of it twice.</summary>
    /// <param name="Cameras">The cameras named.</param>
    /// <param name="LinkedTo">The device whose cameras are meant instead.</param>
    internal abstract record OnCameras(IReadOnlyList<DeviceId> Cameras, DeviceId? LinkedTo) : EffectRequest;

    /// <summary>Takes a picture of each.</summary>
    /// <param name="Cameras">The cameras named.</param>
    /// <param name="LinkedTo">The device whose cameras are meant instead.</param>
    /// <param name="Alarm">The alarm they belong to.</param>
    internal sealed record Photograph(IReadOnlyList<DeviceId> Cameras, DeviceId? LinkedTo, AlarmId? Alarm) : OnCameras(Cameras, LinkedTo);

    /// <summary>Sets a bookmark in the recording of each.</summary>
    /// <param name="Cameras">The cameras named.</param>
    /// <param name="LinkedTo">The device whose cameras are meant instead.</param>
    /// <param name="Text">What it says.</param>
    internal sealed record Mark(IReadOnlyList<DeviceId> Cameras, DeviceId? LinkedTo, string Text) : OnCameras(Cameras, LinkedTo);

    /// <summary>Shows them to people.</summary>
    /// <param name="Cameras">The cameras named.</param>
    /// <param name="LinkedTo">The device whose cameras are meant instead.</param>
    /// <param name="Text">What stands with them; empty: nothing.</param>
    /// <param name="To">Who sees them.</param>
    /// <param name="Duration">For how long.</param>
    internal sealed record Show(IReadOnlyList<DeviceId> Cameras, DeviceId? LinkedTo, string Text, QuestionAudience To, TimeSpan Duration) : OnCameras(Cameras, LinkedTo);
}

/// <summary>The result of a step with an effect outside of the run.</summary>
/// <param name="Succeeded">The devices that did it.</param>
/// <param name="Failed">The devices that did not.</param>
/// <param name="Error">Why the step failed as a whole or in part; <see langword="null"/>: it did not.</param>
/// <param name="Alarm">The alarm it raised.</param>
/// <param name="Run">The run it asked for.</param>
internal sealed record StepResult(int Succeeded, int Failed, string? Error, AlarmId? Alarm = null, AutomationRunId? Run = null)
{
    /// <summary>Gets the other values it gives: the answer to what it asked, or what it did with cameras.</summary>
    public IReadOnlyDictionary<string, WpValue>? Values { get; init; }
}

/// <summary>
/// The rules of a run (spec AUT §7), without a clock, a log or a device: from a state follows one move. The same state gives the same move, with the same
/// command key, so that a run that is continued elsewhere does nothing twice.
/// </summary>
internal static class RunLogic
{
    private const int FailurePriority = 300;
    private const int SafetyFailurePriority = 100;

    /// <summary>What a run does next: one thing that happens, or what each of its flows waits for.</summary>
    /// <param name="compiled">The version the run started with.</param>
    /// <param name="run">The run.</param>
    /// <param name="context">The values at this moment (<see cref="Objects"/>, and <c>device</c>).</param>
    /// <param name="mayBegin">Whether steps may begin; else only those under way come to their end.</param>
    /// <returns>The moves: a single <see cref="RunMove.Happens"/>, or others.</returns>
    public static IReadOnlyList<RunMove> Next(CompiledAutomation compiled, RunState run, FlowContext context, bool mayBegin = true)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(context);
        if (run.RanFor(context.Now) >= compiled.Automation.Limits.MaxDuration)
        {
            return [Ends(RunStatus.TimedOut, AutomationErrors.LimitsExceeded, run.Places.Count > 0 ? run.Places[0] : null)];
        }

        List<RunMove> moves = [];
        foreach (var (key, strand) in run.Strands.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var move = strand switch
            {
                { Next: null } => key.Length == 0 ? Ends(RunStatus.Succeeded, null, null) : null,
                { Current: { } current } => GoesOn(compiled, run, key, StepOf(compiled, strand.Next), current, context),
                _ => mayBegin ? Begins(compiled, run, key, StepOf(compiled, strand.Next), context) : new RunMove.Stands(key),
            };
            if (move is RunMove.Happens)
            {
                return [move];
            }

            if (move is not null)
            {
                moves.Add(move);
            }
        }

        return moves;
    }

    private static Step StepOf(CompiledAutomation compiled, string id) => compiled.Automation.Steps.First(s => s.Id == id);

    /// <summary>What a step that is under way does now.</summary>
    private static RunMove? GoesOn(CompiledAutomation compiled, RunState run, string key, Step step, StepUnderWay current, FlowContext context)
    {
        switch (step)
        {
            case Step.Command s:
                return new RunMove.Sends(key, s, Request(compiled, run, key, s, context));
            case Step.Effect s:
                return Acts(compiled, run, key, s, context);
            case Step.AskOperator s:
                return current.Answer is { } given ? new RunMove.Happens(Done(compiled, run, key, s, Answered(given.Text, given.Name)))
                    : context.Now < current.Until ? new RunMove.Waits(current.Until!.Value, false)
                    : new RunMove.Happens(Done(compiled, run, key, s, s.Default is { } fallback ? Answered(fallback, null) : new StepResult(0, 0, AutomationErrors.StepNotAnswered)));
            case Step.Wait:
                return context.Now >= current.Until ? Completes(compiled, run, key, step, null) : new RunMove.Waits(current.Until!.Value, false);
            case Step.WaitUntil s:
                var condition = compiled.Expressions[s.Path + "/condition"].Evaluate(context);
                return condition.ErrorCode is { } wrong ? Fails(compiled, run, key, step.Id, wrong)
                    : condition.AsCondition() ? Completes(compiled, run, key, step, "met")
                    : context.Now >= current.Until ? Completes(compiled, run, key, step, "timeout")
                    : new RunMove.Waits(current.Until!.Value, true);
            case Step.Repeat s:
                return run.Strands[s.Body.Key] is not { Next: null } body ? null
                    : body.Round < s.Count ? new RunMove.Happens(new RunEvent.RoundStarted(s.Body.Key, body.Round + 1, compiled.Graph.First[s.Body.Key]))
                    : Completes(compiled, run, key, step, null);
            case Step.Try s:
                return run.Strands[s.Body.Key].Next is null ? Completes(compiled, run, key, step, "done") : null;
            case Step.Parallel s:
                var ended = s.Ways.Count(w => run.Strands[w.Key].Next is null);
                return ended == s.Ways.Count || (s.Any && ended > 0) ? Completes(compiled, run, key, step, null) : null;
            default:
                return Ends(RunStatus.Failed, AutomationErrors.BlockNotAvailable, step.Id);
        }
    }

    /// <summary>What a step does that is next.</summary>
    private static RunMove Begins(CompiledAutomation compiled, RunState run, string key, Step step, FlowContext context)
    {
        if (run.Steps >= compiled.Automation.Limits.MaxSteps)
        {
            return Ends(RunStatus.Failed, AutomationErrors.LimitsExceeded, step.Id);
        }

        switch (step)
        {
            case Step.If s:
                var condition = compiled.Expressions[s.Path + "/condition"].Evaluate(context);
                return condition.ErrorCode is { } wrong ? Fails(compiled, run, key, s.Id, wrong) : Completes(compiled, run, key, s, condition.AsCondition() ? "then" : "else");
            case Step.Switch s:
                var value = compiled.Expressions[s.Path + "/value"].Evaluate(context);
                return value.ErrorCode is { } error ? Fails(compiled, run, key, s.Id, error)
                    : Completes(compiled, run, key, s, s.Cases.FirstOrDefault(c => Same(c.Value, value.Value))?.Branch ?? "default");
            case Step.SetVariable s:
                return Sets(compiled, run, key, s, compiled.Expressions[s.Path + "/value"].Evaluate(context));
            case Step.End s:
                return new RunMove.Happens(new RunEvent.Finished(s.Failed ? RunStatus.Failed : RunStatus.Succeeded, s.Failed ? AutomationErrors.FlowFailed : null,
                    s.Message is { } message ? FlowContext.TextOf(context.Fill(message)) : null, s.Id, CanBePersonal(compiled, run, s.Message)), Begins: true);
            case Step.Command s:
                return Request(compiled, run, key, s, context) is { } request ? new RunMove.Sends(key, s, request)
                    : new RunMove.Happens(Done(compiled, run, key, s, new StepResult(0, 0, AutomationErrors.StepTargetInvalid)), Begins: true);
            case Step.Effect s:
                var acts = Acts(compiled, run, key, s, context);
                return acts.Error is { } impossible ? new RunMove.Happens(Done(compiled, run, key, s, new StepResult(0, 0, impossible)), Begins: true) : acts;
            case Step.AskOperator s:
                return FlowContext.TextOf(context.Fill(s.Text)).Trim() is not { Length: > 0 } asks
                    ? new RunMove.Happens(Done(compiled, run, key, s, new StepResult(0, 0, AutomationErrors.StepTextEmpty)), Begins: true)
                    : new RunMove.Happens(new RunEvent.StepStarted(key, run.Steps + 1, s.Id, Until: context.Now + s.Timeout)
                    {
                        Question = new Question(s.Audience, s.Kind,
                            new LocalizedName(asks, s.Translations.ToDictionary(t => t.Key, t => FlowContext.TextOf(context.Fill(t.Value)).Trim(), StringComparer.Ordinal)), s.Options),
                    }, Begins: true);
            case Step.Wait s:
                return Starts(run, key, s, context.Now + s.Duration);
            case Step.WaitUntil s:
                return Starts(run, key, s, context.Now + s.Timeout);
            case Step.Repeat or Step.Try or Step.Parallel:
                return new RunMove.Happens(new RunEvent.StepStarted(key, run.Steps + 1, step.Id)
                {
                    Opens = step.Flows.ToDictionary(f => f.Key, f => compiled.Graph.First[f.Key], StringComparer.Ordinal),
                }, Begins: true);
            default:
                return Ends(RunStatus.Failed, AutomationErrors.BlockNotAvailable, step.Id);
        }
    }

    private static RunMove.Happens Starts(RunState run, string key, Step step, DateTimeOffset until) =>
        new(new RunEvent.StepStarted(key, run.Steps + 1, step.Id, Until: until), Begins: true);

    /// <summary>The command of a step; <see langword="null"/> when a placeholder in its target gives no id.</summary>
    private static CommandRequest? Request(CompiledAutomation compiled, RunState run, string key, Step.Command step, FlowContext context) => Target(step.Target, context) is { } target
        ? new CommandRequest(target, step.CommandPath, context.Fill(step.Arguments),
            new CommandIssuer.Automation(run.Automation, run.Id, compiled.Automation.Identity, compiled.Automation.Safety), step.Reason ?? compiled.Automation.Name.Default,
            null, KeyOf(run, key), step.Priority, null, null, new Pipeline.Contracts.RecordCorrelation(AutomationRun: run.Id, Script: run.Script))
        : null;

    /// <summary>The values of an answer; without a name nobody gave it.</summary>
    private static StepResult Answered(string answer, string? by) => new(0, 0, null)
    {
        Values = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["answer"] = WpValue.String(answer),
            ["answered"] = WpValue.Bool(by is not null),
            ["answeredBy"] = WpValue.String(by ?? string.Empty),
        },
    };

    /// <summary>What a step does outside of the run. Its requests have ids made from the key of the step.</summary>
    private static RunMove.Acts Acts(CompiledAutomation compiled, RunState run, string key, Step.Effect step, FlowContext context)
    {
        var (name, identity) = (KeyOf(run, key), compiled.Automation.Identity);
        string Text(TextTemplate text, int max) => FlowContext.TextOf(context.Fill(text)).Trim() is var filled && filled.Length > max ? filled[..max] : filled;
        Guid? IdOf(TextTemplate text) => Ids([text], context) is [var id] ? id : null;
        RunMove.Acts Does(params EffectRequest[] effects) => new(key, step, effects, null);
        RunMove.Acts Cannot(string error) => new(key, step, [], error);
        switch (step)
        {
            case Step.RaiseAlarm s:
                var device = s.Device is { } named ? IdOf(named) : null;
                return s.Device is not null && device is null ? Cannot(AutomationErrors.StepTargetInvalid)
                    : Text(s.Text, 200) is not { Length: > 0 } says ? Cannot(AutomationErrors.StepTextEmpty)
                    : Does(new EffectRequest.Raise(new AlarmToRaise(AlarmId.From(IdFrom(name)), run.Automation, run.Id, says, s.Priority, device is { } d ? DeviceId.From(d) : null, identity) { Script = run.Script }));
            case Step.ChangeAlarm s:
                if (IdOf(s.Alarm) is not { } alarm)
                {
                    return Cannot(AutomationErrors.StepTargetInvalid);
                }

                AlarmToChange Change(AlarmChangeKind kind) => new(AlarmId.From(alarm), kind, run.Id, identity, IdFrom($"{name}:{kind}")) { Script = run.Script };
                List<EffectRequest> changes = [];
                if (s.Priority is { } priority)
                {
                    changes.Add(new EffectRequest.Change(Change(AlarmChangeKind.Priority) with { Priority = priority }));
                }

                if (s.Comment is { } comment)
                {
                    if (Text(comment, 2000) is not { Length: > 0 } written)
                    {
                        return Cannot(AutomationErrors.StepTextEmpty);
                    }

                    changes.Add(new EffectRequest.Change(Change(AlarmChangeKind.Comment) with { Text = written }));
                }

                if (s.Closes)
                {
                    changes.Add(new EffectRequest.Change(Change(AlarmChangeKind.Close) with { Text = s.Report is { } report ? Text(report, 2000) : null }));
                }

                return Does([.. changes]);
            case Step.StartAutomation s:
                return Does(new EffectRequest.Start(s.Automation, context.Fill(s.Parameters), s.Waits, s.Timeout));
            case Step.Notify s:
                var (subject, text) = (Text(s.Subject, 200), Text(s.Text, 4000));
                return subject.Length == 0 || text.Length == 0 ? Cannot(AutomationErrors.StepTextEmpty)
                    : Does(new EffectRequest.Send(new MessageToSend(IdFrom(name), run.Id, identity, s.To, s.Channels, subject, text, s.Priority)));
            case Step.OnCameras s:
                var linked = s.Cameras is CameraChoice.LinkedTo { Device: var of } ? IdOf(of) : null;
                if (s.Cameras is CameraChoice.LinkedTo && linked is null)
                {
                    return Cannot(AutomationErrors.StepTargetInvalid);
                }

                var (cameras, to) = ((s.Cameras as CameraChoice.Named)?.Ids ?? [], linked is { } from ? DeviceId.From(from) : (DeviceId?)null);
                switch (s)
                {
                    case Step.Snapshot { Alarm: { } template } when IdOf(template) is null:
                        return Cannot(AutomationErrors.StepTargetInvalid);
                    case Step.Snapshot p:
                        return Does(new EffectRequest.Photograph(cameras, to, p.Alarm is { } t && IdOf(t) is { } belongs ? AlarmId.From(belongs) : null));
                    case Step.Bookmark b:
                        return Text(b.Text, 500) is { Length: > 0 } mark ? Does(new EffectRequest.Mark(cameras, to, mark)) : Cannot(AutomationErrors.StepTextEmpty);
                    case Step.ShowOnScreens w:
                        return Does(new EffectRequest.Show(cameras, to, w.Text is { } shown ? Text(shown, 500) : string.Empty, w.To, w.Duration));
                }

                return Cannot(AutomationErrors.BlockNotAvailable);
            default:
                return Cannot(AutomationErrors.BlockNotAvailable);
        }
    }

    /// <summary>The alarm that says that a run failed (failure policy <c>stopAndAlarm</c>): the same however often it is asked for.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="error">Why it failed.</param>
    /// <param name="script">The script that led to the run.</param>
    /// <returns>The alarm.</returns>
    public static AlarmToRaise FailureOf(Automation automation, AutomationRunId run, string? error, Pipeline.Contracts.ScriptCause? script = null)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return new AlarmToRaise(AlarmId.From(IdFrom($"aut:{run.Value:N}:failed")), automation.Id, run, automation.Name.Default,
            automation.Safety ? SafetyFailurePriority : FailurePriority, null, null, error) { Script = script };
    }

    /// <summary>The id of a request: always the same for the same key, another one for every other.</summary>
    private static Guid IdFrom(string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>What follows from the result of a step with an effect outside of the run: the next step, the way of a <c>try</c> for failures, or the end of the run.</summary>
    /// <param name="compiled">The automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="strand">The flow the step is in.</param>
    /// <param name="step">The step.</param>
    /// <param name="result">Its result.</param>
    /// <returns>What happens.</returns>
    public static RunEvent Done(CompiledAutomation compiled, RunState run, string strand, Step step, StepResult result)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(result);
        if (step is not (Step.Command or Step.Effect or Step.AskOperator))
        {
            throw new ArgumentException($"{step.GetType().Name} has no result.", nameof(step));
        }

        var counts = step is Step.AskOperator ? result.Values ?? new Dictionary<string, WpValue>() : step is Step.Effect ? ValuesOf(step, result) : new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["succeeded"] = WpValue.Int(result.Succeeded),
            ["failed"] = WpValue.Int(result.Failed),
            ["total"] = WpValue.Int(result.Succeeded + result.Failed),
        };
        var vars = (step as Step.Command)?.Outputs.ToDictionary(o => o.Value, o => counts[o.Key], StringComparer.Ordinal) ?? [];
        if (result.Error is { } error && !(step.GoesOn ?? compiled.Automation.FailurePolicy == FailurePolicy.Continue))
        {
            return Fails(compiled, run, strand, step.Id, error).Event is RunEvent.StepCompleted caught ? caught with { Results = counts, Vars = vars }
                : new RunEvent.Finished(RunStatus.Failed, error, null, step.Id);
        }

        return new RunEvent.StepCompleted(strand, NumberOf(run, strand), step.Id, NextOf(compiled, step.Id, null), null, result.Error) { Results = counts, Vars = vars };
    }

    /// <summary>What a step with cameras counts.</summary>
    /// <param name="step">The step.</param>
    /// <returns>The names.</returns>
    public static IReadOnlyList<string> CountsOf(Step step) => step switch
    {
        Step.Snapshot => ["taken", "failed"],
        Step.Bookmark => ["marked", "failed"],
        Step.ShowOnScreens => ["reached"],
        _ => [],
    };

    /// <summary>What the flow learns from a step that did something else than send a command.</summary>
    private static Dictionary<string, WpValue> ValuesOf(Step step, StepResult result)
    {
        // The counts of a step with cameras are there however it went.
        var values = CountsOf(step).ToDictionary(n => n, _ => WpValue.Int(0), StringComparer.Ordinal);
        foreach (var (name, value) in result.Values ?? new Dictionary<string, WpValue>())
        {
            values[name] = value;
        }

        if (result.Alarm is { } alarm)
        {
            values["alarm"] = WpValue.String(alarm.Value.ToString("D"));
        }

        if (result.Run is { } run)
        {
            values["run"] = WpValue.String(run.Value.ToString("D"));
        }

        return values;
    }

    /// <summary>A step failed and nothing says to go on: the nearest <c>try</c> around it takes its way for failures; without one the run ends.</summary>
    private static RunMove.Happens Fails(CompiledAutomation compiled, RunState run, string key, string step, string error)
    {
        var failed = run.Strands[key].Current?.Number;
        for (var at = key; run.Strands[at].Parent is { } parent; at = parent)
        {
            if (compiled.Graph.Holders[at] is Step.Try holder)
            {
                return new(new RunEvent.StepCompleted(parent, NumberOf(run, parent), holder.Id, NextOf(compiled, holder.Id, "failed"), "failed", error)
                {
                    Cause = step,
                    Stopped = Stopped(run, parent, failed, error),
                });
            }
        }

        return Ends(RunStatus.Failed, error, step);
    }

    /// <summary>The steps under way in the flows below a flow: they end with the step that holds them.</summary>
    private static List<StoppedStep> Stopped(RunState run, string key, int? failed = null, string? error = null) =>
        [.. run.Below(key).Select(k => run.Strands[k].Current?.Number).OfType<int>().Order().Select(n => new StoppedStep(n, n == failed ? error! : AutomationErrors.StepStopped))];

    /// <summary>
    /// The key of the command of the step under way or about to start: the same in every attempt to go on with this run, another one for every step.
    /// The command service answers a known key with the command it has (CMD §5).
    /// </summary>
    /// <param name="run">The run.</param>
    /// <param name="strand">The flow the step is in.</param>
    /// <returns>The key, at most 64 characters.</returns>
    public static string KeyOf(RunState run, string strand)
    {
        ArgumentNullException.ThrowIfNull(run);
        return KeyOf(run.Id, NumberOf(run, strand));
    }

    /// <summary>The key of the command of a step.</summary>
    /// <param name="run">The run.</param>
    /// <param name="number">The number of the step.</param>
    /// <returns>The key.</returns>
    public static string KeyOf(AutomationRunId run, int number) => string.Create(CultureInfo.InvariantCulture, $"aut:{run.Value:N}:{number}");

    private static int NumberOf(RunState run, string strand) => run.Strands[strand].Current?.Number ?? run.Steps + 1;

    /// <summary>The objects of a run for its expressions and placeholders, without <c>device</c>.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The objects by name.</returns>
    public static Dictionary<string, IExprObject> Objects(RunState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new(StringComparer.Ordinal) { ["trigger"] = new ValueBag(run.Trigger), ["vars"] = new ValueBag(run.Vars), ["steps"] = new ValueBag(run.Results) };
    }

    /// <summary>
    /// Whether a text of the flow can hold personal data: it passes on, directly or through a variable, what an event or a person gave, or who answered a question.
    /// </summary>
    private static bool CanBePersonal(CompiledAutomation compiled, RunState run, TextTemplate? text)
    {
        if (text is null)
        {
            return false;
        }

        var given = run.Trigger.Keys.Any(k => k.StartsWith("payload.", StringComparison.Ordinal) || k.StartsWith("parameters.", StringComparison.Ordinal));
        var asked = compiled.Automation.Steps.OfType<Step.AskOperator>().Where(s => run.Results.ContainsKey(s.Id + ".answer")).ToList();
        return text.Placeholders.Any(p => (given && (p.StartsWith("trigger.payload.", StringComparison.Ordinal) || p.StartsWith("trigger.parameters.", StringComparison.Ordinal)))
            || ((given || asked.Count > 0) && p.StartsWith("vars.", StringComparison.Ordinal))
            || asked.Exists(s => p == $"steps.{s.Id}.answeredBy" || (s.Kind == QuestionKind.Text && p == $"steps.{s.Id}.answer")));
    }

    private static RunMove.Happens Ends(RunStatus status, string? error, string? step) => new(new RunEvent.Finished(status, error, null, step));

    private static RunMove.Happens Completes(CompiledAutomation compiled, RunState run, string key, Step step, string? branch) =>
        new(new RunEvent.StepCompleted(key, NumberOf(run, key), step.Id, NextOf(compiled, step.Id, branch), branch) { Stopped = Stopped(run, key) }, Begins: run.Strands[key].Current is null);

    private static string? NextOf(CompiledAutomation compiled, string step, string? branch) => compiled.Graph.Next.GetValueOrDefault((step, branch ?? string.Empty));

    private static RunMove.Happens Sets(CompiledAutomation compiled, RunState run, string key, Step.SetVariable step, EvalResult result)
    {
        var type = run.Vars[step.Name].Kind;
        var value = type == WpValueKind.Decimal && result.Value.Kind == WpValueKind.Int ? WpValue.Decimal(result.Value.AsInt())
            : type == WpValueKind.String && result.Value.Kind == WpValueKind.Enum ? WpValue.String(result.Value.AsEnum())
            : result.Value;

        // A variable keeps its type: an unknown value would make every later comparison silently false.
        var error = result.ErrorCode ?? (value.Kind == type ? null : AutomationErrors.StepValueUnknown);
        if (error is not null)
        {
            return compiled.Automation.FailurePolicy == FailurePolicy.Continue
                ? new(new RunEvent.StepCompleted(key, NumberOf(run, key), step.Id, NextOf(compiled, step.Id, null), null, error), Begins: true)
                : Fails(compiled, run, key, step.Id, error);
        }

        return new(new RunEvent.StepCompleted(key, NumberOf(run, key), step.Id, NextOf(compiled, step.Id, null)) { Vars = new Dictionary<string, WpValue> { [step.Name] = value } }, Begins: true);
    }

    private static CommandTargetSpec? Target(CommandTarget target, FlowContext context)
    {
        switch (target)
        {
            case CommandTarget.Device one:
                return Ids([one.Id], context) is [var id] ? new CommandTargetSpec.Device(DeviceId.From(id)) : null;
            case CommandTarget.Several { Selector: var s }:
                var lists = new[] { s.Devices, s.Locations, s.Servers, s.TagsAll, s.TagsAny }.Select(l => l is null ? null : Ids(l, context)).ToArray();
                if (new[] { s.Devices, s.Locations, s.Servers, s.TagsAll, s.TagsAny }.Zip(lists).Any(l => l.First is not null && l.Second is null))
                {
                    // Leaving a filter out would reach more devices than meant.
                    return null;
                }

                return new CommandTargetSpec.Selector(new DeviceQuery(
                    Servers: lists[2]?.Select(ServerId.From).ToList(), LocationsSubtree: lists[1]?.Select(LocationId.From).ToList(), Types: s.Types, Categories: s.Categories,
                    TagsAll: lists[3]?.Select(TagId.From).ToList(), TagsAny: lists[4]?.Select(TagId.From).ToList(), Enabled: true)
                { Ids = lists[0]?.Select(DeviceId.From).ToList() });
            default:
                return null;
        }
    }

    /// <summary>The ids of a list; <see langword="null"/> when one of them is not an id.</summary>
    private static List<Guid>? Ids(IReadOnlyList<TextTemplate> entries, FlowContext context)
    {
        List<Guid> ids = [];
        foreach (var entry in entries)
        {
            if (!Guid.TryParse(FlowContext.TextOf(context.Fill(entry)), out var id) || id == Guid.Empty)
            {
                return null;
            }

            ids.Add(id);
        }

        return ids;
    }

    private static bool Same(WpValue expected, WpValue actual) => (expected.Kind, actual.Kind) switch
    {
        (WpValueKind.String, WpValueKind.Enum) => expected.AsString() == actual.AsEnum(),
        (WpValueKind.Int, WpValueKind.Decimal) => expected.AsInt() == actual.AsDecimal(),
        (WpValueKind.Decimal, WpValueKind.Int) => expected.AsDecimal() == actual.AsInt(),
        var (a, b) => a == b && expected.Equals(actual),
    };
}
