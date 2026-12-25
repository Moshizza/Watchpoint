using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Internal;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Nats;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Observations between two real nodes on three <c>nats-server</c> processes (spec PIP §8.1, CLU §7).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterObservationTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// B owns every partition, A runs the connection and owns nothing. B is cut off with its server when it has written the records of a
    /// call and A has no answer yet: A takes the partitions, and every observation is in the log once and in order.
    /// </summary>
    [Fact]
    public async Task PIP_I_026_A_node_without_partitions_passes_its_observations_on_and_none_is_lost_or_doubled_when_their_owner_is_cut_off()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var id = Guid.NewGuid().ToString("N")[..8];
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        var settings = ClusterTestNode.Settings("t" + id + "_");
        var connection = ConnectionId.New();
        var directory = new MemoryDirectory();
        var devices = Enumerable.Range(0, Partitioning.PartitionCount).Select(PipelineNode.DeviceIn).ToList();
        devices.ForEach(d => directory.AddDoor(connection, d));

        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, Configure(directory));
        await b.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "B owns every partition", ct: Ct);
        LosingTransport? transport = null;
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: services =>
        {
            Configure(directory)(services);
            services.AddSingleton<IObservationTransport>(sp => transport = new LosingTransport(
                new NatsObservationTransport(sp.GetRequiredService<NatsConnectionProvider>(), pipeline, NullLogger<NatsObservationTransport>.Instance)));
        });
        await a.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        a.OwnedPartitions.ShouldBeEmpty();

        // One value and one event per partition in each call.
        var ingest = a.Services.GetRequiredService<IObservationIngest>();
        var sent = new List<Observation>();
        string[] positions = ["open", "closed", "forced", "heldOpen"];
        async Task<IngestResult> ReportAsync(string position)
        {
            Observation[] batch = [.. devices.SelectMany(d => new[] { IngestNode.Property(d, connection, position), IngestNode.Event(d, connection) })];
            sent.AddRange(batch);
            return await ingest.IngestAsync(batch, Ct);
        }

        for (var i = 0; i < 40; i++)
        {
            var watch = Stopwatch.StartNew();
            (await ReportAsync(positions[i % positions.Length])).Accepted.ShouldBe(devices.Count * 2);
            if (i is 0 or 39)
            {
                TestContext.Current.SendDiagnosticMessage($"PIP-I-026: call {i} with 128 observations for 64 partitions of the other node: {watch.Elapsed.TotalMilliseconds:0} ms");
            }
        }

        // B writes what A sends it of this call, A does not hear of it, and B is gone. A lane sends what it has at that moment: its request can
        // hold the first observation only, and the second one then waits behind it until the first has an answer.
        transport!.LoseAnswers = true;
        var last = ReportAsync("open");
        await Eventually.UntilAsync(() => transport.Lost.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "B answered for every partition, unheard", ct: Ct);
        var written = (await RecordsAsync(a)).Select(r => r.Envelope.Dev).Skip(sent.Count - (devices.Count * 2)).ToHashSet();
        written.Count.ShouldBe(Partitioning.PartitionCount, "B wrote for every partition what A must not send twice");
        last.IsCompleted.ShouldBeFalse();
        nats.Isolate(1);
        transport.LoseAnswers = false;
        var failover = Stopwatch.StartNew();
        var result = await last.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        TestContext.Current.SendDiagnosticMessage($"PIP-I-026: answered by A {failover.Elapsed.TotalSeconds:0.0} s after the cut");

        (result.Accepted, result.Unchanged, result.Rejected.Count).ShouldBe((sent.Count / 41, 0, 0));
        a.OwnedPartitions.ShouldNotBeEmpty();
        (await ReportAsync("closed").WaitAsync(TimeSpan.FromSeconds(60), Ct)).Rejected.ShouldBeEmpty();
        var log = await RecordsAsync(a);
        log.Select(r => r.Envelope.Id).Order().ShouldBe(sent.Select(o => o.Id).Order(), "each observation once");
        foreach (var group in log.GroupBy(r => r.Envelope.Dev))
        {
            group.Select(r => r.Envelope.Id).ShouldBe(sent.Where(o => o.Device == group.Key).Select(o => o.Id), "in the order of the reports");
        }
    }

    /// <summary>B owns every partition and A joins: partitions move to A one after the other while A goes on reporting for all of them.</summary>
    [Fact]
    public async Task CLU_I_027_Partitions_move_to_a_node_that_joined_while_observations_go_on_and_none_is_lost_or_doubled()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var id = Guid.NewGuid().ToString("N")[..8];
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        var settings = ClusterTestNode.Settings("t" + id + "_");
        settings["Cluster:Rebalance:Enabled"] = "true";
        settings["Cluster:Rebalance:MaxMovesPerMinute"] = "24";
        var connection = ConnectionId.New();
        var directory = new MemoryDirectory();
        var devices = Enumerable.Range(0, Partitioning.PartitionCount).Select(PipelineNode.DeviceIn).ToList();
        devices.ForEach(d => directory.AddDoor(connection, d));
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, Configure(directory));
        await b.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "B owns every partition", ct: Ct);

        var lostAt = new ConcurrentDictionary<int, long>();
        var pauses = new ConcurrentBag<double>();
        b.Ownership.Changed += change => lostAt[change.Work.Partition] = Stopwatch.GetTimestamp();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: Configure(directory));
        a.Ownership.Changed += change =>
        {
            if (change.Gained && lostAt.TryGetValue(change.Work.Partition, out var at))
            {
                pauses.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
            }
        };
        await a.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);

        var ingest = a.Services.GetRequiredService<IObservationIngest>();
        var sent = new List<Observation>();
        var longest = TimeSpan.Zero;
        string[] positions = ["open", "closed", "forced", "heldOpen"];
        var until = DateTime.UtcNow.AddSeconds(90);
        var calls = 0;
        for (var after = 0; after < 5; calls++)
        {
            DateTime.UtcNow.ShouldBeLessThan(until, $"A has {a.OwnedPartitions.Count} partitions; {Told(b)}; {Told(a)}");
            Observation[] batch = [.. devices.SelectMany(d => new[] { IngestNode.Property(d, connection, positions[calls % positions.Length]), IngestNode.Event(d, connection) })];
            sent.AddRange(batch);
            var watch = Stopwatch.StartNew();
            var result = await ingest.IngestAsync(batch, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct);
            longest = watch.Elapsed > longest ? watch.Elapsed : longest;
            (result.Accepted, result.Rejected.Count).ShouldBe((batch.Length, 0));
            after += a.OwnedPartitions.Count == 24 ? 1 : 0;
        }

        a.OwnedPartitions.Overlaps(b.OwnedPartitions).ShouldBeFalse();
        (a.OwnedPartitions.Count, b.OwnedPartitions.Count).ShouldBe((24, 40));
        b.Logs.WithEventId(3532).ShouldBeEmpty();
        TestContext.Current.SendDiagnosticMessage($"CLU-I-027: {calls} calls; 24 partitions at once, pause {pauses.Min():0} ms at least, {pauses.Order().ElementAt(pauses.Count / 2):0} ms median, {pauses.Max():0} ms at most; longest call {longest.TotalMilliseconds:0} ms");
        var log = await RecordsAsync(a);
        log.Select(r => r.Envelope.Id).Order().ShouldBe(sent.Select(o => o.Id).Order(), "each observation once");
        foreach (var group in log.GroupBy(r => r.Envelope.Dev))
        {
            group.Select(r => r.Envelope.Id).ShouldBe(sent.Where(o => o.Device == group.Key).Select(o => o.Id), "in the order of the reports");
        }
    }

    /// <summary>What a node logged about leases and moves, but for what is told for every partition at the start.</summary>
    private static string Told(ClusterTestNode node) => string.Join(" | ", node.Logs.Entries.Where(e => e.EventId is >= 3502 and <= 3540 and not 3507).TakeLast(60).Select(e => $"{e.EventId} {e.RenderedMessage}"));

    private static Action<IServiceCollection> Configure(MemoryDirectory directory) => services =>
    {
        services.AddSingleton<IValueValidator, ValueValidator>();
        services.AddSingleton<IIngestDirectory>(directory);
    };

    private static async Task<List<LogRecord>> RecordsAsync(ClusterTestNode node)
    {
        var records = new List<LogRecord>();
        await foreach (var record in node.Services.GetRequiredService<IEventLogReader>().ReadPartitionsAsync(
            Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet(), 0, Ct))
        {
            records.Add(record);
        }

        return records;
    }

    /// <summary>Loses the answers of the owner while told to.</summary>
    private sealed class LosingTransport(IObservationTransport inner) : IObservationTransport
    {
        private volatile bool _loseAnswers;

        /// <summary>The partitions of which an answer was lost: the owner had written what it answered.</summary>
        public ConcurrentDictionary<int, bool> Lost { get; } = [];

        public bool LoseAnswers
        {
            get => _loseAnswers;
            set => _loseAnswers = value;
        }

        public async Task<byte[]> RequestAsync(int partition, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
        {
            var lose = LoseAnswers;
            var answer = await inner.RequestAsync(partition, request, timeout, ct);
            if (!lose)
            {
                return answer;
            }

            Lost[partition] = true;
            throw new TimeoutException("the answer is lost");
        }

        public Task<IAsyncDisposable> ListenAsync(int partition, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct) =>
            inner.ListenAsync(partition, handler, ct);
    }
}
