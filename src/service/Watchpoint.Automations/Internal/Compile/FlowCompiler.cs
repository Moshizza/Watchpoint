using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Validation;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>An automation that can run.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Graph">The order of its steps.</param>
/// <param name="Expressions">Its expressions by their JSON pointer.</param>
internal sealed record CompiledAutomation(Automation Automation, FlowGraph Graph, IReadOnlyDictionary<string, CompiledExpression> Expressions);

/// <summary>What compiling an automation gives.</summary>
/// <param name="Compiled">The automation, when nothing prevents it from running.</param>
/// <param name="Automation">The automation as read, also when its flow has problems; <see langword="null"/> when the document could not be read.</param>
/// <param name="Problems">The problems, warnings included.</param>
/// <param name="Calendars">The calendars its expressions name.</param>
internal sealed record Compilation(CompiledAutomation? Compiled, Automation? Automation, IReadOnlyList<Problem> Problems, IReadOnlyList<string> Calendars)
{
    /// <summary>Gets what it gives the automations it starts, by the path of the step.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, ExprType?>> Gives { get; init; } = new Dictionary<string, IReadOnlyDictionary<string, ExprType?>>();

    /// <summary>Gets the expressions that compile, by their JSON pointer.</summary>
    public IReadOnlyDictionary<string, CompiledExpression> Expressions { get; init; } = new Dictionary<string, CompiledExpression>();

    /// <summary>
    /// Gets the expressions that go on although their attributes do not fit (EXP §4.5). A draft may keep them as they are published; one that was right is not among them, so a
    /// change that makes it wrong is refused.
    /// </summary>
    public IReadOnlySet<string> Unchecked { get; init; } = new HashSet<string>();
}

/// <summary>Turns the document of an automation into something the engine can run, and says in the document's own terms why it cannot (spec AUT §5).</summary>
/// <param name="expressions">The expression compiler.</param>
/// <param name="site">The devices and their types.</param>
/// <param name="values">Checks the arguments of commands.</param>
/// <param name="times">Checks the times of schedules.</param>
internal sealed class FlowCompiler(IExpressionCompiler expressions, SiteTypes site, IValueValidator values, IAutomationTimes times)
{
    private const string ConcurrencyKey = "/concurrency/key";

    /// <summary>Compiles a document.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="content">The document.</param>
    /// <param name="calendarExists">Whether a calendar exists.</param>
    /// <param name="mayGoOn">
    /// Whether an expression goes on with its attributes unchecked when it does not compile with their types (EXP §4.5), with a warning: all of a published document
    /// (<see cref="Stored"/>), those of a draft that are published like that (<see cref="Compilation.Unchecked"/>). <see langword="null"/>: none.
    /// </param>
    /// <param name="scriptEvents">
    /// The fields of the events that scripts declare. <see langword="null"/> for what is published: it goes on whatever its scripts declare now, and a field that is not there is unknown.
    /// </param>
    /// <returns>The compilation.</returns>
    public Compilation Compile(Guid id, JsonElement content, Func<string, bool> calendarExists, Func<string, bool>? mayGoOn = null, Func<string, JsonElement?>? scriptEvents = null)
    {
        ArgumentNullException.ThrowIfNull(calendarExists);
        var typed = CompileOnce(id, content, calendarExists, _ => false, scriptEvents);
        var failed = Failed(typed);
        if (mayGoOn is null || failed.Count == 0)
        {
            return typed;
        }

        // The whole document again: the type of an expression also decides what a switch and a variable take.
        var asBefore = CompileOnce(id, content, calendarExists, mayGoOn, scriptEvents);
        failed.ExceptWith(Failed(asBefore));
        return failed.Count == 0
            ? typed
            : asBefore with
            {
                Unchecked = At(failed, asBefore.Expressions),
                Problems = [.. asBefore.Problems, .. failed.Order(StringComparer.Ordinal).Select(path => Fields.Error(AutomationErrors.AttributesUnchecked, path) with { Severity = ProblemSeverity.Warning })],
            };
    }

    /// <summary>Every expression of a published document goes on.</summary>
    /// <param name="source">The expression.</param>
    /// <returns>Always <see langword="true"/>.</returns>
    public static bool Stored(string source) => true;

    /// <summary>The expressions at the paths; the type of a switch's expression is also checked at its cases.</summary>
    private static HashSet<string> At(IReadOnlySet<string> paths, IReadOnlyDictionary<string, CompiledExpression> expressions) =>
        [.. expressions.Where(e => paths.Any(p => p == e.Key || (e.Key.EndsWith("/value", StringComparison.Ordinal) && p.StartsWith(e.Key[..^"value".Length] + "cases/", StringComparison.Ordinal))))
            .Select(e => e.Value.Source)];

    private static HashSet<string> Failed(Compilation compilation) =>
        [.. compilation.Problems.Where(p => p.Severity == ProblemSeverity.Error).Select(p => p.Path ?? string.Empty)];

    private Compilation CompileOnce(Guid id, JsonElement content, Func<string, bool> calendarExists, Func<string, bool> isUnchecked, Func<string, JsonElement?>? scriptEvents)
    {
        var (automation, problems) = AutomationReader.Read(id, content);
        if (automation is null)
        {
            return new Compilation(null, null, problems, []);
        }

        var graph = FlowGraph.Build(automation, problems);
        var pass = new Pass(this, automation, graph, problems, calendarExists, isUnchecked, scriptEvents);
        pass.Run();
        return new Compilation(graph is not null && problems.All(p => p.Severity != ProblemSeverity.Error) ? new CompiledAutomation(automation, graph, pass.Expressions) : null,
            automation, problems, [.. pass.Calendars.Order(StringComparer.Ordinal)])
        {
            Gives = pass.Gives,
            Expressions = pass.Expressions,
        };
    }

    /// <summary>The devices a trigger can come from now.</summary>
    /// <param name="trigger">The trigger.</param>
    /// <returns>Their selector, or <see langword="null"/> when they are not limited or there are none.</returns>
    public static DeviceSelector? ScopeOf(Trigger trigger) => trigger switch
    {
        Trigger.Event e => e.Scope,
        Trigger.Property p => p.Scope,
        Trigger.Alarm a => a.Scope,
        Trigger.CommandResult r => r.Scope,
        _ => null,
    };

    /// <summary>One document being compiled.</summary>
    private sealed class Pass
    {
        private static readonly ExprType _counts = ExprType.ObjectOf(Step.Command.Counts.ToDictionary(c => c, _ => ExprType.Int, StringComparer.Ordinal));
        private static readonly ExprType _started = ExprType.ObjectOf(new Dictionary<string, ExprType>(StringComparer.Ordinal) { ["run"] = ExprType.String });
        private static readonly ExprType _alarm = ExprType.ObjectOf(new Dictionary<string, ExprType>(StringComparer.Ordinal) { ["alarm"] = ExprType.String });
        private static readonly ExprType _answer = ExprType.ObjectOf(new Dictionary<string, ExprType>(StringComparer.Ordinal)
        {
            ["answer"] = ExprType.String,
            ["answered"] = ExprType.Bool,
            ["answeredBy"] = ExprType.String,
        });

        private readonly FlowCompiler _owner;
        private readonly Automation _automation;
        private readonly FlowGraph? _graph;
        private readonly List<Problem> _problems;
        private readonly Func<string, bool> _calendarExists;
        private readonly Func<string, bool> _isUnchecked;
        private readonly Func<string, JsonElement?>? _scriptEvents;
        private readonly IReadOnlyList<DeviceTypeDefinition> _types;
        private readonly ExprType _trigger;
        private readonly ExprType _vars;

        public Pass(FlowCompiler owner, Automation automation, FlowGraph? graph, List<Problem> problems, Func<string, bool> calendarExists, Func<string, bool> isUnchecked,
            Func<string, JsonElement?>? scriptEvents)
        {
            _owner = owner;
            _automation = automation;
            _graph = graph;
            _problems = problems;
            _calendarExists = calendarExists;
            _isUnchecked = isUnchecked;
            _scriptEvents = scriptEvents;
            _types = ScopeOf(automation.Trigger) is { } scope ? owner._site.InScope(scope) : [];
            _trigger = TriggerNames.Of(automation.Trigger, _types, scriptEvents);
            _vars = ExprType.ObjectOf(automation.Variables.ToDictionary(v => v.Name, v => v.Type, StringComparer.Ordinal));
        }

        public Dictionary<string, CompiledExpression> Expressions { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Calendars { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IReadOnlyDictionary<string, ExprType?>> Gives { get; } = new(StringComparer.Ordinal);

        public void Run()
        {
            Dictionary<string, ExprType> atStart = new(StringComparer.Ordinal) { ["trigger"] = _trigger };
            CheckTrigger(atStart);
            if (_automation.Concurrency.Key is { } key)
            {
                Placeholders(key, ConcurrencyKey, atStart, expected: null);
            }

            foreach (var step in _automation.Steps)
            {
                var names = NamesAt(step);
                switch (step)
                {
                    case Step.If s:
                        Expression(s.Expression, s.Path + "/condition", names, ExpectedType.Bool);
                        break;
                    case Step.Wait s when s.Duration >= _automation.Limits.MaxDuration:
                        Problem(CommonErrorCodes.ValueOutOfRange.Value, s.Path + "/duration", ("min", "PT1S"), ("max", XmlConvert.ToString(_automation.Limits.MaxDuration)));
                        break;
                    case Step.AskOperator s:
                        if (s.Timeout >= _automation.Limits.MaxDuration)
                        {
                            Problem(CommonErrorCodes.ValueOutOfRange.Value, s.Path + "/timeout", ("min", "PT1S"), ("max", XmlConvert.ToString(_automation.Limits.MaxDuration)));
                        }

                        Placeholders(s.Text, s.Path + "/text/default", names, expected: null);
                        foreach (var (culture, text) in s.Translations)
                        {
                            Placeholders(text, $"{s.Path}/text/translations/{culture}", names, expected: null);
                        }

                        break;
                    case Step.WaitUntil s:
                        Expression(s.Expression, s.Path + "/condition", names, ExpectedType.Bool);
                        break;
                    case Step.Switch s:
                        CheckSwitch(s, names);
                        break;
                    case Step.SetVariable s:
                        CheckSetVariable(s, names);
                        break;
                    case Step.End { Message: { } message } s:
                        Placeholders(message, s.Path + "/message", names, expected: null);
                        break;
                    case Step.Command s:
                        CheckCommand(s, names);
                        break;
                    case Step.Effect s:
                        CheckEffect(s, names);
                        break;
                }
            }
        }

        private void CheckTrigger(Dictionary<string, ExprType> names)
        {
            if (_automation.Trigger is Trigger.Event e)
            {
                for (var i = 0; i < e.Kinds.Count; i++)
                {
                    if (!_types.Any(t => t.Events.ContainsKey(e.Kinds[i])))
                    {
                        Problem(AutomationErrors.EventUnknown, "/trigger/events/" + Index(i), ("kind", e.Kinds[i].Value));
                    }
                }
            }
            else if (_automation.Trigger is Trigger.ScriptEvent { Kinds: var kinds } && _scriptEvents is not null)
            {
                for (var i = 0; i < kinds.Count; i++)
                {
                    if (_scriptEvents(kinds[i]) is null)
                    {
                        Problem(AutomationErrors.EventUnknown, "/trigger/events/" + Index(i), ("kind", kinds[i]));
                    }
                }
            }
            else if (_automation.Trigger is Trigger.CommandResult r)
            {
                var types = r.Scope is null ? _owner._site.All() : _types;
                for (var i = 0; i < r.Commands.Count; i++)
                {
                    if (!types.Any(t => t.Commands.ContainsKey(r.Commands[i])))
                    {
                        Problem(AutomationErrors.CommandUnsupported, "/trigger/commands/" + Index(i), ("command", r.Commands[i].Value));
                    }
                }
            }

            else if (_automation.Trigger is Trigger.Schedule { When: var times })
            {
                if (times is AutomationTimes.Calendar { Key: var calendar })
                {
                    Calendar(calendar, "/trigger/calendar");
                }
                else if (!_owner._times.CanRead(times))
                {
                    Problem(CommonErrorCodes.ValueInvalidFormat.Value, "/trigger/cron", ("expected", "minute hour day month weekday"));
                }
                else if (!_owner._times.EverCome(times))
                {
                    Problem(AutomationErrors.TriggerNever, times is AutomationTimes.Cron ? "/trigger/cron" : "/trigger/latitude");
                }
            }

            var condition = _automation.Trigger switch
            {
                Trigger.Event t => t.Condition,
                Trigger.Property t => t.Condition,
                Trigger.Alarm t => t.Condition,
                Trigger.CommandResult t => t.Condition,
                Trigger.ScriptEvent t => t.Condition,
                _ => null,
            };
            if (condition is not null && Expression(condition, "/trigger/condition", names, ExpectedType.Bool) is not null
                && _automation.Trigger is Trigger.Property && Expressions["/trigger/condition"].ReferencedProperties.Count == 0)
            {
                // Only a property record says what was before, so only that shows that the condition became true.
                Problem(AutomationErrors.TriggerNoProperty, "/trigger/condition");
            }
        }

        private void CheckSwitch(Step.Switch step, Dictionary<string, ExprType> names)
        {
            if (Expression(step.Expression, step.Path + "/value", names, ExpectedType.Any) is not { } type)
            {
                return;
            }

            for (var i = 0; i < step.Cases.Count; i++)
            {
                var value = step.Cases[i].Value;
                var at = $"{step.Path}/cases/{Index(i)}/equals";
                if (!Fits(type, TypeOf(value)) && !Fits(TypeOf(value), type))
                {
                    Problem(AutomationErrors.ValueType, at, ("expected", Word(type)), ("actual", Word(TypeOf(value))));
                }
                else if (type.IsEnum && value.Kind == WpValueKind.String && !type.EnumValues!.Contains(value.AsString()))
                {
                    Problem(CommonErrorCodes.ValueNotAllowed.Value, at, ("allowed", type.EnumValues));
                }
            }
        }

        private void CheckSetVariable(Step.SetVariable step, Dictionary<string, ExprType> names)
        {
            var type = Expression(step.Expression, step.Path + "/value", names, ExpectedType.Any);
            if (Variable(step.Name, step.Path + "/variable") is { } variable && type is not null && !Fits(variable.Type, type))
            {
                Problem(AutomationErrors.ValueType, step.Path + "/value", ("expected", Word(variable.Type)), ("actual", Word(type)));
            }
        }

        private void CheckEffect(Step.Effect step, Dictionary<string, ExprType> names)
        {
            foreach (var (field, text, isId) in step.Texts)
            {
                if (text is not null)
                {
                    Placeholders(text, $"{step.Path}/{field}", names, isId ? ExprType.String : null);
                }
            }

            if (step is Step.StartAutomation call)
            {
                CheckCall(call, names);
            }

            if (step is Step.RaiseAlarm { Device: { IsPlain: true } device } && _owner._site.Find(DeviceId.From(Guid.Parse(device.Source))) is null)
            {
                Problem(AutomationErrors.TargetNotPublished, step.Path + "/deviceId", ("id", device.Source));
            }

            if (step is Step.OnCameras films)
            {
                CheckCameras(films);
            }
        }

        private void CheckCameras(Step.OnCameras step)
        {
            if (step.Cameras is CameraChoice.LinkedTo { Device: { IsPlain: true } linked } && _owner._site.Find(DeviceId.From(Guid.Parse(linked.Source))) is null)
            {
                Problem(AutomationErrors.TargetNotPublished, step.Path + "/camerasOf", ("id", linked.Source));
            }

            var ids = (step.Cameras as CameraChoice.Named)?.Ids ?? [];
            for (var i = 0; i < ids.Count; i++)
            {
                var camera = _owner._site.Find(ids[i]);
                if (camera is null || _owner._site.Of(camera)?.Has(SiteTypes.Video) != true)
                {
                    Problem(camera is null ? AutomationErrors.TargetNotPublished : AutomationErrors.TargetNotCamera, $"{step.Path}/cameras/{Index(i)}", ("id", ids[i].Value.ToString("D")));
                }
            }

            // A picture is never put at an alarm that somebody names from outside: only at that of the start, which the alarms themselves say, or one a step before raised.
            if (step is Step.Snapshot { Alarm: { } alarm } && !(alarm.Single is { } name
                && ((name == "trigger.alarm" && _automation.Trigger is Trigger.Alarm or Trigger.Called) || _automation.Steps.OfType<Step.RaiseAlarm>().Any(s => name == $"steps.{s.Id}.alarm"))))
            {
                Problem(AutomationErrors.AlarmNotOfRun, step.Path + "/alarm");
            }
        }

        /// <summary>Whether the values make sense by themselves; whether they fit the other automation is checked with its document (<see cref="AutomationCalls"/>).</summary>
        private void CheckCall(Step.StartAutomation step, Dictionary<string, ExprType> names)
        {
            if (step.Waits && step.Timeout >= _automation.Limits.MaxDuration)
            {
                Problem(CommonErrorCodes.ValueOutOfRange.Value, step.Path + "/timeout", ("min", "PT1S"), ("max", XmlConvert.ToString(_automation.Limits.MaxDuration)));
            }

            Dictionary<string, ExprType?> given = new(StringComparer.Ordinal);
            var dynamic = new Dictionary<string, ExprType?>(StringComparer.Ordinal);
            foreach (var parameter in step.Parameters.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null))
            {
                var pointer = JsonPointer.Append(string.Empty, parameter.Name);
                if (parameter.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    Problem(CommonErrorCodes.ValueInvalidFormat.Value, step.Path + "/parameters" + pointer, ("expected", "value"));
                    continue;
                }

                Arguments(parameter.Value, pointer, step.Path + "/parameters", names, dynamic);
                given[parameter.Name] = dynamic.TryGetValue(pointer, out var type) ? type : parameter.Value.ValueKind switch
                {
                    JsonValueKind.True or JsonValueKind.False => ExprType.Bool,
                    JsonValueKind.Number => parameter.Value.TryGetInt64(out _) ? ExprType.Int : ExprType.Decimal,
                    _ => ExprType.String,
                };
            }

            Gives[step.Path] = given;
        }

        private void CheckCommand(Step.Command step, Dictionary<string, ExprType> names)
        {
            foreach (var (output, name) in step.Outputs)
            {
                if (Variable(name, $"{step.Path}/outputs/{output}") is { } variable && variable.Type.Kind != ExprTypeKind.Int)
                {
                    Problem(AutomationErrors.ValueType, $"{step.Path}/outputs/{output}", ("expected", "int"), ("actual", Word(variable.Type)));
                }
            }

            foreach (var (entry, at) in TargetEntries(step))
            {
                Placeholders(entry, at, names, ExprType.String);
            }

            var dynamic = new Dictionary<string, ExprType?>(StringComparer.Ordinal);
            foreach (var argument in step.Arguments.EnumerateObject())
            {
                Arguments(argument.Value, JsonPointer.Append(string.Empty, argument.Name), step.Path + "/arguments", names, dynamic);
            }

            var definitions = Types(step).Select(t => t.Commands.GetValueOrDefault(step.CommandPath)).OfType<CommandDefinition>().ToList();
            if (definitions.Count == 0)
            {
                Problem(AutomationErrors.CommandUnsupported, step.Path + "/command", ("command", step.CommandPath.Value));
                return;
            }

            // What a placeholder gives is only known in a run: the value itself is checked then, its type now.
            List<Problem> found = [];
            foreach (var definition in definitions)
            {
                var fields = TriggerNames.Fields(definition.Parameters);
                foreach (var (pointer, type) in dynamic)
                {
                    if (type is not null && fields.TryGetValue(pointer[1..], out var expected) && expected.Kind != ExprTypeKind.Unknown && !Fits(expected, type))
                    {
                        found.Add(Fields.Error(AutomationErrors.ValueType, step.Path + "/arguments" + pointer, ("expected", Word(expected)), ("actual", Word(type))));
                    }
                }

                if (!_owner._values.ValidateArguments(definition, step.Arguments).TryGetValue(out _, out var error))
                {
                    found.AddRange(error.FieldErrors.Where(f => !dynamic.Keys.Any(p => f.Path == p || f.Path.StartsWith(p + "/", StringComparison.Ordinal)))
                        .Select(f => Fields.Error(f.Code.Value, step.Path + "/arguments" + f.Path, [.. f.Args.Select(a => (a.Key, a.Value))])));
                }
            }

            _problems.AddRange(found.DistinctBy(p => (p.Code, p.Path)));
        }

        /// <summary>The device types a command can go to; empty when they are not known or do not exist.</summary>
        private IReadOnlyList<DeviceTypeDefinition> Types(Step.Command step)
        {
            switch (step.Target)
            {
                case CommandTarget.Device { Id.IsPlain: true } target:
                    if (_owner._site.Find(DeviceId.From(Guid.Parse(target.Id.Source))) is not { } device)
                    {
                        Problem(AutomationErrors.TargetNotPublished, step.Path + "/target/deviceId", ("id", target.Id.Source));
                        return _owner._site.All();
                    }

                    return _owner._site.Of(device) is { } type ? [type] : [];
                case CommandTarget.Device { Id.Single: "trigger.device" } when ScopeOf(_automation.Trigger) is not null:
                    return _types;
                case CommandTarget.Several several:
                    return _owner._site.InScope(several.Selector);
                default:
                    return _owner._site.All();
            }
        }

        private static IEnumerable<(TextTemplate Entry, string Path)> TargetEntries(Step.Command step) => step.Target switch
        {
            CommandTarget.Device d => [(d.Id, step.Path + "/target/deviceId")],
            CommandTarget.Several { Selector: var s } => new[]
                {
                    ("devices", s.Devices), ("locationsSubtree", s.Locations), ("servers", s.Servers), ("tagsAll", s.TagsAll), ("tagsAny", s.TagsAny),
                }
                .SelectMany(l => (l.Item2 ?? []).Select((entry, i) => (entry, $"{step.Path}/target/selector/{l.Item1}/{Index(i)}"))),
            _ => [],
        };

        /// <summary>Finds the texts with placeholders in the arguments, and the type of those that are nothing but one.</summary>
        private void Arguments(JsonElement value, string pointer, string root, Dictionary<string, ExprType> names, Dictionary<string, ExprType?> dynamic)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    if (TextTemplate.Parse(value.GetString()!) is not { } text)
                    {
                        Problem(CommonErrorCodes.ValueInvalidFormat.Value, root + pointer, ("expected", "{{name}}"));
                    }
                    else if (!text.IsPlain)
                    {
                        dynamic[pointer] = Placeholders(text, root + pointer, names, expected: null);
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var member in value.EnumerateObject())
                    {
                        Arguments(member.Value, JsonPointer.Append(pointer, member.Name), root, names, dynamic);
                    }

                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        Arguments(item, pointer + "/" + Index(i++), root, names, dynamic);
                    }

                    break;
            }
        }

        /// <summary>Checks the placeholders of a text and gives the type of its value: that of a single placeholder, else a text.</summary>
        private ExprType? Placeholders(TextTemplate text, string path, Dictionary<string, ExprType> names, ExprType? expected)
        {
            var known = true;
            ExprType? type = null;
            foreach (var name in text.Placeholders)
            {
                type = Resolve(name, names);
                if (type is null)
                {
                    known = false;
                    Problem(AutomationErrors.PlaceholderUnknown, path, ("name", name));
                }
                else if (expected is not null && !Fits(expected, type))
                {
                    Problem(AutomationErrors.ValueType, path, ("expected", Word(expected)), ("actual", Word(type)));
                }
            }

            return !known ? null : text.Single is null ? ExprType.String : type;
        }

        private static ExprType? Resolve(string name, Dictionary<string, ExprType> names)
        {
            var parts = name.Split('.');
            var type = names.GetValueOrDefault(parts[0]);
            foreach (var part in parts.Skip(1))
            {
                // An object whose members are not known has any.
                type = type is { Kind: ExprTypeKind.Object, Members: null } ? ExprType.Unknown : type?.Members?.GetValueOrDefault(part);
            }

            return type is { Kind: not ExprTypeKind.Object } ? type : null;
        }

        /// <summary>What expressions and placeholders can name at a step: the results of the steps that may have run before it, not of others.</summary>
        private Dictionary<string, ExprType> NamesAt(Step step)
        {
            var before = _automation.Steps.Where(s => _graph is null || _graph.Before[step.Id].Contains(s.Id)).ToList();
            var results = before.OfType<Step.Command>().ToDictionary(s => s.Id, _ => _counts, StringComparer.Ordinal);
            foreach (var raises in before.OfType<Step.RaiseAlarm>())
            {
                results[raises.Id] = _alarm;
            }

            foreach (var starts in before.OfType<Step.StartAutomation>())
            {
                results[starts.Id] = _started;
            }

            foreach (var films in before.OfType<Step.OnCameras>())
            {
                results[films.Id] = ExprType.ObjectOf(Engine.RunLogic.CountsOf(films).ToDictionary(c => c, _ => ExprType.Int, StringComparer.Ordinal));
            }

            foreach (var asks in before.OfType<Step.AskOperator>())
            {
                results[asks.Id] = _answer;
            }

            return new Dictionary<string, ExprType>(StringComparer.Ordinal)
            {
                ["trigger"] = _trigger,
                ["vars"] = _vars,
                ["steps"] = ExprType.ObjectOf(results),
            };
        }

        private ExprType? Expression(string source, string path, Dictionary<string, ExprType> names, ExpectedType expected)
        {
            var result = _owner._expressions.Compile(source, new ExpressionEnvironment { DeviceTypes = _types, Variables = names, AttributesUnchecked = _isUnchecked(source) }, expected);
            foreach (var d in result.Diagnostics)
            {
                _problems.Add(Fields.Error(AutomationErrors.ExpressionInvalid, path, [("code", d.Code), ("start", d.Start), ("length", d.Length), .. d.Args.Where(a => a.Key is not ("code" or "start" or "length")).Select(a => (a.Key, a.Value))])
                    with
                { Severity = d.Severity == DiagnosticSeverity.Error ? ProblemSeverity.Error : ProblemSeverity.Warning });
            }

            if (!result.Success)
            {
                return null;
            }

            var expression = result.Expression!;
            foreach (var foreign in Foreign(expression))
            {
                Problem(AutomationErrors.PlaceholderUnknown, path, ("name", foreign));
            }

            foreach (var calendar in expression.ReferencedCalendars.Distinct(StringComparer.Ordinal))
            {
                Calendar(calendar, path);
            }

            Expressions[path] = expression;
            return expression.ResultType;
        }

        private void Calendar(string calendar, string path)
        {
            Calendars.Add(calendar);
            if (!_calendarExists(calendar))
            {
                Problem(AutomationErrors.CalendarUnknown, path, ("calendar", calendar));
            }
        }

        /// <summary>
        /// Names the language has and this automation has not: <c>event</c> and <c>refs</c> always, <c>device</c> when nothing says which device
        /// started it. They would silently be empty.
        /// </summary>
        private IEnumerable<string> Foreign(CompiledExpression expression)
        {
            HashSet<string> used = new(StringComparer.Ordinal);
            Identifiers(JsonNode.Parse(expression.ToAstJson()), used);
            return used.Where(n => n is "event" or "refs" || (n == "device" && !_automation.Trigger.HasDevice));
        }

        private static void Identifiers(JsonNode? node, HashSet<string> names)
        {
            switch (node)
            {
                case JsonObject o:
                    if (o["type"]?.ToString() == "Identifier" && o["name"] is { } name)
                    {
                        names.Add(name.ToString());
                    }

                    foreach (var (_, child) in o)
                    {
                        Identifiers(child, names);
                    }

                    break;
                case JsonArray items:
                    foreach (var item in items)
                    {
                        Identifiers(item, names);
                    }

                    break;
            }
        }

        private Variable? Variable(string name, string path)
        {
            var variable = _automation.Variables.FirstOrDefault(v => v.Name == name);
            if (variable is null)
            {
                Problem(AutomationErrors.VariableUnknown, path, ("name", name));
            }

            return variable;
        }

        private void Problem(string code, string path, params (string Name, object? Value)[] args) => _problems.Add(Fields.Error(code, path, args));

        /// <summary>Whether a value of a type can be given where another one is expected.</summary>
        internal static bool Fits(ExprType expected, ExprType actual) =>
            actual.Kind == expected.Kind || actual.Kind is ExprTypeKind.Unknown || expected.Kind is ExprTypeKind.Unknown
            || (expected.Kind == ExprTypeKind.Decimal && actual.Kind == ExprTypeKind.Int);

        private static ExprType TypeOf(WpValue value) => value.Kind switch
        {
            WpValueKind.Bool => ExprType.Bool,
            WpValueKind.Int => ExprType.Int,
            WpValueKind.Decimal => ExprType.Decimal,
            _ => ExprType.String,
        };

        private static string Word(ExprType type) => type.Kind.ToString().ToLowerInvariant();

        private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Whether a value of a type can be given where another one is expected.</summary>
    /// <param name="expected">The type expected.</param>
    /// <param name="actual">The type of the value.</param>
    /// <returns>Whether it can.</returns>
    public static bool Fits(ExprType expected, ExprType actual) => Pass.Fits(expected, actual);

    private readonly IExpressionCompiler _expressions = expressions;
    private readonly SiteTypes _site = site;
    private readonly IValueValidator _values = values;
    private readonly IAutomationTimes _times = times;
}
