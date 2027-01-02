using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;

namespace Watchpoint.Integrations.Tests;

/// <summary>The sink of a connection while a partition of a cluster has no owner (spec IRT §8, PIP §8.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class ClusterSinkTests
{
    private static readonly DeviceKey _stuck = new("root", "stuck");
    private static readonly DeviceKey _free = new("root", "free");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_146_A_partition_without_an_owner_holds_up_only_its_own_reports()
    {
        await using var h = new ConnectionHarness();
        var owner = new TaskCompletionSource();
        await using var sink = Sink(h, owner.Task, clustered: true, out var ids, out var counters);

        sink.ReportEvent(_stuck, "doorPosition.forced", Number(0));
        await h.AdvanceUntilAsync(() => h.Ingest.Calls == 1, TimeSpan.FromMilliseconds(10), "the first report waits in the ingest");
        for (var i = 1; i <= 3; i++)
        {
            sink.ReportEvent(_stuck, "doorPosition.forced", Number(i));
            sink.ReportEvent(_free, "doorPosition.forced", Number(i));
            await h.AdvanceUntilAsync(() => counters.Accepted == i, TimeSpan.FromMilliseconds(10), "the other partition goes on");
        }

        Of(h, ids.Stuck).ShouldBe([0], "one batch at a time: a second one could overtake it");
        sink.Buffered.ShouldBe(4);
        owner.SetResult();
        await h.AdvanceUntilAsync(() => counters.Accepted == 7, TimeSpan.FromMilliseconds(10), "the partition has an owner again");

        Of(h, ids.Stuck).ShouldBe([0, 1, 2, 3], "in order, each once");
        Of(h, ids.Free).ShouldBe([1, 2, 3]);
        sink.Buffered.ShouldBe(0);
    }

    [Fact]
    public async Task IRT_U_147_A_flush_waits_a_second_for_such_a_partition_unless_it_asks_for_a_device_of_it()
    {
        await using var h = new ConnectionHarness();
        var owner = new TaskCompletionSource();
        await using var sink = Sink(h, owner.Task, clustered: true, out _, out var counters);
        sink.ReportEvent(_stuck, "doorPosition.forced");
        sink.ReportEvent(_free, "doorPosition.forced");

        var all = sink.FlushAsync(Ct).AsTask();
        var stuck = sink.FlushAsync([_free, _stuck], Ct).AsTask();
        var settle = sink.SettleAsync("root", "stuck", Ct);
        await Eventually.UntilAsync(() => counters.Accepted == 1 && h.Ingest.Calls == 2, because: "both are sent", ct: Ct);
        all.IsCompleted.ShouldBeFalse("a log that is only slow is waited for");
        var sent = h.Clock.GetUtcNow();

        // In steps: the sender may have worked out how long to wait, and not wait yet. A single step would be lost then.
        await h.AdvanceUntilAsync(() => all.IsCompleted, TimeSpan.FromMilliseconds(100), "the flush waits no longer");
        await all;
        ObservationSink.HoldBackAfter.ShouldBe(TimeSpan.FromSeconds(1));
        (h.Clock.GetUtcNow() - sent).ShouldBeGreaterThanOrEqualTo(ObservationSink.HoldBackAfter);

        // What comes meanwhile does not wait at all.
        sink.ReportEvent(_free, "doorPosition.forced");
        await sink.FlushAsync([_free], Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct);
        counters.Accepted.ShouldBe(2);
        (sink.IsOnItsWay("root", "stuck"), sink.IsOnItsWay("root", "free")).ShouldBe((true, false));
        (stuck.IsCompleted, settle.IsCompleted).ShouldBe((false, false), "a crash now loses the report");

        owner.SetResult();
        await stuck.WaitAsync(TestTimeouts.Default, Ct);
        await settle.WaitAsync(TestTimeouts.Default, Ct);
        sink.IsOnItsWay("root", "stuck").ShouldBeFalse();
    }

    [Fact]
    public async Task IRT_U_148_The_bounds_and_the_stop_of_the_sink_stay()
    {
        await using var h = new ConnectionHarness();
        h.Options.SinkBuffer = 10;
        var sink = Sink(h, new TaskCompletionSource().Task, clustered: true, out _, out var counters);
        for (var i = 0; i < 9; i++)
        {
            sink.ReportEvent(_stuck, "doorPosition.forced");
        }

        var early = sink.FlushAsync(Ct).AsTask();
        await h.AdvanceUntilAsync(() => early.IsCompleted, TimeSpan.FromMilliseconds(100), "there is room");
        sink.ReportEvent(_stuck, "doorPosition.forced");
        var full = sink.FlushAsync(Ct).AsTask();
        await h.AdvanceAsync(ObservationSink.HoldBackAfter * 3);
        full.IsCompleted.ShouldBeFalse("the buffer is full: the connector waits");
        var asked = sink.FlushAsync([_stuck], Ct).AsTask();

        var close = sink.CloseAsync(TimeSpan.FromSeconds(5));
        await h.AdvanceUntilAsync(() => close.IsCompleted, TimeSpan.FromSeconds(1), "the sink ends");

        await close;
        counters.Rejected.ShouldBe(10, "counted, never lost in silence");
        await Should.ThrowAsync<OperationCanceledException>(() => full);
        await Should.ThrowAsync<OperationCanceledException>(() => asked);
    }

    [Fact]
    public async Task IRT_U_149_A_single_node_sends_one_batch_at_a_time_and_a_flush_waits_for_all()
    {
        await using var h = new ConnectionHarness();
        var log = new TaskCompletionSource();
        await using var sink = Sink(h, log.Task, clustered: false, out _, out var counters);
        sink.ReportEvent(_stuck, "doorPosition.forced");
        sink.ReportEvent(_free, "doorPosition.forced");
        var flush = sink.FlushAsync(Ct).AsTask();
        await Eventually.UntilAsync(() => h.Ingest.Calls == 1, because: "both go in one batch", ct: Ct);
        sink.ReportEvent(_free, "doorPosition.forced");
        await h.AdvanceAsync(ObservationSink.HoldBackAfter * 3);

        (h.Ingest.Calls, h.Ingest.Batches[0].Count, flush.IsCompleted, sink.IsOnItsWay("root", "stuck")).ShouldBe((1, 2, false, false));
        log.SetResult();
        await flush.WaitAsync(TestTimeouts.Default, Ct);
        await h.AdvanceUntilAsync(() => counters.Accepted == 3, TimeSpan.FromMilliseconds(10), "the rest follows");
        h.Ingest.Calls.ShouldBe(2);
    }

    private static Dictionary<string, WpValue> Number(int n) => new() { ["n"] = WpValue.Int(n) };

    private static int[] Of(ConnectionHarness h, DeviceId device) =>
        [.. h.Ingest.All.Where(o => o.Device == device).Select(o => (int)o.Payload!["n"].AsInt())];

    /// <summary>A sink with two devices in different partitions; a batch with the first one stays in the ingest until <paramref name="owner"/>.</summary>
    private static ObservationSink Sink(ConnectionHarness h, Task owner, bool clustered, out (DeviceId Stuck, DeviceId Free) ids, out ConnectionCounterSource counters)
    {
        var id = ConnectionId.New();
        var server = h.Registry.AddServer(id, "root");
        var stuck = h.Registry.AddDevice(server, "stuck").Id;
        DeviceId free;
        do
        {
            free = DeviceId.New();
        }
        while (Partitioning.Of(free) == Partitioning.Of(stuck));

        h.Registry.AddDevice(server, "free", id: free);
        ids = (stuck, free);
        h.Ingest.HoldBatch = batch => batch.Any(o => o.Device == stuck) ? owner : null;
        var map = new DeviceMap(h.Logger, id.Value);
        map.Update(DeviceMapSnapshot.Load(h.Registry, id));
        map.MarkRebuilt();
        counters = new ConnectionCounterSource();
        return new ObservationSink(id, h.Ingest, map, counters, _ => { }, h.Options.SinkBuffer, h.Options.UnknownDeviceHold, h.Clock, h.Logger, clustered: clustered);
    }
}
