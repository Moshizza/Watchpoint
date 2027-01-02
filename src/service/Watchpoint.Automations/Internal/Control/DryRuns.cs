using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Trial;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>What a tester asks for.</summary>
/// <param name="Document">The document; <see langword="null"/>: the published one.</param>
/// <param name="Trigger">The values of <c>trigger</c>.</param>
/// <param name="Answers">What steps give, by step.</param>
/// <param name="Sample">An event of the past as the tester sees it, instead of <paramref name="Trigger"/>.</param>
internal sealed record TrialRequest(JsonElement? Document, JsonElement? Trigger, IReadOnlyDictionary<string, TrialAnswer> Answers, JournalEvent? Sample = null);

/// <summary>What a tester gets.</summary>
/// <param name="Problems">What is wrong with the automation; with an error it does not run.</param>
/// <param name="Trial">What happened.</param>
internal sealed record TrialResult(IReadOnlyList<Problem> Problems, Trial.Trial? Trial);

/// <summary>
/// Dry runs over HTTP (spec AUT §8). The trace shows what the identity of the automation sees, so it is only for whoever could publish it: they may change it and let
/// its identity act.
/// </summary>
/// <param name="catalog">The published automations.</param>
/// <param name="compiler">Checks a document.</param>
/// <param name="identities">Checks the rights.</param>
/// <param name="site">The devices and their types.</param>
/// <param name="calendars">Which calendars exist.</param>
/// <param name="control">The rights of the tester.</param>
/// <param name="names">The names of the users.</param>
/// <param name="signedIn">Who is there now.</param>
/// <param name="run">The dry run.</param>
/// <param name="time">The clock.</param>
/// <param name="scriptEvents">The events that scripts declare; <see langword="null"/> without scripts.</param>
internal sealed class DryRuns(AutomationCatalog catalog, FlowCompiler compiler, IdentityCheck identities, SiteTypes site, ICalendarUsage calendars, AutomationControl control, IUserNames names,
    SignedIn signedIn, DryRun run, TimeProvider time, IDraftEventKinds? scriptEvents = null)
{
    /// <summary>Goes through an automation without doing anything.</summary>
    /// <param name="id">The automation; with a document it need not be published.</param>
    /// <param name="request">What to go through.</param>
    /// <param name="tester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What happened, or what is wrong with the request.</returns>
    public Result<TrialResult> Test(AutomationId id, TrialRequest request, UserId tester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var live = catalog.All.GetValueOrDefault(id);
        if (request.Document is null && (live is null || !control.May(tester, AutomationPermissions.ConfigView, live)))
        {
            return Error.NotFound(AutomationErrors.AutomationNotFound, ("id", id.Value));
        }

        // A calendar that only the draft has is no error here: it is never active, and the trace says so.
        var compilation = request.Document is { } document ? compiler.Compile(id.Value, document, _ => true, live is null ? null : live.Unchecked.Contains, ScriptEvent) : new Compilation(live!.Compiled, live.Automation, live.Problems, []);
        var tested = new LiveAutomation(id, 0, default, compilation.Compiled, []) { Automation = compilation.Automation };
        if (new[] { live, tested }.OfType<LiveAutomation>().Any(a => !control.May(tester, AutomationPermissions.ConfigEdit, a)))
        {
            return CommonErrors.Forbidden(PermissionCode.FromTrusted(AutomationPermissions.ConfigEdit));
        }

        List<Problem> problems = [.. compilation.Problems];
        if (compilation.Automation is { } automation)
        {
            // Checked as if it were on: one that is off could otherwise be used to look through the eyes of any identity.
            var on = automation with { Enabled = true };
            Automation? Find(AutomationId other) => other == id ? on : catalog.All.GetValueOrDefault(other)?.Automation;
            problems.AddRange(identities.Check(on, tester).Problems);
            problems.AddRange(identities.CheckCalls(on, Find));
            if (request.Document is not null)
            {
                problems.AddRange(AutomationCalls.Check(compilation, Find));
            }
        }

        if (compilation.Compiled is not { } compiled || problems.Exists(p => p.Severity == ProblemSeverity.Error))
        {
            return new TrialResult(problems, null);
        }

        List<FieldError> errors = [];
        List<TrialAssumption> assumed = [];
        var values = request.Sample is { } sample ? Sampled(compiled.Automation, sample, request.Trigger, errors) : Trigger(compiled.Automation, request.Trigger, errors);
        Check(compiled.Automation, request.Answers, errors);
        if (errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        if (compiled.Expressions.ContainsKey(AutomationSubscriber.ConditionPath))
        {
            assumed.Add(new TrialAssumption(TrialSubject.TriggerCondition));
        }

        assumed.AddRange(compiled.Expressions.Values.SelectMany(e => e.ReferencedCalendars).Distinct().Where(c => !calendars.Exists(c, [])).Order(StringComparer.Ordinal)
            .Select(c => new TrialAssumption(TrialSubject.Calendar, c)));
        var reached = compiled.Automation.Steps.OfType<Step.ShowOnScreens>().ToDictionary(s => s.Id, s => signedIn.Reached(s.To), StringComparer.Ordinal);
        var trial = run.Run(compiled, values, request.Answers, reached, (tester, names.NameOf(tester) ?? tester.Value.ToString("D")), ct);
        return new TrialResult(problems, trial with { Assumed = [.. assumed, .. trial.Assumed] });
    }

    private static void Check(Automation automation, IReadOnlyDictionary<string, TrialAnswer> answers, List<FieldError> errors)
    {
        var decided = automation.Steps.Where(s => DryRun.OutcomesOf(s).Count > 0).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var (id, answer) in answers)
        {
            var path = "/steps/" + id;
            if (!decided.TryGetValue(id, out var step))
            {
                errors.Add(CommonErrors.NotAllowedAt(path, [.. decided.Keys]));
            }
            else if (!DryRun.OutcomesOf(step).Contains(answer.Outcome))
            {
                errors.Add(CommonErrors.NotAllowedAt(path + "/outcome", [.. DryRun.OutcomesOf(step).Select(o => JsonNamingPolicy.CamelCase.ConvertName(o.ToString()))]));
            }
            else if (step is Step.AskOperator asks && answer.Outcome == TrialOutcome.Succeeded)
            {
                if (OperatorQuestions.Problem(asks.Kind, asks.Options, answer.Answer, path + "/answer") is { } problem)
                {
                    errors.Add(problem);
                }
            }
            else if (answer.Answer is not null)
            {
                errors.Add(CommonErrors.NotAllowedAt(path + "/answer", []));
            }
        }
    }

    private JsonElement? ScriptEvent(string kind) => scriptEvents?.Find(kind, []);

    /// <summary>The values of <c>trigger</c>, checked against what the trigger gives; what is left out is empty, and the trace says so when the flow asks for it.</summary>
    private Dictionary<string, WpValue> Trigger(Automation automation, JsonElement? given, List<FieldError> errors)
    {
        var values = new Dictionary<string, WpValue>(StringComparer.Ordinal) { ["time"] = WpValue.Timestamp(time.GetUtcNow().ToUniversalTime()) };
        if (given is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors.Add(CommonErrors.InvalidFormatAt("/trigger", "object"));
            return values;
        }

        var body = given is { ValueKind: JsonValueKind.Object } o ? o.EnumerateObject().Where(m => m.Value.ValueKind != JsonValueKind.Null).DistinctBy(m => m.Name).ToDictionary(m => m.Name, m => m.Value) : [];
        var scope = FlowCompiler.ScopeOf(automation.Trigger);
        var members = TriggerNames.Of(automation.Trigger, scope is null ? [] : site.InScope(scope), ScriptEvent).Members!;
        if (automation.Trigger.HasDevice)
        {
            // Its name, type and place are those of the device.
            members = members.Where(m => m.Key is not ("deviceName" or "type" or "location")).ToDictionary(m => m.Key, m => m.Value);
            if (body.TryGetValue("device", out var device))
            {
                Device(automation, device.ValueKind == JsonValueKind.String && Guid.TryParse(device.GetString(), out var id) ? id : null, scope, "/trigger/device", values, errors);
            }
            else if (scope is not null)
            {
                // An alarm can come from the system; everything else comes from a device.
                errors.Add(CommonErrors.RequiredAt("/trigger/device"));
            }
        }

        foreach (var name in body.Keys.Where(n => !members.ContainsKey(n)))
        {
            errors.Add(CommonErrors.NotAllowedAt("/trigger/" + name, [.. members.Keys]));
        }

        foreach (var (name, type) in members.Where(m => m.Key != "device"))
        {
            if (name == "parameters")
            {
                List<FieldError> wrong = [];
                foreach (var (key, value) in GivenValues.Read(automation.Trigger.Given, body.TryGetValue(name, out var parameters) ? parameters : null, wrong))
                {
                    values[key] = value;
                }

                errors.AddRange(wrong.Select(e => e with { Path = "/trigger" + e.Path }));
            }
            else if (type.Members is { } fields)
            {
                Object(name, fields, body.TryGetValue(name, out var nested) ? nested : null, values, errors);
            }
            else if (body.TryGetValue(name, out var value))
            {
                Value(name, type, value, "/trigger/" + name, values, errors);
            }
        }

        return values;
    }

    /// <summary>The values an event of the past gives. What the tester does not see, and personal data the identity may not see, stays empty (spec AUT §8).</summary>
    private Dictionary<string, WpValue> Sampled(Automation automation, JournalEvent sample, JsonElement? given, List<FieldError> errors)
    {
        const string at = "/sampleRecordId";
        Dictionary<string, WpValue> values = new(StringComparer.Ordinal) { ["time"] = WpValue.Timestamp(sample.ReceivedTime.ToUniversalTime()) };
        if (given is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors.Add(CommonErrors.NotAllowedAt("/trigger", []));
        }

        if (automation.Trigger is not Trigger.Event trigger || sample.Source is not { IsServer: false } source || !trigger.Kinds.Any(k => k.Value == sample.Kind))
        {
            errors.Add(CommonErrors.InvalidFormatAt(at, "event"));
            return values;
        }

        Device(automation, source.EntityId, FlowCompiler.ScopeOf(trigger), at, values, errors);
        values["event"] = WpValue.String(sample.Kind);
        values["severity"] = WpValue.String(JsonNamingPolicy.CamelCase.ConvertName(sample.Severity.ToString()));
        var personal = !sample.Masked && (sample.PersonalDataFields.Count == 0 || identities.MaySeePersonalData(automation.Identity, DeviceId.From(source.EntityId)));
        foreach (var (name, value) in sample.Payload.Where(p => personal || !sample.PersonalDataFields.Contains(p.Key)))
        {
            values["payload." + name] = value;
        }

        return values;
    }

    private void Device(Automation automation, Guid? given, DeviceSelector? scope, string path, Dictionary<string, WpValue> values, List<FieldError> errors)
    {
        // One that is not there, that does not start this automation or that its identity may not see: the same answer.
        if (given is not { } id || site.Find(DeviceId.From(id)) is not { } device
            || (scope is not null && site.Devices(scope.Widest()).All(d => d.Id != device.Id)) || identities.RefusalToStart(automation, device.Id) is not null)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "device"));
            return;
        }

        values["device"] = WpValue.String(device.Id.Value.ToString("D"));
        values["deviceName"] = WpValue.String(DeviceObject.NameOf(device));
        values["type"] = WpValue.String(device.Type.Id.Value);
        values["location"] = WpValue.String(device.LocationId.Value.ToString("D"));
    }

    private static void Object(string name, IReadOnlyDictionary<string, ExprType> fields, JsonElement? given, Dictionary<string, WpValue> values, List<FieldError> errors)
    {
        if (given is { ValueKind: not JsonValueKind.Object })
        {
            errors.Add(CommonErrors.InvalidFormatAt("/trigger/" + name, "object"));
            return;
        }

        var body = given is { } o ? o.EnumerateObject().DistinctBy(m => m.Name).ToDictionary(m => m.Name, m => m.Value) : [];
        foreach (var field in body.Keys.Where(k => !fields.ContainsKey(k)))
        {
            errors.Add(CommonErrors.NotAllowedAt($"/trigger/{name}/{field}", [.. fields.Keys]));
        }

        foreach (var (field, type) in fields)
        {
            if (body.TryGetValue(field, out var value))
            {
                Value($"{name}.{field}", type, value, $"/trigger/{name}/{field}", values, errors);
            }
        }
    }

    private static void Value(string name, ExprType type, JsonElement given, string path, Dictionary<string, WpValue> values, List<FieldError> errors)
    {
        WpValueKind? kind = type.Kind switch
        {
            ExprTypeKind.Bool => WpValueKind.Bool,
            ExprTypeKind.Int => WpValueKind.Int,
            ExprTypeKind.Decimal => WpValueKind.Decimal,
            ExprTypeKind.String => WpValueKind.String,
            ExprTypeKind.Timestamp => WpValueKind.Timestamp,
            ExprTypeKind.Duration => WpValueKind.Duration,
            _ => null,
        };
        if (kind is null || !WpValue.ReadCompact(given, kind).TryGetValue(out var value, out _))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, GivenValues.NameOf(type)));
        }
        else if (type.IsEnum && !type.EnumValues!.Contains(value.AsString()))
        {
            errors.Add(CommonErrors.NotAllowedAt(path, type.EnumValues!));
        }
        else if (value.Kind == WpValueKind.String && value.AsString().Length > GivenValues.MaxText)
        {
            errors.Add(CommonErrors.TooLongAt(path, GivenValues.MaxText));
        }
        else
        {
            values[name] = value;
        }
    }
}
