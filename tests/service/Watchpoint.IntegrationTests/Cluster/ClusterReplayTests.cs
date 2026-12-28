using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Log;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Replays on a cluster of which one server is behind (spec PIP §5.4).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterReplayTests
{
    private const long Mb = 1024 * 1024;
    private const int Rounds = 3;
    private const int Records = 1_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// JetStream may place the consumer of a replay on the server that has just come back: its copy of the stream ends before
    /// the records the others stored meanwhile, and it says that nothing is pending (#419).
    /// </summary>
    [Fact]
    public async Task PIP_I_024_A_replay_is_complete_while_a_server_that_came_back_catches_up()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var options = new PipelineOptions
        {
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var node = await PipelineNode.StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, Ct);
        var device = PipelineNode.DeviceIn(5);
        var incomplete = new List<string>();
        var replays = 0;
        for (var round = 0; round < Rounds; round++)
        {
            nats.Isolate(2);
            var sequences = await node.Writer.AppendAsync([.. Enumerable.Range(0, Records).Select(n => node.Envelope(device, n))], Ct);
            nats.Isolate(2, cut: false);

            // One replay after the other, from before the server is back until it has caught up.
            var healed = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(healed) < TimeSpan.FromSeconds(6))
            {
                var count = await node.Reader.ReadPartitionAsync(5, sequences[0], Ct).CountAsync(Ct);
                replays++;
                if (count != Records)
                {
                    incomplete.Add($"{count} after {TimeProvider.System.GetElapsedTime(healed).TotalSeconds:0.0} s");
                }
            }
        }

        incomplete.ShouldBeEmpty($"{replays} replays of {Records} records");
    }

    /// <summary>The same server is asked where the records from a time on begin (spec PIP §8.3): "nowhere" would make a repeated operation run again.</summary>
    [Fact]
    public async Task PIP_I_030_The_records_from_a_time_on_are_found_while_a_server_that_came_back_catches_up()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var options = new PipelineOptions
        {
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var node = await PipelineNode.StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, Ct);
        var wrong = new List<string>();
        var searches = 0;
        for (var round = 0; round < Rounds; round++)
        {
            // A partition of its own in every round: what the server does not have yet is all there is.
            var device = PipelineNode.DeviceIn(5 + round);
            nats.Isolate(2);
            var from = DateTimeOffset.UtcNow.AddMinutes(-1);
            var sequences = await node.Writer.AppendAsync([.. Enumerable.Range(0, Records).Select(n => node.Envelope(device, n))], Ct);
            nats.Isolate(2, cut: false);
            var healed = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(healed) < TimeSpan.FromSeconds(6))
            {
                var found = await node.Reader.FindSequenceAsync(LogStream.Log, 5 + round, from, Ct);
                searches++;
                if (found != sequences[0])
                {
                    wrong.Add($"{found?.ToString(CultureInfo.InvariantCulture) ?? "nothing"} after {TimeProvider.System.GetElapsedTime(healed).TotalSeconds:0.0} s");
                }
            }
        }

        wrong.ShouldBeEmpty($"{searches} searches");
    }

    /// <summary>
    /// The server that was cut off led the stream: when it comes back it takes itself for the leader for a moment, and two servers answer the
    /// same question. Replays, searches by time and single messages must not take "nothing" from it.
    /// </summary>
    [Fact]
    public async Task PIP_I_031_Nothing_is_only_nothing_when_the_reading_reached_the_end_also_beside_a_former_leader()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var options = new PipelineOptions
        {
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var node = await PipelineNode.StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, Ct);
        var broker = node.Services.GetRequiredService<ILogBroker>();
        var stream = node.StreamName(LogStream.Log);
        var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();
        var asked = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var partition = 5 + round;
            var device = PipelineNode.DeviceIn(partition);
            await nats.LeadAsync(stream, 2, Ct);
            nats.Isolate(2);
            var from = DateTimeOffset.UtcNow.AddMinutes(-1);
            var sequences = await node.Writer.AppendAsync([.. Enumerable.Range(0, Records).Select(n => node.Envelope(device, n))], Ct);

            // The end of the stream is of another partition: a replay of this one does not get it.
            var end = (await node.Writer.AppendAsync([node.Envelope(PipelineNode.DeviceIn(40), round)], Ct)).ShouldHaveSingleItem();
            nats.Isolate(2, cut: false);
            var healed = TimeProvider.System.GetTimestamp();
            var ends = new System.Collections.Concurrent.ConcurrentBag<long>();
            await Task.WhenAll(
            [
                // Half of them write marks, so the end moves on: it is never before the last record, and after that there are only marks.
                .. Enumerable.Range(0, 8).Select(i => AskAsync(
                    "end",
                    async () =>
                    {
                        var last = (await broker.GetConfirmedStateAsync(stream, i % 2 == 0, Ct)).LastSequence;
                        ends.Add(last);
                        return Math.Min(last, end);
                    },
                    end)),
                AskAsync("replay", async () => await node.Reader.ReadPartitionAsync(partition, sequences[0], Ct).CountAsync(Ct), Records),
                AskAsync("replay of the rest", async () => await node.Reader.ReadPartitionAsync(partition, sequences[^10], Ct).CountAsync(Ct), 10),
                AskAsync("search", async () => await node.Reader.FindSequenceAsync(LogStream.Log, partition, from, Ct), sequences[0]),
                AskAsync("message", async () => (await broker.GetMessageAsync(stream, sequences[^1], Ct)) is not null, true),
                AskAsync("next message", async () => (await broker.GetNextMessageAsync(stream, sequences[^1], Ct))?.Sequence, sequences[^1]),
            ]);
            var used = node.Services.GetRequiredService<PipelineOptions>();

            // As every reader: "that server is behind" is no answer, another one is asked.
            var after = await BrokerRetry.RunAsync(
                async token => await broker.ReadAsync(stream, [new LogNaming(used).StreamSubjects(LogStream.Log)], end + 1, ends.Max(), token).ToListAsync(token),
                used, TimeProvider.System, NullLogger.Instance, Ct);
            after.ShouldAllBe(m => LogNaming.IsMark(m.Subject));
            after.Count.ShouldBe((int)(ends.Max() - end), "every number up to the last answer is a mark that is stored");

            async Task AskAsync<T>(string what, Func<Task<T>> ask, T expected)
            {
                while (TimeProvider.System.GetElapsedTime(healed) < TimeSpan.FromSeconds(6))
                {
                    try
                    {
                        var answer = await ask();
                        Interlocked.Increment(ref asked);
                        if (!Equals(answer, expected))
                        {
                            wrong.Add($"{what}: {answer} after {TimeProvider.System.GetElapsedTime(healed).TotalSeconds:0.0} s");
                        }
                    }
                    catch (BrokerUnavailableException)
                    {
                        // No answer is not a wrong one.
                    }
                }
            }
        }

        wrong.ShouldBeEmpty($"{asked} answers");
    }

    /// <summary>
    /// The number of the last message can be one that is gone: retention took everything, or a damaged file lost it. The reading ends at the
    /// last one there is, instead of waiting for it.
    /// </summary>
    [Fact]
    public async Task PIP_I_032_A_reading_ends_also_when_the_last_messages_of_the_stream_are_gone()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await using var node = await PipelineNode.StartAsync(
            nats.Urls,
            new PipelineOptions { Replicas = 3, MaxBytes = 64 * Mb, GlobalMaxBytes = 16 * Mb, MinStreamBytes = 8 * Mb, AllowInsecureRemote = true },
            Ct);
        var broker = node.Services.GetRequiredService<ILogBroker>();
        const string Stream = "HOLES";
        await broker.CreateStreamAsync(
            new StreamSettings
            {
                Name = Stream,
                Subjects = ["holes.>"],
                MaxAge = TimeSpan.FromDays(1),
                MaxBytes = 8 * Mb,
                DuplicateWindow = TimeSpan.FromMinutes(2),
                MaxMessageSize = 1024,
                Replicas = 3,
                DenyDelete = false,
                DenyPurge = false,
            },
            Ct);
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var i = 1; i <= 20; i++)
        {
            await broker.PublishAsync(new BrokerMessage(Stream, i <= 10 ? "holes.kept" : "holes.gone", $"m{i}", [], [1]), Ct);
        }

        await nats.PurgeAsync(Stream, "holes.gone", Ct);

        (await broker.GetConfirmedStateAsync(Stream, false, Ct)).LastSequence.ShouldBe(20, "the numbers stay");
        (await CountAsync("holes.kept", 1)).ShouldBe(10);
        (await CountAsync("holes.gone", 1)).ShouldBe(0);
        (await CountAsync("holes.kept", 11)).ShouldBe(0);
        (await broker.FindSequenceAsync(Stream, ["holes.kept"], from, null, Ct)).ShouldBe(1);
        (await broker.FindSequenceAsync(Stream, ["holes.gone"], from, null, Ct)).ShouldBeNull();
        (await broker.GetMessageAsync(Stream, 20, Ct)).ShouldBeNull();
        (await broker.GetNextMessageAsync(Stream, 11, Ct)).ShouldBeNull();

        await nats.PurgeAsync(Stream, ">", Ct);
        (await CountAsync("holes.kept", 1)).ShouldBe(0);
        (await broker.FindSequenceAsync(Stream, ["holes.kept"], from, null, Ct)).ShouldBeNull();
        (await broker.GetNextMessageAsync(Stream, 1, Ct)).ShouldBeNull();

        async Task<int> CountAsync(string filter, long first) => await broker.ReadAsync(Stream, [filter], first, 20, Ct).CountAsync(Ct);
    }

    /// <summary>
    /// A recovery does not wait for a quiet stream: one mark serves all who ask at the same time, no reader sees it, and a log in use gets none.
    /// The other questions never write one.
    /// </summary>
    [Fact]
    public async Task PIP_I_034_A_recovery_proves_the_end_of_a_quiet_log_with_one_mark()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await using var node = await PipelineNode.StartAsync(
            nats.Urls,
            new PipelineOptions { Replicas = 3, MaxBytes = 64 * Mb, GlobalMaxBytes = 16 * Mb, MinStreamBytes = 8 * Mb, AllowInsecureRemote = true },
            Ct);
        var statistics = (ILogBrokerStatistics)node.Services.GetRequiredService<ILogBroker>();
        var stream = node.StreamName(LogStream.Log);
        var device = PipelineNode.DeviceIn(5);
        var sequences = await node.Writer.AppendAsync([.. Enumerable.Range(0, 100).Select(n => node.Envelope(device, n))], Ct);
        var last = sequences[^1];
        var from = DateTimeOffset.UtcNow.AddMinutes(-1);

        await QuietAsync();
        var waited = await MeasureAsync(async () => (await node.Reader.GetLastSequenceAsync(Ct)).ShouldBe(sequences[^1]));
        (await MarksAsync()).ShouldBe(0, "this question can be asked again and again");

        await QuietAsync();
        var ends = Array.Empty<long>();
        var marked = await MeasureAsync(async () => ends = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => node.Reader.GetRecoverySequenceAsync(LogStream.Log, Ct).AsTask())));
        var marks = await MarksAsync();
        // How many there are depends on how long the 64 take to arrive: who comes while one is written shares the next (PIP-U-136 has the exact rule).
        marks.ShouldBeInRange(1, ends.Length / 4, "shared, not one for each");
        Enumerable.Range(1, (int)marks).ShouldAllBe(n => ends.Contains(last + n), "no mark that nobody waited for");
        // The confirmation of a mark is a contact too: who asks the second time after it needs none, and its first answer is the end.
        ends.ShouldAllBe(end => end >= last && end <= last + marks);

        var replayed = await node.Reader.ReadPartitionsAsync(Enumerable.Range(0, 64).ToHashSet(), 1, ends.Max(), Ct).CountAsync(Ct);
        replayed.ShouldBe(100);
        (await node.Reader.FindSequenceAsync(LogStream.Log, null, from, ends.Max(), Ct)).ShouldBe(sequences[0]);
        (await node.Reader.FindSequenceAsync(LogStream.Log, 6, from, ends.Max(), Ct)).ShouldBeNull();

        // In use: the leader hears from the others all the time.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writing = Task.Run(async () =>
        {
            for (var n = 1_000; !stop.IsCancellationRequested; n++)
            {
                await node.Writer.AppendAsync([node.Envelope(device, n)], Ct);
            }
        }, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        var before = await MarksAsync();
        var busy = await MeasureAsync(async () => await node.Reader.GetRecoverySequenceAsync(LogStream.Log, Ct));
        (await MarksAsync()).ShouldBe(before);
        await stop.CancelAsync();
        await writing;

        TestContext.Current.SendDiagnosticMessage(
            $"PIP-I-034: end of a quiet log {waited.TotalMilliseconds:0} ms, for 64 at once in a recovery {marked.TotalMilliseconds:0} ms ({marks} marks), of a log in use {busy.TotalMilliseconds:0} ms.");

        async Task<long> MarksAsync() => (await statistics.ReadStatisticsAsync(stream, [], Ct)).StreamMarks;

        static Task QuietAsync() => Task.Delay(TimeSpan.FromSeconds(2.5), TimeProvider.System, Ct);

        static async Task<TimeSpan> MeasureAsync(Func<Task> ask)
        {
            var started = TimeProvider.System.GetTimestamp();
            await ask();
            return TimeProvider.System.GetElapsedTime(started);
        }
    }
}
