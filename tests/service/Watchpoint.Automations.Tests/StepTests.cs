using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Control;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Runs that wait, do several things at once or are held, with takeovers by another node (spec AUT §7).</summary>
public sealed class StepTests : IDisposable
{
    private readonly EngineSite _s = new();
    private readonly Caller _alice;

    public StepTests()
    {
        _alice = new Caller(_s.Harness.Users.Add("Alice", UserKind.Person), SessionId.New(), ClientKind.Web);
    }

    public void Dispose() => _s.Dispose();

    private static string Open(string id, string mode = "unlocked") =>
        $$$"""{"id":"{{{id}}}","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"{{{mode}}}"},"timeout":"PT10M"}""";

    private Task<AutomationId> PublishAsync(string nodes, string edges = "", Action<JsonObject>? change = null, string key = "steps") => _s.PublishAsync(d =>
    {
        d["location"] = _s.Harness.BuildingA.Value.ToString();
        d["nodes"] = JsonNode.Parse($"[{nodes}]");
        d["edges"] = JsonNode.Parse($"[{edges}]");
        d["limits"]!["maxStartAge"] = "PT5M";
        change?.Invoke(d);
    }, key);

    private static RunState? Run(EngineNode node, AutomationRunId run) => node.Store.Find(run);

    [Fact]
    public async Task AUT_U_128_Ways_that_run_at_the_same_time_go_on_on_the_next_node_and_every_command_is_sent_once()
    {
        _s.Answer = null;
        var id = await PublishAsync($$$"""
            {"id":"both","type":"parallel","join":"all","branches":[
              {"name":"a","nodes":[{{{Open("left")}}},{{{Open("right")}}}],"edges":[{"from":"left","to":"right"}]},
              {"name":"b","nodes":[{{{Open("other")}}}]},
              {"name":"c","nodes":[{"id":"pause","type":"wait","duration":"PT4M"}]}]},
            {{{Open("last")}}}
            """, """{"from":"both","to":"last"}""");
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(first, run)?.Strands.Values.Count(x => x.Sent is not null) == 2, "two commands wait at the same time");
        await first.StopAsync();

        await using var second = await EngineNode.CreateAsync(_s);
        second.WriteHistoryWithLease();
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        _s.Taken.Count.ShouldBe(2);
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Taken.Count == 3, "the first way goes on");
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the wait ends at its time", TimeSpan.FromSeconds(1));
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Taken.Select(t => t.ClientCommandId).Distinct().Count().ShouldBe(4);
        var records = _s.Log.Of(LogStream.Aut).Where(r => r.Envelope.Corr.AutomationRun == run).ToList();
        (records[^1].Envelope.Ts - records[0].Envelope.Ts).ShouldBeInRange(TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(4.2), "the takeover does not begin the wait again");

        await _s.UntilAsync(() => _s.History.Runs.GetValueOrDefault(run.Value)?.FinishedAt is not null, "it is in the history");
        _s.History.Steps.Values.OrderBy(x => x.Number).Select(x => (x.Step, x.Error, x.CompletedAt is not null))
            .ShouldBe([("both", null, true), ("left", null, true), ("other", null, true), ("pause", null, true), ("right", null, true), ("last", null, true)], ignoreOrder: true);
    }

    [Fact]
    public async Task AUT_U_129_The_first_way_ends_the_others_and_a_failure_that_is_caught_is_in_the_history()
    {
        _s.Answer = null;
        var id = await PublishAsync($$$"""
            {"id":"any","type":"parallel","join":"any","branches":[{"name":"a","nodes":[{{{Open("slow")}}},{{{Open("never")}}}],"edges":[{"from":"slow","to":"never"}]},
              {"name":"b","nodes":[{"id":"pause","type":"wait","duration":"PT5S"}]}]},
            {"id":"safe","type":"try","body":{"nodes":[{{{Open("fails")}}}]}},
            {"id":"end","type":"end","message":"@@F@@ failed"}
            """.Replace("@@F@@", "{{steps.fails.failed}}", StringComparison.Ordinal), """{"from":"any","to":"safe"},{"from":"safe","to":"end","branch":"failed"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => _s.Taken.Count == 2, "the second step began without an answer to the first command");
        _s.AnswerAll(CommandRecordKinds.TimedOut);
        await _s.UntilAsync(() => _s.History.Runs.GetValueOrDefault(run.Value)?.FinishedAt is not null, "it ends");

        (_s.History.Runs[run.Value].Status, _s.History.Runs[run.Value].Message, _s.Taken.Count).ShouldBe((RunStage.Succeeded, "1 failed", 2));
        var steps = _s.History.Steps.Values.ToDictionary(x => x.Step);
        (steps["slow"].Error, steps["fails"].Error, steps["fails"].Failed, steps["safe"].Branch, steps["safe"].Error, steps["any"].Error)
            .ShouldBe((AutomationErrors.StepStopped, AutomationErrors.StepTimedOut, 1, "failed", AutomationErrors.StepTimedOut, null));
        steps.Values.ShouldAllBe(x => x.CompletedAt != null);
    }

    [Fact]
    public async Task AUT_U_057_Maintenance_lets_the_step_end_holds_the_run_and_ends_one_that_stood_longer_than_its_start_may_be_old()
    {
        _s.Answer = null;
        const string Edge = """{"from":"one","to":"two"}""";
        var id = await PublishAsync(Open("one") + "," + Open("two"), Edge);
        var elsewhere = await PublishAsync(Open("one"), change: d => d["location"] = _s.Harness.BuildingB.Value.ToString(), key: "elsewhere");
        var fire = await PublishAsync(Open("one") + "," + Open("two"), Edge, d => d["safety"] = true, "fire");
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(node, run)?.Sent is not null, "the first command waits");

        _s.Maintenance.Paused.Add(_s.Harness.BuildingA);
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        Run(node, run)!.IsHeld.ShouldBeFalse("its step goes on");
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => Run(node, run)!.IsHeld, "it stands before the next step");
        (Run(node, run)!.Places.Single(), _s.Taken.Count).ShouldBe(("two", 1));
        await _s.UntilAsync(() => _s.History.Runs[run.Value] is { Status: RunStage.Held, InMaintenance: true, HeldBy: null }, "the list says so");
        _s.Request(id);
        _s.Request(elsewhere);
        _s.Request(fire);
        await _s.UntilAsync(() => _s.Ended().Count == 2 && _s.Skipped().Count == 1, "another place and what protects life go on");
        _s.Skipped().ShouldBe([AutomationErrors.StartMaintenance]);

        // A short one: it goes on.
        _s.Maintenance.Paused.Clear();
        await _s.UntilAsync(() => _s.Ended().Count == 3, "it goes on");
        _s.Ended().ShouldAllBe(e => e == "Succeeded");
        _s.History.Runs[run.Value].Error.ShouldBeNull();

        // A long one, on the next node: it ends, and somebody is told what was not done.
        _s.Answer = null;
        var late = _s.Request(id);
        await _s.UntilAsync(() => Run(node, late)?.Sent is not null, "the first command waits");
        _s.Maintenance.Paused.Add(null);
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => Run(node, late)!.IsHeld, "it stands");
        await node.StopAsync();
        var sent = _s.Taken.Count;
        _s.Harness.Time.Advance(TimeSpan.FromMinutes(6));
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        _s.Ended().Count.ShouldBe(3, "the maintenance goes on");
        _s.Maintenance.Paused.Clear();
        await _s.UntilAsync(() => next.NotResumed.Count == 1, "it is not resumed");
        _s.Ended()[^1].ShouldBe($"Cancelled {AutomationErrors.RunMaintenance}");
        var told = next.NotResumed.Single();
        (told.Automation, told.Run, told.Steps, told.Place, _s.Taken.Count).ShouldBe(("steps", late, 1, "two", sent));
        told.Stood.ShouldBeGreaterThan(TimeSpan.FromMinutes(6));
    }

    [Fact]
    public async Task AUT_U_130_A_long_wait_through_a_maintenance_is_no_pause()
    {
        var id = await PublishAsync($$$"""{"id":"night","type":"wait","duration":"PT30M"},{{{Open("one")}}}""", """{"from":"night","to":"one"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(node, run)?.Steps == 1, "it waits");
        _s.Maintenance.Paused.Add(null);
        await _s.PassAsync(TimeSpan.FromMinutes(1));
        _s.Harness.Time.Advance(TimeSpan.FromMinutes(20));
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        _s.Maintenance.Paused.Clear();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on at its time", TimeSpan.FromSeconds(1));
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Log.Kinds().ShouldNotContain("runHeld");
    }

    [Fact]
    public async Task AUT_U_131_Somebody_holds_a_run_and_whoever_resumes_it_decides_however_long_it_stood()
    {
        _s.Answer = null;
        var id = await PublishAsync(Open("one") + "," + Open("two"), """{"from":"one","to":"two"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(node, run)?.Sent is not null, "the first command waits");
        async Task<string?> AskAsync(Func<AutomationRunId, Caller, CancellationToken, Task<Kernel.Results.Result>> what, AutomationRunId? which = null) =>
            await what(which ?? run, _alice, Harness.Ct) is { IsSuccess: false } refused ? refused.Error.Code.Value : null;

        _s.Harness.Rights.Places[(_alice.User, AutomationPermissions.Control)] = [_s.Harness.BuildingB];
        (await AskAsync(other.Control.HoldAsync)).ShouldBe("common.forbidden");
        _s.Harness.Rights.Places.Clear();
        (await AskAsync(other.Control.ResumeAsync)).ShouldBeNull("nobody holds it: nothing to do");
        (await AskAsync(other.Control.HoldAsync)).ShouldBeNull();
        (await AskAsync(other.Control.HoldAsync)).ShouldBeNull();
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => Run(node, run)?.Next == "two", "its step ends");
        _s.Harness.Time.Advance(TimeSpan.FromHours(5));
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        (_s.Taken.Count, _s.Ended().Count).ShouldBe((1, 0));
        await _s.UntilAsync(() => _s.History.Runs[run.Value].Status == RunStage.Held, "the list says so");
        (_s.History.Runs[run.Value].HeldBy, _s.History.Runs[run.Value].InMaintenance).ShouldBe((_alice.User.Value, false));

        (await AskAsync(other.Control.ResumeAsync)).ShouldBeNull();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on; the hours do not count");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Audit.Records.Select(r => r.Action.Value).ShouldBe(["automations.held", "automations.resumed"]);
        (await AskAsync(other.Control.HoldAsync)).ShouldBe(AutomationErrors.RunNotRunning);

        // One that is held can be ended, and nobody can forget one for ever.
        _s.Answer = null;
        var ended = _s.Request(id);
        await _s.UntilAsync(() => Run(node, ended)?.Sent is not null, "it waits");
        (await AskAsync(other.Control.HoldAsync, ended)).ShouldBeNull();
        (await AskAsync(other.Control.CancelAsync, ended)).ShouldBeNull();
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it ends");
        var forgotten = _s.Request(id);
        await _s.UntilAsync(() => Run(node, forgotten)?.Sent is not null, "it waits");
        (await AskAsync(other.Control.HoldAsync, forgotten)).ShouldBeNull();
        await _s.UntilAsync(() => Run(node, forgotten)!.IsHeld, "it is held");

        // Its command is over long before the week: else both would be due in the same moment, and either could end the run.
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => Run(node, forgotten)?.Next == "two", "its step ends");
        _s.Harness.Time.Advance(AutomationEngine.LongestHold);
        await _s.UntilAsync(() => _s.Ended().Count == 3, "after a week it ends", TimeSpan.FromSeconds(5));
        _s.Ended().Skip(1).ShouldBe([$"Cancelled {AutomationErrors.RunCancelled}", $"Cancelled {AutomationErrors.RunHeldTooLong}"]);
        await _s.UntilAsync(() => node.NotResumed.Count == 1, "the operators are told");
        (node.NotResumed.Single().Run, node.NotResumed.Single().Steps).ShouldBe((forgotten, 1));
    }

    [Fact]
    public async Task AUT_U_132_A_snapshot_of_another_form_is_not_read_and_the_log_gives_the_runs()
    {
        var id = await PublishAsync("""{"id":"pause","type":"wait","duration":"PT4M"}""");
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(first, run)?.Steps == 1, "it waits");
        await first.Journal.SaveAsync(Harness.Ct);
        await first.StopAsync();
        _s.Snapshots.Stored = _s.Snapshots.Stored!.Replace($"\"format\":{EngineSnapshot.Present}", "\"format\":1", StringComparison.Ordinal);
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on", TimeSpan.FromSeconds(1));
        (_s.Ended().Single(), second.Interrupted.Count).ShouldBe(("Succeeded", 0));
    }

    /// <summary>One way opens the door that a variable names, another one makes that variable useless.</summary>
    private Task<AutomationId> PublishChangingTargetAsync(bool safety = false) => PublishAsync("""
        {"id":"both","type":"parallel","join":"all","branches":[
          {"name":"a","nodes":[{"id":"one","type":"command","target":{"deviceId":"{{vars.door}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"},"timeout":"PT10M"}]},
          {"name":"b","nodes":[{"id":"pause","type":"wait","duration":"PT2S"},{"id":"spoil","type":"setVariable","variable":"door","value":"'nothing'"}],"edges":[{"from":"pause","to":"spoil"}]}]}
        """, change: d =>
    {
        d["variables"] = new JsonArray(new JsonObject { ["name"] = "door", ["type"] = "string", ["initial"] = _s.Harness.DoorA1.Value.ToString() });
        d["safety"] = safety;
    });

    [Fact]
    public async Task AUT_U_134_A_command_that_was_sent_is_waited_for_after_a_takeover_although_its_target_cannot_be_made_any_more()
    {
        _s.Answer = null;
        var id = await PublishChangingTargetAsync();
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            var run = _s.Request(id);
            await _s.UntilAsync(() => Run(first, run) is { } r && r.Strands.Values.Any(x => x.Sent is not null) && r.Vars["door"].AsString() == "nothing", "it is sent, and the variable is changed");
            await first.StopAsync();
        }

        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        _s.Ended().ShouldBeEmpty("the door has not answered");
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the result counts");
        (_s.Ended().Single(), _s.Taken.Count).ShouldBe(("Succeeded", 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUT_U_135_When_nobody_knows_whether_it_was_sent_and_the_target_is_gone_the_outcome_is_unknown(bool safety)
    {
        _s.Harness.Commands.OnRequest = _ => throw new PipelineException(PipelineErrors.LogUnavailable("the node is dying"));
        var id = await PublishChangingTargetAsync(safety);
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            var run = _s.Request(id);
            await _s.UntilAsync(() => _s.Harness.Commands.Requests.Count > 0 && Run(first, run)?.Vars["door"].AsString() == "nothing", "it tries to send, and the variable is changed");
            await first.StopAsync();
        }

        _s.Harness.Commands.OnRequest = r => Task.FromResult(_s.Take(r));
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it ends");
        (_s.Ended().Single(), _s.Taken.Count).ShouldBe(($"Failed {AutomationErrors.StepOutcomeUnknown}", 0));
    }

    [Fact]
    public async Task AUT_U_136_A_wait_for_a_value_nobody_knows_goes_on_until_the_value_is_there()
    {
        var id = await PublishAsync($$$"""{"id":"open","type":"waitUntil","condition":"device.doorPosition.position == 'open'","timeout":"PT5M"},{{{Open("one")}}}""",
            """{"from":"open","to":"one","branch":"met"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => Run(node, run)?.Steps == 1, "it waits");
        await _s.PassAsync(TimeSpan.FromSeconds(30));
        (_s.Ended().Count, _s.Taken.Count).ShouldBe((0, 0));
        _s.Harness.States.Set(_s.Harness.DoorA1, "doorPosition.position", Kernel.Values.WpValue.Enum("open"));
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it sees the door");
        (_s.Ended().Single(), _s.Taken.Count).ShouldBe(("Succeeded", 1));
    }
}
