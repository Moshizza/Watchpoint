using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>An abandoned in-process instance keeps running beside its successor (ADR-003): it must record nothing.</summary>
[Trait("layer", "U")]
[Trait("spec", "IRT")]
public sealed class AbandonedInstanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IRT_U_097_An_abandoned_instance_records_nothing()
    {
        await using var h = new ConnectionHarness();
        var hung = new TaskCompletionSource();
        h.Host.Configure = c => c.OnStop = (stopping, _) => stopping == h.Host.Created[0] ? new ValueTask(hung.Task) : ValueTask.CompletedTask;
        var (id, old) = await AbandonFirstAsync(h);
        var accepted = h.Manager.GetStatus(id).Counters.ObservationsAccepted;
        var rejected = h.Manager.GetStatus(id).Counters.ObservationsRejected;
        var sent = h.Ingest.All.Count;
        var device = new DeviceKey("root", "d1");

        old.Context.Sink.ReportProperty(device, "doorPosition.position", WpValue.Enum("open"));
        old.Context.Sink.ReportEvent(device, "doorPosition.forced");
        old.Context.Sink.ReportDeviceHealth(device, Connectivity.Offline);
        old.Context.Sink.ReportInventoryChanged(Ghost());
        old.Context.Health.Report(ConnectorStatus.Disconnected);
        await Should.ThrowAsync<InvalidOperationException>(async () => await old.Context.Store.SetAsync("cursor", new byte[] { 1 }, Ct));
        await Should.ThrowAsync<InvalidOperationException>(async () => await old.Context.Store.DeleteAsync("cursor", Ct));
        await old.Context.Sink.FlushAsync(Ct);
        await h.RecordedAsync(id);

        h.Ingest.All.Count.ShouldBe(sent, "no observation of the abandoned instance");
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Connected);
        h.Manager.GetStatus(id).Counters.ObservationsAccepted.ShouldBe(accepted);
        h.Manager.GetStatus(id).Counters.ObservationsRejected.ShouldBe(rejected + 7, "every refused report and write is counted");
        h.Registry.ReconciledSnapshot().SelectMany(r => r.Report.Devices).ShouldNotContain(d => d.NativeId == "ghost");
        (await ((IConnectionStoreRepository)h.Repository).LoadAsync(id, Ct)).ShouldBeEmpty();
        h.Logs.WithEventId(1817).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task IRT_U_098_A_description_that_arrives_after_the_abandonment_is_not_reconciled()
    {
        await using var h = new ConnectionHarness();
        var described = new TaskCompletionSource<InventorySnapshot>();
        var asked = new TaskCompletionSource();
        var hold = false;
        h.Host.Configure = c => c.OnDescribe = (_, _) =>
        {
            if (!hold)
            {
                return ValueTask.FromResult(FakeConnector.Inventory());
            }

            hold = false;
            asked.SetResult();
            return new ValueTask<InventorySnapshot>(described.Task);
        };
        var id = await h.StartedAsync();
        await Eventually.UntilAsync(() => h.Registry.ReconciledSnapshot().Count == 1, because: "the first connect reconciles", ct: Ct);
        hold = true;
        var describe = h.Manager.DescribeAndReconcileAsync(id, Ct);
        await asked.Task;

        (await h.Manager.RestartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        described.SetResult(Ghost());

        (await describe).IsSuccess.ShouldBeFalse("the instance that described is gone");
        h.Registry.ReconciledSnapshot().SelectMany(r => r.Report.Devices).ShouldNotContain(d => d.NativeId == "ghost");
    }

    private static InventorySnapshot Ghost() => new(
        [new InventoryServerItem("root", null, "acme.server", "1.0.0", "Acme", new Dictionary<string, WpValue>())],
        [new InventoryDeviceItem("ghost", "root", null, "ac.door", "1.0", "Ghost", new Dictionary<string, WpValue>(), [], [])],
        true);

    // The first instance's stop never ends: it is abandoned, and a second one runs beside it.
    private static async Task<(ConnectionId Id, FakeConnector Old)> AbandonFirstAsync(ConnectionHarness h)
    {
        var id = await h.CreateAsync();
        h.Registry.AddDevice(h.Registry.AddServer(id, "root"), "d1");
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var old = h.Host.Created.Single();

        var restart = h.Manager.RestartAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        await h.AdvanceUntilAsync(() => h.Host.Created.Count == 2, TimeSpan.FromSeconds(1), "the stop is abandoned");
        (await restart).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        return (id, old);
    }
}
