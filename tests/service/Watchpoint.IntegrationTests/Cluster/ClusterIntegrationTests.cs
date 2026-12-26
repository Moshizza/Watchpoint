using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// The cluster on three real <c>nats-server</c> processes (spec CLU §13): two Watchpoint nodes on servers 0 and 1, server 2
/// is the witness (JetStream member, no Watchpoint role).
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialTiming.Name)]
public sealed class ClusterIntegrationTests
{
    private const long Mb = 1024 * 1024;
    private const int Witness = 2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_001_Three_node_cluster_forms_and_streams_are_R3()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);

        await Eventually.UntilAsync(() => BothActive(a, b), timeout: TimeSpan.FromSeconds(20), because: "both nodes see each other active", ct: Ct);

        await using var client = new NatsConnection(NatsOpts.Default with { Url = nats.ClientUrl(Witness) });
        var js = new NatsJSContext(client);
        var prefix = settings["Cluster:BucketPrefix"];
        string[] streams =
        [
            pipeline.StreamPrefix + "WP_LOG", pipeline.StreamPrefix + "WP_CFG", pipeline.StreamPrefix + "WP_SYS", pipeline.StreamPrefix + "WP_AUT",
            "KV_" + prefix + "leases", "KV_" + prefix + "members", "KV_" + prefix + "join_tokens",
        ];
        foreach (var name in streams)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            StreamInfo info;
            while (true)
            {
                info = (await js.GetStreamAsync(name, cancellationToken: Ct)).Info;
                if ((info.Cluster?.Replicas?.Count == 2 && info.Cluster.Replicas.All(r => r.Current)) || DateTime.UtcNow > deadline)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
            }

            info.Config.NumReplicas.ShouldBe(3, name);
            info.Cluster.ShouldNotBeNull(name).Replicas.ShouldNotBeNull(name).Count.ShouldBe(2, $"{name}: two other peers");
            info.Cluster.Replicas!.ShouldAllBe(r => r.Current, $"{name}: replicas current");
        }
    }

    [Fact]
    public async Task CLU_I_005_A_clock_that_is_off_is_seen_by_the_other_node()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, configure: s => s.AddSingleton<TimeProvider>(new FastClock(TimeSpan.FromSeconds(3))));

        foreach (var (node, sign) in new[] { (a, 1), (b, -1) })
        {
            // As the host hands it to health (HLT §5): over 2 s is an error, over 1 s a warning.
            var collector = new ClockCollector(new HealthNode(node.Id.Value, "self", []), new Watchpoint.Host.Modules.HealthModule.ClockSource(node.Services.GetRequiredService<IClusterClocks>()));
            IReadOnlyList<HealthReading> readings = [];
            await Eventually.UntilAsync(async () => (readings = await collector.CollectAsync(DateTimeOffset.UnixEpoch, Ct)).Count == 1, TimeSpan.FromSeconds(30), "measured", ct: Ct);
            readings[0].Metrics.Single().Value.ShouldBeInRange(2.5m, 3.5m);
            Math.Sign((double)readings[0].Message!.Args["offset"]!).ShouldBe(sign);
        }
    }

    /// <summary>A clock that is ahead; it runs as fast as the others.</summary>
    private sealed class FastClock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + ahead;
    }

    [Fact]
    public async Task CLU_I_002_Leases_are_distributed_and_partitions_split_across_nodes()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);

        await Eventually.UntilAsync(() => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);

        a.OwnedPartitions.Overlaps(b.OwnedPartitions).ShouldBeFalse("one owner per partition");
        a.OwnedPartitions.Count.ShouldBeInRange(16, 48, "rendezvous hashing splits the partitions");
        TestContext.Current.SendDiagnosticMessage($"CLU-I-002: node A owns {a.OwnedPartitions.Count} partitions, node B {b.OwnedPartitions.Count}.");

        // Both nodes read the same owners from wp_leases.
        var leasesOfA = a.Services.GetRequiredService<ILeaseManager>();
        var leasesOfB = b.Services.GetRequiredService<ILeaseManager>();
        await Eventually.UntilAsync(() => leasesOfB.List(LeaseKey.PartitionPrefix).Count == Partitioning.PartitionCount, because: "B watched every lease", ct: Ct);
        foreach (var lease in leasesOfA.List(LeaseKey.PartitionPrefix))
        {
            lease.Key.TryGetPartition(out var partition).ShouldBeTrue();
            lease.Owner.ShouldBe(a.OwnedPartitions.Contains(partition) ? a.Id : b.Id);
            leasesOfB.Find(lease.Key)!.Token.ShouldBe(lease.Token);
        }
    }

    [Fact]
    public async Task CLU_I_004_Witness_down_the_cluster_continues_with_two_of_three()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);
        var ownedByA = a.OwnedPartitions;

        nats.Kill(Witness);

        // Longer than the quorum loss timeout (10 s): a majority (2 of 3) is left, so nothing stops.
        var watchUntil = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < watchUntil)
        {
            a.Membership.HasQuorum.ShouldBeTrue("A keeps its quorum");
            b.Membership.HasQuorum.ShouldBeTrue("B keeps its quorum");
            a.OwnedPartitions.ShouldBe(ownedByA, ignoreOrder: true, "A keeps its partitions");
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Ct);
        }

        a.Logs.WithEventId(3502).ShouldBeEmpty("no isolation");
        a.Logs.WithEventId(3512).ShouldBeEmpty("no lease reached its local deadline");

        // The KV still takes new leases.
        using var acquire = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(Ct, acquire.Token);
        var held = await a.Services.GetRequiredService<ILeaseGate>().WaitUntilHeldAsync("clu-i-004", linked.Token);
        held.IsCancellationRequested.ShouldBeFalse();
        b.Membership.Members.Count(m => m.State == NodeState.Active).ShouldBe(2);
    }

    [Fact]
    public async Task CLU_I_021_Two_nodes_open_the_same_buckets_at_once_without_a_lost_answer()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await using var a = new NatsConnection(NatsOpts.Default with { Url = nats.ClientUrl(0) });
        await using var b = new NatsConnection(NatsOpts.Default with { Url = nats.ClientUrl(1) });
        var id = "t_open_" + Guid.NewGuid().ToString("N")[..8];
        await OpenWhenReadyAsync(a, id);
        await OpenWhenReadyAsync(b, id);

        // Like two nodes starting together: each opens its buckets one after the other. A request that JetStream leaves without
        // an answer throws KvUnavailableException (after 5 s), so passing means that every one was answered.
        async Task OpenAllAsync(NatsConnection node)
        {
            for (var i = 0; i < 9; i++)
            {
                await JetStreamClusterKv.OpenAsync(node, $"{id}_{i}", replicas: 3, Ct);
            }
        }

        await Task.WhenAll(OpenAllAsync(a), OpenAllAsync(b));

        // A bucket that exists with another configuration is updated.
        await JetStreamClusterKv.OpenAsync(a, id + "_grow", replicas: 1, Ct);
        await JetStreamClusterKv.OpenAsync(b, id + "_grow", replicas: 3, Ct);
        (await new NatsJSContext(a).GetStreamAsync($"KV_{id}_grow", cancellationToken: Ct)).Info.Config.NumReplicas.ShouldBe(3);
    }

    [Fact]
    public async Task CLU_I_006_Lease_store_renews_5000_leases_every_2_seconds()
    {
        const int Leases = 5000;
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await using var connection = new NatsConnection(NatsOpts.Default with { Url = nats.ClientUrl(0) });
        var bucket = await OpenWhenReadyAsync(connection, "t_leases_" + Guid.NewGuid().ToString("N")[..8]);
        var settings = new ClusterSettings();
        var manager = new JetStreamLeaseManager(bucket, NodeId.New(), settings, TimeProvider.System, NullLogger.Instance);
        var renewer = new LeaseRenewer(manager, settings, TimeProvider.System, NullLogger.Instance);
        var keys = Enumerable.Range(0, Leases).Select(_ => LeaseKey.Connection(ConnectionId.New())).ToList();
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = settings.RenewalConcurrency, CancellationToken = Ct }, async (key, ct) =>
            (await renewer.AcquireAsync(key, ct)).IsSuccess.ShouldBeTrue());

        var limit = TimingLimits.For(settings.RenewInterval, settings.RenewInterval * 3);
        var rounds = new List<TimeSpan>();
        for (var round = 0; round < 3; round++)
        {
            var started = Stopwatch.GetTimestamp();
            await renewer.RenewAllAsync(Ct);
            rounds.Add(Stopwatch.GetElapsedTime(started));
        }

        TestContext.Current.SendDiagnosticMessage(
            $"CLU-I-006: {Leases} leases renewed (R3) in {string.Join(", ", rounds.Select(r => $"{r.TotalMilliseconds:0} ms"))}.");
        renewer.Held.Count(h => h.IsHeld).ShouldBe(Leases, "every renewal succeeded");
        rounds.Max().ShouldBeLessThan(limit, $"a round renews {Leases} leases within the renew interval");
    }

    [Fact]
    public async Task CLU_U_082_R3_lane_throughput_is_measured()
    {
        const int PerPartition = 2000;
        const int Batch = 100;
        const int Spread = 200;
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (_, pipeline) = Setup();
        var ownership = new TestWorkOwnership();
        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            ownership.Gain(p, (ulong)(p + 1));
        }

        await using var node = await PipelineNode.StartAsync(nats.ClientUrl(0), pipeline, Ct, configure: s => s.AddSingleton<IWorkOwnership>(ownership));

        var (_, unfencedOptions) = Setup();
        await using var unfenced = await PipelineNode.StartAsync(nats.ClientUrl(0), unfencedOptions, Ct);

        // Warm-up of both writers (JIT, stream leaders, the fenced writer's first read of the last sequence).
        var device = PipelineNode.DeviceIn(7);
        foreach (var warm in new[] { node, unfenced })
        {
            for (var sent = 0; sent < 500; sent += Batch)
            {
                await warm.Writer.AppendAsync([.. Enumerable.Range(sent, Batch).Select(n => warm.Envelope(device, n))], Ct);
            }
        }

        // One partition: the lane waits for each replicated ack (fenced appends, CLU §5).
        var started = Stopwatch.GetTimestamp();
        for (var sent = 0; sent < PerPartition; sent += Batch)
        {
            await node.Writer.AppendAsync([.. Enumerable.Range(sent, Batch).Select(n => node.Envelope(device, n))], Ct);
        }

        var onePartition = PerPartition / Stopwatch.GetElapsedTime(started).TotalSeconds;

        // All 64 lanes at once.
        var devices = Enumerable.Range(0, Partitioning.PartitionCount).Select(PipelineNode.DeviceIn).ToList();
        started = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(devices, new ParallelOptions { MaxDegreeOfParallelism = devices.Count, CancellationToken = Ct }, async (d, ct) =>
        {
            for (var sent = 0; sent < Spread; sent += Batch)
            {
                await node.Writer.AppendAsync([.. Enumerable.Range(sent, Batch).Select(n => node.Envelope(d, n))], ct);
            }
        });
        var allPartitions = devices.Count * Spread / Stopwatch.GetElapsedTime(started).TotalSeconds;

        // The same lane without fencing (M1 writer on R3), for comparison.
        started = Stopwatch.GetTimestamp();
        for (var sent = 0; sent < PerPartition; sent += Batch)
        {
            await unfenced.Writer.AppendAsync([.. Enumerable.Range(sent, Batch).Select(n => unfenced.Envelope(device, n))], Ct);
        }

        var unfencedPartition = PerPartition / Stopwatch.GetElapsedTime(started).TotalSeconds;

        var report = $"CLU-U-082 (R3, 3 local nats-server 2.15.2): fenced {onePartition:0} records/s on one partition, {allPartitions:0} records/s over 64 partitions; "
            + $"unfenced {unfencedPartition:0} records/s on one partition.";
        TestContext.Current.SendDiagnosticMessage(report);
        TestContext.Current.AddWarning(report);
        if (onePartition < 2000)
        {
            TestContext.Current.AddWarning("CLU-U-082: below 2,000 records/s per partition the atomic-batch path is required before T9.02 (PIP §5.4).");
        }

        node.Logs.WithEventId(1670).ShouldBeEmpty();
        onePartition.ShouldBeGreaterThan(0);
    }

    /// <summary>Opens an R3 bucket once the new cluster elected its JetStream meta leader.</summary>
    private static async Task<JetStreamClusterKv> OpenWhenReadyAsync(NatsConnection connection, string bucket)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return await JetStreamClusterKv.OpenAsync(connection, bucket, replicas: 3, Ct);
            }
            catch (KvUnavailableException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Ct);
            }
        }
    }

    private static (Dictionary<string, string?> Settings, PipelineOptions Pipeline) Setup()
    {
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
        return (ClusterTestNode.Settings("t" + id + "_"), pipeline);
    }

    private static bool BothActive(ClusterTestNode a, ClusterTestNode b) =>
        a.Membership.Members.Count(m => m.State == NodeState.Active) == 2 && b.Membership.Members.Count(m => m.State == NodeState.Active) == 2;
}
