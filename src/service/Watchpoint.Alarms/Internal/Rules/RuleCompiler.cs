using System.Text.RegularExpressions;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>What the compiler needs to know about the site to check a rule (spec ALM §4.2).</summary>
internal interface IRuleEnvironment
{
    /// <summary>The device types a scope can match: the types listed, or every type present in the registry within the scope.</summary>
    /// <param name="scope">The scope.</param>
    /// <returns>The types.</returns>
    IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope);

    /// <summary>Looks an event kind up.</summary>
    /// <param name="kind">The kind (<c>doorPosition.forced</c>, <c>sysevent:…</c>).</param>
    /// <param name="types">The types of the scope.</param>
    /// <param name="definition">The event definition when a type declares it; <see langword="null"/> for system kinds.</param>
    /// <returns>Whether the kind exists.</returns>
    bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition);

    /// <summary>The known calendar keys.</summary>
    IReadOnlySet<string> Calendars { get; }

    /// <summary>Whether a procedure exists.</summary>
    /// <param name="id">The procedure.</param>
    /// <returns>Whether it exists.</returns>
    bool ProcedureExists(ProcedureId id);
}

/// <summary>A problem of a rule: data, never message text.</summary>
/// <param name="Code">The code (<see cref="AlarmErrors"/>).</param>
/// <param name="Path">The JSON pointer of the field, such as <c>/trigger/condition</c>.</param>
/// <param name="Args">The arguments.</param>
internal sealed record RuleProblem(string Code, string Path, IReadOnlyDictionary<string, object?> Args);

/// <summary>A rule whose expressions are compiled (spec ALM §4.2).</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Expressions">The compiled expressions by JSON pointer.</param>
/// <param name="Types">The types the scope can match.</param>
internal sealed record CompiledRule(AlarmRule Rule, IReadOnlyDictionary<string, CompiledExpression> Expressions, IReadOnlyList<DeviceTypeDefinition> Types)
{
    /// <summary>Gets the properties the expressions reference.</summary>
    public IReadOnlySet<PropertyPath> ReferencedProperties { get; } = Expressions.Values.SelectMany(e => e.ReferencedProperties).ToHashSet();

    /// <summary>Gets a value indicating whether a rule expression uses <c>now</c> or a calendar, or the rule is gated by a calendar.</summary>
    public bool TimeDependent { get; } = Rule.ActiveCalendar is not null || Rule.PriorityByCalendar.Count > 0
        || Expressions.Values.Any(e => e.UsesNow || e.ReferencedCalendars.Count > 0);

    /// <summary>Gets the compiled expression at a path.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <returns>The expression, or <see langword="null"/>.</returns>
    public CompiledExpression? At(string path) => Expressions.GetValueOrDefault(path);
}

/// <summary>The outcome of compiling a rule.</summary>
/// <param name="Compiled">The compiled rule, when there is no problem.</param>
/// <param name="Problems">The problems.</param>
internal sealed record RuleCompilation(CompiledRule? Compiled, IReadOnlyList<RuleProblem> Problems)
{
    /// <summary>Gets a value indicating whether the rule is valid.</summary>
    public bool Success => Compiled is not null && Problems.Count == 0;
}

/// <summary>Checks a rule and compiles its expressions with the environment of its scope (spec ALM §4.2, EXP §4.5).</summary>
/// <param name="compiler">The expression compiler.</param>
/// <param name="environment">The site.</param>
internal sealed partial class RuleCompiler(IExpressionCompiler compiler, IRuleEnvironment environment)
{
    private static readonly TimeSpan _maxDelay = TimeSpan.FromHours(24);

    /// <summary>Checks and compiles a rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="otherKeys">The keys of the other rules.</param>
    /// <returns>The compilation.</returns>
    public RuleCompilation Compile(AlarmRule rule, IReadOnlySet<string>? otherKeys = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var problems = new List<RuleProblem>();
        var expressions = new Dictionary<string, CompiledExpression>(StringComparer.Ordinal);
        if (!KeyPattern().IsMatch(rule.Key))
        {
            problems.Add(Problem(AlarmErrors.RuleKeyInvalid, "/key"));
        }
        else if (otherKeys?.Contains(rule.Key) == true)
        {
            problems.Add(Problem(AlarmErrors.RuleKeyDuplicate, "/key", ("key", rule.Key)));
        }

        if (rule.Scope.IsEmpty)
        {
            problems.Add(Problem(AlarmErrors.RuleScopeEmpty, "/scope"));
        }

        if (rule.Priority is < 1 or > 1000)
        {
            problems.Add(Problem(AlarmErrors.RulePriorityRange, "/priority", ("min", 1), ("max", 1000)));
        }

        for (var i = 0; i < rule.PriorityByCalendar.Count; i++)
        {
            if (rule.PriorityByCalendar[i].Priority is < 1 or > 1000)
            {
                problems.Add(Problem(AlarmErrors.RulePriorityRange, $"/priorityByCalendar/{i}/priority", ("min", 1), ("max", 1000)));
            }

            CheckCalendar(rule.PriorityByCalendar[i].Calendar, $"/priorityByCalendar/{i}/calendar", problems);
        }

        CheckDelay(rule.StartDelay, "/startDelay", problems);
        CheckDelay(rule.EndDelay, "/endDelay", problems);
        if (rule.ActiveCalendar is { } calendar)
        {
            CheckCalendar(calendar, "/activeCalendar", problems);
        }

        if (rule.Procedure is { } procedure && !environment.ProcedureExists(procedure))
        {
            problems.Add(Problem(AlarmErrors.RuleProcedureUnknown, "/procedure", ("procedure", procedure.Value)));
        }

        if ((rule.Display.TitleKey is { } titleKey && !TitleKeyPattern().IsMatch(titleKey)) || rule.Display.TitleArgs is { Count: > 10 }
            || rule.Display.TitleArgs?.Any(a => a is null || !TitleArgPattern().IsMatch(a) || a == "name") == true)
        {
            problems.Add(Problem(AlarmErrors.RuleTitleInvalid, "/display"));
        }

        for (var i = 1; i < rule.Escalation.Count; i++)
        {
            if (rule.Escalation[i].After < rule.Escalation[i - 1].After)
            {
                problems.Add(Problem(AlarmErrors.RuleEscalationOrder, $"/escalation/{i}/after"));
            }
        }

        for (var i = 0; i < rule.Escalation.Count; i++)
        {
            var step = rule.Escalation[i];
            if (step.After < TimeSpan.Zero)
            {
                problems.Add(Problem(AlarmErrors.RuleEscalationInvalid, $"/escalation/{i}/after"));
            }

            if (step.RaisePriorityTo is { } to && to is < 1 or > 1000)
            {
                problems.Add(Problem(AlarmErrors.RuleEscalationInvalid, $"/escalation/{i}/raisePriorityTo"));
            }

            if (step.When == EscalationWhen.RepeatedCount && step.RepeatCountThreshold is not (>= 2 and <= 1000))
            {
                problems.Add(Problem(AlarmErrors.RuleEscalationInvalid, $"/escalation/{i}/repeatCountThreshold"));
            }
        }

        for (var i = 0; i < rule.Actions.Count; i++)
        {
            if (Actions.AlarmActionParameters.Check(rule.Actions[i]) is { } invalid)
            {
                problems.Add(Problem(AlarmErrors.RuleActionInvalid, $"/actions/{i}/parameters{invalid}"));
            }
        }

        var types = rule.Scope.IsEmpty ? [] : environment.TypesInScope(rule.Scope);
        var plain = Env(types, null);
        if (rule.Condition is { } condition)
        {
            Expression(condition, "/condition", plain, problems, expressions);
        }

        CheckTrigger(rule.Trigger, types, plain, problems, expressions);
        return new RuleCompilation(problems.Count == 0 ? new CompiledRule(rule, expressions, types) : null, problems);
    }

    private void CheckTrigger(RuleTrigger trigger, IReadOnlyList<DeviceTypeDefinition> types, ExpressionEnvironment plain, List<RuleProblem> problems,
        Dictionary<string, CompiledExpression> expressions)
    {
        switch (trigger)
        {
            case RuleTrigger.OnEvent e:
                Kinds(e.Kinds, "/trigger/kinds", types, problems);
                Payload(e.PayloadCondition, "/trigger/payloadCondition", e.Kinds, types, problems, expressions);
                End(e.End, "/trigger/end", types, plain, problems, expressions);
                break;
            case RuleTrigger.OnState s:
                Expression(s.Condition, "/trigger/condition", plain, problems, expressions);
                break;
            case RuleTrigger.OnHealth h:
                if (h.Connectivity.Count == 0 && h.AnyFaults.Count == 0)
                {
                    problems.Add(Problem(AlarmErrors.RuleTriggerEmpty, "/trigger"));
                }

                break;
            case RuleTrigger.OnCount c:
                if (c.Count is < 2 or > 1000 || c.Within <= TimeSpan.Zero)
                {
                    problems.Add(Problem(AlarmErrors.RuleCountRange, "/trigger/count", ("min", 2), ("max", 1000)));
                }

                Kinds(c.Kinds, "/trigger/kinds", types, problems);
                Payload(c.PayloadCondition, "/trigger/payloadCondition", c.Kinds, types, problems, expressions);
                End(c.End, "/trigger/end", types, plain, problems, expressions);
                break;
            case RuleTrigger.OnSequence q:
                CheckSequence(q, types, problems, expressions);
                End(q.End, "/trigger/end", types, plain, problems, expressions);
                break;
        }
    }

    private void CheckSequence(RuleTrigger.OnSequence q, IReadOnlyList<DeviceTypeDefinition> types, List<RuleProblem> problems, Dictionary<string, CompiledExpression> expressions)
    {
        if (q.Steps.Count is < 2 or > 5 || q.Within <= TimeSpan.Zero)
        {
            problems.Add(Problem(AlarmErrors.RuleStepsRange, "/trigger/steps", ("min", 2), ("max", 5)));
        }

        var absent = 0;
        for (var i = 0; i < q.Steps.Count; i++)
        {
            var step = q.Steps[i];
            if (step.Absent && (++absent > 1 || i == 0))
            {
                problems.Add(Problem(AlarmErrors.RuleAbsentPosition, $"/trigger/steps/{i}/absent"));
            }

            Kinds(step.Kinds, $"/trigger/steps/{i}/kinds", types, problems);
            Payload(step.PayloadCondition, $"/trigger/steps/{i}/payloadCondition", step.Kinds, types, problems, expressions);
        }
    }

    private void End(EndMode end, string path, IReadOnlyList<DeviceTypeDefinition> types, ExpressionEnvironment plain, List<RuleProblem> problems,
        Dictionary<string, CompiledExpression> expressions)
    {
        switch (end)
        {
            case EndMode.OnEvent e:
                Kinds(e.Kinds, path + "/kinds", types, problems);
                break;
            case EndMode.OnCondition c:
                Expression(c.Condition, path + "/condition", plain, problems, expressions);
                break;
        }
    }

    private void Kinds(IReadOnlyList<string> kinds, string path, IReadOnlyList<DeviceTypeDefinition> types, List<RuleProblem> problems)
    {
        if (kinds.Count == 0)
        {
            problems.Add(Problem(AlarmErrors.RuleTriggerEmpty, path));
        }

        for (var i = 0; i < kinds.Count; i++)
        {
            if (!environment.TryGetEvent(kinds[i], types, out _))
            {
                problems.Add(Problem(AlarmErrors.RuleEventKindUnknown, $"{path}/{i}", ("kind", kinds[i])));
            }
        }
    }

    private void Payload(string? condition, string path, IReadOnlyList<string> kinds, IReadOnlyList<DeviceTypeDefinition> types, List<RuleProblem> problems,
        Dictionary<string, CompiledExpression> expressions)
    {
        if (condition is null)
        {
            return;
        }

        // The payload is checked against the first kind that a type declares; kinds with other payloads are the rule author's business.
        EventDefinition? definition = null;
        foreach (var kind in kinds)
        {
            if (environment.TryGetEvent(kind, types, out var found) && found is not null)
            {
                definition = found;
                break;
            }
        }

        Expression(condition, path, Env(types, definition), problems, expressions);
    }

    private void Expression(string source, string path, ExpressionEnvironment env, List<RuleProblem> problems, Dictionary<string, CompiledExpression> expressions)
    {
        var result = compiler.Compile(source, env, ExpectedType.Bool);
        foreach (var diagnostic in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            problems.Add(Problem(AlarmErrors.RuleExpressionInvalid, path, ("code", diagnostic.Code), ("start", diagnostic.Start), ("length", diagnostic.Length)));
        }

        if (result.Success)
        {
            expressions[path] = result.Expression!;
        }
    }

    /// <summary>Compiles one expression of any type with the environment of a rule condition over some types (spec ALM §8 <c>test-condition</c>).</summary>
    /// <param name="source">The expression.</param>
    /// <param name="types">The device types the expression is checked against.</param>
    /// <returns>The compilation.</returns>
    public CompileResult CompileExpression(string source, IReadOnlyList<DeviceTypeDefinition> types) => compiler.Compile(source, Env(types, null), ExpectedType.Any);

    private ExpressionEnvironment Env(IReadOnlyList<DeviceTypeDefinition> types, EventDefinition? definition) => new()
    {
        DeviceTypes = types,
        Event = definition,
        KnownCalendars = environment.Calendars,
        Functions = AlarmFunctions.Declared,
    };

    private void CheckCalendar(string calendar, string path, List<RuleProblem> problems)
    {
        if (!environment.Calendars.Contains(calendar))
        {
            problems.Add(Problem(AlarmErrors.RuleCalendarUnknown, path, ("calendar", calendar)));
        }
    }

    /// <summary>
    /// Checks an override (spec ALM §4.1): it applies to devices, locations or tags only, and at least one of them; priority, delays and
    /// procedure follow the rule checks.
    /// </summary>
    /// <param name="value">The override.</param>
    /// <returns>The problems; empty when valid.</returns>
    public IReadOnlyList<RuleProblem> CheckOverride(RuleOverride value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var problems = new List<RuleProblem>();
        var scope = value.AppliesTo;
        if (scope is null || scope.Types is { Count: > 0 } || scope.Categories is { Count: > 0 } || scope.Servers is { Count: > 0 } || scope.System
            || (scope.Devices is not { Count: > 0 } && scope.LocationsSubtree is not { Count: > 0 } && scope.TagsAll is not { Count: > 0 } && scope.TagsAny is not { Count: > 0 }))
        {
            problems.Add(Problem(AlarmErrors.OverrideScopeInvalid, "/appliesTo"));
        }

        if (value.Priority is { } priority && priority is < 1 or > 1000)
        {
            problems.Add(Problem(AlarmErrors.RulePriorityRange, "/priority", ("min", 1), ("max", 1000)));
        }

        if (value.StartDelay is { } start)
        {
            CheckDelay(start, "/startDelay", problems);
        }

        if (value.EndDelay is { } end)
        {
            CheckDelay(end, "/endDelay", problems);
        }

        if (value.Procedure is { } procedure && !environment.ProcedureExists(procedure))
        {
            problems.Add(Problem(AlarmErrors.RuleProcedureUnknown, "/procedure", ("procedure", procedure.Value)));
        }

        return problems;
    }

    private static void CheckDelay(TimeSpan delay, string path, List<RuleProblem> problems)
    {
        if (delay < TimeSpan.Zero || delay > _maxDelay)
        {
            problems.Add(Problem(AlarmErrors.RuleDelayRange, path, ("max", "PT24H")));
        }
    }

    private static RuleProblem Problem(string code, string path, params (string Key, object? Value)[] args) =>
        new(code, path, args.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal));

    [GeneratedRegex(Watchpoint.Kernel.Text.Message.KeyPattern)]
    private static partial Regex TitleKeyPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,31}$")]
    private static partial Regex TitleArgPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9.-]{1,99}$")]
    private static partial Regex KeyPattern();
}
