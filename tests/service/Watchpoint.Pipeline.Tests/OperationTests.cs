using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Operations;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Operations on partitions (spec PIP §8.3): two nodes with one log, one clock and one network between them; A is asked.</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class OperationTests : IAsyncDisposable
{
    [Fact]
    public void PIP_U_181_What_is_asked_for_again_is_what_can_be_over_a_moment_later()
    {
        Kernel.Results.Error[] passing = [PipelineErrors.OperationNotTaken(), PipelineErrors.OperationNotYet(), PipelineErrors.OperationNotConfirmed(), PipelineErrors.LogUnavailable("test"),
            PipelineErrors.PartitionNotOwned(1), PipelineErrors.FencedOut(1, 2)];
        passing.Where(e => !PipelineErrors.IsPassing(e)).ShouldBeEmpty();
        Kernel.Results.Error[] stays = [PipelineErrors.OperationFailed(), PipelineErrors.RecordTooLarge(Guid.NewGuid(), 2, 1), PipelineErrors.RecordInvalid(Guid.NewGuid(), "test"),
            PipelineErrors.TargetUnknown(Guid.NewGuid()), Kernel.Results.Error.Unavailable("test.away")];
        stays.Where(PipelineErrors.IsPassing).ShouldBeEmpty();
    }

    private readonly TestWorkOwnership _ownsA = new();
    private readonly TestWorkOwnership _ownsB = new();
    private readonly IngestHarness _a;
    private readonly IngestHarness _b;
    private readonly Network _network;
    private readonly Handler _handlerA;
    private readonly Handler _handlerB;
    private readonly PartitionOperations _operationsA;
    private readonly PartitionOperations _operationsB;
    private readonly int _p;
    private readonly Guid _id = Guid.NewGuid();

    public OperationTests()
    {
        var a = new RecordingSubscriber("sta", 100);
        var b = new RecordingSubscriber("sta", 100);
        _a = new IngestHarness(null, null, false, _ownsA, a);
        _b = new IngestHarness(null, null, false, _ownsB, _a, null, b);
        _p = Partitioning.Of(_a.Door);
        a.Checkpoints[_p] = 0;
        b.Checkpoints[_p] = 0;
        _network = new Network(_a.Time);
        _handlerA = new Handler(_a);
        _handlerB = new Handler(_a);
        _operationsA = Operations(_a, _ownsA, _handlerA);
        _operationsB = Operations(_b, _ownsB, _handlerB);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _operationsA.DisposeAsync();
        await _operationsB.DisposeAsync();
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PIP_U_104_The_owner_runs_an_operation_and_answers_when_its_record_is_in_the_log(bool here)
    {
        await StartAsync();
        await GainAsync(here ? _a : _b, here ? _ownsA : _ownsB, 7);
        var acknowledged = new TaskCompletionSource();
        _a.Log.Broker.AckGate = acknowledged.Task;

        var call = AskAsync("closed");
        await Eventually.UntilAsync(() => _a.Log.Broker.PublishAttempts.Count == 1, ct: Ct);
        await Eventually.UntilAsync(() => (here ? _handlerA : _handlerB).Runs == 1, ct: Ct);
        call.IsCompleted.ShouldBeFalse("the log has not confirmed the record");
        acknowledged.SetResult();

        (await DoneAsync(call)).ShouldBe(("ran closed", here));
        (_handlerA.Runs, _handlerB.Runs).ShouldBe(here ? (1, 0) : (0, 1));
        _a.Records().Single().Envelope.Id.ShouldBe(RecordId());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task PIP_U_105_An_owner_that_stops_between_the_write_and_its_answer_does_not_make_it_happen_twice(int minutesUntilRepeat)
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _a.Log.Broker.AckGate = new TaskCompletionSource().Task;
        var call = AskAsync("closed");
        await Eventually.UntilAsync(() => _a.Log.Broker.PublishAttempts.Count == 1, ct: Ct);
        if (minutesUntilRepeat > 0)
        {
            // The caller gave up, and asks again later with the same id.
            (await Should.ThrowAsync<PipelineException>(DoneAsync(call))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
            _a.Time.Advance(TimeSpan.FromMinutes(minutesUntilRepeat));
        }

        await LoseAsync(_b, _ownsB);
        _a.Log.Broker.AckGate = null;
        await GainAsync(_a, _ownsA, 8);
        if (minutesUntilRepeat > 0)
        {
            call = AskAsync("closed");
        }

        (await DoneAsync(call)).ShouldBe(("found closed", true));
        _a.Records().Count.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_128_A_search_that_finds_nothing_is_not_taken_for_an_empty_log()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        (await DoneAsync(AskAsync("closed"))).ShouldBe(("ran closed", false));

        // The next owner looks for what was recorded before it, and the server that answers has not got it yet.
        await LoseAsync(_b, _ownsB);
        await GainAsync(_a, _ownsA, 8);
        _a.Log.Broker.SearchesInVain = 1;

        (await DoneAsync(AskAsync("closed"))).ShouldBe(("found closed", true));
        _a.Records().Count.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_106_The_same_operation_again_gets_the_first_answer_for_ten_minutes()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _a.Time.Advance(PartitionOperation.Remembered + TimeSpan.FromMinutes(1));

        (await DoneAsync(AskAsync("closed"))).Answer.ShouldBe("ran closed");
        _network.LoseAnswers = 1;
        (await DoneAsync(AskAsync("closed"))).Answer.ShouldBe("ran closed");
        _a.Time.Advance(PartitionOperation.Remembered - TimeSpan.FromMinutes(1));
        (await DoneAsync(AskAsync("closed"))).Answer.ShouldBe("ran closed");
        _handlerB.Runs.ShouldBe(1);

        (await DoneAsync(AskAsync("open", Guid.NewGuid()))).Answer.ShouldBe("ran open");
        _handlerB.Runs.ShouldBe(2);
    }

    [Fact]
    public async Task PIP_U_107_An_operation_nobody_waits_for_any_more_is_never_run()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        using var busy = new ManualResetEventSlim();
        var work = _b.Router.PostAsync(_p, _ =>
        {
            busy.Wait(Ct);
            return ValueTask.CompletedTask;
        }, Ct).AsTask();

        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        busy.Set();
        await work;
        await _b.Router.PostAsync(_p, _ => ValueTask.CompletedTask, Ct);

        _handlerB.Runs.ShouldBe(0);
        _a.Records().ShouldBeEmpty();
    }

    [Fact]
    public async Task PIP_U_108_Without_an_owner_the_caller_learns_that_nothing_happened()
    {
        await StartAsync();

        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotTakenCode);

        // An owner that comes in time takes it.
        var call = AskAsync("open");
        await GainAsync(_b, _ownsB, 7);
        (await DoneAsync(call)).Answer.ShouldBe("ran open");
    }

    [Fact]
    public async Task PIP_U_160_A_handler_that_cannot_answer_yet_is_asked_again_and_in_the_end_nothing_happened()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _handlerB.NotYet = true;

        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotYetCode);
        _handlerB.Runs.ShouldBeGreaterThan(1);
        _a.Records().ShouldBeEmpty();
        _handlerB.NotYet = false;
        (await DoneAsync(AskAsync("closed"))).Answer.ShouldBe("ran closed");

        // A single node says it at once.
        await using var single = new IngestHarness();
        var handler = new Handler(single) { NotYet = true };
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();
        (await Should.ThrowAsync<PipelineException>(operations.InvokeAsync(_p, Handler.Operation, _id, Encoding.UTF8.GetBytes("closed"), Ct)))
            .Error.Code.Value.ShouldBe(PipelineErrors.OperationNotYetCode);
        handler.NotYet = false;
        (await operations.InvokeAsync(_p, Handler.Operation, _id, Encoding.UTF8.GetBytes("closed"), Ct)).Here.ShouldBeTrue();
    }

    [Fact]
    public async Task PIP_U_109_What_the_log_did_not_take_is_not_confirmed()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _a.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Rejected;
        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _handlerB.Runs.ShouldBe(1, "what the handler changed is still there: the same worker must not do it again");

        _a.Log.Broker.PublishFault = null;
        _handlerB.Written = Task.FromResult(false);
        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed", Guid.NewGuid())))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _handlerB.Runs.ShouldBe(2);

        // Another worker of the partition starts from the log, and does it.
        _handlerB.Written = null;
        await LoseAsync(_b, _ownsB);
        await GainAsync(_b, _ownsB, 8);
        (await DoneAsync(AskAsync("closed"))).ShouldBe(("ran closed", false));
    }

    [Fact]
    public async Task PIP_U_110_A_handler_that_fails_is_logged_and_not_asked_again()
    {
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _handlerB.Failure = new InvalidOperationException("broken");

        // Whoever asks cannot know how far it came. The same operation later has the same answer.
        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _handlerB.Failure = null;
        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);

        _handlerB.Runs.ShouldBe(1);
        _b.Logs.Entries.Single(e => e.EventId == 1682).RenderedMessage.ShouldContain(_id.ToString());
    }

    [Fact]
    public async Task PIP_U_118_A_single_node_runs_it_on_its_worker_and_sends_nothing()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single);
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();

        var result = await operations.InvokeAsync(_p, Handler.Operation, _id, Encoding.UTF8.GetBytes("closed"), Ct);

        (Encoding.UTF8.GetString(result.Body.Span), result.Here, handler.Runs).ShouldBe(("ran closed", true, 1));
        _network.Listening.ShouldBe(0);
        _network.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task PIP_U_119_A_single_node_does_the_same_operation_once()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single);
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();
        using var busy = new ManualResetEventSlim();
        var work = single.Router.PostAsync(_p, _ =>
        {
            busy.Wait(Ct);
            return ValueTask.CompletedTask;
        }, Ct).AsTask();

        // The person who asked is gone before it runs, and asks again while it waits and after it ran.
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var first = AskAsync(_id, gone.Token);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(first);
        var second = AskAsync(_id, Ct);
        busy.Set();
        await work;
        (await second).ShouldBe("ran closed");
        single.Time.Advance(PartitionOperation.Remembered - TimeSpan.FromMinutes(1));
        (await AskAsync(_id, Ct)).ShouldBe("ran closed");
        handler.Runs.ShouldBe(1);

        var broken = Guid.NewGuid();
        handler.Failure = new InvalidOperationException("broken");
        (await Should.ThrowAsync<PipelineException>(AskAsync(broken, Ct))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        handler.Failure = null;
        (await Should.ThrowAsync<PipelineException>(AskAsync(broken, Ct))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        handler.Runs.ShouldBe(2);
        single.Logs.Entries.Single(e => e.EventId == 1682).RenderedMessage.ShouldContain(broken.ToString());

        // Longer ago than a repeat is recognised.
        single.Time.Advance(PartitionOperation.Remembered + TimeSpan.FromMinutes(1));
        (await AskAsync(Guid.NewGuid(), Ct)).ShouldBe("ran closed");
        (await AskAsync(_id, Ct)).ShouldBe("ran closed");
        handler.Runs.ShouldBe(4);

        async Task<string> AskAsync(Guid id, CancellationToken ct) =>
            Encoding.UTF8.GetString((await operations.InvokeAsync(_p, Handler.Operation, id, Encoding.UTF8.GetBytes("closed"), ct)).Body.Span);
    }

    [Fact]
    public async Task PIP_U_170_A_single_node_says_that_a_record_was_refused()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single);
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();

        single.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Rejected;
        (await Should.ThrowAsync<PipelineException>(AloneAsync(single, operations, _id))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        handler.TakenBack.ShouldBe(1, "the handler takes back what it changed");

        // The same press again is not done a second time, and another one is done.
        single.Log.Broker.PublishFault = null;
        (await Should.ThrowAsync<PipelineException>(AloneAsync(single, operations, _id))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        handler.Runs.ShouldBe(1);
        (await AloneAsync(single, operations, Guid.NewGuid())).ShouldBe("ran closed");
        handler.TakenBack.ShouldBe(1);
        single.Records().Count.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_172_A_single_node_whose_log_is_away_answers_not_confirmed_and_done_to_the_same_press_when_it_is_back()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single);
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();

        single.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;
        (await Should.ThrowAsync<PipelineException>(AloneAsync(single, operations, _id))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);

        // What is asked for meanwhile waits behind it, and is not begun later when nobody waits for it any more.
        (await Should.ThrowAsync<PipelineException>(AloneAsync(single, operations, Guid.NewGuid()))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);

        single.Log.Broker.PublishFault = null;
        (await AloneAsync(single, operations, _id)).ShouldBe("ran closed");
        (handler.Runs, handler.TakenBack, single.Records().Count).ShouldBe((1, 0, 1));
    }

    [Fact]
    public async Task PIP_U_173_A_single_node_does_not_do_it_twice_after_a_restart()
    {
        await using var single = new IngestHarness();
        await using (var before = Operations(single, new SingleNodeWorkOwnership(), new Handler(single)))
        {
            await single.StartAsync();
            (await AloneAsync(single, before, _id)).ShouldBe("ran closed");
        }

        await single.Router.StopAsync(Ct);
        await using var restarted = new IngestHarness(null, null, false, null, single, null, new RecordingSubscriber("sta", 100));
        await using var after = Operations(restarted, new SingleNodeWorkOwnership(), new Handler(single));
        await restarted.StartAsync();

        (await AloneAsync(restarted, after, _id)).ShouldBe("found closed");
        single.Records().Count.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_174_On_a_single_node_what_may_not_wait_for_the_log_is_done_at_once_also_right_after_a_start()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single) { AtOnce = true };
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();
        single.Log.Broker.StateUnavailable = true;
        single.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;

        // Without a step of the clock.
        var result = await operations.InvokeAsync(_p, Handler.Operation, _id, Encoding.UTF8.GetBytes("closed"), Ct).WaitAsync(TestTimeouts.Default, Ct);
        Encoding.UTF8.GetString(result.Body.Span).ShouldBe("ran closed");
        single.Log.Broker.StateUnavailable = false;
        single.Log.Broker.PublishFault = null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PIP_U_178_In_a_cluster_what_may_not_wait_for_the_log_runs_at_once_right_after_a_takeover_and_is_answered_when_its_record_is_kept(bool here)
    {
        var handler = here ? _handlerA : _handlerB;
        handler.AtOnce = true;
        await StartAsync();
        await GainAsync(here ? _a : _b, here ? _ownsA : _ownsB, 7);
        _a.Log.Broker.StateUnavailable = true;
        _a.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;

        // Without a step of the clock: the log is not read first.
        var call = AskAsync("closed");
        await Eventually.UntilAsync(() => handler.Runs == 1, ct: Ct);
        (await Should.ThrowAsync<PipelineException>(DoneAsync(call))).Error.Code.Value
            .ShouldBe(PipelineErrors.OperationNotConfirmedCode, "another node may take the partition before the record is kept: whoever asked must ask again");

        _a.Log.Broker.StateUnavailable = false;
        _a.Log.Broker.PublishFault = null;
        (await DoneAsync(AskAsync("closed"))).ShouldBe(("ran closed", here));
        (handler.Runs, _a.Records().Count).ShouldBe((1, 1));
    }

    [Fact]
    public async Task PIP_U_179_The_next_owner_does_at_once_what_the_one_before_it_could_not_write()
    {
        (_handlerA.AtOnce, _handlerB.AtOnce) = (true, true);
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _a.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;
        (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed")))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _handlerB.Runs.ShouldBe(1);

        await LoseAsync(_b, _ownsB);
        _a.Log.Broker.PublishFault = null;
        await GainAsync(_a, _ownsA, 8);

        (await DoneAsync(AskAsync("closed"))).ShouldBe(("ran closed", true));
        (_handlerA.Runs, _handlerB.Runs).ShouldBe((1, 1));
        _a.Records().Single().Envelope.Id.ShouldBe(RecordId());
    }

    [Fact]
    public async Task PIP_U_180_Nobody_waits_for_ever_for_a_record_that_the_log_refuses_for_good()
    {
        _handlerB.AtOnce = true;
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        _a.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Rejected;

        (await DoneAsync(AskAsync("closed"))).ShouldBe(("ran closed", false), "as on a single node: it was done, and no node will ever have its record");
        (_handlerB.Runs, _a.Records().Count).ShouldBe((1, 0));

        // A handler that fails says so: to ask again is of no use.
        _handlerB.Failure = new InvalidOperationException("broken");
        var failed = (await Should.ThrowAsync<PipelineException>(DoneAsync(AskAsync("closed", Guid.NewGuid())))).Error;
        (failed.Code.Value, failed.Args.ContainsKey(PipelineErrors.OperationFailedArg)).ShouldBe((PipelineErrors.OperationNotConfirmedCode, true));
    }

    [Fact]
    public async Task PIP_U_183_What_may_not_wait_is_done_too_when_another_stream_refuses_its_record_for_good()
    {
        _handlerB.AtOnce = true;
        _handlerB.Written = Task.FromResult(false);
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);

        (await DoneAsync(AskAsync("no device"))).ShouldBe(("ran no device", false), "the same answer as for a record of the partition");
        (_handlerB.Runs, _handlerB.TakenBack).ShouldBe((1, 1), "the handler is told, and says it in the log");
    }

    [Fact]
    public async Task PIP_U_184_What_another_stream_did_not_get_because_the_partition_went_is_done_once_by_the_next_owner()
    {
        var written = new TaskCompletionSource<bool>();
        (_handlerA.AtOnce, _handlerB.AtOnce, _handlerB.Written) = (true, true, written.Task);
        await StartAsync();
        await GainAsync(_b, _ownsB, 7);
        var asked = AskAsync("no device");
        await Eventually.UntilAsync(() => _handlerB.Runs == 1, ct: Ct);

        _ownsB.Lose(_p);
        written.SetResult(false);
        (await Should.ThrowAsync<PipelineException>(DoneAsync(asked))).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _handlerB.TakenBack.ShouldBe(0, "it is not refused");

        await GainAsync(_a, _ownsA, 8);
        (await DoneAsync(AskAsync("no device"))).ShouldBe(("ran no device", true));
        (_handlerA.Runs, _handlerB.Runs).ShouldBe((1, 1));
    }

    [Fact]
    public async Task PIP_U_176_What_may_not_wait_for_the_log_is_late_but_never_lost_behind_a_record_that_waits_for_it()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single) { AtOnce = true };
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();
        single.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Lost;
        (await AloneAsync(single, operations, _id)).ShouldBe("ran closed");

        // The worker holds the record of the first one. Whoever asks for the second waits with it, and asks again with the same id.
        var next = Guid.NewGuid();
        var second = operations.InvokeAsync(_p, Handler.Operation, next, Encoding.UTF8.GetBytes("closed"), Ct);
        var away = single.Time.GetUtcNow();
        await single.PumpAsync(PassedAsync(), TimeSpan.FromMilliseconds(100));
        (second.IsCompleted, handler.Runs).ShouldBe((false, 1), "nobody is told that it failed");
        var again = operations.InvokeAsync(_p, Handler.Operation, next, Encoding.UTF8.GetBytes("closed"), Ct);

        single.Log.Broker.PublishFault = null;
        foreach (var asked in new[] { second, again })
        {
            Encoding.UTF8.GetString((await single.PumpAsync(asked, TimeSpan.FromMilliseconds(100))).Body.Span).ShouldBe("ran closed");
        }

        await Eventually.UntilAsync(() => single.Records().Count == 2, ct: Ct);
        handler.Runs.ShouldBe(2);

        async Task<bool> PassedAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(90), single.Time, Ct);
            return single.Time.GetUtcNow() - away >= TimeSpan.FromSeconds(90);
        }
    }

    [Fact]
    public async Task PIP_U_175_A_single_node_reads_the_log_once_for_all_partitions_and_only_what_operations_write()
    {
        await using var single = new IngestHarness();
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), new Handler(single) { Silent = true });
        await single.Log.Writer.AppendAsync([single.Log.Envelope(1, single.Door)], Ct);
        await single.StartAsync();
        var before = single.Log.Broker.Reads.Count;

        for (var partition = 0; partition < 3; partition++)
        {
            await single.PumpAsync(operations.InvokeAsync(partition, Handler.Operation, Guid.NewGuid(), Encoding.UTF8.GetBytes("closed"), Ct), TimeSpan.FromMilliseconds(100));
        }

        single.Log.Broker.Reads.Skip(before).Where(filter => filter.Contains(".log.", StringComparison.Ordinal)).ShouldHaveSingleItem().ShouldEndWith($"wp.log.*.{RecordKinds.Health}");

        // One whose operations nobody repeats after a restart reads nothing.
        await using var unread = Operations(single, new SingleNodeWorkOwnership(), new Handler(single) { RepeatedKinds = [], Silent = true });
        before = single.Log.Broker.Reads.Count;
        await single.PumpAsync(unread.InvokeAsync(_p, Handler.Operation, Guid.NewGuid(), Encoding.UTF8.GetBytes("closed"), Ct), TimeSpan.FromMilliseconds(100));
        single.Log.Broker.Reads.Count.ShouldBe(before);
    }

    private async Task<string> AloneAsync(IngestHarness single, PartitionOperations operations, Guid id) => Encoding.UTF8.GetString((await single.PumpAsync(
        operations.InvokeAsync(_p, Handler.Operation, id, Encoding.UTF8.GetBytes("closed"), Ct), TimeSpan.FromMilliseconds(100))).Body.Span);

    private Guid RecordId() => PartitionOperation.RecordId(_id, _a.Door.Value, 0);

    private PartitionOperations Operations(IngestHarness node, IWorkOwnership ownership, Handler handler) =>
        new(node.Router, ownership, _network, node.Log.Reader, () => [handler], node.Time, node.LoggerFactory.CreateLogger<PartitionOperations>());

    private async Task<(string Answer, bool Here)> AskAsync(string body, Guid? id = null)
    {
        var result = await _operationsA.InvokeAsync(_p, Handler.Operation, id ?? _id, Encoding.UTF8.GetBytes(body), Ct);
        return (Encoding.UTF8.GetString(result.Body.Span), result.Here);
    }

    private Task<T> DoneAsync<T>(Task<T> call) => _a.PumpAsync(call, TimeSpan.FromMilliseconds(100));

    private async Task StartAsync()
    {
        await _a.StartAsync();
        await _b.StartAsync();
    }

    private async Task GainAsync(IngestHarness node, TestWorkOwnership ownership, ulong token)
    {
        ownership.Gain(_p, token);
        await node.Router.OwnershipChangesApplied();
        await Eventually.UntilAsync(() => _network.Listens(_p), ct: Ct);
    }

    private async Task LoseAsync(IngestHarness node, TestWorkOwnership ownership)
    {
        ownership.Lose(_p);
        await _a.PumpAsync(AppliedAsync(), TimeSpan.FromMilliseconds(100));
        await Eventually.UntilAsync(() => !_network.Listens(_p), ct: Ct);

        async Task<bool> AppliedAsync()
        {
            await node.Router.OwnershipChangesApplied();
            return true;
        }
    }

    /// <summary>Writes one record per operation and says what it did.</summary>
    private sealed class Handler(IngestHarness node) : IPartitionOperationHandler
    {
        public const string Operation = "test.position";

        private int _runs;

        public string Name => Operation;

        public IReadOnlyList<string> RepeatedKinds { get; init; } = [RecordKinds.Health];

        public bool AtOnce { get; set; }

        public bool Silent { get; init; }

        public int Runs => Volatile.Read(ref _runs);

        public Exception? Failure { get; set; }

        public Task<bool>? Written { get; set; }

        /// <summary>How often it was told that a record was refused.</summary>
        public int TakenBack { get; private set; }

        /// <summary>It does not know enough yet.</summary>
        public bool NotYet { get; set; }

        public PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation)
        {
            Interlocked.Increment(ref _runs);
            if (NotYet)
            {
                return null;
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            var id = PartitionOperation.RecordId(operation.Id, node.Door.Value, 0);
            var found = operation.IsRecorded(id);
            if (!found && !Silent)
            {
                context.Emit(node.Log.Envelope(1, node.Door) with { Id = id });
            }

            return new PartitionOperationAnswer(Encoding.UTF8.GetBytes((found ? "found " : "ran ") + Encoding.UTF8.GetString(operation.Request.Span)), Written, () => TakenBack++);
        }
    }

    private sealed class Network(TimeProvider time) : IOperationTransport
    {
        private readonly ConcurrentDictionary<int, Func<ReadOnlyMemory<byte>, Task<byte[]>>> _listeners = new();
        private int _requests;

        public int LoseAnswers { get; set; }

        public int Listening => _listeners.Count;

        public int Requests => Volatile.Read(ref _requests);

        public bool Listens(int partition) => _listeners.ContainsKey(partition);

        public async Task<byte[]> RequestAsync(int partition, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var answer = _listeners.TryGetValue(partition, out var handler)
                ? await handler(request).WaitAsync(timeout, time, ct)
                : throw new NoOwnerException("nobody listens");
            return LoseAnswers-- > 0 ? throw new TimeoutException("the answer is lost") : answer;
        }

        public Task<IAsyncDisposable> ListenAsync(int partition, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
        {
            _listeners[partition] = handler;
            return Task.FromResult<IAsyncDisposable>(new Subscription(() => _listeners.TryRemove(new(partition, handler))));
        }

        private sealed class Subscription(Action end) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                end();
                return ValueTask.CompletedTask;
            }
        }
    }
}
