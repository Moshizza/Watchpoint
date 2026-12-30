using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Model.Internal;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Xunit;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The sink of a connection between two real nodes on three <c>nats-server</c> processes (spec IRT §8.3, PIP §8.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "IRT")]
[Collection(SerialTiming.Name)]
public sealed class FirstStatesFailoverTests
{
    private const long Mb = 1024 * 1024;
    private const int Doors = 10_000;
    private const int Changed = 500;
    private const string Position = "doorPosition.position";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// B owns every partition, A runs the connection. B is cut off while the first states are on their way, and doors are forced before A
    /// has the partitions: each report is in the log once, and those of a door in the order they were made.
    /// </summary>
    [Fact]
    public async Task IRT_I_025_The_owner_is_cut_off_during_the_first_states_and_the_order_of_each_device_stays()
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
        var server = new Server(ServerId.New(), new TypeRef(TypeId.FromTrusted("acme.server"), new SemVersion(1, 0, 0)), connection, null, "root", null, "root", LocationId.New(), [],
            new Dictionary<string, WpValue>(), true, false, 1);
        var doors = Enumerable.Range(0, Doors).Select(i => new Device(DeviceId.New(), new TypeRef(TypeId.FromTrusted("ac.door"), new SemVersion(1, 0, 0)), server.Id, null, "d" + i, null,
            "d" + i, server.LocationId, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false,
            DateTimeOffset.UnixEpoch, 1)).ToList();
        doors.ForEach(d => directory.AddDoor(connection, d.Id));

        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, provisionStreams: true, Configure(directory));
        await b.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        await Eventually.UntilAsync(() => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(30), "B owns every partition", ct: Ct);
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, configure: Configure(directory));
        await a.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(Ct);
        a.OwnedPartitions.ShouldBeEmpty();

        var map = new DeviceMap(NullLogger.Instance, connection.Value);
        map.Update(new DeviceMapSnapshot([new MappedServer(server.Id, "root", true)], doors.Select(d => (d, "root"))));
        map.MarkRebuilt();
        var counters = new ConnectionCounterSource();
        await using var sink = new ObservationSink(connection, a.Services.GetRequiredService<IObservationIngest>(), map, counters, _ => { }, 50_000, TimeSpan.FromSeconds(30),
            TimeProvider.System, NullLogger.Instance, clustered: true);

        sink.OnConnection(ConnectorStatus.Connected);
        doors.ForEach(d => sink.ReportProperty(new DeviceKey("root", d.NativeId), Position, WpValue.Enum("closed")));
        await Eventually.UntilAsync(() => counters.Accepted > ObservationSink.BatchSize, TimeSpan.FromSeconds(30), "the first states are on their way", ct: Ct);
        nats.Isolate(1);
        var watch = Stopwatch.StartNew();
        var before = counters.Accepted;
        before.ShouldBeLessThan(Doors, "the cut comes while others wait");

        // Doors whose first state is in, on its way, or waits: from the whole range.
        var forced = Enumerable.Range(0, Changed).Select(i => doors[i * (Doors / Changed)]).ToList();
        foreach (var door in forced)
        {
            sink.ReportProperty(new DeviceKey("root", door.NativeId), Position, WpValue.Enum("forced"));
            sink.ReportEvent(new DeviceKey("root", door.NativeId), "doorPosition.forced");
        }

        const int All = Doors + (2 * Changed);
        await Eventually.UntilAsync(() => counters.Accepted == All, TimeSpan.FromSeconds(90), "A took over and all are in", ct: Ct);
        TestContext.Current.SendDiagnosticMessage($"IRT-I-025: {before} first states before the cut, all {watch.Elapsed.TotalSeconds:0.0} s after it");

        counters.Rejected.ShouldBe(0);
        a.OwnedPartitions.ShouldNotBeEmpty();
        var log = await RecordsAsync(a);
        log.Select(r => r.Envelope.Id).ShouldBeUnique();
        log.Count.ShouldBe(All, "each report once");
        var byDoor = log.GroupBy(r => r.Envelope.Dev!.Value).ToDictionary(g => g.Key, g => g.Select(Shape).ToArray());
        var changed = forced.Select(d => d.Id).ToHashSet();
        var broken = doors.Where(d => !byDoor[d.Id].SequenceEqual(changed.Contains(d.Id) ? ["closed", "forced", "event"] : ["closed"]))
            .Select(d => $"{d.NativeId}: {string.Join(", ", byDoor[d.Id])}");
        broken.ShouldBeEmpty("in the order of the reports");

        string Shape(LogRecord record) => record.Envelope.Kind == RecordKinds.Event
            ? "event"
            : record.BodyAs<PropertyRecordBody>(a.Services.GetRequiredService<ILogRecordTypeRegistry>()).Value.AsEnum();
    }

    private static Action<IServiceCollection> Configure(MemoryDirectory directory) => services =>
    {
        services.AddSingleton<IValueValidator, ValueValidator>();
        services.AddSingleton<Watchpoint.Pipeline.Internal.Ingest.IIngestDirectory>(directory);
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
}
