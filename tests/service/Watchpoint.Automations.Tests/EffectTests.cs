using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Steps on alarms, messages, and the alarm of a failed run (spec AUT §7.7).</summary>
public sealed class EffectTests : IDisposable
{
    private const string Raise = """{"id":"raise","type":"raiseAlarm","text":"Gate {{vars.word}}","priority":250,"deviceId":"{{trigger.device}}"}""";
    private const string More = """{"id":"more","type":"updateAlarm","alarm":"{{steps.raise.alarm}}","priority":10,"comment":"it is {{vars.word}}"}""";
    private const string Say = """{"id":"say","type":"comment","alarm":"{{steps.raise.alarm}}","text":"still open"}""";
    private const string Shut = """{"id":"shut","type":"closeAlarm","alarm":"{{steps.raise.alarm}}","report":"over"}""";
    private static readonly Guid _guard = Guid.NewGuid();
    private readonly EngineSite _s = new();
    private AutomationId? _first;

    private Harness H => _s.Harness;

    public void Dispose() => _s.Dispose();

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static string Message(string more = "") =>
        $$$"""{"id":"tell","type":"notify","recipients":{"users":["{{{_guard}}}"]},"subject":"Gate","text":"{{trigger.device}} is open"{{{more}}}}""";

    private static void Flow(JsonObject d, string nodes, string edges = "")
    {
        d["variables"] = JsonNode.Parse("""[{"name":"word","type":"string","initial":"open"}]""");
        d["nodes"] = JsonNode.Parse($"[{nodes}]");
        d["edges"] = JsonNode.Parse($"[{edges}]");
    }

    private Task<AutomationId> PublishAsync(string nodes, string edges = "", Action<JsonObject>? change = null) => _s.PublishAsync(d =>
    {
        Flow(d, nodes, edges);
        change?.Invoke(d);
    });

    private async Task<string> EndAsync(string because)
    {
        await _s.UntilAsync(() => _s.Ended().Count > 0, because);
        return _s.Ended()[^1];
    }

    [Fact]
    public void AUT_U_138_Steps_on_alarms_and_messages_are_read_and_what_is_wrong_is_named()
    {
        IEnumerable<string> Problems(string nodes, string edges = "") => H.Compile(H.Document(d => Flow(d, nodes, edges))).Problems.Lines();

        Problems($"{Raise},{More},{Say},{Shut},{Message(""","channels":["sms","push"],"priority":"high" """)}",
            """{"from":"raise","to":"more"},{"from":"more","to":"say"},{"from":"say","to":"shut"},{"from":"shut","to":"tell"}""").ShouldBeEmpty();

        // The alarm of a step is known after it, not before.
        Problems($"{Say},{Raise}", """{"from":"say","to":"raise"}""").ShouldBe(["aut.placeholder.unknown /nodes/0/alarm"]);
        Problems("""{"id":"a","type":"raiseAlarm","text":"x"}""").ShouldBe(["common.value.required /nodes/0/priority"]);
        Problems("""{"id":"a","type":"raiseAlarm","text":"x","priority":1001}""").ShouldBe(["common.value.out_of_range /nodes/0/priority"]);
        Problems("""{"id":"a","type":"raiseAlarm","text":"{{vars.nothing}}","priority":1}""").ShouldBe(["aut.placeholder.unknown /nodes/0/text"]);
        Problems($$"""{"id":"a","type":"raiseAlarm","text":"x","priority":1,"deviceId":"{{Guid.NewGuid()}}"}""").ShouldBe(["aut.target.not_published /nodes/0/deviceId"]);
        Problems("""{"id":"a","type":"updateAlarm","alarm":"{{trigger.device}}"}""").ShouldBe(["common.value.required /nodes/0/priority"]);
        Problems("""{"id":"a","type":"comment","alarm":"the last one","text":"{{vars.nothing}}"}""").ShouldBe(["common.value.invalid_format /nodes/0/alarm"]);
        Problems("""{"id":"a","type":"comment","alarm":"{{trigger.device}}","text":"{{vars.nothing}}"}""").ShouldBe(["aut.placeholder.unknown /nodes/0/text"]);
        Problems("""{"id":"a","type":"notify","recipients":{},"subject":"x","text":"y"}""").ShouldBe(["common.value.required /nodes/0/recipients"]);
        Problems("""{"id":"a","type":"notify","recipients":{"addresses":["a@example.com"]},"subject":"x","text":"y"}""")
            .ShouldBe(["common.value.not_allowed /nodes/0/recipients/addresses", "common.value.required /nodes/0/recipients"], ignoreOrder: true);
    }

    [Fact]
    public async Task AUT_U_139_The_identity_needs_the_rights_of_the_step_when_it_is_published()
    {
        async Task<string[]> MissingAsync(string nodes, string edges = "") =>
            [.. (await H.ValidateAsync(H.Document(d => Flow(d, nodes, edges)))).Select(p => $"{p.Severity} {p.Path} {p.Args.GetValueOrDefault("permission")}")];

        const string Close = $"{Raise},{Shut}";
        const string Then = """{"from":"raise","to":"shut"}""";
        (await MissingAsync(Close, Then)).ShouldBeEmpty();
        H.Rights.Denied.Add((H.Robot, "alarms.acknowledge", null));
        H.Rights.Denied.Add((H.Robot, "alarms.close", null));
        (await MissingAsync(Close, Then)).ShouldBe(["Error /nodes/1 alarms.acknowledge", "Error /nodes/1 alarms.close"]);

        // Another priority needs one of two rights: which one is known in a run only.
        const string Changes = $"{Raise},{More}";
        const string ThenMore = """{"from":"raise","to":"more"}""";
        (await MissingAsync(Changes, ThenMore)).ShouldBe(["Error /nodes/1 alarms.acknowledge", "Error /nodes/1 alarms.close"]);
        H.Rights.Denied.Remove((H.Robot, "alarms.close", null));
        (await MissingAsync(Changes, ThenMore)).ShouldBe(["Warning /nodes/1 alarms.acknowledge"]);

        // One of the doors that can start it: known in a run only.
        H.Rights.Denied.Add((H.Robot, "alarms.view", H.DoorA1));
        (await MissingAsync(Raise)).ShouldBe(["Warning /nodes/0 alarms.view"]);

        // The priority of the alarm is within what the identity may see.
        H.Rights.Denied.Clear();
        H.Rights.Constraints[H.DoorA1] = new GrantConstraints(Priorities: new PriorityRange(300, 1000));
        (await MissingAsync(Raise.Replace("{{trigger.device}}", H.DoorA1.Value.ToString(), StringComparison.Ordinal))).ShouldBe(["Error /nodes/0 "]);

        // An alarm without a device belongs to the whole site.
        H.Rights.Places[(H.Robot, "alarms.view")] = [H.BuildingA];
        (await MissingAsync("""{"id":"a","type":"raiseAlarm","text":"x","priority":500}""")).ShouldBe(["Error /nodes/0 alarms.view"]);
    }

    [Fact]
    public async Task AUT_U_140_A_run_raises_an_alarm_works_on_it_and_tells_somebody()
    {
        var id = await PublishAsync($"{Raise},{More},{Shut},{Message(""","channels":["sms"],"priority":"critical" """)}",
            """{"from":"raise","to":"more"},{"from":"more","to":"shut"},{"from":"shut","to":"tell"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(id);

        (await EndAsync("it runs to its end")).ShouldBe("Succeeded");
        var raised = _s.Effects.Done[0].ShouldBeOfType<AlarmToRaise>();
        (raised.Automation, raised.Run, raised.Text, raised.Priority, raised.Device, raised.Identity).ShouldBe((id, run, "Gate open", 250, H.DoorA1, H.Robot));
        _s.Effects.Done.Skip(1).Take(3).Cast<AlarmToChange>().Select(c => (c.Alarm, c.Kind, c.Priority, c.Text, c.Identity))
            .ShouldBe([(raised.Id, AlarmChangeKind.Priority, 10, null, H.Robot), (raised.Id, AlarmChangeKind.Comment, null, "it is open", H.Robot), (raised.Id, AlarmChangeKind.Close, null, "over", H.Robot)]);
        var message = _s.Effects.Done[4].ShouldBeOfType<MessageToSend>();
        (message.Subject, message.Text, message.Priority, message.To.Users.Single(), message.Channels!.Single()).ShouldBe(("Gate", $"{H.DoorA1.Value} is open", MessagePriority.Critical, _guard, MessageChannel.Sms));
        _s.Effects.Asked.Distinct().Count().ShouldBe(5, "each request has its own id");
    }

    [Fact]
    public async Task AUT_U_141_What_was_not_answered_is_asked_again_with_the_same_id_also_by_the_next_node()
    {
        var id = await PublishAsync($"{Raise},{Message()}", """{"from":"raise","to":"tell"}""");
        _s.Effects.LosesAnswers = true;
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Effects.Asked.Count >= 2, "it asks again", TimeSpan.FromMilliseconds(100));
        await first.StopAsync();
        _s.Ended().ShouldBeEmpty();
        _s.Effects.Asked.Distinct().ShouldHaveSingleItem();

        var asked = _s.Effects.Asked.Count;
        _s.Effects.LosesAnswers = false;
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        (await EndAsync("the next node goes on")).ShouldBe("Succeeded");
        _s.Effects.Asked[asked].ShouldBe(_s.Effects.Asked[0]);
        _s.Effects.Done.Count.ShouldBe(2, "one alarm and one message");
    }

    [Fact]
    public async Task AUT_U_142_A_step_that_gets_no_answer_or_a_refusal_fails_with_the_reason()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        async Task<string> RunAsync(string nodes)
        {
            var before = _s.Ended().Count;
            var id = await PublishAsync(nodes);
            await node.ReloadAsync();
            _s.Request(id);
            await _s.UntilAsync(() => _s.Ended().Count > before, "it ends", TimeSpan.FromMilliseconds(200));
            return _s.Ended()[^1];
        }

        _s.Effects.LosesAnswers = true;
        (await RunAsync(Message())).ShouldBe("Failed aut.step.effect_unknown");

        // It was not done, and that is certain: the reason is given.
        _s.Effects.LosesAnswers = false;
        _s.Effects.Refuses = _ => PipelineErrors.OperationNotTaken();
        (await RunAsync(Message())).ShouldBe("Failed " + PipelineErrors.OperationNotTakenCode);
        _s.Effects.Refuses = _ => Error.Forbidden("alarms.forbidden");
        var asked = _s.Effects.Asked.Count;
        (await RunAsync(Raise)).ShouldBe("Failed alarms.forbidden");
        _s.Effects.Asked.Count.ShouldBe(asked + 1, "a refusal is not asked again");
        (await RunAsync(Raise.Replace("\"priority\"", "\"onFailure\":\"continue\",\"priority\"", StringComparison.Ordinal))).ShouldBe("Succeeded");

        // Not found: another node may show it in a moment.
        var tries = 0;
        _s.Effects.Refuses = _ => ++tries < 4 ? Error.NotFound("alarms.not_found") : null;
        (await RunAsync($$"""{"id":"say","type":"comment","alarm":"{{Guid.NewGuid()}}","text":"x"}""")).ShouldBe("Succeeded");
        _s.Effects.Refuses = _ => Error.NotFound("alarms.not_found");
        (await RunAsync($$"""{"id":"say","type":"comment","alarm":"{{Guid.NewGuid()}}","text":"x"}""")).ShouldBe("Failed alarms.not_found");

        // Nothing is asked for that makes no sense.
        asked = _s.Effects.Asked.Count;
        (await RunAsync("""{"id":"say","type":"comment","alarm":"{{vars.word}}","text":"x"}""")).ShouldBe("Failed aut.step.target_invalid");
        (await RunAsync("""{"id":"clear","type":"raiseAlarm","text":"{{trigger.event}}","priority":5}""")).ShouldBe("Failed aut.step.text_empty");
        _s.Effects.Asked.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task AUT_U_235_A_run_goes_on_without_an_alarm_that_waits_for_the_log_and_the_alarm_comes_late()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();

        // Ten minutes, and each of the three answers that say so. The run ends after 30 s.
        string[] away = [PipelineErrors.OperationNotConfirmedCode, PipelineErrors.OperationNotTakenCode, PipelineErrors.OperationNotYetCode];
        var asked = 0;
        _s.Effects.Refuses = _ => Error.Create(ErrorKind.Unavailable, away[asked++ % away.Length]);
        var from = H.Time.GetUtcNow();
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on without the alarm", TimeSpan.FromSeconds(1));
        (H.Time.GetUtcNow() - from).ShouldBeLessThan(TimeSpan.FromMinutes(1));
        await _s.UntilAsync(() => H.Time.GetUtcNow() - from > TimeSpan.FromMinutes(10), "the log is away", TimeSpan.FromSeconds(1));
        _s.Effects.Done.ShouldBeEmpty();
        _s.Effects.Refuses = _ => null;
        await _s.UntilAsync(() => Logged(node, 2934) == 1, "the log is back", TimeSpan.FromSeconds(1));
        _s.Effects.Done.ShouldHaveSingleItem().ShouldBeOfType<AlarmToRaise>();
        _s.Effects.Asked.Distinct().ShouldHaveSingleItem("always the same id");

        // The alarm of a failed run as well.
        _s.Effects.Refuses = e => e is MessageToSend ? Error.Forbidden("test.refused") : PipelineErrors.OperationNotConfirmed();
        await StartAsync(node, Message(), d => d["failurePolicy"] = "stopAndAlarm");
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it ends without the alarm", TimeSpan.FromSeconds(1));
        _s.Effects.Done.Count.ShouldBe(1);
        _s.Effects.Refuses = _ => null;
        await _s.UntilAsync(() => Logged(node, 2934) == 2, "the log is back", TimeSpan.FromSeconds(1));
        _s.Effects.Done.OfType<AlarmToRaise>().Count().ShouldBe(2);

        // What fails at the owner of the partition is not asked for without an end.
        _s.Effects.Refuses = _ => PipelineErrors.OperationFailed();
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 3, "it gives up", TimeSpan.FromSeconds(1));
        _s.Ended()[^1].ShouldBe("Failed aut.step.effect_unknown");
        var until = _s.Effects.Asked.Count;
        await _s.PassAsync(TimeSpan.FromSeconds(10));
        _s.Effects.Asked.Count.ShouldBe(until);
    }

    [Fact]
    public async Task AUT_U_236_A_late_alarm_is_not_raised_for_a_cancelled_run_and_one_that_falls_out_is_logged()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.MaxLateAlarms = 1;
        node.TakeLease();
        _s.Effects.Refuses = _ => PipelineErrors.OperationNotConfirmed();
        const string Waits = """{"id":"wait","type":"wait","duration":"PT5M"}""";
        const string Then = """{"from":"raise","to":"wait"}""";
        var run = await StartAsync(node, $"{Raise},{Waits}", d => d["failurePolicy"] = "continue", Then);
        await _s.UntilAsync(() => node.Store.Find(run)?.Strands.Values.Any(s => s.Current?.Number == 2) == true, "the next step runs", TimeSpan.FromSeconds(1));

        // No room for a second one.
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it ends without the alarm", TimeSpan.FromSeconds(1));
        Reasons().ShouldBe(["too many wait"]);

        var guard = new Caller(H.Users.Add("Guard", UserKind.Person), SessionId.New(), ClientKind.Web);
        (await node.Control.CancelAsync(run, guard, Harness.Ct)).IsSuccess.ShouldBeTrue();
        await _s.UntilAsync(() => Logged(node, 2933) == 2, "it is not asked for any more", TimeSpan.FromSeconds(1));
        Reasons().ShouldBe(["too many wait", "the run was cancelled"]);

        // The place is free again. What still waits when the engine stops is named: nobody asks for it any more.
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 3, "it ends without the alarm", TimeSpan.FromSeconds(1));
        Logged(node, 2933).ShouldBe(2);
        await node.StopAsync();
        Reasons().ShouldBe(["too many wait", "the run was cancelled", "the engine stopped"]);
        _s.Effects.Done.ShouldBeEmpty();

        string[] Reasons() => [.. node.Logs.Entries.Where(e => e.EventId == 2933).Select(e => (string)e.Properties["Reason"]!)];
    }

    [Theory]
    [InlineData("log")]
    [InlineData("partition")]
    [InlineData("database")]
    public async Task AUT_U_237_An_alarm_is_asked_for_beside_its_run_also_when_what_does_not_answer_throws(string away)
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Effects.Refuses = _ => throw (away switch
        {
            "log" => new PipelineException(PipelineErrors.LogUnavailable("test")),
            "partition" => new PipelineException(PipelineErrors.PartitionNotOwned(1)),
            _ => new TestDbException(),
        });
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on without the alarm", TimeSpan.FromSeconds(1));
        _s.Ended()[^1].ShouldBe("Failed aut.step.effect_unknown");
        _s.Effects.Refuses = _ => null;
        await _s.UntilAsync(() => Logged(node, 2934) == 1, "it is there again", TimeSpan.FromSeconds(1));
        _s.Effects.Done.ShouldHaveSingleItem().ShouldBeOfType<AlarmToRaise>();
    }

    [Fact]
    public async Task AUT_U_238_What_never_changes_is_not_asked_for_again()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();

        // In the step.
        _s.Effects.Refuses = _ => throw new PipelineException(PipelineErrors.RecordTooLarge(Guid.NewGuid(), 2, 1));
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it is refused");
        _s.Ended()[^1].ShouldBe("Failed pipeline.record.too_large");
        _s.Effects.Asked.Count.ShouldBe(1);

        // Beside the run.
        _s.Effects.Refuses = _ => throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        await StartAsync(node, Raise);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it goes on without the alarm", TimeSpan.FromSeconds(1));
        _s.Effects.Refuses = _ => throw new PipelineException(PipelineErrors.RecordTooLarge(Guid.NewGuid(), 2, 1));
        await _s.UntilAsync(() => Logged(node, 2933) == 1, "it is refused", TimeSpan.FromSeconds(1));
        var asked = _s.Effects.Asked.Count;
        await _s.PassAsync(TimeSpan.FromSeconds(10));
        _s.Effects.Asked.Count.ShouldBe(asked);
    }

    private sealed class TestDbException : System.Data.Common.DbException;

    private static int Logged(EngineNode node, int id) => node.Logs.Entries.Count(e => e.EventId == id);

    private async Task<AutomationRunId> StartAsync(EngineNode node, string nodes, Action<JsonObject>? change = null, string edges = "")
    {
        var id = await PublishAsync(nodes, edges, change);
        await node.ReloadAsync();
        return _s.Request(id);
    }

    [Fact]
    public async Task AUT_U_055_Failure_policies_stop_continue_and_stop_with_an_alarm()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        const string Late = """{"id":"end","type":"end","status":"succeeded"}""";
        async Task<string> RunAsync(string policy, string nodes, string edges = "", Action<JsonObject>? change = null)
        {
            var before = _s.Ended().Count;
            var id = await PublishAsync(nodes, edges, d =>
            {
                d["failurePolicy"] = policy;
                change?.Invoke(d);
            });
            await node.ReloadAsync();
            _s.Request(id);
            await _s.UntilAsync(() => _s.Ended().Count > before, "it ends", TimeSpan.FromMilliseconds(200));
            return _s.Ended()[^1];
        }

        _s.Effects.Refuses = e => e is MessageToSend ? Error.Forbidden("test.refused") : null;
        (await RunAsync("stop", $"{Message()},{Late}", """{"from":"tell","to":"end"}""")).ShouldBe("Failed test.refused");
        (await RunAsync("continue", $"{Message()},{Late}", """{"from":"tell","to":"end"}""")).ShouldBe("Succeeded");
        _s.Effects.Done.ShouldBeEmpty();

        (await RunAsync("stopAndAlarm", $"{Message()},{Late}", """{"from":"tell","to":"end"}""")).ShouldBe("Failed test.refused");
        var alarm = _s.Effects.Done.ShouldHaveSingleItem().ShouldBeOfType<AlarmToRaise>();
        (alarm.Text, alarm.Priority, alarm.Device, alarm.Identity, alarm.Error).ShouldBe(("doors", 300, null, null, "test.refused"));

        // A run that took too long did not do what it should either; one that is safety shouts louder.
        (await RunAsync("stopAndAlarm", """{"id":"w","type":"waitUntil","condition":"false","timeout":"PT5M"}""", change: d => (d["limits"]!["maxDuration"], d["safety"]) = ("PT10S", true)))
            .ShouldBe("TimedOut aut.limits.exceeded");
        _s.Effects.Done[^1].ShouldBeOfType<AlarmToRaise>().Priority.ShouldBe(100);

        // Without the alarm the run ends all the same, and the log says it.
        _s.Effects.Refuses = _ => PipelineErrors.OperationNotTaken();
        (await RunAsync("stopAndAlarm", Message())).ShouldBe("Failed " + PipelineErrors.OperationNotTakenCode);
        node.Logs.Entries.Count(e => e.EventId == 2916).ShouldBe(1);
    }

    [Fact]
    public async Task AUT_U_143_The_alarm_of_a_failed_run_is_raised_before_the_run_ends_and_once_over_a_takeover()
    {
        var id = await PublishAsync("""{"id":"bad","type":"end","status":"failed"}""", change: d => d["failurePolicy"] = "stopAndAlarm");
        _s.Effects.LosesAnswers = true;
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Effects.Done.Count == 1, "the alarm is raised");
        _s.Ended().ShouldBeEmpty();
        await first.StopAsync();

        _s.Effects.LosesAnswers = false;
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        (await EndAsync("the next node ends it")).ShouldBe("Failed aut.flow.failed");
        _s.Effects.Done.ShouldHaveSingleItem();
        _s.Effects.Asked.Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AUT_U_144_An_automation_that_raises_too_many_alarms_counts_the_others_in_its_last_one()
    {
        static string Flood(int count, string more = "") => $$"""{"id":"flood","type":"repeat","count":{{count}},"body":{"nodes":[{{Raise}}{{more}}]} }""";
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        async Task<List<AlarmToRaise>> RunAsync(string nodes, string edges = "")
        {
            var (ended, done) = (_s.Ended().Count, _s.Effects.Done.Count);
            _s.Request(_first is { } id ? await _s.PublishAsync(d => Flow(d, nodes, edges), replaces: id) : (_first = await PublishAsync(nodes, edges)).Value);
            await node.ReloadAsync();
            await _s.UntilAsync(() => _s.Ended().Count > ended, "it ends");
            _s.Ended()[^1].ShouldBe("Succeeded");
            return [.. _s.Effects.Done.Skip(done).Cast<AlarmToRaise>()];
        }

        var alarms = await RunAsync(Flood(25));
        alarms.Count.ShouldBe(25);
        alarms.Take(20).ShouldAllBe(a => a.CountedIn == null);
        alarms.Skip(20).ShouldAllBe(a => a.CountedIn == alarms[19].Id && a.CountedInDevice == H.DoorA1);
        node.Logs.WithEventId(2917).ShouldHaveSingleItem();

        // A more urgent one is not hidden in one that is less so.
        (await RunAsync("""{"id":"fire","type":"raiseAlarm","text":"Fire","priority":1}""")).ShouldHaveSingleItem().CountedIn.ShouldBeNull();
        (await RunAsync(Raise)).ShouldHaveSingleItem().CountedIn.ShouldBe(_s.Effects.Done.Cast<AlarmToRaise>().Single(a => a.Priority == 1).Id);

        // A minute later it raises again.
        await _s.PassAsync(TimeSpan.FromSeconds(61));
        (await RunAsync(Raise)).ShouldHaveSingleItem().CountedIn.ShouldBeNull();
    }
}
