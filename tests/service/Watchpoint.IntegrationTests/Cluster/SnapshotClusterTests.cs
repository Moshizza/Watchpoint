using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Snapshots of the partitions of two nodes of a real cluster (spec STA §8.1, CLU §6).</summary>
[Trait("layer", "I")]
[Trait("spec", "STA")]
[Collection(SerialTiming.Name)]
public sealed class SnapshotClusterTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STA_I_007_Each_node_writes_the_snapshots_of_all_its_partitions_and_of_no_other()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var id = Guid.NewGuid().ToString("N")[..8];
        var settings = ClusterTestNode.Settings("t" + id + "_");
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
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);
        a.OwnedPartitions.ShouldNotBeEmpty();
        b.OwnedPartitions.ShouldNotBeEmpty();

        foreach (var node in new[] { a, b })
        {
            await node.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
            var written = new Written();
            await using var snapshotter = Snapshotter(node, written);

            (await snapshotter.SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();

            written.Partitions.ShouldBe(node.OwnedPartitions, ignoreOrder: true);

            // The final snapshot is collected without the workers: it keeps to the partitions of the node too.
            written.Partitions.Clear();
            (await snapshotter.SnapshotAsync(onWorkers: false, Ct)).ShouldBeTrue();
            written.Partitions.ShouldBe(node.OwnedPartitions, ignoreOrder: true);
        }
    }

    private static Snapshotter Snapshotter(ClusterTestNode node, Written written)
    {
        var loggers = node.Services.GetRequiredService<ILoggerFactory>();
        var ring = new RecentChangesRing(10);

        // No entities: the registry, the types and the summaries are never asked.
        var store = new StateStore(null!, null!, null!, node.Services.GetRequiredService<ILogRecordTypeRegistry>(), new AggregateCounters(), ring,
            new ChangeFanout(ring, loggers.CreateLogger<ChangeFanout>()));
        return new Snapshotter(store, new DispatcherPartitionWork(node.Services), written, [new OneItemEach()], new StateOptions(), TimeProvider.System,
            loggers.CreateLogger<Snapshotter>(), node.Ownership);
    }

    /// <summary>A participant with a changed item in every partition it is asked for.</summary>
    private sealed class OneItemEach : ISnapshotParticipant
    {
        public string Consumer => "things";

        public string Kind => "thing";

        public SnapshotContribution Collect(int partition) => new([new StateItem(Kind, Guid.NewGuid(), partition, "{}"u8.ToArray(), 0)], []);

        public void Restore(int partition, IReadOnlyList<StateItem> items)
        {
        }
    }

    private sealed class Written : IStateStore
    {
        public List<int> Partitions { get; } = [];

        public Task<bool> WriteSnapshotAsync(StateSnapshotBatch batch, CancellationToken ct)
        {
            Partitions.Add(batch.Partition);
            return Task.FromResult(true);
        }

        public IAsyncEnumerable<StateItem> ReadItemsAsync(string kind, IReadOnlyCollection<int> partitions, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, long>> ReadCheckpointsAsync(string consumer, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<int, long>> ReadStreamsAsync(string consumer, CancellationToken ct) => throw new NotSupportedException();
    }
}
