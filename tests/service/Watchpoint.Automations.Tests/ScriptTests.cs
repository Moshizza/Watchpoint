using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Configuration;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Automations and scripts: events of scripts that start automations, scripts that start them, and what a run carries on (spec AUT §6, §7.8, SCR §7, §8).</summary>
public sealed class ScriptTests : IDisposable
{
    private const string Kind = "script.doors.stuck";
    private const string End = """{ "id": "done", "type": "end", "message": "{{trigger.payload.door}} {{trigger.payload.name}}" }""";
    private readonly EngineSite _s = new();
    private readonly ScriptCause _cause = new(ScriptId.New(), ScriptRunId.New(), 3);

    private Harness H => _s.Harness;

    public ScriptTests()
    {
        var options = WatchpointJson.Create(JsonProfile.Log, new DefaultJsonTypeInfoResolver());
        H.Records.Register(HistoryRecordKinds.SysEvent, 1, (JsonTypeInfo<SysEventBody>)options.GetTypeInfo(typeof(SysEventBody)));
    }

    public void Dispose() => _s.Dispose();

    private static string On(string more = "") => $$"""{"kind":"scriptEvent","events":["{{Kind}}"]{{more}}}""";

    /// <summary>A document with a trigger and steps, one after the other.</summary>
    private JsonObject Document(string key, string trigger, params string[] steps)
    {
        var nodes = JsonNode.Parse($"[{string.Join(",", steps)}]")!.AsArray();
        return H.Document(d =>
        {
            (d["key"], d["name"], d["trigger"], d["concurrency"]) = ("run-" + key, JsonNode.Parse($$"""{"default":"{{key}}"}"""), JsonNode.Parse(trigger), JsonNode.Parse("""{"policy":"parallel"}"""));
            d["edges"] = new JsonArray([.. nodes.Zip(nodes.Skip(1)).Select(p => new JsonObject { ["from"] = p.First!["id"]!.ToString(), ["to"] = p.Second!["id"]!.ToString() })]);
            d["nodes"] = nodes;
        });
    }

    /// <summary>A script emits an event, now or a while ago.</summary>
    private void Emit(string door, ScriptCause? cause = null, TimeSpan ago = default, string kind = Kind)
    {
        var at = H.Time.GetUtcNow() - ago;
        var body = new SysEventBody(kind, new Dictionary<string, WpValue> { ["door"] = WpValue.String(door), ["name"] = WpValue.String("Ada") }, Severity.Warning, ["name"], "Stuck");
        _s.Log.Append(LogStream.Sys, new LogEnvelope(Guid.CreateVersion7(at), HistoryRecordKinds.SysEvent, at, null, 0, null, null, RecordOrigin.System, new RecordCorrelation(Script: cause),
            H.Records.SerializeBody(HistoryRecordKinds.SysEvent, body)));
    }

    private List<string> Said() => [.. _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(f => f.Message!).Order(StringComparer.Ordinal)];

    [Fact]
    public void AUT_U_240_The_fields_of_a_script_event_are_those_its_script_declares_and_what_is_in_force_goes_on_without_them()
    {
        var declared = JsonSerializer.SerializeToElement(new { type = "object", properties = new { door = new { type = "string" }, times = new { type = "integer" } } });
        List<string> Problems(string trigger, string says, bool stored = false) =>
            [.. H.Compiler.Compile(Guid.NewGuid(), Harness.Element(Document("a", trigger, $$$"""{ "id": "done", "type": "end", "message": "{{{{{says}}}}}" }""")), _ => true, null,
                stored ? null : kind => kind == Kind ? declared : null).Problems.Lines()];

        Problems(On(""","condition":"trigger.payload.times > 2 && trigger.severity == 'warning'" """), "trigger.payload.door").ShouldBeEmpty();
        Problems(On(), "trigger.payload.gate").ShouldBe([AutomationErrors.PlaceholderUnknown + " /nodes/0/message"]);
        Problems(On(""","condition":"trigger.payload.gate == 'x'" """), "trigger.event").ShouldHaveSingleItem().ShouldEndWith(" /trigger/condition");
        Problems(On(), "trigger.device").ShouldBe([AutomationErrors.PlaceholderUnknown + " /nodes/0/message"]);
        Problems(On().Replace("stuck", "gone", StringComparison.Ordinal), "trigger.event").ShouldBe([AutomationErrors.EventUnknown + " /trigger/events/0"]);
        Problems(On().Replace(Kind, "identity.accountLocked", StringComparison.Ordinal), "trigger.event").ShouldHaveSingleItem().ShouldEndWith(" /trigger/events/0");

        // In force: whatever its script declares by now.
        Problems(On(""","condition":"trigger.payload.gate == 'x'" """).Replace("stuck", "gone", StringComparison.Ordinal), "trigger.payload.gate", stored: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_241_An_event_that_an_automation_names_has_to_be_declared_in_the_draft_and_is_held_by_it()
    {
        var events = new FakeScriptEvents();
        var documents = new AutomationDocuments(H.Store, H.Compiler, H.Identities, H.Calendars, H.Starters, events);
        var document = Document("a", On(), End);
        async Task<List<string>> ProblemsAsync() => [.. (await documents.ValidateAsync(Harness.Entry(document), new Harness.View(H.Alice), Harness.Ct)).Lines()];
        (await ProblemsAsync()).ShouldContain(AutomationErrors.EventUnknown + " /trigger/events/0");
        events.Then[Kind] = JsonSerializer.SerializeToElement(new { type = "object", properties = new { door = new { type = "string" }, name = new { type = "string" } } });
        (await ProblemsAsync()).ShouldBeEmpty();

        // The identity sees the events of the system, or it may not be told of this one.
        H.Rights.Denied.Add((H.Robot, EventPermissions.SystemEventsView, null));
        (await ProblemsAsync()).ShouldBe([AutomationErrors.IdentityMissingRights + " /trigger"]);

        var id = await H.PublishAsync(document);
        var uses = new AutomationEventKinds(H.Catalog);
        var use = uses.UsersOf(new HashSet<string> { Kind }, []).ShouldHaveSingleItem();
        (use.Kind, use.Id, use.Name).ShouldBe((AutomationDocuments.Type, id.Value, "a"));
        uses.UsersOf(new HashSet<string> { "script.doors.other" }, []).ShouldBeEmpty();
        uses.UsersOf(new HashSet<string> { Kind }, [Harness.Entry(null, EntryOperation.Delete, id.Value)]).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_242_An_event_of_a_script_starts_an_automation_once_over_a_change_of_the_node()
    {
        Emit("before", ago: TimeSpan.FromMinutes(1));
        await H.PublishAsync(Document("a", On(""","condition":"trigger.payload.door != 'calm'" """), End));
        H.Rights.Places[(H.Robot, PersonalData.Permission)] = [H.BuildingA];
        H.Time.Advance(TimeSpan.FromSeconds(1));
        Emit("waiting", _cause);
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Harness.Ct);
        var starts = node.ScriptStarts(_s).RunAsync(stop.Token);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the one from before this node began");
        Emit("calm");
        Emit("other", kind: "script.doors.other");
        Emit("now");
        await _s.UntilAsync(() => _s.Ended().Count == 2, "the new one");

        // What is personal is left out: the identity has the right for a part of the site only.
        Said().ShouldBe(["now ", "waiting "]);
        _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Select(b => b.Start.Script).ShouldBe([_cause, null]);

        // The next node reads the same events again: they had their runs.
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starts);
        await node.StopAsync();
        H.Rights.Places.Clear();
        await using var next = await EngineNode.CreateAsync(_s);
        next.WriteHistoryWithLease();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Harness.Ct);
        starts = next.ScriptStarts(_s).RunAsync(end.Token);
        Emit("later");
        await _s.UntilAsync(() => _s.History.Runs.Values.Count(r => r.FinishedAt is not null) == 3, "one more");
        Said().ShouldBe(["later Ada", "now ", "waiting "]);
        _s.History.Runs.Values.Select(r => r.Kind).Distinct().ShouldBe(["scriptEvent"]);

        // Without the right to see such events it does not run, and the list says why.
        H.Rights.Denied.Add((H.Robot, EventPermissions.SystemEventsView, null));
        Emit("hidden");
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "refused");
        _s.Skipped().ShouldBe([AutomationErrors.IdentityMissingRights]);
        await end.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starts);
    }

    [Fact]
    public async Task AUT_U_243_What_a_run_does_names_the_script_that_led_to_it()
    {
        var called = await H.PublishAsync(Document("b", """{"kind":"called"}""", """{ "id": "done", "type": "end", "status": "failed" }""").With(d => d["failurePolicy"] = "stopAndAlarm"));
        await H.PublishAsync(Document("a", On(),
            $$"""{ "id": "open", "type": "command", "target": { "deviceId": "{{H.DoorA1.Value}}" }, "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "completed", "timeout": "PT15S" }""",
            """{ "id": "tell", "type": "raiseAlarm", "text": "stuck", "priority": 400 }""",
            """{ "id": "say", "type": "comment", "alarm": "{{steps.tell.alarm}}", "text": "by itself" }""",
            $$"""{ "id": "call", "type": "startAutomation", "automationId": "{{called.Value}}" }"""));
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Harness.Ct);
        var starts = node.ScriptStarts(_s).RunAsync(stop.Token);
        Emit("x", _cause);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "both end");

        _s.Taken.ShouldHaveSingleItem().Correlation!.Script.ShouldBe(_cause);
        _s.Effects.Done.Select(d => (d as AlarmToRaise)?.Script ?? (d as AlarmToChange)?.Script).ShouldBe([_cause, _cause, _cause], "raised, commented, and the one about the failure");
        _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Select(b => b.Start.Script).ShouldBe([_cause, _cause]);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starts);
    }

    [Fact]
    public async Task AUT_U_244_A_script_starts_an_automation_that_is_made_for_it_and_learns_what_became_of_it()
    {
        var b = await H.PublishAsync(Document("b", """{"kind":"called","parameters":[{"name":"door","type":"string","required":true}]}""",
            """{ "id": "long", "type": "wait", "duration": "PT2M" }""", """{ "id": "done", "type": "end", "message": "{{trigger.caller}} {{trigger.parameters.door}}" }"""));
        var off = await H.PublishAsync(Document("off", """{"kind":"called"}""", """{ "id": "done", "type": "end" }""").With(d => d["enabled"] = false));
        await using var node = await EngineNode.CreateAsync(_s);
        await using var starts = node.Starts(_s);
        starts.Find(H.Robot, "run-b").ShouldBe(b);
        starts.Find(H.Robot, b.Value.ToString()).ShouldBe(b);
        starts.Find(H.Robot, "run-c").ShouldBeNull();

        // Seen and not started, started and not seen, neither.
        H.Rights.Places[(H.Robot, AutomationPermissions.Run)] = [H.BuildingB];
        starts.Find(H.Robot, "run-b").ShouldBe(b);
        H.Rights.Places[(H.Robot, AutomationPermissions.View)] = [H.BuildingB];
        starts.Find(H.Robot, "run-b").ShouldBeNull();
        H.Rights.Places.Remove((H.Robot, AutomationPermissions.Run));
        starts.Find(H.Robot, "run-b").ShouldBe(b);

        using var json = JsonDocument.Parse("""{"door":"x"}""");
        var start = new AutomationStart(b, json.RootElement.Clone(), H.Robot, "script|1", H.Time.GetUtcNow(), "script.doors", null, null) { Script = _cause };
        var run = (await starts.StartAsync(start, Harness.Ct)).Value;
        (await starts.StartAsync(start, Harness.Ct)).Value.ShouldBe(run, "asked for again");
        var taken = starts.WaitAsync(run, untilEnded: false, Harness.Ct);
        taken.IsCompleted.ShouldBeFalse("nobody decided yet");
        node.TakeLease();
        await _s.UntilAsync(() => taken.IsCompleted, "it runs");
        (await taken).ShouldBe(new AutomationOutcome(true, null));
        var ended = starts.WaitAsync(run, untilEnded: true, Harness.Ct);
        ended.IsCompleted.ShouldBeFalse();
        await _s.UntilAsync(() => ended.IsCompleted, "it ended", TimeSpan.FromSeconds(1));
        (await ended).ShouldBe(new AutomationOutcome(true, null));
        Said().ShouldBe(["script.doors x"]);

        var refused = (await starts.StartAsync(start with { Automation = off, Parameters = null, Reason = "script|2" }, Harness.Ct)).Value;
        var no = starts.WaitAsync(refused, untilEnded: true, Harness.Ct);
        await _s.UntilAsync(() => no.IsCompleted, "refused");
        (await no).ShouldBe(new AutomationOutcome(false, AutomationErrors.StartDisabled));
        (await starts.WaitAsync(AutomationRunId.New(), untilEnded: true, Harness.Ct)).ShouldBeNull();

        await starts.DisposeAsync();
        var record = _s.Audit.Records.Where(r => r.RecordId == run.Value).DistinctBy(r => r.RecordId).ShouldHaveSingleItem();
        (record.Action.Value, record.Actor.Kind, record.Actor.Id).ShouldBe(("automations.started", ActorKind.Script, (Guid?)_cause.Id.Value));
        var detail = record.Details!.Value;
        (detail.GetProperty("run").GetGuid(), detail.GetProperty("runsAs").GetGuid(), detail.GetProperty("scriptRun").GetGuid()).ShouldBe((run.Value, H.Robot.Value, _cause.Run!.Value.Value));
    }

    private sealed class FakeScriptEvents : IDraftEventKinds
    {
        public Dictionary<string, JsonElement> Then { get; } = [];

        public JsonElement? Find(string kind, IReadOnlyCollection<DraftEntry> draft) => Then.TryGetValue(kind, out var fields) ? fields : null;
    }
}

internal static class Documents
{
    public static JsonObject With(this JsonObject document, Action<JsonObject> change)
    {
        change(document);
        return document;
    }
}
