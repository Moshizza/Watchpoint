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
    public async Task PIP_U_118_A_single_node_runs_it_on_its_worker_and_sends_and_reads_nothing()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single);
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();
        single.Log.Broker.StateUnavailable = true;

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
    public async Task PIP_U_170_A_single_node_says_that_a_record_is_lost_when_the_handler_asks_for_it()
    {
        await using var single = new IngestHarness();
        var handler = new Handler(single) { MustBeKept = true };
        await using var operations = Operations(single, new SingleNodeWorkOwnership(), handler);
        await single.StartAsync();

        single.Log.Broker.PublishFault = (_, _) => Fakes.PublishFault.Rejected;
        (await Should.ThrowAsync<PipelineException>(AskAsync())).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);

        single.Log.Broker.PublishFault = null;
        (await AskAsync()).ShouldBe("ran closed", "asked again it is done");

        async Task<string> AskAsync() =>
            Encoding.UTF8.GetString((await operations.InvokeAsync(_p, Handler.Operation, Guid.NewGuid(), Encoding.UTF8.GetBytes("closed"), Ct)).Body.Span);
    }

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

        public int Runs => Volatile.Read(ref _runs);

        public Exception? Failure { get; set; }

        public Task<bool>? Written { get; set; }

        /// <summary>A lost record must not be answered as done, on a single node either.</summary>
        public bool MustBeKept { get; set; }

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
            if (!found)
            {
                context.Emit(node.Log.Envelope(1, node.Door) with { Id = id });
            }

            return new PartitionOperationAnswer(Encoding.UTF8.GetBytes((found ? "found " : "ran ") + Encoding.UTF8.GetString(operation.Request.Span)), Written, MustBeKept);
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
