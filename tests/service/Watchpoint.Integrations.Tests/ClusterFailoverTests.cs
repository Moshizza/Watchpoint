using System.Text;
using Shouldly;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using ConnectorStatus = Watchpoint.Integration.Abstractions.Context.ConnectionStatus;

namespace Watchpoint.Integrations.Tests;

/// <summary>Connections across a failover (spec CLU §7 step 4, §8; CLU-U-045, CLU-U-051).</summary>
public sealed class ClusterFailoverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_045_A_gained_connection_starts_and_catches_up_from_the_stored_cursor_of_the_previous_owner()
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var connectors = new List<CatchUpConnector>();
        h.Host.OtherFactory = () =>
        {
            var connector = new CatchUpConnector();
            lock (connectors)
            {
                connectors.Add(connector);
            }

            return connector;
        };
        var id = await h.CreateAsync();
        await h.Manager.ActivateAsync(Ct);

        // The first owner runs the connection and stores its cursor in the connection store (database, shared by the nodes).
        ownership.Gain(id, 7);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var first = connectors.ShouldHaveSingleItem();
        await first.Context.Store.SetAsync(CatchUpConnector.CursorKey, Encoding.UTF8.GetBytes("seq-4242"), Ct);

        // The lease moves away (the connector stops), then comes back to this node with a newer token.
        ownership.Lose(id);
        await h.WaitForAsync(id, ConnectionState.Configured, occurrence: 2);
        first.Stopped.ShouldBeTrue();
        ownership.Gain(id, 9);
        await h.WaitForAsync(id, ConnectionState.Connected, occurrence: 2);

        CatchUpConnector second;
        lock (connectors)
        {
            connectors.Count.ShouldBe(2, "a gained connection starts a new connector instance");
            second = connectors[1];
        }

        await Eventually.UntilAsync(() => second.CaughtUpFrom is not null, because: "the new owner catches up", ct: Ct);
        second.CaughtUpFrom.ShouldBe("seq-4242");
    }

    [Fact]
    public async Task CLU_U_051_An_old_owner_whose_session_is_kicked_by_the_new_owner_does_not_restart_its_connector()
    {
        var ownership = new TestWorkOwnership();
        await using var h = new ConnectionHarness { Ownership = ownership };
        var id = await h.CreateAsync();
        ownership.Gain(id, 3);
        await h.Manager.ActivateAsync(Ct);
        await h.WaitForAsync(id, ConnectionState.Connected);
        var connector = h.Host.Created.ShouldHaveSingleItem();

        // The lease is lost; while it stops, the vendor system drops this session because the new owner logged in.
        connector.OnStop = (c, _) =>
        {
            c.Context.Health.Report(ConnectorStatus.Disconnected, ConnectorMessage.Of("vendor.session_replaced"));
            return ValueTask.CompletedTask;
        };
        ownership.Lose(id);
        ownership.HeldElsewhere(id, 4);
        await h.WaitForAsync(id, ConnectionState.Configured, occurrence: 2);

        // Long after any restart backoff: still stopped here, no new session that would kick the new owner back.
        for (var i = 0; i < 10; i++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Yield();
        }

        await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        h.Host.Created.Count.ShouldBe(1);
        h.Manager.GetStatus(id).State.ShouldBe(ConnectionState.Configured);

        // Commands sent with the old token are refused here (the new owner's token is 4).
        var refused = await h.Manager.ExecuteAsync(id, ConnectionRuntimeTests.Command("d1", h.Clock.GetUtcNow().AddSeconds(5)), 3, Ct);
        refused.Message!.Key.ShouldBe("cluster.fence.stale_token");
    }

    /// <summary>A connector that supports catch-up from a cursor kept in its connection store.</summary>
    private sealed class CatchUpConnector : IConnector, IEventCatchUp
    {
        public const string CursorKey = "cursor";

        public IConnectorContext Context { get; private set; } = null!;

        public string? CaughtUpFrom { get; private set; }

        public bool Stopped { get; private set; }

        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
        {
            Context = context;
            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(ConnectionTestResult.Succeeded());

        public ValueTask StartAsync(CancellationToken ct)
        {
            Context.Health.Report(ConnectorStatus.Connected);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync(CancellationToken ct)
        {
            Stopped = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(FakeConnector.Inventory());

        public async ValueTask CatchUpAsync(CancellationToken ct)
        {
            var cursor = await Context.Store.GetAsync(CursorKey, ct);
            CaughtUpFrom = cursor is null ? "(none)" : Encoding.UTF8.GetString(cursor);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
