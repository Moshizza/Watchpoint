using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.IntegrationHost;
using Watchpoint.IntegrationHost.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Values;
using Xunit;
using DeviceKey = Watchpoint.Integration.Abstractions.Model.DeviceKey;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>What an isolated host keeps while its node is busy (spec IHO §5.3, #890).</summary>
public sealed class HostQueueTests
{
    private const int Devices = 50_000;
    private const string Server = "srv";

    private static readonly string[] _paths = ["a.one", "b.two", "c.three"];

    [Fact]
    public async Task IHO_U_083_More_than_100_000_first_reports_in_one_go_all_reach_the_node()
    {
        var ct = TestContext.Current.CancellationToken;
        ProbeConnector probe = new();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        await using var connector = harness.Connector();
        var context = HostHarness.Context();
        (await connector.InitializeAsync(context, ct)).IsSuccess.ShouldBeTrue();
        await connector.StartAsync(ct);
        var sink = probe.Context!.Sink;

        // As a refresh does: one alarm, then every property of every device, and only then a flush.
        sink.ReportEvent(new DeviceKey(Server, "d0"), "alarm.raised");
        for (var i = 0; i < Devices; i++)
        {
            var device = new DeviceKey(Server, "d" + i);
            foreach (var path in _paths)
            {
                sink.ReportProperty(device, path, WpValue.Int(i));
            }
        }

        await sink.FlushAsync(ct);

        context.Sink.Properties.Count.ShouldBe(Devices * _paths.Length);
        context.Sink.Properties.Select(p => (p.Device, p.PropertyPath)).Distinct().Count().ShouldBe(Devices * _paths.Length);
        context.Sink.Events.Count.ShouldBe(1);
        await connector.StopAsync(ct);
    }

    [Fact]
    public void IHO_U_084_A_connector_that_never_flushes_keeps_every_first_state_the_newest_values_and_every_event()
    {
        List<ObservationBatch> sent = [];
        using ObservationBatcher batcher = new(m => sent.Add(m.Observations), maxBatchItems: 1, maxBuffered: 50);

        // The node acknowledges nothing: item 0 is in flight, the rest waits.
        batcher.Enqueue(Health("a", "first"));
        for (var round = 0; round < 100; round++)
        {
            for (var device = 0; device < 40; device++)
            {
                batcher.Enqueue(Property("a", "d" + device, round));
            }

            batcher.Enqueue(ServerProperty("a", round));
            batcher.Enqueue(Event("a", "d" + round));
        }

        batcher.Dropped.ShouldBe(0);
        batcher.Buffered.ShouldBeLessThan(200, "50 until it is full, then one value of each of the 41 properties and the 100 events");
        var all = Drain(batcher, sent);
        all.Count(o => o.Event is not null).ShouldBe(100);
        for (var device = 0; device < 40; device++)
        {
            var values = all.Where(o => o.Property?.Device.NativeId == "d" + device).Select(o => o.Property.Value.IntValue).ToList();
            values.ShouldNotBeEmpty("no property goes missing");
            values[^1].ShouldBe(99, "its newest value");
            values.ShouldBeInOrder();
        }

        all.Last(o => o.ServerProperty is not null).ServerProperty.Value.IntValue.ShouldBe(99);
    }

    [Fact]
    public async Task IHO_U_085_At_the_limit_in_bytes_properties_go_before_health_and_events_and_the_loss_is_said()
    {
        var ct = TestContext.Current.CancellationToken;
        List<ObservationBatch> sent = [];
        var size = ReportQueue.ItemOverhead + (2 * Property("a", "d100", 100).CalculateSize());
        using ObservationBatcher batcher = new(m => sent.Add(m.Observations), maxBatchItems: 1000, maxBuffered: 100_000, maxBytes: 10 * size);
        batcher.Enqueue(Property("a", "first", 1));

        // An event first, then health, then more properties than there is room for; the other instance holds little.
        batcher.Enqueue(Event("a", "d1"));
        batcher.Enqueue(Health("a", "d1"));
        batcher.Enqueue(Property("b", "d100", 100));
        for (var i = 100; i < 150; i++)
        {
            batcher.Enqueue(Property("a", "d" + i, i));
        }

        var lost = batcher.Dropped;
        lost.ShouldBeInRange(43, 45);
        batcher.OnAck(new ObservationAck { Batch = 1 });
        sent[1].Dropped.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, ulong>("a", (ulong)lost), "the instance that holds the most loses first");
        sent[1].Items.Count(o => o.Event is not null).ShouldBe(1);
        sent[1].Items.Count(o => o.DeviceHealth is not null).ShouldBe(1);
        sent[1].Items.Count(o => o.InstanceId == "b").ShouldBe(1);
        sent[1].Items[^1].Property.Value.IntValue.ShouldBe(149, "the oldest property values went");
        batcher.OnAck(new ObservationAck { Batch = 2 });
        (await batcher.FlushAsync("a", ct)).ShouldBe(new SinkFlushResult(0, (int)lost, 0));

        // Only events left: the oldest goes, the last one never, however large it is.
        batcher.Enqueue(Property("a", "first", 1));
        batcher.Enqueue(Health("a", "d1"));
        for (var i = 0; i < 20; i++)
        {
            batcher.Enqueue(Event("a", "e" + i));
        }

        batcher.Enqueue(Event("a", new string('x', 20 * size)));
        batcher.OnAck(new ObservationAck { Batch = 3 });
        sent[3].Items.ShouldHaveSingleItem().Event.Device.NativeId.Length.ShouldBe(20 * size);
        sent[3].Dropped["a"].ShouldBe(21ul, "the health and the 20 events");
    }

    [Fact]
    public async Task IHO_U_086_The_node_counts_what_its_host_lost_for_the_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        ProbeConnector probe = new();
        await using var harness = await HostHarness.StartAsync(_ => probe);
        harness.HostOptionsOf = launch => new HostOptions { HostId = launch.HostId, Endpoint = launch.Endpoint, SessionToken = launch.Token, MaxBufferedBytes = 100_000 };
        await using var connector = harness.Connector();
        using var inner = HostHarness.Context();
        HoldingSink holding = new(inner.Sink, new DeviceKey(Server, "nobody"));
        (await connector.InitializeAsync(new CountingContext(inner) { SinkOverride = holding }, ct)).IsSuccess.ShouldBeTrue();
        await connector.StartAsync(ct);
        var sink = probe.Context!.Sink;
        for (var i = 0; i < 20_000; i++)
        {
            sink.ReportProperty(new DeviceKey(Server, "d" + i), "a.one", WpValue.Int(i));
        }

        var result = await sink.FlushAsync(ct);

        result.Rejected.ShouldBeGreaterThan(0);
        holding.Lost.Sum().ShouldBe(result.Rejected);
        inner.Sink.Properties.Count.ShouldBe(20_000 - result.Rejected);
        await connector.StopAsync(ct);
    }

    private static List<Observation> Drain(ObservationBatcher batcher, List<ObservationBatch> sent)
    {
        for (var next = 1; next <= sent.Count; next++)
        {
            batcher.OnAck(new ObservationAck { Batch = (ulong)next });
        }

        return [.. sent.SelectMany(b => b.Items)];
    }

    private static Observation Property(string instance, string device, long value) =>
        new() { InstanceId = instance, Property = new PropertyReport { Device = new DeviceKey(Server, device).ToProto(), Path = "a.one", Value = WpValue.Int(value).ToProto() } };

    private static Observation ServerProperty(string instance, long value) =>
        new() { InstanceId = instance, ServerProperty = new ServerPropertyReport { ServerNativeId = Server, Path = "a.one", Value = WpValue.Int(value).ToProto() } };

    private static Observation Health(string instance, string device) =>
        new() { InstanceId = instance, DeviceHealth = new DeviceHealthReport { Device = new DeviceKey(Server, device).ToProto(), Connectivity = Watchpoint.Integrations.HostProtocol.Connectivity.Online } };

    private static Observation Event(string instance, string device) =>
        new() { InstanceId = instance, Event = new EventReport { Device = new DeviceKey(Server, device).ToProto(), Path = "alarm.raised" } };
}
