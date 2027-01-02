using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Commands.Contracts;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>From start requests to finished runs, with takeovers by another node (spec AUT §7).</summary>
public sealed class EngineTests : IDisposable
{
    private readonly EngineSite _s = new();

    public void Dispose() => _s.Dispose();

    private static void Concurrency(JsonObject document, string policy, string? key = null, int? maxParallel = null)
    {
        var rule = new JsonObject { ["policy"] = policy };
        if (key is not null)
        {
            rule["key"] = key;
        }

        if (maxParallel is not null)
        {
            rule["maxParallel"] = maxParallel;
        }

        document["concurrency"] = rule;
    }

    [Fact]
    public async Task AUT_U_041_A_run_writes_what_it_does_before_it_counts_and_the_records_give_the_same_state_again()
    {
        var id = await _s.PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run ends");

        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Log.Kinds().ShouldBe(["runStarted", "stepStarted", "commandSent", "stepCompleted", "stepStarted", "commandSent", "stepCompleted", "runFinished"]);
        _s.Log.Of(LogStream.Aut).Where(r => r.Envelope.Kind != AutomationRecords.RequestsRead).ShouldAllBe(r => r.Envelope.Corr.AutomationRun == run);
        _s.Taken.Select(t => t.ClientCommandId).ShouldBe([$"aut:{run.Value:N}:1", $"aut:{run.Value:N}:2"]);
        _s.Bodies<CommandSentBody>(AutomationRecords.CommandSent).Select(c => (c.Command.Group, c.Command.Count)).ShouldBe([(true, 2), (false, 1)]);

        // A node that only reads has the same: nothing runs, and the run is not started again.
        await using var other = await EngineNode.CreateAsync(_s);
        await node.Journal.CatchUpAsync(Harness.Ct);
        await other.Journal.CatchUpAsync(Harness.Ct);
        (other.Store.Position, other.Store.Open().Count, other.Store.Knows(run)).ShouldBe((node.Store.Position, 0, true));
    }

    [Fact]
    public async Task AUT_U_046_The_next_node_waits_for_what_the_first_one_sent_and_sends_nothing_again()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync();
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the group is sent");
        (await first.StopAsync()).ShouldBeNull();

        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(2));
        _s.Ended().ShouldBeEmpty("the devices have not answered");
        (_s.Answer, var requests) = (CommandRecordKinds.Succeeded, _s.Harness.Commands.Requests.Count);
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the second node ends it");
        _s.Ended().ShouldBe(["Succeeded"]);
        (_s.Taken.Count, _s.Harness.Commands.Requests.Count).ShouldBe((2, requests + 1), "the group once, then the single door");
    }

    [Fact]
    public async Task AUT_U_231_A_device_that_answers_while_the_node_stops_beside_the_engine_ends_the_step_on_the_next_node()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync();
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the group is sent");

        // The engine knows that it stops; the commands of the node end at the same time.
        var stopping = first.StopAsync();
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        (await stopping).ShouldBeNull();
        _s.Taken.Count.ShouldBe(1, "a node that stops sends nothing new");

        _s.Answer = CommandRecordKinds.Succeeded;
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the second node ends it");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Taken.Count.ShouldBe(2, "the group once, then the single door");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUT_U_047_A_command_that_was_recorded_is_found_although_the_node_died_before_it_wrote_so(bool one)
    {
        // The command service takes it, and the node dies before it hears of it.
        var dies = new TaskCompletionSource();
        using var gone = new CancellationTokenSource();
        _s.Harness.Commands.OnRequest = async r =>
        {
            _s.Take(r);
            dies.TrySetResult();
            return await new TaskCompletionSource<Kernel.Results.Result<CommandAccepted>>().Task.WaitAsync(gone.Token);
        };
        var id = await _s.PublishAsync(one ? d => { d["nodes"]!.AsArray().RemoveAt(0); d["edges"] = new JsonArray(); } : null);
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            _s.Request(id);
            await _s.UntilAsync(() => dies.Task.IsCompleted, "the command is taken");
            gone.CancelAfter(TimeSpan.FromMilliseconds(100));
            await first.StopAsync();
        }

        _s.Log.Kinds().ShouldBe(["runStarted", "stepStarted"]);
        _s.Harness.Commands.OnRequest = r => Task.FromResult(_s.Take(r));
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the second node ends it");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Harness.Commands.Requests.Count.ShouldBe(one ? 1 : 2, "what was recorded is not asked for again");
    }

    [Theory]
    [InlineData(false, 5, "Failed aut.step.outcome_unknown", 0)]
    [InlineData(true, 5, "Succeeded", 1)]
    [InlineData(true, 1000, "Failed aut.step.outcome_unknown", 0)]
    public async Task AUT_U_048_A_command_that_was_never_recorded_is_sent_only_for_safety_and_in_time(bool safety, int seconds, string ends, int sent)
    {
        var id = await _s.PublishAsync(d => { d["safety"] = safety; d["nodes"]!.AsArray().RemoveAt(0); d["edges"] = new JsonArray(); });
        _s.Harness.Commands.OnRequest = _ => throw new PipelineException(PipelineErrors.LogUnavailable("the node is dying"));
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            _s.Request(id);
            await _s.UntilAsync(() => _s.Harness.Commands.Requests.Count > 0, "it tries to send");
            await first.StopAsync();
        }

        _s.Harness.Commands.OnRequest = r => Task.FromResult(_s.Take(r));
        _s.Harness.Time.Advance(TimeSpan.FromSeconds(seconds));
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the second node ends it");
        _s.Ended().ShouldBe([ends]);
        _s.Taken.Count.ShouldBe(sent);
    }

    [Fact]
    public async Task AUT_U_102_A_run_that_waits_longer_than_the_log_keeps_its_records_goes_on_from_the_snapshot()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync(d => { d["nodes"]![0]!["timeout"] = "PT1H"; d["limits"]!["maxDuration"] = "P7D"; });
        await using var first = await EngineNode.CreateAsync(_s);
        first.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the group is sent");
        await _s.UntilAsync(() => _s.Snapshots.Stored?.Contains("\"sent\"", StringComparison.Ordinal) == true, "a snapshot is written every minute", TimeSpan.FromSeconds(1));
        await first.StopAsync();

        // Retention took every record; the automation was published again meanwhile, without the group.
        _s.Log.DropAll(LogStream.Aut);
        await _s.PublishAsync(d => { d["nodes"]!.AsArray().RemoveAt(0); d["edges"] = new JsonArray(); }, replaces: id);
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(1));
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run goes on");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Bodies<StepCompletedBody>(AutomationRecords.StepCompleted).Select(c => c.Step).ShouldBe(["all", "one"], "on the version it started with");
        second.Interrupted.ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_103_Requests_nobody_took_in_time_are_recorded_as_skipped_after_a_takeover_and_never_run_late()
    {
        var id = await _s.PublishAsync();
        _s.Request(id);
        _s.Harness.Time.Advance(TimeSpan.FromMinutes(16));
        _s.Request(id);
        _s.Harness.Time.Advance(TimeSpan.FromSeconds(30));
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();

        await _s.UntilAsync(() => _s.Ended().Count == 1, "the younger one runs");
        _s.Skipped().ShouldBe([AutomationErrors.StartTooOld]);

        // The next node looks at neither of them again.
        await node.StopAsync();
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        await _s.PassAsync(TimeSpan.FromSeconds(3));
        (_s.Skipped().Count, _s.Ended().Count).ShouldBe((1, 1));
    }

    [Fact]
    public async Task AUT_U_104_When_the_log_of_the_runs_is_lost_the_runs_end_and_are_named_and_nothing_starts_again()
    {
        _s.Answer = null;
        var waits = await _s.PublishAsync(d => Concurrency(d, "queue"), "night-round");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var run = _s.Request(waits);
        var queued = _s.Request(waits);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("runQueued") && _s.Log.Kinds().Contains("commandSent"), "one runs, one waits");

        // As a restore of a backup does: the first record is there again, the others are not.
        _s.Harness.Time.Advance(TimeSpan.FromSeconds(1));
        _s.Log.Replace(LogStream.Aut, keep: 2);
        await _s.UntilAsync(() => node.Running.IsCompleted, "the engine notices", TimeSpan.FromMilliseconds(100));
        (await node.StopAsync()).ShouldBeOfType<JournalReplacedException>();
        await using var fresh = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1 && _s.Skipped().Count == 1 && node.Interrupted.Count > 0, "what ran and what waited ends");

        _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Single().ShouldSatisfyAllConditions(f => f.Run.ShouldBe(run), f => f.Error.ShouldBe(AutomationErrors.RunInterrupted));
        _s.Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Single().ShouldSatisfyAllConditions(f => f.Run.ShouldBe(queued), f => f.Reason.ShouldBe(AutomationErrors.RunInterrupted));
        var (runs, names) = node.Interrupted.ShouldHaveSingleItem();
        (runs, string.Join(",", names)).ShouldBe((2, "night-round"));
        _s.Taken.Count.ShouldBe(1);

        // New ones run, and the next node ends nothing again.
        await node.StopAsync();
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.Request(waits);
        fresh.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 2, "a new start runs");
        _s.Ended()[1].ShouldBe("Succeeded");
        fresh.Interrupted.ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_105_A_full_log_that_dropped_records_after_the_snapshot_ends_what_was_running()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync();
        await using (var first = await EngineNode.CreateAsync(_s))
        {
            first.TakeLease();
            _s.Request(id);
            await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the first step waits");
            await first.Journal.SaveAsync(Harness.Ct);
            _s.AnswerAll(CommandRecordKinds.Succeeded);
            await _s.UntilAsync(() => _s.Taken.Count == 2, "the second step waits");
            await first.StopAsync();
        }

        _s.Log.DropAll(LogStream.Aut);
        _s.Log.Append(LogStream.Aut, new LogEnvelope(Guid.NewGuid(), AutomationRecords.RequestsRead, _s.Harness.Time.GetUtcNow(), null, 0, null, null, RecordOrigin.System, RecordCorrelation.None,
            _s.Harness.Records.SerializeBody(AutomationRecords.RequestsRead, new RequestsReadBody(1, 0))));
        await using var second = await EngineNode.CreateAsync(_s);
        second.TakeLease();
        await _s.UntilAsync(() => _s.Ended().Count == 1 && second.Interrupted.Count > 0, "it ends");
        _s.Ended().ShouldBe([$"Failed {AutomationErrors.RunInterrupted}"]);
        _s.Taken.Count.ShouldBe(2);
        second.Interrupted.Single().Runs.ShouldBe(1);
    }

    [Fact]
    public async Task AUT_U_037_Concurrency_parallel_up_to_a_number_and_skip_while_one_runs_told_apart_by_key()
    {
        _s.Answer = null;
        var parallel = await _s.PublishAsync(d => Concurrency(d, "parallel", maxParallel: 2), "parallel");
        var skip = await _s.PublishAsync(d => Concurrency(d, "skipIfRunning", "{{trigger.device}}"), "skip");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        for (var i = 0; i < 3; i++)
        {
            _s.Request(parallel);
        }

        _s.Request(skip);
        _s.Request(skip);
        _s.Request(skip, device: _s.Harness.DoorA2);
        await _s.UntilAsync(() => _s.Skipped().Count == 2 && node.Store.Open().Count == 4, "two do not run, the others do");
        _s.Skipped().ShouldBe([AutomationErrors.StartParallelLimit, AutomationErrors.StartRunning]);
        node.Store.Open().Select(r => (r.Automation, r.Key)).ShouldBe(
            [(parallel, null), (parallel, null), (skip, _s.Harness.DoorA1.Value.ToString()), (skip, _s.Harness.DoorA2.Value.ToString())], ignoreOrder: true);
    }

    [Fact]
    public async Task AUT_U_038_Concurrency_queue_runs_one_after_the_other_and_drops_the_oldest_beyond_fifty()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync(d => { Concurrency(d, "queue"); d["limits"]!["maxStartAge"] = "PT4M"; });
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var runs = Enumerable.Range(0, 52).Select(_ => _s.Request(id)).ToList();

        // The last start is in the queue after the oldest one went, and the first run has sent its command: only then does the next node wait for the doors.
        await _s.UntilAsync(() => node.Store.Queued().Any(q => q.Run == runs[^1]) && node.Store.Find(runs[0])?.Sent is not null, "the oldest goes, then the last one waits");
        _s.Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Single().Run.ShouldBe(runs[1]);
        (node.Store.Open().Single().Id, node.Store.Queued().Count).ShouldBe((runs[0], 50));

        // The queue is there on the next node too, and goes on in its order. Waiting is not being too old.
        await node.StopAsync();
        _s.Harness.Time.Advance(TimeSpan.FromMinutes(5));
        _s.Answer = CommandRecordKinds.Succeeded;
        await using var next = await EngineNode.CreateAsync(_s);
        next.TakeLease();
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 51, "all run");
        _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).Select(r => r.Start.Run).ShouldBe([runs[0], .. runs.Skip(2)]);
        _s.Ended().ShouldAllBe(e => e == "Succeeded");
    }

    [Fact]
    public async Task AUT_U_039_Concurrency_replace_ends_the_run_there_is()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync(d => Concurrency(d, "replace"));
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the first one waits for the doors");
        var second = _s.Request(id);
        await _s.UntilAsync(() => node.Store.Find(second) is not null, "the second one runs");
        _s.Ended().ShouldBe([$"Cancelled {AutomationErrors.RunReplaced}"]);
        node.Store.Open().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AUT_U_106_Automations_that_start_each_other_stop_at_the_first_repeat()
    {
        _s.Answer = null;
        var a = await _s.PublishAsync(key: "a");
        var b = await _s.PublishAsync(key: "b");
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        var first = _s.Request(a);
        await _s.UntilAsync(() => node.Store.Find(first) is not null, "a runs");
        var second = _s.Request(b, cause: first);
        await _s.UntilAsync(() => node.Store.Find(second) is not null, "a starts b");
        node.Store.Find(second)!.Chain.ShouldBe([a]);
        _s.Request(a, cause: second);
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "b must not start a");
        _s.Skipped().ShouldBe([AutomationErrors.StartLoop]);

        // A chain without a repeat ends too.
        var cause = second;
        foreach (var key in new[] { "c", "d", "e" })
        {
            var next = _s.Request(await _s.PublishAsync(key: key), cause);
            await node.ReloadAsync();
            await _s.UntilAsync(() => node.Store.Find(next) is not null, key);
            cause = next;
        }

        _s.Request(await _s.PublishAsync(key: "f"), cause);
        await node.ReloadAsync();
        await _s.UntilAsync(() => _s.Skipped().Count == 2, "five led to it");
        _s.Skipped()[1].ShouldBe(AutomationErrors.StartLoop);
    }

    [Fact]
    public async Task AUT_U_107_Limits_of_an_automation_and_of_the_site_hold_and_what_protects_life_is_not_held_back_by_others()
    {
        _s.Answer = null;
        var busy = await _s.PublishAsync(d => { d["limits"]!["maxStartsPerMinute"] = 2; Concurrency(d, "parallel", maxParallel: 20); }, "busy");
        var other = await _s.PublishAsync(key: "other");
        var fire = await _s.PublishAsync(d => d["safety"] = true, "fire");
        await using var node = await EngineNode.CreateAsync(_s, new AutomationsOptions(MaxRunning: 3));
        node.TakeLease();
        for (var i = 0; i < 3; i++)
        {
            _s.Request(busy);
        }

        _s.Request(other);
        _s.Request(other);
        var saves = _s.Request(fire);
        await _s.UntilAsync(() => node.Store.Find(saves) is not null, "fire runs");
        _s.Skipped().ShouldBe([AutomationErrors.StartRateLimit, AutomationErrors.StartSiteLimit]);

        await using var strict = await EngineNode.CreateAsync(_s, new AutomationsOptions(MaxStartsPerMinute: 1));
        await node.StopAsync();
        strict.TakeLease();
        _s.Request(other);
        await _s.UntilAsync(() => _s.Skipped().Count == 3, "one start a minute for the site");
        _s.Skipped()[2].ShouldBe(AutomationErrors.StartSiteLimit);
    }

    [Fact]
    public async Task AUT_U_108_A_storm_of_starts_that_do_not_run_is_counted_not_written_one_by_one()
    {
        _s.Answer = null;
        var id = await _s.PublishAsync(d => { Concurrency(d, "skipIfRunning"); });
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        for (var i = 0; i < 101; i++)
        {
            _s.Request(id);
        }

        await _s.UntilAsync(() => _s.Skipped().Count == 11, "ten, then how many more", TimeSpan.FromSeconds(1));
        _s.Skipped()[^1].ShouldBe($"{AutomationErrors.StartRunning} x90");
        _s.Log.Of(LogStream.Aut).Count.ShouldBeLessThan(30);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("rights")]
    [InlineData("off")]
    [InlineData("deleted")]
    public async Task AUT_U_109_Who_or_what_is_gone_stops_the_automation_at_the_next_step_and_says_why(string what)
    {
        _s.Answer = null;
        var id = await _s.PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "the first step waits");
        var h = _s.Harness;
        switch (what)
        {
            case "disabled":
                h.Users.Change(h.Robot, u => u with { Enabled = false });
                break;
            case "expired":
                h.Users.Change(h.Robot, u => u with { ValidUntil = h.Time.GetUtcNow() });
                break;
            case "rights":
                h.Rights.Denied.Add((h.Robot, "operate.devices.view", h.DoorA1));
                break;
            case "off":
                await _s.PublishAsync(d => d["enabled"] = false, replaces: id);
                break;
            case "deleted":
                h.Store.Rows.Remove(id.Value);
                break;
        }

        await node.ReloadAsync();
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run ends");
        _s.Request(id, version: h.Store.Rows.GetValueOrDefault(id.Value)?.Version ?? 3);
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "and none starts");

        // What a right hides stops the next start; one that runs has its values already, and each command is authorised by itself.
        var (ends, skips, sent) = what switch
        {
            "rights" => ("Succeeded", AutomationErrors.IdentityMissingRights, 2),
            "off" => ("Succeeded", AutomationErrors.StartDisabled, 2),
            "deleted" => ($"Cancelled {AutomationErrors.AutomationDeleted}", AutomationErrors.AutomationDeleted, 1),
            _ => ($"Failed {AutomationErrors.IdentityUnusable}", AutomationErrors.IdentityUnusable, 1),
        };
        (_s.Ended()[0], _s.Skipped()[0], _s.Taken.Count).ShouldBe((ends, skips, sent));
    }

    [Fact]
    public async Task AUT_U_110_Safety_goes_on_with_normal_priority_when_its_identity_loses_the_right_and_an_administrator_sees_it()
    {
        var id = await _s.PublishAsync(d => d["safety"] = true);
        var faults = new AutomationFaultFinder(_s.Harness.Catalog, _s.Harness.Identities, _s.Harness.Time);
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it runs");
        faults.Find().ShouldBe(new AutomationFaults(0, 0));

        _s.Harness.Rights.Denied.Add((_s.Harness.Robot, "commands.priority.critical", null));
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "it runs all the same");
        _s.Ended().ShouldBe(["Succeeded", "Succeeded"]);
        _s.Taken.Select(t => ((CommandIssuer.Automation)t.Issuer).LifeSafety).ShouldBe([true, true, false, false]);
        node.Logs.WithEventId(2912).ShouldHaveSingleItem();
        faults.Find().ShouldBe(new AutomationFaults(0, 1));
        _s.Harness.Users.Change(_s.Harness.Robot, u => u with { Enabled = false });
        faults.Find().ShouldBe(new AutomationFaults(1, 0));
    }

    [Fact]
    public async Task AUT_U_111_A_step_ends_with_what_the_devices_did_and_a_request_that_did_not_get_through_is_repeated_with_the_same_key()
    {
        // Another node has the device for a moment: asked again, with the same key.
        var refusals = 2;
        _s.Harness.Commands.OnRequest = r => refusals-- > 0 ? throw new PipelineException(PipelineErrors.PartitionNotOwned(3)) : Task.FromResult(_s.Take(r));
        var id = await _s.PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it gets through");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Harness.Commands.Requests.Take(3).Select(r => r.ClientCommandId).Distinct().ShouldHaveSingleItem();

        // Doors that do not answer fail the step when its time is over; one that refuses fails it at once.
        _s.Answer = null;
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "ten minutes", TimeSpan.FromSeconds(10));
        _s.Answer = CommandRecordKinds.TimedOut;
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 3, "the doors time out");
        _s.Ended().Skip(1).ShouldBe([$"Failed {AutomationErrors.StepTimedOut}", $"Failed {AutomationErrors.StepTimedOut}"]);
        _s.Harness.Commands.OnRequest = _ => Task.FromResult<Kernel.Results.Result<CommandAccepted>>(CommandErrors.GroupTooLarge(5, 6));
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 4, "refused");
        _s.Ended()[3].ShouldBe("Failed " + CommandErrors.GroupTooLarge(5, 6).Code.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AUT_U_239_A_command_whose_record_is_too_large_is_asked_for_once(bool throws)
    {
        var tooLarge = PipelineErrors.RecordTooLarge(Guid.NewGuid(), 2, 1);
        _s.Harness.Commands.OnRequest = _ => throws ? throw new PipelineException(tooLarge) : Task.FromResult<Kernel.Results.Result<CommandAccepted>>(tooLarge);
        var id = await _s.PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it fails at once");
        _s.Ended().ShouldBe(["Failed " + PipelineErrors.RecordTooLargeCode]);
        var requests = _s.Harness.Commands.Requests;
        requests.Count.ShouldBe(requests.Select(r => r.ClientCommandId).Distinct().Count(), "nothing is asked for twice");
    }

    [Fact]
    public async Task AUT_U_112_Two_engines_for_a_moment_do_nothing_twice()
    {
        var id = await _s.PublishAsync();
        await using var a = await EngineNode.CreateAsync(_s);
        await using var b = await EngineNode.CreateAsync(_s);
        a.TakeLease();
        b.TakeLease();
        for (var i = 0; i < 10; i++)
        {
            _s.Request(id);
            await _s.PassAsync(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20));
        }

        bool Done() => a.Store.Open().Count == 0 && b.Store.Open().Count == 0 && _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(r => r.Run).Distinct().Count() == 10;
        await _s.UntilAsync(Done, "all run");
        _s.Taken.Count.ShouldBe(20, "two commands for each of the ten: " + string.Join("; ", _s.Log.Of(LogStream.Aut).Where(r => r.Envelope.Corr.AutomationRun is not null)
            .GroupBy(r => r.Envelope.Corr.AutomationRun).Where(g => g.Count(r => r.Envelope.Kind == AutomationRecords.StepCompleted) < 2)
            .Select(g => string.Join(", ", g.Select(r => $"{r.Envelope.Kind["automation.".Length..]} {r.Envelope.Ts:ss.fff}")))));
        await a.Journal.CatchUpAsync(Harness.Ct);
        await b.Journal.CatchUpAsync(Harness.Ct);
        (a.Store.Position, a.Store.Request).ShouldBe((b.Store.Position, b.Store.Request));
    }

    [Fact]
    public async Task AUT_U_113_Without_the_log_the_automations_wait_and_go_on_when_it_is_back()
    {
        var id = await _s.PublishAsync();
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Answer = null;
        _s.Request(id);
        await _s.UntilAsync(() => _s.Log.Kinds().Contains("commandSent"), "it waits for the doors");
        _s.Answer = CommandRecordKinds.Succeeded;
        _s.AnswerAll(CommandRecordKinds.Succeeded);
        _s.Log.Down = true;
        await _s.PassAsync(TimeSpan.FromSeconds(5));
        _s.Ended().ShouldBeEmpty();
        node.Running.IsCompleted.ShouldBeFalse();
        _s.Log.Down = false;
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it goes on");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Taken.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("open", true)]
    [InlineData("closed", false)]
    [InlineData(null, false)]
    public async Task AUT_U_124_A_step_sees_the_device_of_the_trigger_as_it_is_now(string? position, bool opened)
    {
        var id = await _s.PublishAsync(d =>
        {
            d["nodes"]![0] = JsonNode.Parse("""{ "id": "check", "type": "if", "condition": "device.doorPosition.position == 'open'" }""");
            d["edges"] = JsonNode.Parse("""[ { "from": "check", "to": "one", "branch": "then" } ]""");
        });
        if (position is not null)
        {
            _s.Harness.States.Set(_s.Harness.DoorA1, "doorPosition.position", Kernel.Values.WpValue.Enum(position));
        }

        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "the run ends");
        _s.Ended().ShouldBe(["Succeeded"]);
        _s.Taken.Count.ShouldBe(opened ? 1 : 0);
    }

    [Fact]
    public async Task AUT_U_176_A_start_right_after_the_publish_runs_although_the_engine_has_not_read_the_automation_yet()
    {
        await using var node = await EngineNode.CreateAsync(_s);
        node.TakeLease();

        // Another node has read it already and asks for the start: here it is not known, which is not the same as deleted.
        var id = await _s.PublishAsync();
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count + _s.Skipped().Count == 1, "the new one is decided about");
        _s.Skipped().ShouldBeEmpty();
        _s.Ended().ShouldBe(["Succeeded"]);

        // It was off, and is switched on.
        await _s.PublishAsync(d => d["enabled"] = false, replaces: id);
        await node.ReloadAsync();
        await _s.PublishAsync(replaces: id);
        _s.Request(id);
        await _s.UntilAsync(() => _s.Ended().Count + _s.Skipped().Count == 2, "the one that is on again is decided about");
        _s.Skipped().ShouldBeEmpty();
        _s.Ended().ShouldBe(["Succeeded", "Succeeded"]);

        // One that is gone does not run.
        var gone = await _s.PublishAsync(key: "gone");
        var record = _s.Harness.Store.Rows[gone.Value];
        _s.Harness.Store.Rows.Remove(gone.Value);
        _s.Request(gone, version: record.Version);
        await _s.UntilAsync(() => _s.Skipped().Count == 1, "the one that is gone is decided about");
        _s.Skipped().ShouldBe([AutomationErrors.AutomationDeleted]);
    }
}
