using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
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
    public async Task IRT_U_106_An_abandoned_instance_records_nothing()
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
    public async Task IRT_U_107_A_description_that_arrives_after_the_abandonment_is_not_reconciled()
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

    [Fact]
    public async Task IRT_U_103_A_hosted_instance_is_ended_before_its_successor_starts_and_the_second_time_gets_its_own_process()
    {
        await using var h = new ConnectionHarness();
        var never = new TaskCompletionSource();
        var ended = new TaskCompletionSource<bool>();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Host.Configure = c =>
        {
            c.OnStop = (_, _) => new ValueTask(never.Task);
            c.OnAbandon = _ => ended.Task;
        };
        var id = await StartedIsolatedAsync(h);
        var old = h.Host.Created.Single();

        var restart = h.Manager.RestartAsync(id, Ct);
        await h.WaitForAsync(id, ConnectionState.Stopping);
        await h.AdvanceUntilAsync(() => old.AbandonCalls == 1, TimeSpan.FromSeconds(1), "the stop is abandoned");
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        await h.Manager.Runtime(id)!.RecordedAsync();
        h.Host.Created.Count.ShouldBe(1, "no successor while the old process has not ended");
        old.Disposed.ShouldBeFalse("nothing more is asked of an abandoned instance");

        ended.SetResult(true);
        (await restart).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Host.OwnProcess.ShouldBe([false, false]);

        restart = h.Manager.RestartAsync(id, Ct);
        await h.AdvanceUntilAsync(() => h.Host.Created.Count == 3, TimeSpan.FromSeconds(1), "abandoned again");
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 3);
        h.Host.OwnProcess.ShouldBe([false, false, true]);
        h.Manager.GetStatus(id).Reason!.Key.ShouldBe("irt.connection.isolatedDidNotStop");
    }

    [Fact]
    public async Task IRT_U_104_A_hosted_instance_whose_start_never_returns_is_ended_though_it_stops()
    {
        await using var h = new ConnectionHarness();
        var never = new TaskCompletionSource();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Host.Configure = c => c.OnStart = (_, _) => new ValueTask(never.Task);
        var id = await h.CreateIsolatedAsync();
        await h.Manager.ActivateAsync(Ct);
        await h.AdvanceUntilAsync(() => h.Manager.GetStatus(id).State == ConnectionState.Faulted, TimeSpan.FromSeconds(1), "the start is hung");
        var first = h.Host.Created[0];

        await h.AdvanceUntilAsync(() => first.AbandonCalls == 1, TimeSpan.FromSeconds(1), "ended by force");
        first.StopCalls.ShouldBe(1, "asked to stop first");
    }

    [Fact]
    public async Task IRT_U_105_A_connection_whose_old_instance_may_still_run_says_so()
    {
        await using var h = new ConnectionHarness();
        var never = new TaskCompletionSource();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Host.Configure = c =>
        {
            c.OnStop = (_, _) => new ValueTask(never.Task);
            c.OnAbandon = _ => Task.FromResult(false);
        };
        var id = await StartedIsolatedAsync(h);

        var restart = h.Manager.RestartAsync(id, Ct);
        await h.AdvanceUntilAsync(() => h.Host.Created.Count == 2, TimeSpan.FromSeconds(1), "the stop is abandoned");
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        h.Manager.GetStatus(id).Reason!.Key.ShouldBe("irt.connection.oldInstanceMayRun");
    }

    [Fact]
    public async Task IRT_U_108_An_instance_that_takes_long_to_end_is_said_and_still_waited_for()
    {
        await using var h = new ConnectionHarness();
        var never = new TaskCompletionSource();
        var ended = new TaskCompletionSource<bool>();
        h.Host.Modes.Add(HostMode.Isolated);
        h.Host.Configure = c =>
        {
            c.OnStop = (_, _) => new ValueTask(never.Task);
            c.OnAbandon = _ => ended.Task;
        };
        var id = await StartedIsolatedAsync(h);
        var old = h.Host.Created.Single();

        var restart = h.Manager.RestartAsync(id, Ct);
        await h.AdvanceUntilAsync(() => old.AbandonCalls == 1, TimeSpan.FromSeconds(1), "the stop is abandoned");
        await h.AdvanceUntilAsync(() => h.Manager.GetStatus(id).Reason?.Key == "irt.connection.oldInstanceStillEnding", TimeSpan.FromSeconds(1), "said after 30 s");
        h.Logs.WithEventId(1818).ShouldHaveSingleItem();
        h.Host.Created.Count.ShouldBe(1, "still no successor");

        ended.SetResult(true);
        (await restart).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Manager.GetStatus(id).Reason.ShouldBeNull();
    }

    [Fact]
    public async Task IRT_U_121_A_connection_says_what_its_host_found_of_an_earlier_instance()
    {
        await using var h = new ConnectionHarness();
        h.Host.Modes.Add(HostMode.Isolated);
        var mayRun = true;
        h.Host.Configure = c => c.OnInitialize = self =>
        {
            // As a remote host asked before the instance starts, also after a node restart.
            self.RaisePredecessorChecked(mayRun);
            return ValueTask.FromResult(Result.Success());
        };
        var id = await StartedIsolatedAsync(h);
        h.Manager.GetStatus(id).Reason!.Key.ShouldBe("irt.connection.oldInstanceMayRun");

        mayRun = false;
        (await h.Manager.RestartAsync(id, Ct)).IsSuccess.ShouldBeTrue();
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);
        h.Manager.GetStatus(id).Reason.ShouldBeNull();
    }

    private static async Task<ConnectionId> StartedIsolatedAsync(ConnectionHarness h)
    {
        var id = await h.CreateIsolatedAsync();
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        return id;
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
