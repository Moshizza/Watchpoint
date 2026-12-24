using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Events.Internal.Live;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Internal;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Fakes;
using Watchpoint.State.Tests.Support;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>What the clients of a node see of the partitions of the others, on three <c>nats-server</c> processes (spec PIP §7.5).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterStateTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A owns every partition, B none. B has the states and the live events of all of them; it still has each once when A is cut off
    /// and B takes the partitions over.
    /// </summary>
    [Fact]
    public async Task PIP_I_027_A_node_without_partitions_shows_every_state_and_event_and_misses_none_when_it_takes_over()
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

        var viewA = new View(devices);
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, viewA.Configure(directory));
        await viewA.StartAsync(a);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "A owns every partition", ct: Ct);

        async Task ReportAsync(ClusterTestNode node, string position) =>
            (await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
                [.. devices.SelectMany(d => new[] { IngestNode.Property(d, connection, position), IngestNode.Event(d, connection) })], Ct))
            .Accepted.ShouldBe(devices.Count * 2);

        // B starts later: it has the states from the log, and only what happens from now on as live events.
        await ReportAsync(a, "open");
        var viewB = new View(devices);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: viewB.Configure(directory));
        await viewB.StartAsync(b);
        await Eventually.UntilAsync(() => viewB.Recovery.Recovered, TimeSpan.FromSeconds(30), "B follows every partition", ct: Ct);
        b.OwnedPartitions.ShouldBeEmpty();
        viewB.ShouldShow("open", 0);

        for (var i = 0; i < 20; i++)
        {
            await ReportAsync(a, i % 2 == 0 ? "closed" : "open");
        }

        await Eventually.UntilAsync(() => viewB.Shows("open", 20), TimeSpan.FromSeconds(10), "B has what A wrote", ct: Ct);

        await ReportAsync(a, "closed");
        nats.Isolate(1);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(60), "B takes over", ct: Ct);
        await ReportAsync(b, "forced").WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await Eventually.UntilAsync(() => viewB.Shows("forced", 22), TimeSpan.FromSeconds(10), "B has its own", ct: Ct);
        viewB.ShouldShow("forced", 22);
    }

    /// <summary>The state and the live events of a node, as its clients get them.</summary>
    private sealed class View : IEventSourceResolver
    {
        private readonly ConcurrentDictionary<DeviceId, int> _events = new();
        private readonly List<DeviceId> _devices;
        private readonly FakeRegistryReader _registry = new();
        private readonly FakeTypeCatalog _types = new();
        private StateStore? _store;
        private StateRecovery? _recovery;

        public View(List<DeviceId> devices)
        {
            _devices = devices;
            _types.Add(TestTypes.Door());
            devices.ForEach(d => _registry.CreateDevice(TestEntities.Door(d)));
        }

        public StateRecovery Recovery => _recovery!;

        public Action<IServiceCollection> Configure(MemoryDirectory directory) => services =>
        {
            services.AddSingleton<IValueValidator, ValueValidator>();
            services.AddSingleton<IIngestDirectory>(directory);
            services.AddSingleton<IPartitionSubscriber>(StateOf);
            services.AddSingleton<IPartitionSubscriber>(sp => new LiveEventSubscriber(
                new RecordProjector(sp.GetRequiredService<ILogRecordTypeRegistry>(), this, _types),
                new EventsTopic(null!, TimeProvider.System),
                NullLogger<LiveEventSubscriber>.Instance));
        };

        /// <summary>Restores the state and starts the pipeline, like the host.</summary>
        public async Task StartAsync(ClusterTestNode node)
        {
            _ = node.Services.GetServices<IPartitionSubscriber>().Count();
            await Recovery.RestoreAsync(Ct);
            await node.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        }

        public bool Shows(string position, int events) => _devices.All(d => PositionOf(d) == WpValue.Enum(position) && _events.GetValueOrDefault(d) == events);

        public void ShouldShow(string position, int events)
        {
            _devices.Select(PositionOf).Distinct().ShouldBe([WpValue.Enum(position)]);
            _devices.Select(d => _events.GetValueOrDefault(d)).Distinct().ShouldBe([events]);
        }

        /// <summary>Asked once for each event that goes to the live topic.</summary>
        public ResolvedSource? ForDevice(DeviceId device)
        {
            _events.AddOrUpdate(device, 1, (_, n) => n + 1);
            return null;
        }

        public ResolvedSource? ForServer(ServerId server) => null;

        private WpValue? PositionOf(DeviceId device) => _store!.Get(device.Value).Value.Properties[TestTypes.Position].Value;

        private StateSubscriber StateOf(IServiceProvider services)
        {
            var ring = new RecentChangesRing(1_000);
            _store = new StateStore(_types, new FakeStateSummaryEvaluator(), _registry, services.GetRequiredService<ILogRecordTypeRegistry>(), new AggregateCounters(), ring,
                new ChangeFanout(ring, NullLogger<ChangeFanout>.Instance));
            var work = new DispatcherPartitionWork(services);
            var persistence = new FakeStateStore();
            var snapshotter = new Snapshotter(_store, work, persistence, [], new StateOptions(), TimeProvider.System, NullLogger<Snapshotter>.Instance);
            _recovery = new StateRecovery(_store, snapshotter, persistence, _registry, TimeProvider.System, NullLogger<StateRecovery>.Instance);
            return new StateSubscriber(_store, new ServerAvailabilityCascade(_registry, work, _store, TimeProvider.System), _recovery);
        }
    }
}
