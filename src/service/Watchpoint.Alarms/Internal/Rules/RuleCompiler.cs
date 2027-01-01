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
internal sealed partial record CompiledRule(AlarmRule Rule, IReadOnlyDictionary<string, CompiledExpression> Expressions, IReadOnlyList<DeviceTypeDefinition> Types)
{
    /// <summary>Gets the properties the expressions reference.</summary>
    public IReadOnlySet<PropertyPath> ReferencedProperties { get; } = Expressions.Values.SelectMany(e => e.ReferencedProperties).ToHashSet();

    /// <summary>
    /// Gets a value indicating whether a rule expression uses <c>now</c>, a calendar, <c>changedAgo</c> or <c>quality</c> (a value gets stale without a record),
    /// or the rule is gated by a calendar.
    /// </summary>
    public bool TimeDependent { get; } = Rule.ActiveCalendar is not null || Rule.PriorityByCalendar.Count > 0
        || Expressions.Values.Any(UsesTime);

    /// <summary>Gets a value indicating whether a rule expression reads what the registry knows of the device: it changes without a record of the device.</summary>
    public bool RegistryDependent { get; } = Expressions.Values.Any(UsesRegistry);

    /// <summary>Gets a value indicating whether the condition that ends the alarm depends on time.</summary>
    public bool EndTimeDependent { get; } = Expressions.TryGetValue(EndCondition, out var end) && UsesTime(end);

    /// <summary>Gets a value indicating whether the condition that ends the alarm reads the registry.</summary>
    public bool EndRegistryDependent { get; } = Expressions.TryGetValue(EndCondition, out var end) && UsesRegistry(end);

    /// <summary>Gets the compiled expression at a path.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <returns>The expression, or <see langword="null"/>.</returns>
    public CompiledExpression? At(string path) => Expressions.GetValueOrDefault(path);

    /// <summary>The JSON pointer of the condition that ends an event alarm.</summary>
    public const string EndCondition = "/trigger/end/condition";

    private static bool UsesTime(CompiledExpression e) => e.UsesNow || e.ReferencedCalendars.Count > 0 || TimeReference().IsMatch(e.Source);

    private static bool UsesRegistry(CompiledExpression e) => e.ReferencedCapabilities.Count > 0 || RegistryReference().IsMatch(e.Source);

    [GeneratedRegex(@"\bdevice\s*\.\s*(changedAgo|quality)\b")]
    private static partial Regex TimeReference();

    [GeneratedRegex(@"\bdevice\s*\.\s*(tags|location|type|isA|name|attributes|maintenance|enabled)\b")]
    private static partial Regex RegistryReference();
}

/// <summary>The outcome of compiling a rule.</summary>
/// <param name="Compiled">The compiled rule, when there is no problem.</param>
/// <param name="Problems">The problems.</param>
/// <param name="Calendars">The keys of every calendar the rule names, whether they exist or not.</param>
internal sealed record RuleCompilation(CompiledRule? Compiled, IReadOnlyList<RuleProblem> Problems, IReadOnlyList<string> Calendars)
{
    /// <summary>Gets the types a stored rule was compiled without, because they lack members it names; it runs for the others.</summary>
    public IReadOnlyList<TypeId> LeftOut { get; init; } = [];

    /// <summary>
    /// Gets the stored expressions that compile only with their attributes unchecked (EXP §4.5), by JSON pointer; they give what they always gave.
    /// </summary>
    public IReadOnlyDictionary<string, string> AttributesUnchecked { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets a value indicating whether the rule is valid.</summary>
    public bool Success => Compiled is not null && Problems.Count == 0;
}

/// <summary>Checks a rule and compiles its expressions with the environment of its scope (spec ALM §4.2, EXP §4.5).</summary>
/// <param name="compiler">The expression compiler.</param>
/// <param name="environment">The site.</param>
internal sealed partial class RuleCompiler(IExpressionCompiler compiler, IRuleEnvironment environment)
{
    private static readonly TimeSpan _maxDelay = TimeSpan.FromHours(24);

    /// <summary>The compiler for the site as it is once a draft is published.</summary>
    /// <param name="scriptEvent">Whether a script declares an event then.</param>
    /// <returns>The compiler.</returns>
    public RuleCompiler With(Func<string, bool> scriptEvent) => new(compiler, new DraftRuleEnvironment(environment, scriptEvent));

    /// <summary>The types a scope has now.</summary>
    public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope) => environment.TypesInScope(scope);

    /// <summary>Checks and compiles a rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <param name="otherKeys">The keys of the other rules.</param>
    /// <param name="calendarExists">Whether a calendar exists; <see langword="null"/> asks for the calendars in force.</param>
    /// <param name="stored">
    /// The rule is stored already: a calendar that is missing in a condition is no reason to stop it (<c>inSchedule</c> is false, the rest of the
    /// condition still counts); it is reported as faulty (SCH §8). A new or changed rule is refused.
    /// </param>
    /// <param name="mayGoOn">
    /// Whether an expression goes on with its attributes unchecked when it does not compile with their types (EXP §4.5): because it is stored like that. <see langword="null"/>:
    /// every one of a stored rule, none of a new or changed one.
    /// </param>
    /// <returns>The compilation.</returns>
    public RuleCompilation Compile(AlarmRule rule, IReadOnlySet<string>? otherKeys = null, Func<string, bool>? calendarExists = null, bool stored = false,
        Func<string, bool>? mayGoOn = null)
    {
        mayGoOn ??= _ => stored;
        ArgumentNullException.ThrowIfNull(rule);
        IReadOnlyList<DeviceTypeDefinition> types = rule.Scope.IsEmpty ? [] : environment.TypesInScope(rule.Scope);
        var result = Compile(rule, types, otherKeys, calendarExists, stored, mayGoOn);
        if (!stored || result.Success || !rule.Scope.NamesPlaces || types.Count < 2)
        {
            return result;
        }

        // ALM §4.2: a device added to a room never stops a stored rule; it goes on for the types that compile.
        var kept = types.Where(t => Compile(rule, [t], otherKeys, calendarExists, stored, mayGoOn).Success).ToList();
        if (kept.Count == 0 || kept.Count == types.Count)
        {
            return result;
        }

        var narrowed = Compile(rule with { Scope = rule.Scope with { Types = [.. kept.Select(t => t.Ref.Id)] } }, kept, otherKeys, calendarExists, stored, mayGoOn);
        return narrowed.Success ? narrowed with { LeftOut = [.. types.Except(kept).Select(t => t.Ref.Id)] } : result;
    }

    private RuleCompilation Compile(AlarmRule rule, IReadOnlyList<DeviceTypeDefinition> types, IReadOnlySet<string>? otherKeys, Func<string, bool>? calendarExists,
        bool stored, Func<string, bool> mayGoOn)
    {
        calendarExists ??= environment.Calendars.Contains;
        var calendars = new CalendarNames(calendarExists, stored);
        var expressions = new RuleExpressions(mayGoOn);
        var problems = new List<RuleProblem>();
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

            calendars.Check(rule.PriorityByCalendar[i].Calendar, $"/priorityByCalendar/{i}/calendar", problems);
        }

        CheckDelay(rule.StartDelay, "/startDelay", problems);
        CheckDelay(rule.EndDelay, "/endDelay", problems);
        if (rule.ActiveCalendar is { } calendar)
        {
            calendars.Check(calendar, "/activeCalendar", problems);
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
            // A stored rule goes on raising alarms although its message was never read, or its automation never started; it is refused when it is saved again.
            if (Actions.AlarmActionParameters.Check(rule.Actions[i]) is { } invalid && !(stored && rule.Actions[i].Kind is (AlarmActionKind.Notify or AlarmActionKind.Automation)))
            {
                problems.Add(Problem(AlarmErrors.RuleActionInvalid, $"/actions/{i}/parameters{invalid}"));
            }
        }

        var plain = Env(types, null);
        if (rule.Condition is { } condition)
        {
            Expression(condition, "/condition", plain, problems, expressions, calendars);
        }

        CheckTrigger(rule.Trigger, types, plain, problems, expressions, calendars);
        return new RuleCompilation(problems.Count == 0 ? new CompiledRule(rule, expressions.ByPath, types) : null, problems, calendars.Named)
        {
            AttributesUnchecked = expressions.Unchecked,
        };
    }

    private void CheckTrigger(RuleTrigger trigger, IReadOnlyList<DeviceTypeDefinition> types, ExpressionEnvironment plain, List<RuleProblem> problems,
        RuleExpressions expressions, CalendarNames calendars)
    {
        switch (trigger)
        {
            case RuleTrigger.OnEvent e:
                Kinds(e.Kinds, "/trigger/kinds", types, problems);
                Payload(e.PayloadCondition, "/trigger/payloadCondition", e.Kinds, types, problems, expressions, calendars);
                End(e.End, "/trigger/end", types, plain, problems, expressions, calendars);
                break;
            case RuleTrigger.OnState s:
                Expression(s.Condition, "/trigger/condition", plain, problems, expressions, calendars);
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
                Payload(c.PayloadCondition, "/trigger/payloadCondition", c.Kinds, types, problems, expressions, calendars);
                End(c.End, "/trigger/end", types, plain, problems, expressions, calendars);
                break;
            case RuleTrigger.OnSequence q:
                CheckSequence(q, types, problems, expressions, calendars);
                End(q.End, "/trigger/end", types, plain, problems, expressions, calendars);
                break;
        }
    }

    private void CheckSequence(RuleTrigger.OnSequence q, IReadOnlyList<DeviceTypeDefinition> types, List<RuleProblem> problems, RuleExpressions expressions,
        CalendarNames calendars)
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
            Payload(step.PayloadCondition, $"/trigger/steps/{i}/payloadCondition", step.Kinds, types, problems, expressions, calendars);
        }
    }

    private void End(EndMode end, string path, IReadOnlyList<DeviceTypeDefinition> types, ExpressionEnvironment plain, List<RuleProblem> problems,
        RuleExpressions expressions, CalendarNames calendars)
    {
        switch (end)
        {
            case EndMode.OnEvent e:
                Kinds(e.Kinds, path + "/kinds", types, problems);
                break;
            case EndMode.OnCondition c:
                Expression(c.Condition, path + "/condition", plain, problems, expressions, calendars);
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
        RuleExpressions expressions, CalendarNames calendars)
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

        Expression(condition, path, Env(types, definition), problems, expressions, calendars);
    }

    private void Expression(string source, string path, ExpressionEnvironment env, List<RuleProblem> problems, RuleExpressions expressions,
        CalendarNames calendars)
    {
        var result = compiler.Compile(source, env, ExpectedType.Bool);
        if (!result.Success && expressions.MayGoOn(source) && compiler.Compile(source, Unchecked(env), ExpectedType.Bool) is { Success: true } asBefore)
        {
            result = asBefore;
            expressions.Unchecked[path] = source;
        }

        foreach (var diagnostic in result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            problems.Add(Problem(AlarmErrors.RuleExpressionInvalid, path, ("code", diagnostic.Code), ("start", diagnostic.Start), ("length", diagnostic.Length)));
        }

        if (result.Success)
        {
            expressions.ByPath[path] = result.Expression!;
            foreach (var calendar in result.Expression!.ReferencedCalendars.Distinct(StringComparer.Ordinal))
            {
                calendars.CheckInExpression(calendar, path, problems);
            }
        }
        else
        {
            // Wrong for another reason (a type that changed): it still names its calendars.
            foreach (Match call in InSchedulePattern().Matches(source))
            {
                calendars.Name(call.Groups[1].Value);
            }
        }
    }

    /// <summary>Compiles one expression of any type with the environment of a rule condition over some types (spec ALM §8 <c>test-condition</c>).</summary>
    /// <param name="source">The expression.</param>
    /// <param name="types">The device types the expression is checked against.</param>
    /// <returns>The compilation.</returns>
    public CompileResult CompileExpression(string source, IReadOnlyList<DeviceTypeDefinition> types) => compiler.Compile(source, Env(types, null), ExpectedType.Any);

    private static ExpressionEnvironment Unchecked(ExpressionEnvironment env) => new()
    {
        DeviceTypes = env.DeviceTypes,
        Event = env.Event,
        Functions = env.Functions,
        AttributesUnchecked = true,
    };

    private static ExpressionEnvironment Env(IReadOnlyList<DeviceTypeDefinition> types, EventDefinition? definition) => new()
    {
        DeviceTypes = types,
        Event = definition,
        Functions = AlarmFunctions.Declared,
    };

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

    [GeneratedRegex("""inSchedule\s*\(\s*["']([^"']+)["']""")]
    private static partial Regex InSchedulePattern();

    [GeneratedRegex(Watchpoint.Kernel.Text.Message.KeyPattern)]
    private static partial Regex TitleKeyPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,31}$")]
    private static partial Regex TitleArgPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9.-]{1,99}$")]
    private static partial Regex KeyPattern();

    /// <summary>The expressions of a rule by JSON pointer.</summary>
    private sealed class RuleExpressions(Func<string, bool> mayGoOn)
    {
        public bool MayGoOn(string source) => mayGoOn(source);

        public Dictionary<string, CompiledExpression> ByPath { get; } = new(StringComparer.Ordinal);

        /// <summary>Those that compile only with their attributes unchecked.</summary>
        public Dictionary<string, string> Unchecked { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>The calendars a rule names, checked where they stand.</summary>
    private sealed class CalendarNames(Func<string, bool> exists, bool stored)
    {
        private readonly List<string> _named = [];

        public IReadOnlyList<string> Named => _named;

        public void Name(string calendar)
        {
            if (!_named.Contains(calendar, StringComparer.Ordinal))
            {
                _named.Add(calendar);
            }
        }

        public void Check(string calendar, string path, List<RuleProblem> problems)
        {
            Name(calendar);
            if (!exists(calendar))
            {
                problems.Add(Problem(AlarmErrors.RuleCalendarUnknown, path, ("calendar", calendar)));
            }
        }

        public void CheckInExpression(string calendar, string path, List<RuleProblem> problems)
        {
            if (stored)
            {
                Name(calendar);
            }
            else
            {
                Check(calendar, path, problems);
            }
        }
    }
}
