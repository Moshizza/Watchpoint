using System.Globalization;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Commands.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>What a run does next.</summary>
internal abstract record RunMove
{
    private RunMove()
    {
    }

    /// <summary>Something that has no effect outside the run.</summary>
    /// <param name="Event">What happens.</param>
    internal sealed record Happens(RunEvent Event) : RunMove;

    /// <summary>A command to send, after the start of the step is recorded.</summary>
    /// <param name="Step">The step.</param>
    /// <param name="Request">The command.</param>
    internal sealed record Sends(Step.Command Step, CommandRequest Request) : RunMove;
}

/// <summary>The result of a command step.</summary>
/// <param name="Succeeded">The devices that did it.</param>
/// <param name="Failed">The devices that did not.</param>
/// <param name="Error">Why the step failed as a whole or in part; <see langword="null"/>: it did not.</param>
internal sealed record StepResult(int Succeeded, int Failed, string? Error);

/// <summary>
/// The rules of a run (spec AUT §7), without a clock, a log or a device: from a state follows one move. The same state gives the same move, with the same
/// command key, so that a run that is continued elsewhere does nothing twice.
/// </summary>
internal static class RunLogic
{
    /// <summary>What a run does next.</summary>
    /// <param name="compiled">The version the run started with.</param>
    /// <param name="run">The run.</param>
    /// <param name="context">The values at this moment (<see cref="Objects"/>, and <c>device</c>).</param>
    /// <returns>The move.</returns>
    public static RunMove Next(CompiledAutomation compiled, RunState run, FlowContext context)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(context);
        var limits = compiled.Automation.Limits;
        if (context.Now - run.StartedAt >= limits.MaxDuration)
        {
            return Ends(RunStatus.TimedOut, AutomationErrors.LimitsExceeded, run.Next);
        }

        if (run.Next is not { } id)
        {
            return Ends(RunStatus.Succeeded, null, null);
        }

        if (!run.UnderWay && run.Steps >= limits.MaxSteps)
        {
            return Ends(RunStatus.Failed, AutomationErrors.LimitsExceeded, id);
        }

        var step = compiled.Automation.Steps.First(s => s.Id == id);
        switch (step)
        {
            case Step.If s:
                var condition = compiled.Expressions[s.Path + "/condition"].Evaluate(context);
                return condition.ErrorCode is { } wrong ? Ends(RunStatus.Failed, wrong, id) : Takes(compiled, id, condition.AsCondition() ? "then" : "else");
            case Step.Switch s:
                var value = compiled.Expressions[s.Path + "/value"].Evaluate(context);
                return value.ErrorCode is { } error ? Ends(RunStatus.Failed, error, id) : Takes(compiled, id, s.Cases.FirstOrDefault(c => Same(c.Value, value.Value))?.Branch ?? "default");
            case Step.SetVariable s:
                return Sets(compiled, run, s, compiled.Expressions[s.Path + "/value"].Evaluate(context));
            case Step.End s:
                return new RunMove.Happens(new RunEvent.Finished(s.Failed ? RunStatus.Failed : RunStatus.Succeeded, s.Failed ? AutomationErrors.FlowFailed : null,
                    s.Message is { } message ? FlowContext.TextOf(context.Fill(message)) : null, id, CanBePersonal(run, s.Message)));
            case Step.Command s:
                return Target(s.Target, context) is { } target
                    ? new RunMove.Sends(s, new CommandRequest(target, s.CommandPath, context.Fill(s.Arguments),
                        new CommandIssuer.Automation(run.Automation, run.Id, compiled.Automation.Identity, compiled.Automation.Safety), s.Reason ?? compiled.Automation.Name.Default,
                        null, KeyOf(run), s.Priority, null, null, new Pipeline.Contracts.RecordCorrelation(AutomationRun: run.Id)))
                    : new RunMove.Happens(Done(compiled, run, s, new StepResult(0, 0, AutomationErrors.StepTargetInvalid)));
            default:
                return Ends(RunStatus.Failed, AutomationErrors.BlockNotAvailable, id);
        }
    }

    /// <summary>What follows from the result of a command step: the next step, or the end of the run.</summary>
    /// <param name="compiled">The automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="step">The step.</param>
    /// <param name="result">Its result.</param>
    /// <returns>What happens.</returns>
    public static RunEvent Done(CompiledAutomation compiled, RunState run, Step.Command step, StepResult result)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Error is not null && !(step.ContinueOnFailure ?? compiled.Automation.FailurePolicy == FailurePolicy.Continue))
        {
            return new RunEvent.Finished(RunStatus.Failed, result.Error, null, step.Id);
        }

        var counts = new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["succeeded"] = WpValue.Int(result.Succeeded),
            ["failed"] = WpValue.Int(result.Failed),
            ["total"] = WpValue.Int(result.Succeeded + result.Failed),
        };
        return new RunEvent.StepCompleted(step.Id, NextOf(compiled, step.Id, null), null, result.Error)
        {
            Results = counts,
            Vars = step.Outputs.ToDictionary(o => o.Value, o => counts[o.Key], StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// The key of the command of the step under way or about to start: the same in every attempt to go on with this run, another one for every step.
    /// The command service answers a known key with the command it has (CMD §5).
    /// </summary>
    /// <param name="run">The run.</param>
    /// <returns>The key, at most 64 characters.</returns>
    public static string KeyOf(RunState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return string.Create(CultureInfo.InvariantCulture, $"aut:{run.Id.Value:N}:{(run.UnderWay ? run.Steps : run.Steps + 1)}");
    }

    /// <summary>The objects of a run for its expressions and placeholders, without <c>device</c>.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The objects by name.</returns>
    public static Dictionary<string, IExprObject> Objects(RunState run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new(StringComparer.Ordinal) { ["trigger"] = new ValueBag(run.Trigger), ["vars"] = new ValueBag(run.Vars), ["steps"] = new ValueBag(run.Results) };
    }

    /// <summary>Whether a text of the flow can hold personal data: it passes on, directly or through a variable, what an event or a person gave.</summary>
    private static bool CanBePersonal(RunState run, TextTemplate? text) =>
        text is not null && run.Trigger.Keys.Any(k => k.StartsWith("payload.", StringComparison.Ordinal) || k.StartsWith("parameters.", StringComparison.Ordinal))
        && text.Placeholders.Any(p => p.StartsWith("trigger.payload.", StringComparison.Ordinal) || p.StartsWith("trigger.parameters.", StringComparison.Ordinal)
            || p.StartsWith("vars.", StringComparison.Ordinal));

    private static RunMove.Happens Ends(RunStatus status, string? error, string? step) => new(new RunEvent.Finished(status, error, null, step));

    private static RunMove.Happens Takes(CompiledAutomation compiled, string step, string branch) =>
        new(new RunEvent.StepCompleted(step, NextOf(compiled, step, branch), branch));

    private static string? NextOf(CompiledAutomation compiled, string step, string? branch) => compiled.Graph.Next.GetValueOrDefault((step, branch ?? string.Empty));

    private static RunMove.Happens Sets(CompiledAutomation compiled, RunState run, Step.SetVariable step, EvalResult result)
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
                ? new(new RunEvent.StepCompleted(step.Id, NextOf(compiled, step.Id, null), null, error))
                : Ends(RunStatus.Failed, error, step.Id);
        }

        return new(new RunEvent.StepCompleted(step.Id, NextOf(compiled, step.Id, null)) { Vars = new Dictionary<string, WpValue> { [step.Name] = value } });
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
