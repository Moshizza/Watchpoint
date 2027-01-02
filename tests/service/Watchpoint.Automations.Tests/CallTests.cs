using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Automations that start others (spec AUT §5.2, §7.8).</summary>
public sealed class CallTests : IDisposable
{
    private const string End = """{ "id": "done", "type": "end" }""";
    private readonly EngineSite _s = new();

    private Harness H => _s.Harness;

    public void Dispose() => _s.Dispose();

    private static string Call(Guid automation, string more = "", string id = "call") => $$"""{ "id": "{{id}}", "type": "startAutomation", "automationId": "{{automation}}"{{more}} }""";

    /// <summary>A document with a trigger and steps, one after the other.</summary>
    private JsonObject Document(string key, string trigger, params string[] steps)
    {
        var nodes = JsonNode.Parse($"[{string.Join(",", steps)}]")!.AsArray();
        return H.Document(d =>
        {
            (d["key"], d["name"], d["trigger"], d["concurrency"]) = ("call-" + key, JsonNode.Parse($$"""{"default":"{{key}}"}"""), JsonNode.Parse(trigger), JsonNode.Parse("""{"policy":"parallel"}"""));
            d["edges"] = new JsonArray([.. nodes.Zip(nodes.Skip(1)).Select(p => new JsonObject { ["from"] = p.First!["id"]!.ToString(), ["to"] = p.Second!["id"]!.ToString() })]);
            d["nodes"] = nodes;
        });
    }

    private JsonObject Called(string key, params string[] steps) => Document(key, """{"kind":"called"}""", steps.Length == 0 ? [End] : steps);

    private Task<AutomationId> PutAsync(Guid id, JsonObject document) => H.PublishAsync(document, AutomationId.From(id));

    private async Task<List<string>> ProblemsAsync(Guid id, JsonObject document, params DraftEntry[] others)
    {
        var entry = Harness.Entry(document, id: id);
        return [.. (await H.Documents.ValidateAsync(entry, new Harness.View(H.Alice, [entry, .. others]), Harness.Ct)).Lines()];
    }

    private static string Parameters(string values) => $$""", "parameters": {{values}}""";

    [Fact]
    public async Task AUT_U_171_Who_changes_an_automation_learns_which_rules_and_procedures_it_no_longer_starts_for()
    {
        var id = Guid.NewGuid();
        AutomationStarter Starter(string name, string? parameters, bool byHand = false) =>
            new(new ObjectUse("alarms.rule", Guid.NewGuid(), name, "config.alarms.view"), parameters is null ? null : JsonDocument.Parse(parameters).RootElement.Clone(), byHand);
        async Task<List<string>> LostAsync(JsonObject document)
        {
            var problems = await H.Documents.ValidateAsync(Harness.Entry(document, id: id), new Harness.View(H.Alice), Harness.Ct);
            return [.. problems.Select(p => $"{p.Severity} {p.Code} {p.Path} {string.Join(", ", ((List<object?>)p.Args["references"]!).Select(r => ((Dictionary<string, object?>)r!)["name"]))}")];
        }

        const string trigger = """{"kind":"called","parameters":[{"name":"door","type":"string","required":true}]}""";
        var twice = Starter("Gate", """{"gate":"north"}""");
        H.Starters.All.AddRange([(AutomationId.From(id), Starter("Door", """{"door":"north"}""")), (AutomationId.From(id), twice), (AutomationId.From(id), twice),
            (AutomationId.New(), Starter("Another one", null))]);
        (await LostAsync(Document("a", trigger, End))).ShouldBe(["Warning aut.call.breaks_alarms /trigger Gate"]);
        (await LostAsync(Document("a", """{"kind":"manual"}""", End))).ShouldBe(["Warning aut.call.breaks_alarms /trigger Door, Gate"]);
        var off = Document("a", trigger, End);
        off["enabled"] = false;
        (await LostAsync(off)).ShouldBe(["Warning aut.call.breaks_alarms /enabled Door, Gate"]);

        // A procedure starts one by hand.
        H.Starters.All.Clear();
        H.Starters.All.Add((AutomationId.From(id), Starter("Evacuation", null, byHand: true)));
        (await LostAsync(Document("a", """{"kind":"manual"}""", End))).ShouldBeEmpty();
        (await LostAsync(Called("a"))).ShouldBe(["Warning aut.call.breaks_alarms /trigger Evacuation"]);
    }

    [Fact]
    public async Task AUT_U_159_What_a_step_gives_must_fit_the_automation_it_starts_also_when_that_one_changes()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var trigger = """{"kind":"called","parameters":[{"name":"door","type":"string","required":true},{"name":"minutes","type":"int"},{"name":"level","type":"decimal"}]}""";
        await PutAsync(b, Document("b", trigger, """{ "id": "done", "type": "end", "message": "{{trigger.caller}} {{trigger.parameters.door}}" }"""));
        Task<List<string>> Gives(string values) => ProblemsAsync(a, Document("a", """{"kind":"manual","parameters":[{"name":"n","type":"int"}]}""", Call(b, Parameters(values))));

        (await Gives("""{"door":"{{trigger.user}}","minutes":"{{trigger.parameters.n}}","level":2}""")).ShouldBeEmpty();
        (await Gives("""{"minutes":null}""")).ShouldBe(["common.value.required /nodes/0/parameters/door"]);
        (await Gives("""{"door":"x","window":1}""")).ShouldBe(["common.value.not_allowed /nodes/0/parameters/window"]);
        (await Gives("""{"door":1,"minutes":1.5}""")).ShouldBe(["aut.expression.type /nodes/0/parameters/door", "aut.expression.type /nodes/0/parameters/minutes"]);
        (await Gives("""{"door":"{{trigger.parameters.n}}"}""")).ShouldBe(["aut.expression.type /nodes/0/parameters/door"]);
        (await Gives("""{"door":["x"]}""")).ShouldContain("common.value.invalid_format /nodes/0/parameters/door");
        (await Gives("""{"door":"{{trigger.nobody}}"}""")).ShouldBe(["aut.placeholder.unknown /nodes/0/parameters/door"]);

        // The result can be used after the step, and a wait is shorter than the run.
        var good = Document("a", """{"kind":"manual"}""", Call(b, Parameters("""{"door":"x"}""") + ""","await":"finished","timeout":"PT5M" """), """{ "id": "done", "type": "end", "message": "{{steps.call.run}}" }""");
        (await ProblemsAsync(a, good)).ShouldBeEmpty();
        good["nodes"]![0]!["timeout"] = "PT10M";
        (await ProblemsAsync(a, good)).ShouldBe(["common.value.out_of_range /nodes/0/timeout"]);
        good["nodes"]![0]!["await"] = "started";
        (await ProblemsAsync(a, good)).ShouldHaveSingleItem().ShouldEndWith("/nodes/0/timeout");
        good["nodes"]![0]!.AsObject().Remove("timeout");
        await PutAsync(a, good);

        // The other one changes: with its caller in the same draft it may.
        var changed = Document("b", trigger.Replace("\"door\"", "\"gate\"", StringComparison.Ordinal), End);
        (await ProblemsAsync(b, changed)).ShouldBe(["aut.call.breaks_caller /trigger"]);
        (await ProblemsAsync(b, Document("b", """{"kind":"manual"}""", End))).ShouldBe(["aut.call.breaks_caller /trigger"]);
        var follows = Document("a", """{"kind":"manual"}""", Call(b, Parameters("""{"gate":"x"}""")));
        (await ProblemsAsync(b, changed, Harness.Entry(follows, id: a))).ShouldBeEmpty();
        (await ProblemsAsync(a, follows, Harness.Entry(changed, id: b))).ShouldBeEmpty();
        (await ProblemsAsync(b, changed, Harness.Entry(null, EntryOperation.Delete, a))).ShouldBeEmpty();

        // Only what is called can be started, and one that is off is worth a word.
        var manual = Guid.NewGuid();
        await PutAsync(manual, Document("manual", """{"kind":"manual"}""", End));
        (await ProblemsAsync(a, Document("a", """{"kind":"manual"}""", Call(manual)))).ShouldBe(["aut.call.not_called /nodes/0/automationId"]);
        var off = Called("off");
        off["enabled"] = false;
        await PutAsync(manual, off);
        (await ProblemsAsync(a, Document("a", """{"kind":"manual"}""", Call(manual)))).ShouldBe(["warning aut.call.disabled /nodes/0/automationId"]);

        // The identity starts it: it needs the right for the place of the other one.
        H.Rights.Places[(H.Robot, AutomationPermissions.Run)] = [H.BuildingB];
        (await ProblemsAsync(a, follows, Harness.Entry(changed, id: b))).ShouldBe(["aut.identity.missing_rights /nodes/0"]);
        H.Rights.Places[(H.Robot, AutomationPermissions.Run)] = [H.BuildingA];
        (await ProblemsAsync(a, follows, Harness.Entry(changed, id: b))).ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_160_Automations_that_start_each_other_in_a_circle_or_too_many_in_a_row_are_refused()
    {
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        (await ProblemsAsync(ids[0], Called("n0", Call(ids[0])))).ShouldBe(["aut.call.circle /nodes/0/automationId"]);

        // 1 → 2 → … → 5: as many as may be. Another one before them is too many.
        await PutAsync(ids[5], Called("n5"));
        for (var i = 4; i > 0; i--)
        {
            (await ProblemsAsync(ids[i], Called("n" + i, Call(ids[i + 1])))).ShouldBeEmpty();
            await PutAsync(ids[i], Called("n" + i, Call(ids[i + 1])));
        }

        (await ProblemsAsync(ids[0], Called("n0", Call(ids[1])))).ShouldBe(["aut.call.too_deep /nodes/0/automationId"]);

        // The last one starts the first one, or one in the middle: a circle, seen by whoever closes it.
        foreach (var back in new[] { 1, 3 })
        {
            var entry = Harness.Entry(Called("n5", Call(ids[back])), id: ids[5]);
            var problem = (await H.Documents.ValidateAsync(entry, new Harness.View(H.Alice, entry), Harness.Ct)).ShouldHaveSingleItem();
            problem.Code.ShouldBe("aut.call.circle");
            problem.Args["automations"].ShouldBe(string.Join(" → ", Enumerable.Range(back, 5 - back).Prepend(5).Append(5).Select(i => "n" + i)));
        }

        // Five rows of eight, each starting all of the next: 4,096 ways, and none is walked again behind an automation another way came by.
        var rows = Enumerable.Range(0, 5).Select(_ => Enumerable.Range(0, 8).Select(_ => AutomationId.New()).ToList()).ToList();
        var asked = 0;
        Compilation Of(int row, int i) => H.Compiler.Compile(rows[row][i].Value,
            Harness.Element(Called($"r{row}-{i}", row == 4 ? [End] : [.. rows[row + 1].Select((id, n) => Call(id.Value, id: "c" + n))])), _ => true);
        var others = rows.SelectMany((row, r) => row.Select((id, i) => (id, Of(r, i).Automation))).ToDictionary(o => o.id, o => o.Automation);
        AutomationCalls.Check(Of(0, 0), id =>
        {
            asked++;
            return others.GetValueOrDefault(id);
        }).ShouldBeEmpty();
        asked.ShouldBeLessThan(1500);

        // Both ends in one draft.
        var (a, b) = (Harness.Entry(Called("x", Call(ids[3])), id: ids[5]), Harness.Entry(Called("n3", Call(ids[5])), id: ids[3]));
        (await H.Documents.ValidateAsync(a, new Harness.View(H.Alice, a, b), Harness.Ct)).Lines().ShouldBe(["aut.call.circle /nodes/0/automationId"]);
        (await H.Documents.ValidateAsync(b, new Harness.View(H.Alice, a, b), Harness.Ct)).Lines().ShouldBe(["aut.call.circle /nodes/0/automationId"]);
    }

    [Fact]
    public async Task AUT_U_161_Starting_what_needs_a_proof_needs_one_too_also_over_several_automations()
    {
        string Opens(string mode) => $$"""
            { "id": "open", "type": "command", "target": { "deviceId": "{{H.DoorA1.Value}}" }, "command": "doorMode.setMode", "arguments": { "mode": "{{mode}}" }, "timeout": "PT15S" }
            """;
        var (first, middle, last) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await PutAsync(last, Called("last", Opens("unlocked")));
        await PutAsync(middle, Called("middle", Call(last)));
        await PutAsync(first, Document("first", """{"kind":"manual"}""", Call(middle)));
        async Task<bool> NeedsAsync(params DraftEntry[] others)
        {
            var entry = Harness.Entry(Document("first", """{"kind":"manual"}""", Call(middle)), id: first);
            return await H.Documents.RequiresStepUpAsync(entry, new Harness.View(H.Alice, [entry, .. others]), Harness.Ct);
        }

        await using var node = await EngineNode.CreateAsync(_s);
        var alice = new Caller(H.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);
        async Task<string?> StartAsync(string? proof = null) =>
            (await node.Control.StartAsync(AutomationId.From(first), new StartByHand(null, proof, null), alice, Harness.Ct)) is { IsSuccess: false } refused ? refused.Error.Code.Value : null;
        (await NeedsAsync()).ShouldBeFalse();
        (await StartAsync()).ShouldBeNull();

        var emergency = Called("last", Opens("emergencyOpen"));
        (await NeedsAsync(Harness.Entry(emergency, id: last))).ShouldBeTrue();
        await PutAsync(last, emergency);
        await node.ReloadAsync();
        (await NeedsAsync()).ShouldBeTrue();
        (await StartAsync()).ShouldBe("identity.stepup.required");
        _s.Proofs.Fresh.Add("proof");
        (await StartAsync("proof")).ShouldBeNull();
    }

    [Fact]
    public async Task AUT_U_162_A_step_starts_another_automation_with_values_and_waits_for_its_end()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await PutAsync(b, Document("b", """{"kind":"called","parameters":[{"name":"door","type":"string","required":true},{"name":"minutes","type":"int"}]}""",
            """{ "id": "pause", "type": "wait", "duration": "PT30S" }""",
            """{ "id": "done", "type": "end", "message": "{{trigger.caller}} gave {{trigger.parameters.door}}" }"""));
        await _s.PublishAsync(d =>
        {
            d["nodes"] = JsonNode.Parse($"[{Call(b, Parameters("""{"door":"{{trigger.device}}","minutes":3}""") + ""","await":"finished","timeout":"PT5M" """)}, {{\"id\":\"done\",\"type\":\"end\",\"message\":\"{{{{steps.call.run}}}}\"}}]");
            d["edges"] = JsonNode.Parse("""[ { "from": "call", "to": "done" } ]""");
        }, "a", AutomationId.From(a));
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        var caller = _s.Request(AutomationId.From(a));
        await _s.UntilAsync(() => node.Store.Open().Count == 2, "both run");
        var run = node.Store.Open().Single(r => r.Automation.Value == b);
        run.Chain.ShouldBe([AutomationId.From(a)], "it counts for the rule against loops");
        run.Trigger.Where(t => t.Key != "time").ToDictionary(t => t.Key, t => t.Value).ShouldBe(new Dictionary<string, WpValue>
        {
            ["caller"] = WpValue.String("auto-a"),
            ["callerRun"] = WpValue.String(caller.Value.ToString("D")),
            ["parameters.door"] = WpValue.String(H.DoorA1.Value.ToString()),
            ["parameters.minutes"] = WpValue.Int(3),
        }, ignoreOrder: true);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "both end", TimeSpan.FromMilliseconds(200));
        _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(f => (f.Run, f.Message)).ShouldBe([(run.Id, $"auto-a gave {H.DoorA1.Value}"), (caller, run.Id.Value.ToString("D"))]);

        await _s.UntilAsync(() => _s.History.Runs.Values.Count(r => r.FinishedAt is not null) == 2, "in the list");
        var row = _s.History.Runs[run.Id.Value];
        (row.Kind, row.CallerRun, row.MessageLeftOut).ShouldBe(("called", caller.Value, true));
        _s.Bodies<StartRequestedBody>(AutomationRecords.StartRequested).ShouldHaveSingleItem().Cause.ShouldBe(caller);
    }

    [Fact]
    public async Task AUT_U_163_A_call_that_does_not_run_fails_or_takes_too_long_fails_its_step()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        async Task<string> RunAsync(JsonObject? called, string more = "")
        {
            // Published like this it would be refused: the other one changed without the check, as on a site that was restored.
            if (called is not null)
            {
                await PutAsync(b, called);
            }

            await _s.PublishAsync(d =>
            {
                d["nodes"] = JsonNode.Parse($"[{Call(b, more)}]");
                d["edges"] = new JsonArray();
            }, "a", AutomationId.From(a));
            await node.ReloadAsync();
            var run = _s.Request(AutomationId.From(a));
            await _s.UntilAsync(() => _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Exists(f => f.Run == run), "it ends", TimeSpan.FromMilliseconds(200));
            return _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Single(f => f.Run == run) is { Error: var error, Status: var status } ? error ?? status.ToString() : string.Empty;
        }

        const string waits = ""","await":"finished","timeout":"PT1M" """;
        (await RunAsync(null)).ShouldBe(AutomationErrors.AutomationDeleted);
        (await RunAsync(Document("b", """{"kind":"manual"}""", End))).ShouldBe(AutomationErrors.CallNotCalled);
        (await RunAsync(Document("b", """{"kind":"called","parameters":[{"name":"door","type":"string","required":true}]}""", End))).ShouldBe(AutomationErrors.CallParameters);
        var off = Called("b");
        off["enabled"] = false;
        (await RunAsync(off)).ShouldBe(AutomationErrors.StartDisabled);
        var fails = Called("b", """{ "id": "no", "type": "end", "status": "failed" }""");
        (await RunAsync(fails, waits)).ShouldBe(AutomationErrors.CallFailed);
        (await RunAsync(fails)).ShouldBe("Succeeded", "it was started, and nobody asked for more");

        // The time of the step is over: the other one goes on.
        (await RunAsync(Called("b", """{ "id": "long", "type": "wait", "duration": "PT5M" }"""), waits)).ShouldBe(AutomationErrors.StepTimedOut);
        await _s.UntilAsync(() => node.Store.Open().Count < 2, "the node has read that the first one ended");
        node.Store.Open().ShouldHaveSingleItem().Automation.Value.ShouldBe(b);

        // One after the other: a call that is not waited for is done when it has its place.
        var queue = Called("b", """{ "id": "long", "type": "wait", "duration": "PT5M" }""");
        queue["concurrency"] = JsonNode.Parse("""{"policy":"queue"}""");
        (await RunAsync(queue)).ShouldBe("Succeeded");
        node.Store.Queued().ShouldHaveSingleItem();

        H.Rights.Places[(H.Robot, AutomationPermissions.Run)] = [H.BuildingB];
        (await RunAsync(Called("b"))).ShouldBe(AutomationErrors.IdentityMissingRights);
        H.Rights.Places.Clear();

        // A circle that was not seen at the publish ends by the rule of every start.
        (await RunAsync(Called("b", Call(a, waits)), waits)).ShouldBe(AutomationErrors.CallFailed);
    }

    [Fact]
    public async Task AUT_U_164_The_next_node_waits_for_the_same_run_and_starts_none_twice()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        await PutAsync(b, Called("b", """{ "id": "long", "type": "wait", "duration": "PT2M" }"""));
        await _s.PublishAsync(d =>
        {
            d["nodes"] = JsonNode.Parse($"[{Call(b, ""","await":"finished","timeout":"PT5M" """)}]");
            d["edges"] = new JsonArray();
        }, "a", AutomationId.From(a));
        await using var first = await EngineNode.CreateAsync(_s);
        await using var second = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        var caller = _s.Request(AutomationId.From(a));
        await _s.UntilAsync(() => first.Store.Open().Count == 2, "both run");
        await first.StopAsync();
        second.WriteHistoryWithLease();
        await _s.UntilAsync(() => _s.Ended().Count == 2, "both end", TimeSpan.FromMilliseconds(500));
        _s.Ended().ShouldBe(["Succeeded", "Succeeded"]);
        _s.Bodies<StartRequestedBody>(AutomationRecords.StartRequested).Count(r => r.Automation.Value == b).ShouldBe(1);

        // Ending the one that waits does not end the other one.
        caller = _s.Request(AutomationId.From(a));
        await _s.UntilAsync(() => second.Store.Open().Count == 2, "again");
        var alice = new Caller(H.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);
        (await second.Control.CancelAsync(caller, alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => _s.Ended().Count == 3 && second.Store.Open().Count < 2, "cancelled, and the node has read it");
        second.Store.Open().ShouldHaveSingleItem().Automation.Value.ShouldBe(b);
    }

    [Fact]
    public async Task AUT_U_165_An_alarm_starts_an_automation_once_on_any_node_and_only_what_the_identity_may()
    {
        var (b, manual) = (Guid.NewGuid(), Guid.NewGuid());
        await PutAsync(b, Document("b", """{"kind":"called","parameters":[{"name":"door","type":"string","required":true}]}""", """{ "id": "done", "type": "end", "message": "{{trigger.caller}} {{trigger.alarm}}" }"""));
        await PutAsync(manual, Document("manual", """{"kind":"manual"}""", End));
        await using var node = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        using var json = System.Text.Json.JsonDocument.Parse("""{"door":"x"}""");
        var start = new AutomationStart(AutomationId.From(b), json.RootElement.Clone(), H.Robot, "alarm|1", H.Time.GetUtcNow(), "forced", AlarmId.New(), null);
        (await other.Starts(_s).StartAsync(start, Harness.Ct)).IsSuccess.ShouldBeTrue();
        (await other.Starts(_s).StartAsync(start, Harness.Ct)).IsSuccess.ShouldBeTrue();
        (await node.Starts(_s).StartAsync(start, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => _s.History.Runs.Values.Any(r => r.FinishedAt is not null), "it ran");
        _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).ShouldHaveSingleItem().Message.ShouldBe($"forced {start.Alarm!.Value.Value}");
        var row = _s.History.Runs.Values.ShouldHaveSingleItem();
        (row.Kind, row.AlarmId, row.CallerRun).ShouldBe(("called", start.Alarm!.Value.Value, null));

        async Task<string> RefusedAsync(AutomationStart what) => (await other.Starts(_s).StartAsync(what, Harness.Ct)).Error.Code.Value;
        (await RefusedAsync(start with { Automation = AutomationId.New() })).ShouldBe(AutomationErrors.AutomationNotFound);
        (await RefusedAsync(start with { Automation = AutomationId.From(manual) })).ShouldBe(AutomationErrors.CallNotCalled);
        (await RefusedAsync(start with { Parameters = null })).ShouldBe("common.validation.failed");
        H.Rights.Places[(H.Robot, AutomationPermissions.Run)] = [H.BuildingB];
        (await RefusedAsync(start with { Reason = "alarm|2" })).ShouldBe(AutomationErrors.IdentityMissingRights);
        var starts = other.Starts(_s);
        (starts.Check(AutomationId.From(manual), null, byHand: true).IsSuccess, starts.Check(AutomationId.From(b), json.RootElement, byHand: true).IsSuccess).ShouldBe((true, false));
        (starts.May(H.Robot, AutomationId.From(b)), starts.May(H.Alice, AutomationId.From(b)), starts.NeedsProof(AutomationId.From(b))).ShouldBe((false, true, false));

        // An alarm of a run of the same automation: the chain ends there.
        H.Rights.Places.Clear();
        var cause = _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Single().Start.Run;
        (await other.Starts(_s).StartAsync(start with { Reason = "alarm|3", Cause = cause }, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "refused");
        _s.Skipped().ShouldBe([AutomationErrors.StartLoop]);
    }
}
