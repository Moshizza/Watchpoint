using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Npgsql;
using Shouldly;
using Watchpoint.Events.Internal.Live;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Cluster;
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
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>What the clients of a node see of the partitions of the others, on three <c>nats-server</c> processes (spec PIP §7.5).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterStateTests(PostgresContainerFixture postgres)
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

        await using var viewA = new View(devices);
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, viewA.Configure(directory));
        await viewA.StartAsync(a);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "A owns every partition", ct: Ct);

        async Task ReportAsync(ClusterTestNode node, string position) =>
            (await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
                [.. devices.SelectMany(d => new[] { IngestNode.Property(d, connection, position), IngestNode.Event(d, connection) })], Ct))
            .Accepted.ShouldBe(devices.Count * 2);

        // B starts later: it has the states from the log, and only what happens from now on as live events.
        await ReportAsync(a, "open");
        await using var viewB = new View(devices);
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

    /// <summary>
    /// A owns every partition, B none. What A sees come in unchanged is not in the log: B shows it all the same, and knows it when it takes over.
    /// </summary>
    [Fact]
    public async Task STA_I_009_A_node_shows_what_is_stale_on_the_node_that_runs_the_partition()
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

        await using var viewA = new View(devices, TimeSpan.FromSeconds(5));
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, viewA.Configure(directory));
        await viewA.StartAsync(a);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "A owns every partition", ct: Ct);
        await using var viewB = new View(devices, TimeSpan.FromSeconds(5));
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: viewB.Configure(directory));
        await viewB.StartAsync(b);
        await Eventually.UntilAsync(() => viewB.Recovery.Recovered, TimeSpan.FromSeconds(30), "B follows every partition", ct: Ct);

        async Task ReportAsync() =>
            await a.Services.GetRequiredService<IObservationIngest>().IngestAsync([.. devices.Select(d => IngestNode.Property(d, connection, "open"))], Ct);

        await ReportAsync();
        await Eventually.UntilAsync(() => viewA.Has(Quality.Stale) && viewB.Has(Quality.Stale), TimeSpan.FromSeconds(30), "nothing came in for 5 s", ct: Ct);

        // The same value again: nothing for the log.
        await ReportAsync();
        await Eventually.UntilAsync(() => viewB.Has(Quality.Good), TimeSpan.FromSeconds(5), "A sees the values again", ct: Ct);

        nats.Isolate(1);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(60), "B takes over", ct: Ct);
        await Eventually.UntilAsync(() => viewB.Has(Quality.Stale), TimeSpan.FromSeconds(30), "B decides now", ct: Ct);
    }

    /// <summary>
    /// A runs every partition, B follows them. B asks for the erasure of a person: both show the values without, and after B took over, the same old
    /// report does not bring the person back.
    /// </summary>
    [Fact]
    public async Task STA_I_010_An_erased_person_is_gone_on_both_nodes_and_stays_gone_when_the_other_one_takes_over()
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
        devices.ForEach(d => directory.AddDoor(connection, d, TestTypes.DoorWithAccess()));

        await using var viewA = new View(devices);
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, viewA.Configure(directory));
        await viewA.StartAsync(a);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "A owns every partition", ct: Ct);
        await using var viewB = new View(devices);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: viewB.Configure(directory));
        await viewB.StartAsync(b);
        await Eventually.UntilAsync(() => viewB.Recovery.Recovered, TimeSpan.FromSeconds(30), "B follows every partition", ct: Ct);

        var at = TimeProvider.System.GetUtcNow();
        async Task<IngestResult> ReportAsync(ClusterTestNode node, string person, DateTimeOffset source) =>
            await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
                [.. devices.Select(d => IngestNode.Property(d, connection, "open") with { Property = TestTypes.LastAccess, Value = TestTypes.Access("Ann Example", person), SourceTime = source })], Ct);

        (await ReportAsync(a, "h-1", at)).Accepted.ShouldBe(devices.Count);
        await Eventually.UntilAsync(() => viewB.HasAccess(TestTypes.Access("Ann Example", "h-1")), TimeSpan.FromSeconds(10), "B has what A wrote", ct: Ct);

        (await new StatePrivacy(b.Services.GetRequiredService<IPartitionOperations>()).EraseSubjectAsync("h-1", Ct)).ShouldBe(devices.Count);

        await Eventually.UntilAsync(() => viewA.HasAccess(TestTypes.ClearedAccess) && viewB.HasAccess(TestTypes.ClearedAccess), TimeSpan.FromSeconds(10), "both show it without", ct: Ct);
        (await ReportAsync(a, "h-1", at)).Unchanged.ShouldBe(devices.Count);

        nats.Isolate(1);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(60), "B takes over", ct: Ct);
        (await ReportAsync(b, "h-1", at).WaitAsync(TimeSpan.FromSeconds(60), Ct)).Unchanged.ShouldBe(devices.Count);
        viewB.HasAccess(TestTypes.ClearedAccess).ShouldBeTrue();

        // A new access of somebody is shown.
        (await ReportAsync(b, "h-2", TimeProvider.System.GetUtcNow())).Accepted.ShouldBe(devices.Count);
        await Eventually.UntilAsync(() => viewB.HasAccess(TestTypes.Access("Ann Example", "h-2")), TimeSpan.FromSeconds(10), "B has its own", ct: Ct);
    }

    /// <summary>
    /// A runs every partition, B follows them. The log is lost under both: A creates it again, B shows what comes after, each once, A's
    /// snapshots move to the new stream, and B takes over from them.
    /// </summary>
    [Fact]
    public async Task PIP_I_029_Two_nodes_go_on_in_a_log_that_was_replaced_under_them_also_through_a_change_of_owner()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        await using var db = await postgres.CreateDatabaseAsync(nameof(ClusterStateTests), Ct);
        await using var source = NpgsqlDataSource.Create(db.ConnectionString);
        await using (var schema = source.CreateCommand(PostgresProvider.EmbeddedSql("state-tables.sql")))
        {
            await schema.ExecuteNonQueryAsync(Ct);
        }

        var store = new PostgresStateStore(new PostgresSource(source));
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
            RecreateMissingAfter = TimeSpan.Zero,
        };
        var settings = ClusterTestNode.Settings("t" + id + "_");
        var connection = ConnectionId.New();
        var directory = new MemoryDirectory();
        var devices = Enumerable.Range(0, Partitioning.PartitionCount).Select(PipelineNode.DeviceIn).ToList();
        devices.ForEach(d => directory.AddDoor(connection, d));
        void Shared(IServiceCollection services) => services.AddSingleton<IEventLogIdentityStore>(store);

        await using var viewA = new View(devices, persistence: store);
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, viewA.Configure(directory) + Shared);
        var identityA = a.Services.GetRequiredService<IEventLogIdentity>();
        await identityA.StartWatchingAsync(Ct);
        await viewA.StartAsync(a);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "A owns every partition", ct: Ct);
        await using var viewB = new View(devices, persistence: store);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: viewB.Configure(directory) + Shared);
        var identityB = b.Services.GetRequiredService<IEventLogIdentity>();
        await identityB.StartWatchingAsync(Ct);
        await viewB.StartAsync(b);
        await Eventually.UntilAsync(() => viewB.Recovery.Recovered, TimeSpan.FromSeconds(30), "B follows every partition", ct: Ct);

        async Task ReportAsync(ClusterTestNode node, string position) =>
            (await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
                [.. devices.SelectMany(d => new[] { IngestNode.Property(d, connection, position), IngestNode.Event(d, connection) })], Ct))
            .Accepted.ShouldBe(devices.Count * 2);

        // The old log gets well ahead of what the new one will hold.
        for (var i = 0; i < 10; i++)
        {
            await ReportAsync(a, i % 2 == 0 ? "open" : "closed");
        }

        await Eventually.UntilAsync(() => viewB.Shows("closed", 10), TimeSpan.FromSeconds(10), "B has what A wrote", ct: Ct);
        (await viewA.SnapshotAsync()).ShouldBeTrue();
        var before = await a.Services.GetRequiredService<IEventLogReader>().GetLastSequenceAsync(Ct);

        await using (var client = new NatsConnection(new NatsOpts { Url = nats.ClientUrl(0) }))
        {
            await new NatsJSContext(client).DeleteStreamAsync(pipeline.StreamPrefix + "WP_LOG", Ct);
        }

        await Eventually.UntilAsync(() => identityA.Generation(LogStream.Log) == 1 && identityB.Generation(LogStream.Log) == 1,
            TimeSpan.FromSeconds(60), "both nodes see the new stream", ct: Ct);
        await ReportAsync(a, "forced");
        await Eventually.UntilAsync(() => viewB.Shows("forced", 11), TimeSpan.FromSeconds(30), "B shows what A writes to the new stream", ct: Ct);
        await Eventually.UntilAsync(() => viewA.Shows("forced", 11), TimeSpan.FromSeconds(10), "so does A, which owns them", ct: Ct);

        var last = await a.Services.GetRequiredService<IEventLogReader>().GetLastSequenceAsync(Ct);
        last.ShouldBeLessThan(before);
        await Eventually.UntilAsync(
            async () => await viewA.SnapshotAsync()
                && (await store.ReadCheckpointsAsync("state", Ct)).Values.All(s => s <= last)
                && (await store.ReadStreamsAsync("state", Ct)).Values.All(s => s == identityA.Stream(LogStream.Log)),
            TimeSpan.FromSeconds(30), "the stored positions are those of the new stream", ct: Ct);

        // The snapshot B takes over from is behind the log: what A wrote after it is read from there (#496).
        await ReportAsync(a, "closed");
        await Eventually.UntilAsync(() => viewB.Shows("closed", 12), TimeSpan.FromSeconds(10), "B has it too", ct: Ct);
        viewA.ShouldShow("closed", 12);

        nats.Isolate(1);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(60), "B takes over", ct: Ct);
        await ReportAsync(b, "open").WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await Eventually.UntilAsync(() => viewB.Shows("open", 13), TimeSpan.FromSeconds(10), "B has its own", ct: Ct);
        viewB.ShouldShow("open", 13);
        await identityA.StopWatchingAsync();
        await identityB.StopWatchingAsync();
    }

    /// <summary>The state and the live events of a node, as its clients get them.</summary>
    private sealed class View : IEventSourceResolver, IAsyncDisposable
    {
        private readonly ConcurrentDictionary<DeviceId, int> _events = new();
        private readonly List<DeviceId> _devices;
        private readonly FakeRegistryReader _registry = new();
        private readonly FakeTypeCatalog _types = new();
        private readonly PersonalData _personal;
        private StateStore? _store;
        private PersonalStates? _states;
        private StateRecovery? _recovery;
        private StateSharing? _sharing;

        private readonly IStateStore _persistence;
        private Snapshotter? _snapshotter;

        public View(List<DeviceId> devices, TimeSpan? staleAfter = null, IStateStore? persistence = null)
        {
            _persistence = persistence ?? new FakeStateStore();
            _devices = devices;
            _types.Add(staleAfter is null ? TestTypes.DoorWithAccess() : TestTypes.Door(staleAfter));
            _personal = new PersonalData(_types);
            devices.ForEach(d => _registry.CreateDevice(TestEntities.Door(d)));
        }

        public StateRecovery Recovery => _recovery!;

        public async ValueTask DisposeAsync()
        {
            if (_sharing is { } sharing)
            {
                await sharing.StopAsync(CancellationToken.None);
                sharing.Dispose();
            }
        }

        public Action<IServiceCollection> Configure(MemoryDirectory directory) => services =>
        {
            services.AddSingleton<IValueValidator, ValueValidator>();
            services.AddSingleton<IIngestDirectory>(directory);
            services.AddSingleton(_personal);
            services.AddSingleton<IPartitionSubscriber>(StateOf);
            services.AddSingleton<ILastValueSource>(sp => Created(sp)._store!);
            services.AddSingleton<IPartitionOperationHandler>(sp => Created(sp)._states!);
            services.AddSingleton<IPartitionSubscriber>(sp => new LiveEventSubscriber(
                new RecordProjector(sp.GetRequiredService<ILogRecordTypeRegistry>(), this, _personal),
                new EventsTopic(null!, TimeProvider.System),
                NullLogger<LiveEventSubscriber>.Instance));
        };

        /// <summary>Restores the state and starts the pipeline, like the host.</summary>
        public async Task StartAsync(ClusterTestNode node)
        {
            _ = node.Services.GetServices<IPartitionSubscriber>().Count();
            await _sharing!.StartAsync(Ct);
            await Recovery.RestoreAsync(Ct);
            await node.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        }

        public Task<bool> SnapshotAsync() => _snapshotter!.SnapshotAsync(onWorkers: true, Ct);

        public bool Shows(string position, int events) => _devices.All(d => PositionOf(d) == WpValue.Enum(position) && _events.GetValueOrDefault(d) == events);

        public bool HasAccess(WpValue value) => _devices.All(d => value.Equals(_store!.Get(d.Value).Value.Properties[TestTypes.LastAccess].Value));

        public bool Has(Quality quality) => _devices.All(d => _store!.Get(d.Value).Value.Properties[TestTypes.Position].Quality == quality);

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

        private View Created(IServiceProvider services)
        {
            _ = services.GetServices<IPartitionSubscriber>().Count();
            return this;
        }

        private StateSubscriber StateOf(IServiceProvider services)
        {
            var ring = new RecentChangesRing(1_000);
            _store = new StateStore(_types, new FakeStateSummaryEvaluator(), _registry, services.GetRequiredService<ILogRecordTypeRegistry>(), new AggregateCounters(), ring,
                new ChangeFanout(ring, NullLogger<ChangeFanout>.Instance));
            var work = new DispatcherPartitionWork(services);
            var snapshotter = _snapshotter = new Snapshotter(_store, work, _persistence, [], new StateOptions(), TimeProvider.System, NullLogger<Snapshotter>.Instance,
                services.GetRequiredService<IWorkOwnership>());
            _sharing = new StateSharing(_store, work, services.GetRequiredService<IWorkOwnership>(), services.GetRequiredService<IPartitionBroadcast>(), TimeProvider.System, NullLogger<StateSharing>.Instance);
            _recovery = new StateRecovery(_store, snapshotter, _persistence, _registry, TimeProvider.System, NullLogger<StateRecovery>.Instance,
                services.GetRequiredService<IEventLogReader>());
            _states = new PersonalStates(_store, _personal, services.GetRequiredService<ILogRecordTypeRegistry>());
            return new StateSubscriber(_store, new ServerAvailabilityCascade(_registry, work, _store, TimeProvider.System), _recovery, _sharing,
                services.GetRequiredService<IEventLogIdentity>(), _states);
        }
    }
}
