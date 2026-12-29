using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Trial;
using Watchpoint.Events.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.State.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Dry runs (spec AUT §8).</summary>
public sealed class TrialTests : IAsyncLifetime
{
    private readonly EngineSite _s = new();
    private readonly AutomationId _id = AutomationId.New();
    private EngineNode _node = null!;
    private readonly UserId _alice;

    public TrialTests() => _alice = H.Users.Add("Alice", UserKind.Person);

    private Harness H => _s.Harness;

    public async ValueTask InitializeAsync() => _node = await EngineNode.CreateAsync(_s);

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        _s.Dispose();
    }

    /// <summary>Steps one after the other, started by hand.</summary>
    private JsonObject Flow(string nodes, string edges = "") => H.Document(d =>
    {
        d["trigger"] = JsonNode.Parse("""{"kind":"manual","parameters":[{"name":"door","type":"string"}]}""");
        (d["concurrency"], d["nodes"], d["edges"]) = (JsonNode.Parse("""{"policy":"parallel"}"""), JsonNode.Parse($"[{nodes}]"), JsonNode.Parse($"[{edges}]"));
    });

    private TrialResult Test(JsonObject? document, string? trigger = null, params (string Step, TrialAnswer Answer)[] answers)
    {
        var tested = Ask(document, trigger, answers);
        tested.IsSuccess.ShouldBeTrue(tested.IsSuccess ? null : string.Join(", ", tested.Error.FieldErrors.Select(e => $"{e.Code.Value} {e.Path}")));
        return tested.Value;
    }

    private Watchpoint.Kernel.Results.Result<TrialResult> Ask(JsonObject? document, string? trigger = null, params (string Step, TrialAnswer Answer)[] answers) => _node.DryRuns(_s).Test(_id,
        new TrialRequest(document is null ? null : Harness.Element(document), trigger is null ? null : JsonDocument.Parse(trigger).RootElement.Clone(), answers.ToDictionary(a => a.Step, a => a.Answer)), _alice, Harness.Ct);

    private Trial Run(JsonObject document, string? trigger = null, params (string Step, TrialAnswer Answer)[] answers)
    {
        var tested = Test(document, trigger, answers);
        tested.Problems.Lines().Where(p => !p.StartsWith("warning", StringComparison.Ordinal)).ShouldBeEmpty();
        return tested.Trial.ShouldNotBeNull();
    }

    private static List<string> Steps(Trial trial) => [.. trial.Steps.Select(s => string.Join(' ', new[] { s.Id, s.Branch, s.Error }.Where(x => x is not null)))];

    private static List<string> Assumed(Trial trial) => [.. trial.Assumed.Select(a => $"{a.What} {a.Name}".Trim())];

    [Fact]
    public void AUT_U_172_A_dry_run_has_no_service_that_could_send_record_or_change_anything()
    {
        // Everything the dry run can hold or be given, over all types of this module it reaches that way.
        var module = typeof(DryRun).Assembly;
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        Queue<Type> open = new(module.GetTypes().Where(t => t.Namespace == typeof(DryRun).Namespace));
        HashSet<Type> seen = [.. open];
        HashSet<Type> services = [];
        while (open.TryDequeue(out var type))
        {
            var used = type.GetFields(all).Select(f => f.FieldType)
                .Concat(type.GetConstructors(all).SelectMany(c => c.GetParameters()).Select(p => p.ParameterType))
                .Concat(type.GetMethods(all).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType).Concat(m.GetMethodBody()?.LocalVariables.Select(l => l.LocalType) ?? [])));
            foreach (var other in used.SelectMany(Parts))
            {
                // A function or a provider could give anything.
                typeof(IServiceProvider).IsAssignableFrom(other).ShouldBeFalse($"{type} gets {other}");
                if (other.IsInterface && other.Namespace?.StartsWith("Watchpoint.", StringComparison.Ordinal) == true)
                {
                    services.Add(other);
                }
                else if (other.Assembly == module && seen.Add(other))
                {
                    open.Enqueue(other);
                }
            }
        }

        services.ShouldBe([typeof(IRegistryReader), typeof(ITypeCatalog), typeof(IStateReader), typeof(IRightsEvaluator), typeof(IExpressionCompiler), typeof(IExprObject),
            typeof(IActiveCalendars)], ignoreOrder: true);
        seen.ShouldNotContain(typeof(RunJournal));
        seen.ShouldNotContain(typeof(AutomationEngine));

        static IEnumerable<Type> Parts(Type type) => type.HasElementType ? Parts(type.GetElementType()!)
            : type.IsGenericType ? type.GetGenericArguments().SelectMany(Parts).Append(type) : type.IsGenericParameter ? [] : [type];
    }

    [Fact]
    public void AUT_U_173_A_dry_run_takes_the_way_a_run_takes_and_lists_what_it_would_have_done()
    {
        var before = _s.Log.Of(Pipeline.Contracts.LogStream.Aut).Count;
        var trigger = $$"""{"device":"{{H.DoorA1.Value}}","event":"doorPosition.forced"}""";
        var good = Run(H.Document(), trigger);
        good.Status.ShouldBe(RunStatus.Succeeded);
        Steps(good).ShouldBe(["unlock", "check else"], "the doors were opened");
        var command = good.Steps[0].Effects.ShouldHaveSingleItem().ShouldBeOfType<TrialEffect.Command>();
        command.Devices.Select(d => d.Id).ShouldBe([H.DoorA1, H.DoorA2], ignoreOrder: true);
        (command.Request.Path.Value, command.Request.Arguments.GetProperty("mode").GetString()).ShouldBe(("doorMode.setMode", "unlocked"));
        Assumed(good).ShouldBe(["Step unlock"], "what was not said is said back");

        var bad = Run(H.Document(d => d["failurePolicy"] = "stopAndAlarm"), trigger, ("unlock", new TrialAnswer(TrialOutcome.TimedOut)));
        (bad.Status, bad.Error).ShouldBe((RunStatus.Failed, AutomationErrors.FlowFailed));
        Steps(bad).ShouldBe(["unlock aut.step.timed_out", "check then", "note", "failed"]);
        bad.Message!.ShouldEndWith(" failed: 2");
        (bad.EndedAt - bad.StartedAt).ShouldBe(TimeSpan.FromSeconds(15), "its own clock");
        bad.Alarm.ShouldNotBeNull().Error.ShouldBe(AutomationErrors.FlowFailed);
        Assumed(bad).ShouldBe(["DeviceState"]);

        // A door the identity has no right for refuses.
        H.Rights.AtNightOnly.Add(H.DoorA2);
        var partly = Run(H.Document(), trigger);
        Steps(partly)[0].ShouldBe("unlock aut.step.command_failed");
        partly.Steps[0].Effects.OfType<TrialEffect.Command>().Single().Refused.ShouldHaveSingleItem().Id.ShouldBe(H.DoorA2);

        // One it may not see looks like one that is not there: a value can name any.
        H.Rights.Denied.Add((H.Robot, "operate.devices.view", H.DoorB));
        const string open = """{"id":"go","type":"command","target":{"deviceId":"{{trigger.parameters.door}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"},"onFailure":"continue"}""";
        List<(DeviceId, string?)> Refused(Guid door) =>
            [.. Run(Flow(open), $$$"""{"parameters":{"door":"{{{door}}}"}}""").Steps.Single().Effects.OfType<TrialEffect.Command>().Single().Refused];
        var nowhere = Guid.NewGuid();
        Refused(H.DoorB.Value).ShouldBe([(H.DoorB, null)]);
        Refused(nowhere).ShouldBe([(DeviceId.From(nowhere), null)]);

        _s.Log.Of(Pipeline.Contracts.LogStream.Aut).Count.ShouldBe(before);
        H.Commands.Requests.ShouldBeEmpty();
        _s.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public void AUT_U_174_Waits_take_no_time_and_the_tester_says_what_the_outside_gives()
    {
        var called = Guid.NewGuid();
        var document = Flow($$$"""
            { "id": "pause", "type": "wait", "duration": "PT2H" },
            { "id": "both", "type": "parallel", "join": "all", "branches": [
              { "name": "a", "nodes": [ { "id": "tell", "type": "notify", "recipients": { "users": ["{{{_alice.Value}}}"] }, "subject": "Door {{trigger.parameters.door}}", "text": "Look" } ] },
              { "name": "b", "nodes": [ { "id": "safe", "type": "try", "body": { "nodes": [ { "id": "alarm", "type": "raiseAlarm", "text": "Night", "priority": 300 } ] } } ] } ] },
            { "id": "ask", "type": "askOperator", "audience": { "users": ["{{{_alice.Value}}}"] }, "kind": "confirm", "text": { "default": "Lock?" }, "timeout": "PT5M", "default": "no" },
            { "id": "quiet", "type": "waitUntil", "condition": "vars.failures > 0", "timeout": "PT30M" },
            { "id": "other", "type": "startAutomation", "automationId": "{{{called}}}", "await": "finished", "timeout": "PT1M" },
            { "id": "done", "type": "end", "message": "{{steps.ask.answer}} {{steps.ask.answeredBy}}" }
            """, """
            {"from":"pause","to":"both"},{"from":"both","to":"ask"},{"from":"ask","to":"quiet"},{"from":"quiet","to":"other","branch":"met"},{"from":"other","to":"done"}
            """);
        document["limits"]!["maxDuration"] = "PT12H";

        var silent = Run(document);
        silent.Status.ShouldBe(RunStatus.Succeeded);
        Steps(silent).ShouldBe(["pause", "both", "tell", "safe done", "alarm", "ask", "quiet timeout"], ignoreOrder: true);
        (silent.EndedAt - silent.StartedAt).ShouldBe(new TimeSpan(2, 35, 0));
        Assumed(silent).ShouldBe(["TriggerValue parameters.door", "Step alarm", "Step ask", "Step tell"], ignoreOrder: true);

        var told = Run(document, """{"parameters":{"door":"north"}}""", ("ask", new TrialAnswer(TrialOutcome.Succeeded, "yes")), ("quiet", new TrialAnswer(TrialOutcome.Succeeded)),
            ("tell", new TrialAnswer(TrialOutcome.Succeeded)), ("alarm", new TrialAnswer(TrialOutcome.Failed)), ("other", new TrialAnswer(TrialOutcome.Succeeded)));
        (told.Status, told.Message).ShouldBe((RunStatus.Succeeded, "yes Alice"));
        Steps(told).ShouldBe(["pause", "both", "tell", "alarm aut.step.effect_unknown", "safe failed aut.step.effect_unknown", "ask", "quiet met", "other", "done"], ignoreOrder: true);
        told.Steps.Single(s => s.Id == "tell").Effects.ShouldHaveSingleItem().ShouldBeOfType<TrialEffect.Other>().Request.ShouldBeOfType<EffectRequest.Send>().Message.Subject.ShouldBe("Door north");
        Assumed(told).ShouldBeEmpty("the request said everything");

        var late = Run(document, null, ("quiet", new TrialAnswer(TrialOutcome.Succeeded)), ("other", new TrialAnswer(TrialOutcome.TimedOut)));
        (late.Status, late.Error).ShouldBe((RunStatus.Failed, AutomationErrors.StepTimedOut));

        // A flow that goes round and round ends by the limits of every run, and the trace stays readable.
        var round = Flow("""{ "id": "r", "type": "repeat", "count": 100, "body": { "nodes": [ { "id": "s", "type": "repeat", "count": 100, "body": { "nodes": [ { "id": "n", "type": "setVariable", "variable": "failures", "value": "vars.failures + 1" } ] } } ] } }""");
        round["limits"]!["maxSteps"] = 5000;
        var many = Run(round);
        (many.Status, many.Error, many.StepCount, many.Steps.Count).ShouldBe((RunStatus.Failed, AutomationErrors.LimitsExceeded, 5000, DryRun.MaxTraced));

        // And after ten seconds of real time it is given up.
        H.Time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
        Run(round).Error.ShouldBe(AutomationErrors.TestTooLong);
    }

    [Fact]
    public async Task AUT_U_175_Only_who_could_publish_it_looks_through_the_eyes_of_the_identity_and_what_they_give_is_checked()
    {
        var trigger = $$"""{"device":"{{H.DoorA1.Value}}"}""";
        H.Rights.Refusal = new DelegationRefusal(null, "missing");
        var off = H.Document(d => d["enabled"] = false);
        foreach (var document in new[] { H.Document(), off })
        {
            var refused = Test(document, trigger);
            refused.Trial.ShouldBeNull();
            refused.Problems.Lines().ShouldContain("aut.identity.not_delegable /identity", "also for one that is off");
        }

        H.Rights.Refusal = null;
        Test(off, trigger).Trial.ShouldNotBeNull();
        H.Rights.Places[(_alice, AutomationPermissions.ConfigEdit)] = [H.BuildingB];
        Ask(H.Document(), trigger).Error.Code.Value.ShouldBe("common.forbidden");
        H.Rights.Places.Clear();
        Test(H.Document(d => d["nodes"]![1]!["condition"] = "vars.nothing > 0"), trigger).Problems.Lines().ShouldContain("aut.expression.invalid /nodes/1/condition");

        List<string> Wrong(string given, JsonObject? document = null, params (string, TrialAnswer)[] answers) =>
            [.. Ask(document ?? H.Document(), given, answers).Error.FieldErrors.Select(e => $"{e.Code.Value} {e.Path}")];
        Wrong("{}").ShouldBe(["common.value.required /trigger/device"]);
        foreach (var device in new[] { "x", Guid.NewGuid().ToString(), H.DoorB.Value.ToString() })
        {
            Wrong($$"""{"device":"{{device}}"}""").ShouldBe(["common.value.invalid_format /trigger/device"], device);
        }

        Wrong($$$"""{"device":"{{{H.DoorA1.Value}}}","evnt":"x","severity":3,"payload":{"nothing":1}}""")
            .ShouldBe(["common.value.not_allowed /trigger/evnt", "common.value.invalid_format /trigger/severity", "common.value.not_allowed /trigger/payload/nothing"], ignoreOrder: true);
        Wrong("""{"parameters":{"door":1}}""", Flow("""{"id":"e","type":"end"}""")).ShouldBe(["common.value.invalid_format /trigger/parameters/door"]);
        Wrong(trigger, null, ("check", new TrialAnswer(TrialOutcome.Failed)), ("unlock", new TrialAnswer(TrialOutcome.Succeeded, "yes")))
            .ShouldBe(["common.value.not_allowed /steps/check", "common.value.not_allowed /steps/unlock/answer"]);

        // The published one.
        Ask(null, trigger).Error.Code.Value.ShouldBe(AutomationErrors.AutomationNotFound);
        await H.PublishAsync(H.Document(d => d["nodes"]![1]!["condition"] = "vars.failures > 0 || inSchedule('gone')"), _id);
        await _node.ReloadAsync();
        var published = Test(null, trigger).Trial.ShouldNotBeNull();
        published.Status.ShouldBe(RunStatus.Succeeded);
        Assumed(published).ShouldContain("Calendar gone");
    }

    [Fact]
    public void AUT_U_216_A_test_says_which_cameras_and_how_many_people_and_does_nothing()
    {
        var (hall, yard, guard) = (H.Registry.Add("video.camera", H.BuildingA), H.Registry.Add("video.camera", H.BuildingB), UserId.New());
        _s.Sessions.SignIn(guard);
        H.Rights.Denied.Add((H.Robot, "video.live", yard));
        var document = Flow($$$"""
            {"id":"shot","type":"snapshot","cameras":["{{{hall.Value}}}","{{{yard.Value}}}"],"onFailure":"continue"},
            {"id":"show","type":"showOnScreens","cameras":["{{{hall.Value}}}"],"text":"Look","to":{"users":["{{{guard.Value}}}"]}},
            {"id":"end","type":"end","message":"{{steps.shot.taken}} {{steps.shot.failed}} {{steps.show.reached}}"}
            """, """{"from":"shot","to":"show"},{"from":"show","to":"end"}""");
        Test(document).Trial.ShouldBeNull("a named camera it may not use is an error");

        H.Registry.Cameras[H.DoorA1] = [hall, yard];
        var linked = JsonNode.Parse(document.ToJsonString().Replace($"\"cameras\":[\"{hall.Value}\",\"{yard.Value}\"]", "\"camerasOf\":\"{{trigger.parameters.door}}\"", StringComparison.Ordinal))!.AsObject();
        var ran = Run(linked, $$$"""{"parameters":{"door":"{{{H.DoorA1.Value}}}"}}""");
        ran.Message.ShouldBe("1 1 1");
        var films = ran.Steps[0].Effects.ShouldHaveSingleItem().ShouldBeOfType<TrialEffect.Films>();
        (films.Cameras.Allowed.Single().Id, films.Cameras.Refused.Single()).ShouldBe((hall, yard));
        _s.Effects.Asked.ShouldBeEmpty();
        _node.Store.Shown().ShouldBeEmpty();
    }

    [Fact]
    public void AUT_U_205_An_event_of_the_past_gives_what_it_gave_but_no_personal_data_that_somebody_may_not_see()
    {
        var at = new DateTimeOffset(2026, 3, 1, 8, 30, 0, TimeSpan.Zero);
        const string kind = "accessEvents.granted";
        var personal = H.PersonalFields("ac.door", kind);
        var field = personal[0];
        var document = H.Document(d =>
        {
            d["trigger"]!["events"] = new JsonArray(kind);
            d["nodes"] = new JsonArray(new JsonObject
            {
                ["id"] = "end",
                ["type"] = "end",
                ["message"] = "{{trigger.deviceName}}, {{trigger.event}}, {{trigger.severity}}, {{trigger.time}}, {{trigger.payload." + field + "}}",
            });
            (d["edges"], d["variables"]) = (new JsonArray(), new JsonArray());
        });
        JournalEvent Past(DeviceId device, string of = kind, bool masked = false) => new(Guid.CreateVersion7(), 1, of, History.Contracts.EventCategory.Device, Severity.Normal, null, at,
            new EventSource(device.Value, false, "Then", "ac.door", null, [], null, []), new RecordOrigin(RecordOriginType.Connection, device.Value),
            new Dictionary<string, WpValue> { [field] = WpValue.String(masked ? "•••" : "Jane Doe") }, Message.Of("events.any"), new RecordCorrelation(), personal)
        { Masked = masked };
        Kernel.Results.Result<TrialResult> Asked(JournalEvent sample, string? trigger = null, JsonObject? of = null) => _node.DryRuns(_s).Test(_id,
            new TrialRequest(Harness.Element(of ?? document), trigger is null ? null : JsonDocument.Parse(trigger).RootElement.Clone(), new Dictionary<string, TrialAnswer>(), sample), _alice, Harness.Ct);

        var seen = Asked(Past(H.DoorA1)).Value.Trial.ShouldNotBeNull();
        seen.Message.ShouldNotBeNull().ShouldEndWith($", {kind}, normal, 2026-03-01T08:30:00.0000000+00:00, Jane Doe");
        seen.Message.ShouldNotStartWith("Then", Case.Sensitive, "the device is the one of now");
        Assumed(seen).ShouldBeEmpty();

        // The tester does not see it: the event came masked, and the mask is no value.
        var masked = Asked(Past(H.DoorA1, masked: true)).Value.Trial.ShouldNotBeNull();
        masked.Message.ShouldNotBeNull().ShouldEndWith("08:30:00.0000000+00:00, ");
        Assumed(masked).ShouldBe([$"TriggerValue payload.{field}"]);

        List<string> Wrong(JournalEvent sample, string? trigger = null, JsonObject? of = null) => [.. Asked(sample, trigger, of).Error.FieldErrors.Select(e => $"{e.Code.Value} {e.Path}")];
        Wrong(Past(H.DoorB)).ShouldBe(["common.value.invalid_format /sampleRecordId"], "a door that does not start it");
        Wrong(Past(H.DoorA1, "doorPosition.forced")).ShouldBe(["common.value.invalid_format /sampleRecordId"], "another event");
        Wrong(Past(H.DoorA1), "{}").ShouldBe(["common.value.not_allowed /trigger"]);
        Wrong(Past(H.DoorA1), null, Flow("""{"id":"e","type":"end"}""")).ShouldBe(["common.value.invalid_format /sampleRecordId"], "started by hand");

        // The tester sees it, the identity would not have got it.
        H.Rights.Denied.Add((H.Robot, "operate.personalData.view", H.DoorA1));
        Asked(Past(H.DoorA1)).Value.Trial.ShouldNotBeNull().Message.ShouldNotBeNull().ShouldEndWith("08:30:00.0000000+00:00, ");
    }
}
