using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Automations.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Automations.Internal.Document;

/// <summary>Reads an automation from its document (spec AUT §4). Everything that is not understood is a problem: a flow never silently leaves something out.</summary>
internal static partial class AutomationReader
{
    /// <summary>The oldest start that runs, unless the document says otherwise.</summary>
    public static readonly TimeSpan DefaultStartAge = TimeSpan.FromSeconds(60);

    /// <summary>The oldest start a document can let run.</summary>
    public static readonly TimeSpan LongestStartAge = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan _maxSunOffset = TimeSpan.FromHours(12);
    private static readonly TimeSpan _callTimeout = TimeSpan.FromMinutes(5);
    private static readonly JsonElement _nothing = JsonSerializer.SerializeToElement(new Dictionary<string, string>());

    /// <summary>The steps of the specification this version does not run.</summary>
    private static readonly HashSet<string> _laterSteps = new(
        ["setVirtual", "callScript", "http"],
        StringComparer.Ordinal);

    /// <summary>The longest text somebody can answer.</summary>
    public const int MaxAnswer = 500;

    /// <summary>The answers to a question that wants to be confirmed.</summary>
    public static readonly string[] Confirmations = ["yes", "no"];

    /// <summary>How deep steps can hold others.</summary>
    private const int MaxDepth = 5;

    private static readonly CommandState[] _outcomes =
        [CommandState.Rejected, CommandState.Succeeded, CommandState.Failed, CommandState.TimedOut, CommandState.Expired, CommandState.Cancelled, CommandState.Verified, CommandState.Unverified];

    /// <summary>Reads a document.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="content">The document.</param>
    /// <returns>The automation and the problems; without the automation when a part of it could not be read.</returns>
    public static (Automation? Automation, List<Problem> Problems) Read(Guid id, JsonElement content)
    {
        List<Problem> problems = [];
        if (content.ValueKind != JsonValueKind.Object)
        {
            return (null, [Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, null, ("expected", "object"))]);
        }

        var f = new Fields(content, string.Empty, problems);
        var key = f.Text("key", required: true, maxLength: 100);
        if (key is not null && !KeyPattern().IsMatch(key))
        {
            f.Refuse(CommonErrorCodes.ValueInvalidFormat.Value, "key", ("expected", KeyPattern().ToString()));
        }

        var name = Name(f);
        var enabled = f.Flag("enabled", fallback: true);
        var safety = f.Flag("safety");
        var identity = Id(f, "identity", required: true);
        var location = Id(f, "location");
        var trigger = f.Object("trigger", required: true) is { } t ? ReadTrigger(t) : null;
        var concurrency = f.Object("concurrency", required: true) is { } c ? Concurrency(c) : null;
        var variables = Variables(f, problems);
        List<Step> steps = [];
        var flow = ReadFlow(f, string.Empty, steps, problems, 0);
        var policy = f.Word("failurePolicy", (FailurePolicy?)FailurePolicy.Stop);
        var limits = f.Object("limits") is { } l ? ReadLimits(l) : _defaultLimits;
        f.Done();
        return problems.Count > 0 || key is null || name is null || identity is null || trigger is null || concurrency is null || policy is null
            ? (null, problems)
            : (new Automation(AutomationId.From(id), key, name, enabled, safety, UserId.From(identity.Value), location is { } at ? LocationId.From(at) : null, trigger, concurrency,
                variables, steps, flow, policy.Value, limits), problems);
    }

    /// <summary>The key of a document, if it has one.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The key, or <see langword="null"/>.</returns>
    public static string? KeyOf(JsonElement? content) =>
        content is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;

    private static readonly Limits _defaultLimits = new(TimeSpan.FromHours(1), 500, DefaultStartAge, 60);

    private static Limits ReadLimits(Fields f)
    {
        var limits = new Limits(
            f.Duration("maxDuration", _defaultLimits.MaxDuration, TimeSpan.FromSeconds(1), TimeSpan.FromDays(7)),
            f.Number("maxSteps", _defaultLimits.MaxSteps, 1, 10_000),
            f.Duration("maxStartAge", _defaultLimits.MaxStartAge, TimeSpan.FromSeconds(1), LongestStartAge),
            f.Number("maxStartsPerMinute", _defaultLimits.MaxStartsPerMinute, 1, 600));
        f.Done();
        return limits;
    }

    private static LocalizedName? Name(Fields parent, string member = "name")
    {
        if (parent.Object(member, required: true) is not { } f)
        {
            return null;
        }

        var text = f.Text("default", required: true);
        Dictionary<string, string> translations = new(StringComparer.Ordinal);
        if (f.Get("translations") is { ValueKind: JsonValueKind.Object } given && f.Object("translations") is { } t)
        {
            foreach (var culture in given.EnumerateObject().Select(p => p.Name))
            {
                if (t.Text(culture) is { } translation)
                {
                    translations[culture] = translation;
                }
            }
        }

        f.Done();
        return text is null ? null : new LocalizedName(text, translations);
    }

    private static ConcurrencyRule? Concurrency(Fields f)
    {
        var policy = f.Word<ConcurrencyPolicy>("policy");
        var key = f.Template("key");
        var max = policy == ConcurrencyPolicy.Parallel ? f.Number("maxParallel", 20, 1, 20) : 1;
        f.Done();
        return policy is null ? null : new ConcurrencyRule(policy.Value, key, max);
    }

    private static List<Variable> Variables(Fields parent, List<Problem> problems)
    {
        List<Variable> variables = [];
        foreach (var f in parent.Objects("variables", max: 50))
        {
            var name = Identifier(f, "name");
            var type = f.Word<ValueType>("type");
            var initial = f.Get("initial", required: true);
            f.Done();
            if (name is null || type is null || initial is null)
            {
                continue;
            }

            if (variables.Any(v => v.Name == name))
            {
                f.Refuse(CommonErrorCodes.ValueDuplicate.Value, "name", ("value", name));
            }

            if (Value(initial.Value, type.Value) is { } value)
            {
                variables.Add(new Variable(name, TypeOf(type.Value), value));
            }
            else
            {
                problems.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, f.At("initial"), ("expected", Word(type.Value))));
            }
        }

        return variables;
    }

    private static Trigger? ReadTrigger(Fields f)
    {
        if (f.Text("kind", required: true) is not { } kind)
        {
            return null;
        }

        Trigger? trigger = null;
        switch (kind)
        {
            case "event":
                var events = Paths(f, "events", (string? t, out EventPath p) => EventPath.Parse(t).TryGetValue(out p, out _));
                var eventScope = Scope(f, required: true);
                var eventCondition = Expression(f, "condition");
                trigger = events is null || eventScope is null ? null : new Trigger.Event(events, eventScope, eventCondition);
                break;
            case "property":
                var scope = Scope(f, required: true);
                var condition = Expression(f, "condition", required: true);
                trigger = scope is null || condition is null ? null : new Trigger.Property(scope, condition);
                break;
            case "alarm":
                var transitions = f.Words<AlarmChange>("transitions");
                var rules = Ids(f, "rules");
                var alarmScope = Scope(f, required: false);
                var min = f.Number("minPriority", 1, 1, 1000);
                var max = f.Number("maxPriority", 1000, 1, 1000);
                if (max < min)
                {
                    f.Refuse(CommonErrorCodes.ValueOutOfRange.Value, "maxPriority", ("min", min), ("max", 1000));
                }

                var alarmCondition = Expression(f, "condition");
                trigger = transitions is null ? null : new Trigger.Alarm(transitions, [.. rules.Select(AlarmRuleId.From)], alarmScope, min, max, alarmCondition);
                break;
            case "commandResult":
                var commands = Paths(f, "commands", (string? t, out CommandPath p) => CommandPath.Parse(t).TryGetValue(out p, out _));
                var outcomes = f.Words("outcomes", _outcomes);
                var commandScope = Scope(f, required: false);
                var commandCondition = Expression(f, "condition");
                trigger = commands is null || outcomes is null ? null : new Trigger.CommandResult(commands, outcomes, commandScope, commandCondition);
                break;
            case "manual":
                trigger = new Trigger.Manual(Parameters(f));
                break;
            case "called":
                trigger = new Trigger.Called(Parameters(f));
                break;
            case "webhook":
                trigger = new Trigger.Webhook(Parameters(f));
                break;
            case "schedule":
                trigger = Times(f) is { } times ? new Trigger.Schedule(times) : null;
                break;
            case "maintenance":
                trigger = f.Words<MaintenanceEdge>("changes") is { } changes ? new Trigger.Maintenance(changes) : null;
                break;
            case "scriptEvent":
                var kinds = Paths(f, "events", (string? t, out string p) => (p = t ?? string.Empty).StartsWith(IScriptEventCatalogue.Prefix, StringComparison.Ordinal));
                var eventHolds = Expression(f, "condition");
                trigger = kinds is null ? null : new Trigger.ScriptEvent(kinds, eventHolds);
                break;
            default:
                Unknown(f, "kind", kind, [], ["event", "property", "alarm", "commandResult", "schedule", "maintenance", "manual", "called", "webhook", "scriptEvent"]);
                return null;
        }

        f.Done();
        return trigger;
    }

    private static AutomationTimes? Times(Fields f)
    {
        switch (f.Word<ScheduleKind>("when"))
        {
            case ScheduleKind.Cron:
                return f.Text("cron", required: true) is { } expression ? new AutomationTimes.Cron(expression) : null;
            case ScheduleKind.Calendar:
                var calendar = f.Text("calendar", required: true);
                var edge = f.Word<PeriodSide>("edge");
                return calendar is null || edge is null ? null : new AutomationTimes.Calendar(calendar, edge.Value);
            case ScheduleKind.Sun:
                var sun = f.Word<SunSide>("event");
                var offset = f.Duration("offset", TimeSpan.Zero, -_maxSunOffset, _maxSunOffset);
                var latitude = f.Real("latitude", -90, 90);
                var longitude = f.Real("longitude", -180, 180);
                return sun is null || latitude is null || longitude is null ? null : new AutomationTimes.Sun(sun.Value, offset, latitude.Value, longitude.Value);
            default:
                return null;
        }
    }

    private static List<Parameter> Parameters(Fields parent)
    {
        List<Parameter> parameters = [];
        foreach (var f in parent.Objects("parameters", max: 20))
        {
            var name = Identifier(f, "name");
            var type = f.Word<ValueType>("type");
            var required = f.Flag("required");
            f.Done();
            if (name is not null && parameters.Any(p => p.Name == name))
            {
                f.Refuse(CommonErrorCodes.ValueDuplicate.Value, "name", ("value", name));
            }

            if (name is not null && type is { } known)
            {
                parameters.Add(new Parameter(name, TypeOf(known), required));
            }
        }

        return parameters;
    }

    /// <summary>Reads steps and what follows what, and the flows the steps hold.</summary>
    /// <param name="parent">Where they stand.</param>
    /// <param name="key">The name of the flow in a run.</param>
    /// <param name="all">Every step of the automation read so far: ids are unique in all of it.</param>
    /// <param name="problems">Where problems go.</param>
    /// <param name="depth">How many steps are around it.</param>
    private static Flow ReadFlow(Fields parent, string key, List<Step> all, List<Problem> problems, int depth) =>
        new(key, parent.Path, Steps(parent, all, problems, depth), Edges(parent));

    private static List<Step> Steps(Fields parent, List<Step> all, List<Problem> problems, int depth)
    {
        List<Step> steps = [];
        foreach (var f in parent.Objects("nodes", required: true))
        {
            var id = Identifier(f, "id");
            if (id is not null && all.Exists(s => s.Id == id))
            {
                f.Refuse(CommonErrorCodes.ValueDuplicate.Value, "id", ("value", id));
            }

            // Where the editor draws it: nothing the engine reads.
            f.Get("position");
            if (f.Text("type", required: true) is not { } type)
            {
                continue;
            }

            var at = id ?? string.Empty;
            Step? step = null;
            switch (type)
            {
                case "command":
                    step = Command(f, at);
                    break;
                case "if":
                    step = Expression(f, "condition", required: true) is { } condition ? new Step.If(at, f.Path, condition) : null;
                    break;
                case "switch":
                    var value = Expression(f, "value", required: true);
                    var cases = Cases(f, problems);
                    step = value is null ? null : new Step.Switch(at, f.Path, value, cases);
                    break;
                case "setVariable":
                    var variable = f.Text("variable", required: true);
                    var source = Expression(f, "value", required: true);
                    step = variable is null || source is null ? null : new Step.SetVariable(at, f.Path, variable, source);
                    break;
                case "raiseAlarm":
                    step = RaiseAlarm(f, at);
                    break;
                case "updateAlarm" or "comment" or "closeAlarm":
                    step = ChangeAlarm(f, at, type);
                    break;
                case "notify":
                    step = Notify(f, at);
                    break;
                case "snapshot":
                    step = Snapshot(f, at);
                    break;
                case "bookmark":
                    step = Bookmark(f, at);
                    break;
                case "showOnScreens":
                    step = ShowOnScreens(f, at);
                    break;
                case "askOperator":
                    step = AskOperator(f, at);
                    break;
                case "startAutomation":
                    step = StartAutomation(f, at);
                    break;
                case "wait":
                    f.Get("duration", required: true);
                    step = new Step.Wait(at, f.Path, f.Duration("duration", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromDays(7)));
                    break;
                case "waitUntil":
                    var until = Expression(f, "condition", required: true);
                    f.Get("timeout", required: true);
                    var longest = f.Duration("timeout", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromDays(7));
                    step = until is null ? null : new Step.WaitUntil(at, f.Path, until, longest);
                    break;
                case "repeat":
                    f.Get("count", required: true);
                    var count = f.Number("count", 1, 1, 100);
                    step = Body(f, at, all, problems, depth) is { } round ? new Step.Repeat(at, f.Path, count, round) : null;
                    break;
                case "try":
                    step = Body(f, at, all, problems, depth) is { } body ? new Step.Try(at, f.Path, body) : null;
                    break;
                case "parallel":
                    var join = f.Word<Join>("join");
                    var ways = Ways(f, at, all, problems, depth);
                    step = join is null || ways is null ? null : new Step.Parallel(at, f.Path, join == Join.Any, ways);
                    break;
                case "end":
                    step = new Step.End(at, f.Path, f.Word("status", (EndStatus?)EndStatus.Succeeded) == EndStatus.Failed, f.Template("message"));
                    break;
                default:
                    Unknown(f, "type", type, _laterSteps, ["command", "if", "switch", "setVariable", "raiseAlarm", "updateAlarm", "comment", "closeAlarm", "notify", "askOperator", "showOnScreens", "snapshot", "bookmark", "startAutomation", "wait", "waitUntil", "repeat", "parallel", "try", "end"]);
                    continue;
            }

            f.Done();
            if (step is not null && id is not null)
            {
                steps.Add(step);
                all.Add(step);
            }
        }

        return steps;
    }

    /// <summary>The flow a step holds in <c>body</c>.</summary>
    private static Flow? Body(Fields f, string id, List<Step> all, List<Problem> problems, int depth)
    {
        if (f.Object("body", required: true) is not { } b || TooDeep(f, "body", depth))
        {
            return null;
        }

        var flow = ReadFlow(b, id, all, problems, depth + 1);
        b.Done();
        return flow;
    }

    /// <summary>The flows a step goes through at the same time.</summary>
    private static List<Flow>? Ways(Fields f, string id, List<Step> all, List<Problem> problems, int depth)
    {
        var given = f.Objects("branches", required: true, max: 10);
        if (given.Count == 0 && f.Get("branches") is { ValueKind: JsonValueKind.Array } none && none.GetArrayLength() == 0)
        {
            f.Refuse(CommonErrorCodes.ValueRequired.Value, "branches");
        }

        if (given.Count == 0 || TooDeep(f, "branches", depth))
        {
            return null;
        }

        List<Flow> ways = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var b in given)
        {
            var name = Identifier(b, "name");
            if (name is not null && !names.Add(name))
            {
                b.Refuse(CommonErrorCodes.ValueDuplicate.Value, "name", ("value", name));
            }

            ways.Add(ReadFlow(b, $"{id}/{name}", all, problems, depth + 1));
            b.Done();
        }

        return ways;
    }

    private static bool TooDeep(Fields f, string name, int depth)
    {
        if (depth < MaxDepth)
        {
            return false;
        }

        f.Refuse(AutomationErrors.FlowTooDeep, name, ("max", MaxDepth));
        return true;
    }

    private static Step.Command? Command(Fields f, string id)
    {
        CommandTarget? target = null;
        if (f.Object("target", required: true) is { } t)
        {
            if (t.Get("deviceId") is not null)
            {
                target = IdOrPlaceholder(t, "deviceId") is { } device ? new CommandTarget.Device(device) : null;
            }
            else if (t.Object("selector", required: true) is { } s)
            {
                var selector = Selector(s, placeholders: true);
                if (selector.IsEmpty)
                {
                    // Never every device because something was left out: the whole site is its top place, chosen on purpose.
                    t.Refuse(AutomationErrors.TargetUnlimited, "selector");
                }

                target = new CommandTarget.Several(selector);
            }

            t.Done();
        }

        CommandPath path = default;
        var known = f.Text("command", required: true) is { } command && (CommandPath.Parse(command).TryGetValue(out path, out _) || f.Format<string>("command", "capability.command") is not null);
        var arguments = f.Get("arguments");
        if (arguments is { ValueKind: not JsonValueKind.Object })
        {
            f.Format<string>("arguments", "object");
        }

        var await = f.Word("await", (CommandAwait?)CommandAwait.Completed);
        var timeout = f.Duration("timeout", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));
        CommandPriority? priority = f.Get("priority") is null ? null : f.Word<CommandPriority>("priority");
        var reason = f.Text("reason", maxLength: 500);
        var goesOn = GoesOn(f);
        Dictionary<string, string> outputs = new(StringComparer.Ordinal);
        if (f.Object("outputs") is { } o)
        {
            foreach (var output in Step.Command.Counts)
            {
                if (o.Text(output) is { } variable)
                {
                    outputs[output] = variable;
                }
            }

            o.Done();
        }

        return target is null || !known || await is null ? null
            : new Step.Command(id, f.Path, target, path, arguments?.Clone() ?? _noArguments, await.Value, timeout, priority, reason, goesOn, outputs);
    }

    private static bool? GoesOn(Fields f) => f.Get("onFailure") is null ? null : f.Word<OnFailure>("onFailure") == OnFailure.Continue;

    private static Step.StartAutomation? StartAutomation(Fields f, string id)
    {
        var automation = Id(f, "automationId", required: true);
        var parameters = f.Get("parameters");
        if (parameters is { ValueKind: not JsonValueKind.Object })
        {
            f.Format<string>("parameters", "object");
        }

        var waits = f.Word("await", (CallAwait?)CallAwait.Started) == CallAwait.Finished;

        // Only a step that waits has a time: one that does not would keep it for nothing.
        var timeout = waits ? f.Duration("timeout", _callTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromDays(7)) : TimeSpan.Zero;
        var goesOn = GoesOn(f);
        return automation is not { } called ? null
            : new Step.StartAutomation(id, f.Path, AutomationId.From(called), parameters is { ValueKind: JsonValueKind.Object } given ? given : _nothing, waits, timeout, goesOn);
    }

    private static Step.RaiseAlarm? RaiseAlarm(Fields f, string id)
    {
        var text = f.Template("text", required: true, maxLength: 200);
        f.Get("priority", required: true);
        var priority = f.Number("priority", 500, 1, 1000);
        var device = f.Get("deviceId") is null ? null : IdOrPlaceholder(f, "deviceId");
        var goesOn = GoesOn(f);
        return text is null ? null : new Step.RaiseAlarm(id, f.Path, text, priority, device, goesOn);
    }

    private static Step.ChangeAlarm? ChangeAlarm(Fields f, string id, string type)
    {
        var alarm = IdOrPlaceholder(f, "alarm");
        int? priority = type == "updateAlarm" && f.Get("priority") is not null ? f.Number("priority", 500, 1, 1000) : null;
        var comment = type switch
        {
            "updateAlarm" => f.Template("comment", maxLength: 1000),
            "comment" => f.Template("text", required: true, maxLength: 1000),
            _ => null,
        };
        var report = type == "closeAlarm" ? f.Template("report", maxLength: 1000) : null;
        if (type == "updateAlarm" && priority is null && f.Get("comment") is null)
        {
            f.Refuse(CommonErrorCodes.ValueRequired.Value, "priority");
        }

        var goesOn = GoesOn(f);
        return alarm is null || (type == "comment" && comment is null) ? null : new Step.ChangeAlarm(id, f.Path, alarm, priority, comment, type == "closeAlarm", report, goesOn)
        {
            CommentField = type == "comment" ? "text" : "comment",
        };
    }

    private static Step.Notify? Notify(Fields f, string id)
    {
        MessageRecipients? to = null;
        if (f.Object("recipients", required: true) is { } r)
        {
            to = new MessageRecipients(Ids(r, "users"), Ids(r, "groups"), Ids(r, "contacts"), Ids(r, "rosters"));
            r.Done();
            if (to.IsEmpty)
            {
                f.Refuse(CommonErrorCodes.ValueRequired.Value, "recipients");
            }
        }

        var channels = f.Get("channels") is null ? null : f.Words<MessageChannel>("channels");
        var subject = f.Template("subject", required: true, maxLength: 200);
        var text = f.Template("text", required: true, maxLength: 2000);
        var priority = f.Word("priority", (MessagePriority?)MessagePriority.Normal);
        var goesOn = GoesOn(f);
        return to is null || subject is null || text is null || priority is null ? null : new Step.Notify(id, f.Path, to, channels, subject, text, priority.Value, goesOn);
    }

    private static QuestionAudience? Audience(Fields f, string name)
    {
        if (f.Object(name, required: true) is not { } a)
        {
            return null;
        }

        var audience = new QuestionAudience(Ids(a, "users"), Ids(a, "groups"), Ids(a, "workstations"));
        a.Done();
        if (audience.Users.Count + audience.Groups.Count + audience.Workstations.Count == 0)
        {
            f.Refuse(CommonErrorCodes.ValueRequired.Value, name);
        }

        return audience;
    }

    /// <summary>The cameras of a step: <c>cameras</c>, or <c>camerasOf</c> a device, never both.</summary>
    private static CameraChoice? Cameras(Fields f)
    {
        if (f.Get("camerasOf") is not null)
        {
            if (f.Get("cameras") is not null)
            {
                f.Refuse(CommonErrorCodes.ValueNotAllowed.Value, "cameras", ("allowed", Array.Empty<string>()));
            }

            return IdOrPlaceholder(f, "camerasOf") is { } device ? new CameraChoice.LinkedTo(device) : null;
        }

        f.Get("cameras", required: true);
        var ids = Ids(f, "cameras").Distinct().Select(DeviceId.From).ToList();
        if (ids.Count is 0 or > Step.OnCameras.MaxCameras)
        {
            if (f.Get("cameras") is { ValueKind: JsonValueKind.Array })
            {
                f.Refuse(CommonErrorCodes.ValueOutOfRange.Value, "cameras", ("min", 1), ("max", Step.OnCameras.MaxCameras));
            }

            return null;
        }

        return new CameraChoice.Named(ids);
    }

    private static Step.Snapshot? Snapshot(Fields f, string id)
    {
        var cameras = Cameras(f);
        var alarm = f.Get("alarm") is null ? null : IdOrPlaceholder(f, "alarm");
        var goesOn = GoesOn(f);
        return cameras is null ? null : new Step.Snapshot(id, f.Path, cameras, alarm, goesOn);
    }

    private static Step.Bookmark? Bookmark(Fields f, string id)
    {
        var cameras = Cameras(f);
        var text = f.Template("text", required: true);
        var goesOn = GoesOn(f);
        return cameras is null || text is null ? null : new Step.Bookmark(id, f.Path, cameras, text, goesOn);
    }

    private static Step.ShowOnScreens? ShowOnScreens(Fields f, string id)
    {
        var cameras = Cameras(f);
        var text = f.Template("text");
        var to = Audience(f, "to");
        var duration = f.Duration("duration", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
        var goesOn = GoesOn(f);
        return cameras is null || to is null ? null : new Step.ShowOnScreens(id, f.Path, cameras, text, to, duration, goesOn);
    }

    private static Step.AskOperator? AskOperator(Fields f, string id)
    {
        var audience = Audience(f, "audience");

        TextTemplate? text = null;
        Dictionary<string, TextTemplate> translations = new(StringComparer.Ordinal);
        if (f.Object("text", required: true) is { } t)
        {
            text = t.Template("default", required: true);
            if (t.Object("translations") is { } others)
            {
                foreach (var culture in SupportedCultures.All)
                {
                    if (others.Get(culture) is not null && others.Template(culture) is { } translated)
                    {
                        translations[culture] = translated;
                    }
                }

                others.Done();
            }

            t.Done();
        }

        var kind = f.Word<QuestionKind>("kind");
        List<QuestionOption> options = [];
        if (kind == QuestionKind.Choose)
        {
            foreach (var o in f.Objects("options", required: true, max: 10))
            {
                var key = Identifier(o, "key");
                var label = Name(o, "label");
                o.Done();
                if (key is not null && options.Exists(x => x.Key == key))
                {
                    o.Refuse(CommonErrorCodes.ValueDuplicate.Value, "key", ("value", key));
                }

                if (key is not null && label is not null)
                {
                    options.Add(new QuestionOption(key, label));
                }
            }
        }

        f.Get("timeout", required: true);
        var timeout = f.Duration("timeout", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromDays(7));
        var fallback = f.Text("default", maxLength: MaxAnswer);
        string[]? allowed = kind switch
        {
            QuestionKind.Confirm => Confirmations,
            QuestionKind.Choose => [.. options.Select(o => o.Key)],
            _ => null,
        };
        if (fallback is not null && allowed is not null && !allowed.Contains(fallback))
        {
            f.Refuse(CommonErrorCodes.ValueNotAllowed.Value, "default", ("allowed", allowed));
        }

        var goesOn = GoesOn(f);
        return audience is null || text is null || kind is null ? null : new Step.AskOperator(id, f.Path, audience, kind.Value, text, translations, options, timeout, fallback, goesOn);
    }

    private static List<SwitchCase> Cases(Fields parent, List<Problem> problems)
    {
        List<SwitchCase> cases = [];
        foreach (var f in parent.Objects("cases", required: true, max: 20))
        {
            var branch = Identifier(f, "branch");
            var value = f.Get("equals", required: true);
            f.Done();
            if (branch is null || value is null)
            {
                continue;
            }

            if (branch == "default" || cases.Any(c => c.Branch == branch))
            {
                f.Refuse(CommonErrorCodes.ValueDuplicate.Value, "branch", ("value", branch));
            }

            if (Literal(value.Value) is { } literal)
            {
                cases.Add(new SwitchCase(branch, literal));
            }
            else
            {
                problems.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, f.At("equals"), ("expected", "string, number or boolean")));
            }
        }

        return cases;
    }

    private static List<Edge> Edges(Fields parent)
    {
        List<Edge> edges = [];
        foreach (var f in parent.Objects("edges", max: 1000))
        {
            var from = f.Text("from", required: true);
            var to = f.Text("to", required: true);
            var branch = f.Text("branch");
            f.Done();
            if (from is not null && to is not null)
            {
                edges.Add(new Edge(from, to, branch, f.Path));
            }
        }

        return edges;
    }

    private static DeviceSelector? Scope(Fields parent, bool required)
    {
        if (parent.Object("scope", required) is not { } f)
        {
            return null;
        }

        var scope = Selector(f, placeholders: false);
        if (scope.IsEmpty)
        {
            parent.Refuse(AutomationErrors.ScopeEmpty, "scope");
        }

        return scope;
    }

    private static DeviceSelector Selector(Fields f, bool placeholders)
    {
        IReadOnlyList<TextTemplate>? Entries(string name)
        {
            if (f.Get(name) is null)
            {
                return null;
            }

            List<TextTemplate> entries = [];
            foreach (var (item, at) in f.Items(name, needsOne: true, max: 1000))
            {
                if (item.ValueKind == JsonValueKind.String && TextTemplate.Parse(item.GetString()!) is { } entry
                    && (Guid.TryParseExact(entry.Source, "D", out _) || (placeholders && entry.Single is not null)))
                {
                    entries.Add(entry);
                }
                else
                {
                    f.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, at, ("expected", "uuid")));
                }
            }

            return entries;
        }

        List<TypeId>? types = null;
        if (f.Get("types") is not null)
        {
            types = [];
            foreach (var (item, at) in f.Items("types", needsOne: true))
            {
                if (item.ValueKind == JsonValueKind.String && TypeId.Parse(item.GetString()).TryGetValue(out var type, out _))
                {
                    types.Add(type);
                }
                else
                {
                    f.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, at, ("expected", "type id")));
                }
            }
        }

        var categories = f.Get("categories") is null ? null : f.Words<Category>("categories");
        var selector = new DeviceSelector(Entries("devices"), Entries("locationsSubtree"), types, categories, Entries("servers"), Entries("tagsAll"), Entries("tagsAny"));
        f.Done();
        return selector;
    }

    private static TextTemplate? IdOrPlaceholder(Fields f, string name) =>
        f.Template(name, required: true) is not { } text ? null
        : text.Single is not null || Guid.TryParseExact(text.Source, "D", out _) ? text : f.Format<TextTemplate>(name, "uuid");

    private static Guid? Id(Fields f, string name, bool required = false)
    {
        if (f.Text(name, required) is not { } text)
        {
            return null;
        }

        if (Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty)
        {
            return id;
        }

        f.Format<string>(name, "uuid");
        return null;
    }

    private static List<Guid> Ids(Fields f, string name)
    {
        List<Guid> ids = [];
        foreach (var (item, at) in f.Items(name))
        {
            if (item.ValueKind == JsonValueKind.String && Guid.TryParseExact(item.GetString(), "D", out var id) && id != Guid.Empty)
            {
                ids.Add(id);
            }
            else
            {
                f.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, at, ("expected", "uuid")));
            }
        }

        return ids;
    }

    private delegate bool PathReader<T>(string? text, out T path);

    private static List<T>? Paths<T>(Fields f, string name, PathReader<T> read)
    {
        List<T> paths = [];
        foreach (var (item, at) in f.Items(name, required: true, needsOne: true))
        {
            if (item.ValueKind == JsonValueKind.String && read(item.GetString(), out var path))
            {
                paths.Add(path);
            }
            else
            {
                f.Add(Fields.Error(CommonErrorCodes.ValueInvalidFormat.Value, at, ("expected", "capability.member")));
            }
        }

        return paths.Count == 0 ? null : paths;
    }

    private static string? Expression(Fields f, string name, bool required = false) => f.Text(name, required, maxLength: 2000);

    private static string? Identifier(Fields f, string name) =>
        f.Text(name, required: true) is not { } text ? null : IdentifierPattern().IsMatch(text) ? text : f.Format<string>(name, IdentifierPattern().ToString());

    private static void Unknown(Fields f, string name, string word, HashSet<string> later, string[] allowed)
    {
        if (later.Contains(word))
        {
            f.Refuse(AutomationErrors.BlockNotAvailable, name, ("type", word));
        }
        else
        {
            f.Refuse(CommonErrorCodes.ValueNotAllowed.Value, name, ("allowed", allowed));
        }
    }

    private static readonly JsonElement _noArguments = JsonDocument.Parse("{}").RootElement.Clone();

    private static ExprType TypeOf(ValueType type) => type switch
    {
        ValueType.Bool => ExprType.Bool,
        ValueType.Int => ExprType.Int,
        ValueType.Decimal => ExprType.Decimal,
        _ => ExprType.String,
    };

    private static string Word(ValueType type) => type.ToString().ToLowerInvariant();

    private static WpValue? Literal(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => WpValue.Bool(true),
        JsonValueKind.False => WpValue.Bool(false),
        JsonValueKind.String => WpValue.String(value.GetString()!),
        JsonValueKind.Number when value.TryGetInt64(out var whole) => WpValue.Int(whole),
        JsonValueKind.Number when value.TryGetDecimal(out var number) => WpValue.Decimal(number),
        _ => null,
    };

    private static WpValue? Value(JsonElement value, ValueType type) => (type, Literal(value)) switch
    {
        (ValueType.Bool, { Kind: WpValueKind.Bool } v) => v,
        (ValueType.Int, { Kind: WpValueKind.Int } v) => v,
        (ValueType.Decimal, { Kind: WpValueKind.Decimal } v) => v,
        (ValueType.Decimal, { Kind: WpValueKind.Int } v) => WpValue.Decimal(v.AsInt()),
        (ValueType.String, { Kind: WpValueKind.String } v) => v,
        _ => null,
    };

    [GeneratedRegex("^[a-z][a-zA-Z0-9.-]{1,99}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9]{0,31}$")]
    private static partial Regex IdentifierPattern();

    private enum ValueType
    {
        Bool,
        Int,
        Decimal,
        String,
    }

    private enum EndStatus
    {
        Succeeded,
        Failed,
    }

    private enum Join
    {
        All,
        Any,
    }

    private enum OnFailure
    {
        Stop,
        Continue,
    }
}
