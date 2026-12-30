using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>IRT → PIP, sink durability (integration matrix §2.9), with the in-process probe connector.</summary>
[Trait("layer", "C")]
[Trait("spec", "IRT")]
public sealed class IrtPipContractTests(PostgresContainerFixture postgres)
{
    private const string Position = "doorPosition.position";
    private const string Forced = "doorPosition.forced";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_IRT_PIP_C_001_FlushAsync_completes_only_when_the_records_are_in_JetStream()
    {
        await using var node = await StartAsync(nameof(X_IRT_PIP_C_001_FlushAsync_completes_only_when_the_records_are_in_JetStream));
        var (connection, context) = await ConnectAsync(node, doors: 50);

        for (var i = 0; i < 50; i++)
        {
            context.Sink.ReportProperty(ProbePackage.Door(i), Position, WpValue.Enum(i % 2 == 0 ? "open" : "heldOpen"));
        }

        // First states: only a flush that names their devices waits for them (IRT §8.3).
        var flushed = await context.Sink.FlushAsync([.. Enumerable.Range(0, 50).Select(ProbePackage.Door)], Ct);
        flushed.Accepted.ShouldBe(50);
        flushed.Rejected.ShouldBe(0);

        // Read the stream right away, without waiting: every record is already there.
        var devices = DevicesOf(node, connection);
        var records = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Property).ToList();
        records.Select(r => r.Envelope.Dev!.Value).ToHashSet().SetEquals(devices.Values).ShouldBeTrue("one record per reported door in WP_LOG");

        // Changes: every flush waits for them.
        for (var i = 0; i < 50; i++)
        {
            context.Sink.ReportProperty(ProbePackage.Door(i), Position, WpValue.Enum("closed"));
        }

        flushed = await context.Sink.FlushAsync(Ct);
        flushed.Accepted.ShouldBe(50);
        flushed.Rejected.ShouldBe(0);
        var after = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Property).Skip(records.Count).ToList();
        after.Select(r => r.Envelope.Dev!.Value).ToHashSet().SetEquals(devices.Values).ShouldBeTrue("one more record per door");
    }

    [Fact]
    public async Task X_IRT_PIP_C_002_Unknown_native_ids_are_counted_not_rejected()
    {
        await using var node = await StartAsync(nameof(X_IRT_PIP_C_002_Unknown_native_ids_are_counted_not_rejected));
        node.Get<ConnectionsOptions>().UnknownDeviceHold = TimeSpan.FromSeconds(5); // read when the connection starts
        var (connection, context) = await ConnectAsync(node, doors: 2);

        context.Sink.ReportProperty(ProbePackage.Door(0), Position, WpValue.Enum("open"));
        context.Sink.ReportProperty(new(ProbePackage.ServerNativeId, "not-imported"), Position, WpValue.Enum("open"));
        context.Sink.ReportEvent(new(ProbePackage.ServerNativeId, "not-imported"), Forced);
        var flushed = await context.Sink.FlushAsync([ProbePackage.Door(0)], Ct);

        flushed.Accepted.ShouldBe(1);
        flushed.Rejected.ShouldBe(0);
        flushed.UnknownDevices.ShouldBe(0, "held: a reconcile may still import them (IRT §7.4)");
        await Eventually.UntilAsync(() => node.Get<IConnectionManager>().GetStatus(connection).Counters.UnknownDevices == 2, TestTimeouts.Container,
            "the connection counts the unknown devices", ct: Ct);
        node.Get<IConnectionManager>().GetStatus(connection).Counters.ObservationsRejected.ShouldBe(0);
    }

    [Fact]
    public async Task X_IRT_PIP_C_003_Back_pressure_reaches_FlushAsync_without_blocking_Report()
    {
        var gate = new IngestGate();
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_IRT_PIP_C_003_Back_pressure_reaches_FlushAsync_without_blocking_Report), Ct,
            new ContractNodeOptions { Seed = false, After = services => Decoration.Decorate<IObservationIngest>(services, (inner, _) => gate.Wrap(inner)) });
        var (_, context) = await ConnectAsync(node, doors: 20);

        // The pipeline stalls: ingest calls do not return until the gate opens.
        gate.Close();
        var reporting = Stopwatch.StartNew();
        for (var round = 0; round < 50; round++)
        {
            for (var i = 0; i < 20; i++)
            {
                context.Sink.ReportProperty(ProbePackage.Door(i), Position, WpValue.Enum(round % 2 == 0 ? "open" : "closed"));
            }
        }

        reporting.Stop();
        reporting.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2), "Report* never waits for the pipeline");

        var flush = context.Sink.FlushAsync(Ct).AsTask();
        await Eventually.UntilAsync(() => gate.Waiting > 0, TestTimeouts.Container, "the sink is blocked in ingest", ct: Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        flush.IsCompleted.ShouldBeFalse("FlushAsync waits while the pipeline is stalled");

        gate.Open();
        var flushed = await flush.WaitAsync(TestTimeouts.Container, Ct);
        flushed.Rejected.ShouldBe(0);
        context.Sink.ReportProperty(ProbePackage.Door(0), Position, WpValue.Enum("forced"));
        (await context.Sink.FlushAsync(Ct)).Accepted.ShouldBe(1, "the sink works normally once the pipeline recovers");
    }

    [Fact]
    public async Task X_IRT_PIP_C_005_A_partition_without_an_owner_holds_up_only_its_own_devices()
    {
        var ownership = new TestWorkOwnership();
        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            ownership.Gain(p, 1);
        }

        await using var node = await ContractNode.StartAsync(postgres, nameof(X_IRT_PIP_C_005_A_partition_without_an_owner_holds_up_only_its_own_devices), Ct,
            new ContractNodeOptions { Seed = false, After = services => services.AddSingleton<IWorkOwnership>(ownership) });
        var connecting = ConnectAsync(node, doors: 40);
        await Eventually.UntilAsync(() => ownership.Declared.Count > 0, TestTimeouts.Container, "the connection asks for a node", ct: Ct);
        ownership.Gain(ownership.Declared.Single(), 1);
        var (connection, context) = await connecting;
        var devices = DevicesOf(node, connection);
        await context.Sink.FlushAsync(Ct);
        var stuck = Partitioning.Of(devices[ProbePackage.Door(0).NativeId]);
        var others = Enumerable.Range(0, 40).Where(i => Partitioning.Of(devices[ProbePackage.Door(i).NativeId]) != stuck).ToArray();

        // The owner of one partition is gone: nobody takes its observations until the partition is taken over.
        ownership.Lose(stuck);
        context.Sink.ReportEvent(ProbePackage.Door(0), Forced);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        foreach (var i in others)
        {
            context.Sink.ReportEvent(ProbePackage.Door(i), Forced);
        }

        var reported = Stopwatch.StartNew();
        await Eventually.UntilAsync(async () => (await EventDevicesAsync(node)).Count == others.Length, TimeSpan.FromSeconds(5), "the events of the other partitions", TimeSpan.FromMilliseconds(50), Ct);
        reported.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));
        await context.Sink.FlushAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var first = context.Sink.FlushAsync([ProbePackage.Door(0)], Ct).AsTask();
        first.IsCompleted.ShouldBeFalse("its event is not in the log");

        ownership.Gain(stuck, 2);
        await first.WaitAsync(TestTimeouts.Container, Ct);
        (await EventDevicesAsync(node)).ShouldBe([.. others.Append(0).Select(i => devices[ProbePackage.Door(i).NativeId])], ignoreOrder: true, "each event once");
    }

    [Fact]
    public async Task X_IRT_PIP_C_004_No_event_up_to_the_persisted_cursor_is_lost_in_a_crash()
    {
        await using var node = await StartAsync(nameof(X_IRT_PIP_C_004_No_event_up_to_the_persisted_cursor_is_lost_in_a_crash));
        var (connection, context) = await ConnectAsync(node, doors: 1);
        var origin = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int n) => origin.AddSeconds(n);

        // The connector's pattern: report, flush, then persist the cursor of what was flushed.
        for (var n = 1; n <= 200; n++)
        {
            context.Sink.ReportEvent(ProbePackage.Door(0), Forced, sourceTime: At(n));
        }

        (await context.Sink.FlushAsync(Ct)).Accepted.ShouldBe(200);
        await context.Store.SetAsync("cursor", Encoding.UTF8.GetBytes("200"), Ct);

        // More events that the cursor does not cover yet, then the node dies (no shutdown).
        for (var n = 201; n <= 220; n++)
        {
            context.Sink.ReportEvent(ProbePackage.Door(0), Forced, sourceTime: At(n));
        }

        await node.CrashAsync(Ct);
        await node.StartAgainAsync(Ct);

        // The connector comes back with its cursor, resumes after it, and nothing up to the cursor is missing.
        var restarted = await ProbePackage.ContextAsync(connection, 2);
        var cursor = int.Parse(Encoding.UTF8.GetString((await restarted.Store.GetAsync("cursor", Ct))!), System.Globalization.CultureInfo.InvariantCulture);
        cursor.ShouldBe(200);
        var times = await EventTimesAsync(node);
        Enumerable.Range(1, cursor).Where(n => !times.Contains(At(n))).ShouldBeEmpty("every event up to the cursor is in WP_LOG");

        await Eventually.UntilAsync(() => node.Get<IConnectionManager>().GetStatus(connection).State == ConnectionState.Connected, TestTimeouts.Container,
            "the probe connection connected again", ct: Ct);
        for (var n = cursor + 1; n <= 220; n++)
        {
            restarted.Sink.ReportEvent(ProbePackage.Door(0), Forced, sourceTime: At(n));
        }

        (await restarted.Sink.FlushAsync(Ct)).Rejected.ShouldBe(0);
        times = await EventTimesAsync(node);
        Enumerable.Range(1, 220).Where(n => !times.Contains(At(n))).ShouldBeEmpty("no gap after the replay from the cursor");
    }

    private Task<ContractNode> StartAsync(string name) =>
        ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Seed = false });

    /// <summary>Connects the probe with <paramref name="doors"/> imported doors and waits until they are in its device map.</summary>
    private static async Task<(ConnectionId Id, IConnectorContext Context)> ConnectAsync(ContractNode node, int doors)
    {
        var (connection, context) = await ProbePackage.ConnectAsync(node, ProbePackage.Inventory(doors));
        (await node.Get<IConnectionManager>().DescribeAndReconcileAsync(connection, Ct)).IsSuccess.ShouldBeTrue();
        await Eventually.UntilAsync(() => context.Devices.All.Count == doors, TestTimeouts.Container, "the doors in the device map", ct: Ct);
        return (connection, context);
    }

    private static Dictionary<string, DeviceId> DevicesOf(ContractNode node, ConnectionId connection)
    {
        var registry = node.Get<IRegistryReader>();
        var server = registry.GetServersOfConnection(connection).Single();
        return registry.QueryDevices(new DeviceQuery(Servers: [server.Id]), new Kernel.Paging.PageRequest(500)).Items.ToDictionary(d => d.NativeId, d => d.Id);
    }

    private static async Task<HashSet<DateTimeOffset>> EventTimesAsync(ContractNode node) =>
        [.. (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Event).Select(r => r.Envelope.Src!.Value)];

    private static async Task<List<DeviceId>> EventDevicesAsync(ContractNode node) =>
        [.. (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev is not null).Select(r => r.Envelope.Dev!.Value)];

    /// <summary>Holds every ingest call while closed: a stalled pipeline.</summary>
    private sealed class IngestGate
    {
        private volatile TaskCompletionSource _open = CompletedSource();
        private int _waiting;

        public int Waiting => Volatile.Read(ref _waiting);

        public void Close() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open() => _open.TrySetResult();

        public IObservationIngest Wrap(IObservationIngest inner) => new Gated(inner, this);

        private static TaskCompletionSource CompletedSource()
        {
            var source = new TaskCompletionSource();
            source.SetResult();
            return source;
        }

        private sealed class Gated(IObservationIngest inner, IngestGate gate) : IObservationIngest
        {
            public async ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
            {
                Interlocked.Increment(ref gate._waiting);
                try
                {
                    await gate._open.Task.WaitAsync(ct);
                }
                finally
                {
                    Interlocked.Decrement(ref gate._waiting);
                }

                return await inner.IngestAsync(batch, ct);
            }
        }
    }
}
