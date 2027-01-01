using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Starts by hand, the end of runs and their history (spec AUT §6, §7.6).</summary>
public sealed class ControlTests : IDisposable
{
    private readonly EngineSite _s = new();
    private readonly Caller _alice;

    public ControlTests()
    {
        _alice = new Caller(_s.Harness.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);
    }

    public void Dispose() => _s.Dispose();

    /// <summary>An automation somebody starts with a door and a number: it opens the door and says so at its end.</summary>
    private Task<AutomationId> PublishAsync(Action<JsonObject>? change = null, AutomationId? replaces = null) => _s.PublishAsync(d =>
    {
        d["location"] = _s.Harness.BuildingA.Value.ToString();
        d["trigger"] = JsonNode.Parse("""
            {"kind":"manual","parameters":[{"name":"door","type":"string","required":true},{"name":"minutes","type":"int"},{"name":"loud","type":"bool"},{"name":"level","type":"decimal"}]}
            """);
        d["nodes"] = JsonNode.Parse("""
            [
              { "id": "check", "type": "if", "condition": "trigger.user == 'Alice'" },
              { "id": "one", "type": "command", "target": { "deviceId": "{{trigger.parameters.door}}" }, "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "completed", "timeout": "PT10M" },
              { "id": "done", "type": "end", "message": "Opened {{trigger.parameters.door}}" }
            ]
            """);
        d["edges"] = JsonNode.Parse("""[ { "from": "check", "to": "one", "branch": "then" }, { "from": "one", "to": "done" } ]""");
        change?.Invoke(d);
    }, "manual", replaces);

    private StartByHand Give(string? parameters = null, string? proof = null, string? key = null)
    {
        using var json = JsonDocument.Parse(parameters ?? $$"""{"door":"{{_s.Harness.DoorA1.Value}}"}""");
        return new StartByHand(json.RootElement.Clone(), proof, key);
    }

    private async Task<AutomationRunId> StartAsync(EngineNode node, AutomationId id, string? key = null) => (await node.Control.StartAsync(id, Give(key: key), _alice, Harness.Ct)).Value;

    private int Asked() => _s.Log.Kinds().Count(k => k == "startRequested");

    [Fact]
    public async Task AUT_U_114_A_start_by_hand_on_any_node_runs_with_its_values_and_says_who_started_it()
    {
        var id = await PublishAsync();
        await using var engine = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        engine.TakeLease();
        engine.WriteHistory();
        var run = (await other.Control.StartAsync(id, Give($$"""{"door":"{{_s.Harness.DoorB.Value}}","minutes":5,"level":1.5,"loud":null}"""), _alice, Harness.Ct)).Value;
        await _s.UntilAsync(() => _s.History.Runs.GetValueOrDefault(run.Value)?.FinishedAt is not null, "it runs on the node that has the lease");

        _s.Log.Of(LogStream.Log).ShouldNotContain(r => r.Envelope.Kind == AutomationRecords.StartRequested);
        var start = _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Single().Start;
        (start.Run, start.Chain.Count).ShouldBe((run, 0));
        start.Trigger.Where(t => t.Key != "time").ToDictionary(t => t.Key, t => t.Value).ShouldBe(new Dictionary<string, WpValue>
        {
            ["user"] = WpValue.String("Alice"),
            ["parameters.door"] = WpValue.String(_s.Harness.DoorB.Value.ToString()),
            ["parameters.minutes"] = WpValue.Int(5),
            ["parameters.level"] = WpValue.Decimal(1.5m),
        }, ignoreOrder: true);
        _s.Taken.Single().Target.ShouldBe(new CommandTargetSpec.Device(_s.Harness.DoorB));
        _s.Taken.Single().Issuer.Identity.ShouldBe(_s.Harness.Robot, "it acts as the automation, not as who started it");

        var row = _s.History.Runs[run.Value];
        (row.Status, row.Kind, row.StartedBy, row.Name, row.Version).ShouldBe((RunStage.Succeeded, "manual", _alice.User.Value, "manual", 3));
        (row.Message, row.MessageLeftOut).ShouldBe((null, true), "what somebody typed is not kept for 90 days");
        _s.History.Steps.Values.OrderBy(s => s.Number).Select(s => (s.Step, s.Branch, s.Error, s.CompletedAt is not null, s.CommandId is not null, s.Succeeded))
            .ShouldBe([("check", "then", null, true, false, null), ("one", null, null, true, true, 1)]);

        var audit = _s.Audit.Records.Single();
        (audit.Action.Value, audit.Actor.Id, audit.Actor.DisplayName, audit.Objects.Single().Id, audit.CorrelationId).ShouldBe(("automations.started", _alice.User.Value, "Alice", id.Value, run.Value));
        audit.Details!.Value.GetRawText().ShouldNotContain(_s.Harness.DoorB.Value.ToString());
    }

    [Fact]
    public async Task AUT_U_115_What_cannot_be_started_by_hand_is_refused_and_nothing_is_written()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        var id = await PublishAsync();
        var byEvent = await _s.PublishAsync();
        var off = await _s.PublishAsync(d => { d["trigger"] = JsonNode.Parse("""{"kind":"manual"}"""); d["enabled"] = false; d["nodes"]!.AsArray().RemoveAt(1); d["edges"] = new JsonArray(); }, "off");
        await node.ReloadAsync();
        async Task<string> RefusedAsync(AutomationId automation, StartByHand? start = null)
        {
            var error = (await node.Control.StartAsync(automation, start ?? Give(), _alice, Harness.Ct)).Error;
            return error.FieldErrors is { Count: > 0 } fields ? string.Join(", ", fields.Select(f => $"{f.Path} {f.Code}").Order(StringComparer.Ordinal)) : error.Code.Value;
        }

        (await RefusedAsync(AutomationId.New())).ShouldBe(AutomationErrors.AutomationNotFound);
        (await RefusedAsync(byEvent)).ShouldBe(AutomationErrors.StartNotManual);
        (await RefusedAsync(off)).ShouldBe(AutomationErrors.StartDisabled, "one that is off was published without a proof and without its rights being checked");
        (await RefusedAsync(id, Give("""{"minutes":"5","loud":1,"level":"x","other":1}"""))).ShouldBe(
            "/parameters common.value.not_allowed, /parameters/door common.value.required, /parameters/level common.value.invalid_format, /parameters/loud common.value.invalid_format, "
            + "/parameters/minutes common.value.invalid_format");
        (await RefusedAsync(id, Give("[1]"))).ShouldBe("/parameters common.value.invalid_format");
        (await RefusedAsync(id, Give($$"""{"door":"{{new string('x', GivenValues.MaxText + 1)}}"}"""))).ShouldBe("/parameters/door common.value.too_long");
        (await RefusedAsync(id, Give(key: new string('k', AutomationControl.MaxClientKey + 1)))).ShouldBe("/clientKey common.value.too_long");

        // The right counts for the place of the automation; without the right to see it, it is not there.
        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Run)] = [_s.Harness.BuildingB];
        (await RefusedAsync(id)).ShouldBe("common.forbidden");
        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.View)] = [_s.Harness.BuildingB];
        (await RefusedAsync(id)).ShouldBe(AutomationErrors.AutomationNotFound);
        _s.Log.Kinds().ShouldBeEmpty();
        _s.Audit.Records.ShouldBeEmpty();

        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Run)] = [_s.Harness.BuildingA];
        (await node.Control.StartAsync(id, Give(), _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();

        // Without the log nobody waits longer than some seconds for an answer.
        _s.Log.Down = true;
        var waiting = node.Control.StartAsync(id, Give(), _alice, Harness.Ct);
        await _s.UntilAsync(() => waiting.IsCompleted, "it is refused");
        (await waiting).Error.Code.Value.ShouldBe(PipelineErrors.LogUnavailableCode);
        _s.Log.Kinds().ShouldBe(["startRequested"]);
    }

    [Fact]
    public async Task AUT_U_116_A_start_that_can_send_a_critical_command_needs_a_proof_as_its_publish_did()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        var plain = await PublishAsync();
        var critical = await PublishAsync(d => { d["key"] = "critical"; d["nodes"]![1]!["arguments"]!["mode"] = "lockedDown"; });
        var safety = await PublishAsync(d => { d["key"] = "safety"; d["safety"] = true; });
        await node.ReloadAsync();
        _s.Proofs.Fresh.Add("proof");
        async Task<string?> StartAsync(AutomationId id, string? proof, string? key = null) =>
            (await node.Control.StartAsync(id, Give(proof: proof, key: key), _alice, Harness.Ct)) is { IsSuccess: false } refused ? refused.Error.Code.Value : null;

        (await StartAsync(critical, null)).ShouldBe("identity.stepup.required");
        (await StartAsync(safety, "old")).ShouldBe("identity.stepup.invalid");
        Asked().ShouldBe(0);
        (await StartAsync(plain, "proof")).ShouldBeNull();
        (await StartAsync(critical, "proof", "again")).ShouldBeNull("the start before did not need it");
        (await StartAsync(critical, "proof", "again")).ShouldBeNull("the same start, asked for twice because the answer was lost");
        (await StartAsync(safety, "proof")).ShouldBe("identity.stepup.invalid", "a proof is for one start");
        Asked().ShouldBe(2);
    }

    [Fact]
    public async Task AUT_U_117_A_start_the_client_asks_for_twice_runs_once_also_on_two_nodes_at_once()
    {
        var id = await PublishAsync();
        await using var a = await EngineNode.CreateAsync(_s);
        await using var b = await EngineNode.CreateAsync(_s);
        a.TakeLease();
        var runs = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => StartAsync(i % 2 == 0 ? a : b, id, "click"))));
        runs.Distinct().ShouldHaveSingleItem();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it runs");
        (await StartAsync(b, id, "click")).ShouldBe(runs[0], "also when it has ended");
        var other = await StartAsync(b, id, "another click");
        other.ShouldNotBe(runs[0]);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "the other one runs");
        _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Select(r => r.Start.Run).ShouldBe([runs[0], other]);
        _s.Audit.Records.Count.ShouldBe(2, "one per run, not per click");

        // A key is remembered as long as a start can be on its way, also by a node that starts from the snapshot.
        await a.Journal.SaveAsync(Harness.Ct);
        await using var c = await EngineNode.CreateAsync(_s);
        await c.Journal.CatchUpAsync(Harness.Ct);
        c.Store.AskedAs(_alice.User, id, "click").ShouldBe(runs[0]);
        c.Store.AskedAs(UserId.New(), id, "click").ShouldBeNull();
    }

    [Fact]
    public async Task AUT_U_118_A_start_by_hand_follows_the_rules_of_every_start_and_each_one_is_answered()
    {
        _s.Answer = null;
        var id = await PublishAsync(d => { d["concurrency"] = JsonNode.Parse("""{"policy":"skipIfRunning"}"""); d["limits"]!["maxStartAge"] = "PT1M"; });
        await using var node = await EngineNode.CreateAsync(_s);

        // Nobody runs the automations: the start waits, and is too old when somebody does.
        var late = await StartAsync(node, id);
        await node.Journal.SaveAsync(Harness.Ct);
        _s.Harness.Time.Advance(TimeSpan.FromMinutes(2));
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        next.WriteHistory();
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "it does not run late");
        _s.Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Single().Run.ShouldBe(late);

        var first = await StartAsync(next, id);
        await _s.UntilAsync(() => next.Store.Find(first)?.Sent is not null, "the first one waits for the door");
        List<AutomationRunId> more = [];
        for (var i = 0; i < AutomationEngine.SkipsInFull + 3; i++)
        {
            more.Add(await StartAsync(next, id));
        }

        // A person looks for the answer: these are never only counted.
        await _s.UntilAsync(() => more.TrueForAll(r => _s.History.Runs.GetValueOrDefault(r.Value)?.FinishedAt is not null), "every one is answered");
        more.ShouldAllBe(r => _s.History.Runs[r.Value].Status == RunStage.Skipped && _s.History.Runs[r.Value].Error == AutomationErrors.StartRunning);
        (_s.History.Runs[late.Value].Status, _s.History.Runs[late.Value].Error).ShouldBe((RunStage.Skipped, AutomationErrors.StartTooOld));
    }

    [Fact]
    public async Task AUT_U_119_Somebody_ends_a_run_that_waits_for_its_command_and_a_start_that_waits_for_the_run()
    {
        _s.Answer = null;
        var id = await PublishAsync(d => d["concurrency"] = JsonNode.Parse("""{"policy":"queue"}"""));
        await using var engine = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        engine.TakeLease();
        engine.WriteHistory();
        var run = await StartAsync(other, id);
        await _s.UntilAsync(() => engine.Store.Find(run)?.Sent is not null, "it waits for the door");
        var second = await StartAsync(other, id);
        var third = await StartAsync(other, id);
        await _s.UntilAsync(() => engine.Store.Queued().Count == 2, "two wait for it");

        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Control)] = [_s.Harness.BuildingB];
        (await other.Control.CancelAsync(run, _alice, Harness.Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Control)] = [_s.Harness.BuildingA];

        (await other.Control.CancelAsync(second, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        (await other.Control.CancelAsync(run, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
        (await other.Control.CancelAsync(run, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue("twice is no error");
        await _s.UntilAsync(() => engine.Store.Find(third)?.Sent is not null, "the third one runs");
        _s.Taken.Count.ShouldBe(2, "the run that was ended sent nothing more, the second one nothing at all");
        _s.Bodies<CancelRequestedBody>(AutomationRecords.CancelRequested).ShouldBe([new(second, _alice.User), new(run, _alice.User)]);
        await _s.UntilAsync(() => _s.History.Lines().Count(l => l == $"Cancelled {AutomationErrors.RunCancelled}") == 2, "both are in the history");
        var row = _s.History.Runs[run.Value];
        (row.CancelledBy, row.Step, _s.History.Runs[second.Value].CancelledBy, _s.History.Runs[second.Value].StartedAt).ShouldBe((_alice.User.Value, "one", _alice.User.Value, null));
        _s.History.Steps[(run.Value, 2)].Error.ShouldBe(AutomationErrors.RunCancelled);
        engine.Store.Snapshot().Cancelled.ShouldBeEmpty();
        _s.Audit.Records.Count(r => r.Action.Value == "automations.cancelled").ShouldBe(2);

        (await other.Control.CancelAsync(run, _alice, Harness.Ct)).Error.Code.Value.ShouldBe(AutomationErrors.RunNotRunning);
        (await other.Control.CancelAsync(AutomationRunId.New(), _alice, Harness.Ct)).Error.Code.Value.ShouldBe(AutomationErrors.RunNotFound);
        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Control)] = [];
        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.View)] = [];
        (await other.Control.CancelAsync(third, _alice, Harness.Ct)).Error.Code.Value.ShouldBe(AutomationErrors.RunNotFound);
    }

    [Fact]
    public async Task AUT_U_120_What_somebody_asked_for_while_no_node_ran_the_automations_is_done_by_the_next_one()
    {
        _s.Answer = null;
        var id = await PublishAsync(d => d["concurrency"] = JsonNode.Parse("""{"policy":"parallel"}"""));
        AutomationRunId run, wanted, unwanted;
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            run = await StartAsync(first, id);
            await _s.UntilAsync(() => first.Store.Find(run)?.Sent is not null, "it waits for the door");
            await first.StopAsync();
        }

        await using (var idle = await EngineNode.CreateAsync(_s))
        {
            wanted = await StartAsync(idle, id);
            unwanted = await StartAsync(idle, id);
            (await idle.Control.CancelAsync(run, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();
            (await idle.Control.CancelAsync(unwanted, _alice, Harness.Ct)).IsSuccess.ShouldBeTrue();

            // The log is so old that only the snapshot has it.
            await idle.Journal.SaveAsync(Harness.Ct);
        }

        _s.Log.DropAll(LogStream.Aut);
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1 && _s.Skipped().Count == 1 && next.Store.Find(wanted)?.Sent is not null && next.Store.Open().Count < 2,
            "the next node does all of it");
        _s.Ended().ShouldBe([$"Cancelled {AutomationErrors.RunCancelled}"]);
        _s.Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Single().ShouldSatisfyAllConditions(b => b.Run.ShouldBe(unwanted), b => b.Reason.ShouldBe(AutomationErrors.RunCancelled));
        next.Store.Open().ShouldHaveSingleItem().Id.ShouldBe(wanted);
    }

    [Fact]
    public async Task AUT_U_121_The_history_has_every_run_once_however_often_the_log_is_read()
    {
        var id = await _s.PublishAsync(d => d["concurrency"] = JsonNode.Parse("""{"policy":"queue"}"""));
        var failing = await _s.PublishAsync(d => { d["key"] = "failing"; d["nodes"]!.AsArray().RemoveAt(0); d["edges"] = new JsonArray(); }, "failing");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var good = _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it ends");
        _s.Answer = CommandRecordKinds.TimedOut;
        var bad = _s.Request(failing);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it fails");
        for (var i = 0; i < AutomationEngine.SkipsInFull + 5; i++)
        {
            _s.Request(id, at: _s.Harness.Time.GetUtcNow().AddMinutes(-16));
        }

        await _s.PassAsync(TimeSpan.FromSeconds(62));
        await _s.UntilAsync(() => _s.Skipped().Count == AutomationEngine.SkipsInFull + 1, "the last ones are counted");

        // The database was away all this time: nothing is lost, the engine did not wait for it.
        _s.History.Down = true;
        node.WriteHistory();
        await _s.UntilAsync(() => node.Logs.WithEventId(2914).Any(), "the database does not answer");
        _s.History.Down = false;
        await _s.UntilAsync(() => _s.History.Runs.Count == 2 + AutomationEngine.SkipsInFull + 1, "all are there", TimeSpan.FromMilliseconds(200));
        var lines = _s.History.Lines();
        lines.Count(l => l == $"Skipped {AutomationErrors.StartTooOld}").ShouldBe(AutomationEngine.SkipsInFull);
        lines.ShouldContain($"Skipped {AutomationErrors.StartTooOld} x5");
        var row = _s.History.Runs[good.Value];
        (row.Status, row.Kind, row.DeviceId, row.StartedBy).ShouldBe((RunStage.Succeeded, "property", _s.Harness.DoorA1.Value, null));
        _s.History.Steps.Values.Where(s => s.RunId == good.Value).OrderBy(s => s.Number).Select(s => (s.Step, s.CommandGroup, s.Succeeded, s.Failed)).ShouldBe([("all", true, 2, 0), ("one", false, 1, 0)]);
        (_s.History.Runs[bad.Value].Status, _s.History.Runs[bad.Value].Step, _s.History.Steps[(bad.Value, 1)].Error)
            .ShouldBe((RunStage.Failed, "one", _s.History.Runs[bad.Value].Error));

        // Another log takes the place, with the old records in it, as from a backup.
        var before = JsonSerializer.Serialize(_s.History.Runs.Values.OrderBy(r => r.Id)) + JsonSerializer.Serialize(_s.History.Steps.Values);
        await node.StopAsync();
        _s.Log.Replace(LogStream.Aut, keep: _s.Log.Of(LogStream.Aut).Count);
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        next.WriteHistory();
        await _s.UntilAsync(() => _s.History.Position.Generation == 1, "the new log is read");
        (JsonSerializer.Serialize(_s.History.Runs.Values.OrderBy(r => r.Id)) + JsonSerializer.Serialize(_s.History.Steps.Values)).ShouldBe(before);
    }

    [Fact]
    public async Task AUT_U_122_A_run_whose_end_was_lost_is_ended_in_the_history_and_old_ones_go()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync(d => d["limits"]!["maxDuration"] = "PT2H");
        await using var node = await EngineNode.CreateAsync(_s, new AutomationsOptions(HistoryDays: 30));
        node.TakeLease();
        node.WriteHistory();
        var alive = _s.Request(id);
        await _s.UntilAsync(() => _s.History.Runs.Count == 1, "it is there");
        var lost = Guid.CreateVersion7();
        _s.History.Runs[lost] = new RunRow { Id = lost, AutomationId = id.Value, Status = RunStage.Running, RequestedAt = _s.Harness.Time.GetUtcNow() };
        await node.TidyAsync();
        _s.History.Runs[lost].FinishedAt.ShouldBeNull("its end can still be on its way");

        // Only a node that has written everything it knows can tell that an end is lost.
        await _s.UntilAsync(() => node.Store.Find(alive)?.Sent is not null && _s.History.Position.Position == node.Store.Position, "all is written");
        await node.StopAsync();
        _s.Harness.Time.Advance(RunHistoryWriter.LostAfter + TimeSpan.FromMinutes(1));
        await node.TidyAsync();
        (_s.History.Runs[lost].Status, _s.History.Runs[lost].Error).ShouldBe((RunStage.Failed, AutomationErrors.RunInterrupted));
        _s.History.Runs[alive.Value].FinishedAt.ShouldBeNull("the run is known");

        _s.Harness.Time.Advance(TimeSpan.FromDays(31));
        await node.TidyAsync();
        _s.History.Runs.Keys.ToList().ShouldBe([alive.Value], "what has not ended stays");
    }

    [Theory]
    [InlineData("{{trigger.payload.holder}} at the door", true)]
    [InlineData("{{vars.note}}", true)]
    [InlineData("Door {{trigger.device}}", false)]
    public void AUT_U_123_A_message_that_can_hold_personal_data_is_marked(string message, bool personal)
    {
        var document = _s.Harness.Document(d =>
        {
            d["nodes"] = new JsonArray(new JsonObject { ["id"] = "end", ["type"] = "end", ["message"] = message.Replace("payload.holder", "event", StringComparison.Ordinal) });
            d["edges"] = new JsonArray();
        });
        var compiled = _s.Harness.Compile(document).Compiled!;
        if (message.Contains("payload", StringComparison.Ordinal))
        {
            var end = (Internal.Document.Step.End)compiled.Automation.Steps.Single();
            compiled = compiled with { Automation = compiled.Automation with { Steps = [end with { Message = Internal.Document.TextTemplate.Parse(message) }] } };
        }

        var run = new RunState(AutomationRunId.New(), compiled.Automation.Id, 1, [], DateTimeOffset.UnixEpoch,
            new Dictionary<string, WpValue> { ["device"] = WpValue.String("d"), ["payload.holder"] = WpValue.String("Jo") },
            new Dictionary<string, WpValue> { ["note"] = WpValue.String("Jo") }, new Dictionary<string, WpValue>(), RunState.At("end"));
        var context = new FlowContext(DateTimeOffset.UnixEpoch, SiteTimeZone.FromIana("UTC").Value, RunLogic.Objects(run), (_, _) => false);
        ((RunEvent.Finished)((RunMove.Happens)RunLogic.Next(compiled, run, context).Single()).Event).Personal.ShouldBe(personal);
    }

    [Fact]
    public async Task AUT_U_133_A_run_is_found_at_once_after_its_start_also_when_it_did_not_run_and_the_database_is_behind()
    {
        _s.Answer = null;
        var id = await PublishAsync(d => d["concurrency"] = JsonNode.Parse("""{"policy":"skipIfRunning"}"""));
        await using var engine = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        engine.TakeLease();
        var first = await StartAsync(engine, id);
        (await other.Control.FindAsync(first, Harness.Ct))!.Value.Run.AutomationId.ShouldBe(id.Value, "on another node, before the database has it");
        await _s.UntilAsync(() => engine.Store.Find(first)?.Sent is not null, "it runs");
        var second = await StartAsync(engine, id);
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "the second one does not run");

        var asked = other.Control.FindAsync(second, Harness.Ct);
        await _s.PassAsync(TimeSpan.FromSeconds(1));
        asked.IsCompleted.ShouldBeFalse("its row is on the way");
        engine.WriteHistory();
        await _s.UntilAsync(() => asked.IsCompleted, "the row is there");
        (await asked)!.Value.Run.Status.ShouldBe(RunStage.Skipped);
        (await other.Control.FindAsync(AutomationRunId.New(), Harness.Ct)).ShouldBeNull();
    }
}
