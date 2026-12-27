using Microsoft.Extensions.Time.Testing;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Internal.Nats;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>The marks that prove the end of a quiet stream to a recovery (spec PIP §5.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class EndMarkTests : IDisposable
{
    private static readonly DateTimeOffset _started = new(2026, 12, 26, 3, 0, 0, TimeSpan.Zero);

    private readonly PipelineHarness _harness = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Theory]
    [InlineData("n0", 0.02, 400, 0, "the leader heard from the others after its answer: nothing is written")]
    [InlineData("n0", 0.9, 401, 1, "a quiet stream: nobody was heard after the answer")]
    [InlineData("n1", 0.02, 401, 1, "another server leads now")]
    public async Task PIP_U_135_A_recovery_writes_a_mark_only_when_nobody_was_heard_after_50_ms(string then, double silentSeconds, long end, int marks, string because)
    {
        var time = new FakeTimeProvider();
        var (asked, written) = (0, 0);
        var confirmed = NatsLogBroker.ConfirmedOrMarkedAsync(
            _ => Task.FromResult(asked++ == 0 ? Info("n0", 400, 0.9) : Info(then, 400, silentSeconds)), _ => Task.FromResult(400L + ++written), time, Ct);

        time.Advance(TimeSpan.FromMilliseconds(49));
        (confirmed.IsCompleted, asked).ShouldBe((false, 1));
        time.Advance(TimeSpan.FromMilliseconds(1));

        (await confirmed).End.ShouldBe(end, because);
        written.ShouldBe(marks, because);
    }

    [Fact]
    public async Task PIP_U_135_Without_a_confirmation_there_is_no_end()
    {
        var time = new FakeTimeProvider();
        var confirmed = NatsLogBroker.ConfirmedOrMarkedAsync(
            _ => Task.FromResult(Info("n2", 200, 7)), _ => Task.FromException<long>(new BrokerUnavailableException("no answer")), time, Ct);
        time.Advance(TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<BrokerUnavailableException>(confirmed);
    }

    [Fact]
    public async Task PIP_U_135_One_server_gets_no_mark_and_is_asked_once()
    {
        var asked = 0;
        var alone = new StreamInfo { Config = new StreamConfig(), State = new StreamState { LastSeq = 7 } };
        var confirmed = await NatsLogBroker.ConfirmedOrMarkedAsync(
            _ => Task.FromResult(asked++ == 0 ? alone : throw new InvalidOperationException()), _ => throw new InvalidOperationException(), new FakeTimeProvider(), Ct);
        confirmed.End.ShouldBe(7);
    }

    [Fact]
    public async Task PIP_U_136_One_mark_serves_all_who_wait_and_who_comes_later_shares_the_next()
    {
        var writes = new List<TaskCompletionSource<long>>();
        var began = new SemaphoreSlim(0);
        var shared = new SharedMark(() =>
        {
            var write = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            writes.Add(write);
            began.Release();
            return write.Task;
        });

        var first = shared.WriteAsync(Ct);
        await began.WaitAsync(Ct);
        var waiting = Enumerable.Range(0, 64).Select(_ => shared.WriteAsync(Ct)).ToList(); // the one on its way was written before they asked
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var givesUp = shared.WriteAsync(gone.Token);
        await gone.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(givesUp);

        writes[0].SetException(new BrokerUnavailableException("no answer"));
        await Should.ThrowAsync<BrokerUnavailableException>(first);
        await began.WaitAsync(Ct);
        writes[1].SetResult(12);

        (await Task.WhenAll(waiting)).ShouldAllBe(end => end == 12);
        writes.Count.ShouldBe(2);
    }

    /// <summary>Every way in which something reads the log: whoever adds one adds it here.</summary>
    [Theory]
    [InlineData("a replay of all partitions (recovery, followers, resumed clients)")]
    [InlineData("a replay of one partition")]
    [InlineData("a replay of a global stream (state, alarms, automations, configuration)")]
    [InlineData("a search by time (operations)")]
    [InlineData("a follower of a stream (live events, copies on other nodes, run history)")]
    [InlineData("a durable consumer (history, notifications, archive)")]
    [InlineData("the watcher of the streams")]
    public async Task PIP_U_137_Every_reader_steps_over_the_marks(string reader)
    {
        var from = _harness.Time.GetUtcNow();
        await MarkAsync(LogStream.Log);
        await MarkAsync(LogStream.Sys);
        await _harness.Writer.AppendAsync([_harness.Envelope(1, PipelineHarness.DeviceIn(5))], Ct);
        await _harness.Writer.AppendGlobalAsync(LogStream.Sys, _harness.GlobalEnvelope(1), Ct);
        await MarkAsync(LogStream.Log);
        await MarkAsync(LogStream.Sys);
        await _harness.Writer.AppendAsync([_harness.Envelope(2, PipelineHarness.DeviceIn(5))], Ct);
        await _harness.Writer.AppendGlobalAsync(LogStream.Sys, _harness.GlobalEnvelope(2), Ct);
        await MarkAsync(LogStream.Log);
        await MarkAsync(LogStream.Sys);
        var read = _harness.Reader;
        var all = Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet();
        long[] records = [2, 4];

        switch (reader.Split(" (")[0])
        {
            case "a replay of all partitions":
                (await SequencesAsync(read.ReadPartitionsAsync(all, 1, Ct))).ShouldBe(records);
                (await SequencesAsync(read.ReadPartitionsAsync(all, 1, 3, Ct))).ShouldBe([2]);
                break;
            case "a replay of one partition":
                (await SequencesAsync(read.ReadPartitionAsync(5, 1, Ct))).ShouldBe(records);
                break;
            case "a replay of a global stream":
                (await SequencesAsync(read.ReadGlobalAsync(LogStream.Sys, 1, Ct))).ShouldBe(records);
                (await SequencesAsync(read.ReadGlobalAsync(LogStream.Sys, 1, 3, Ct))).ShouldBe([2]);
                break;
            case "a search by time":
                (await read.FindSequenceAsync(LogStream.Sys, null, from, Ct)).ShouldBe(2);
                (await read.FindSequenceAsync(LogStream.Log, 5, from, 1, Ct)).ShouldBeNull();
                break;
            case "a follower of a stream":
                foreach (var stream in (LogStream[])[LogStream.Log, LogStream.Sys])
                {
                    var seen = new List<long>();
                    await foreach (var batch in _harness.Consumers.FollowAsync(stream, [], 1, 10, TimeSpan.FromSeconds(1), Ct))
                    {
                        seen.AddRange(batch.Records.Select(r => r.Sequence));
                        if (batch.Position == 5)
                        {
                            break; // the last mark
                        }
                    }

                    seen.ShouldBe(records);
                }

                break;
            case "a durable consumer":
                foreach (var stream in (LogStream[])[LogStream.Log, LogStream.Sys])
                {
                    await using var consumer = _harness.Consumers.CreateDurable("history-" + stream, stream, [], new LogConsumerOptions(MaxBatch: 100));
                    await foreach (var batch in consumer.ReadBatchesAsync(Ct))
                    {
                        batch.Records.Select(r => r.Sequence).ShouldBe(records);
                        await batch.AckAsync(Ct);
                        break;
                    }
                }

                break;
            default:
                await using (var watcher = new EventLogWatcher(
                    _harness.Broker, new InMemoryEventLogIdentityStore(),
                    new StreamProvisioner(_harness.Broker, _harness.Options, _harness.Time, _harness.Logger<StreamProvisioner>()),
                    _harness.Options, _harness.Time, _harness.Logger<EventLogWatcher>()))
                {
                    await watcher.CheckAllAsync(Ct);
                    await MarkAsync(LogStream.Log);
                    await watcher.CheckAllAsync(Ct);
                    watcher.Generation(LogStream.Log).ShouldBe(0, "still the same stream");
                }

                break;
        }

        _harness.Logs.WithEventId(1606).ShouldBeEmpty("a mark is not a record that cannot be read");
    }

    [Fact]
    public void PIP_U_137_No_record_can_have_the_subject_of_a_mark()
    {
        foreach (var stream in Enum.GetValues<LogStream>())
        {
            var subject = _harness.Naming.MarkSubject(stream);
            LogNaming.IsMark(subject).ShouldBeTrue();
            LogNaming.Matches(_harness.Naming.StreamSubjects(stream), subject).ShouldBeTrue("the stream takes it");
            _harness.Naming.MarkSubject(_harness.Naming.StreamName(stream)).ShouldBe(subject);
        }

        LogEnvelope.IsValidKind("_end").ShouldBeFalse();
        _harness.Naming.MarkSubject("OTHER").ShouldBeNull();
    }

    private static async Task<List<long>> SequencesAsync(IAsyncEnumerable<LogRecord> records) => await records.Select(r => r.Sequence).ToListAsync(Ct);

    private async Task MarkAsync(LogStream stream) => await _harness.Broker.PublishAsync(
        new BrokerMessage(_harness.Naming.StreamName(stream), _harness.Naming.MarkSubject(stream), Guid.CreateVersion7().ToString("D"), [], []), Ct);

    private static StreamInfo Info(string leader, ulong last, double silentSeconds) => new()
    {
        Config = new StreamConfig(),
        State = new StreamState { LastSeq = last },
        Cluster = new ClusterInfo
        {
            Leader = leader,
            LeaderSince = _started,
            Replicas = [new PeerInfo { Name = "x", Active = TimeSpan.FromSeconds(silentSeconds) }, new PeerInfo { Name = "y", Active = TimeSpan.FromSeconds(9) }],
        },
    };
}
