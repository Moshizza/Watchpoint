using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>What people order about the place of work: drain, moves and pins (spec CLU §9, §10, §12).</summary>
public sealed class DrainTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private readonly TestCluster _cluster = new();
    private readonly TestClock _clock = new();
    private readonly Guid _admin = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task RunAsync(TestNode[] nodes, int rounds) => TestNodes.RunAsync(_clock, nodes, rounds, _step, Ct);

    private TestNode Node(IReadOnlySet<NodeRole>? roles = null) => new(_cluster, _clock, roles: roles);

    /// <summary>Starts nodes that declare the same connections, and waits until everything has an owner.</summary>
    private async Task<TestNode[]> StartAsync(int count, params ConnectionId[] connections)
    {
        TestNode[] nodes = [.. Enumerable.Range(0, count).Select(_ => Node())];
        foreach (var node in nodes)
        {
            node.Ownership.DeclareConnections(connections);
        }

        await RunAsync(nodes, 8);
        Everything(nodes, connections);
        return nodes;
    }

    /// <summary>Each partition and connection has one owner.</summary>
    private static void Everything(TestNode[] nodes, ConnectionId[] connections)
    {
        nodes.SelectMany(n => n.Ownership.OwnedPartitions).Order().ShouldBe(Enumerable.Range(0, Partitioning.PartitionCount));
        connections.ShouldAllBe(c => nodes.Count(n => n.Ownership.OwnsConnection(c)) == 1);
    }

    [Fact]
    public async Task CLU_U_070_A_drained_node_gives_everything_away_takes_nothing_and_works_again_when_told_to()
    {
        ConnectionId[] connections = [ConnectionId.New(), ConnectionId.New(), ConnectionId.New(), ConnectionId.New()];
        var nodes = await StartAsync(3, connections);
        var a = nodes[0];
        var singleton = await a.Gate.WaitUntilHeldAsync("reports", Ct);
        a.Renewer.Held.Count.ShouldBeGreaterThan(20);

        var lost = new List<bool>();
        a.Ownership.Changed += change =>
        {
            lock (lost)
            {
                if (!change.Gained && !change.Key.Value.StartsWith(LeaseKey.SingletonPrefix, StringComparison.Ordinal))
                {
                    lost.Add(change.Key.TryGetConnection(out _));
                }
            }
        };
        (await nodes[1].Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 5);
        a.Renewer.Held.ShouldBeEmpty();
        lost.ShouldContain(true);
        lost.SkipWhile(isConnection => isConnection).ShouldAllBe(isConnection => !isConnection, "the connections before the partitions");
        singleton.IsCancellationRequested.ShouldBeTrue();
        Everything(nodes, connections);
        nodes.ShouldAllBe(n => n.Membership.Members.Single(m => m.Id == a.Id).State == NodeState.Drained);
        new Internal.ClusterClientNodeList(nodes[1].Membership).Nodes.ShouldNotContain(n => a.Identity.Endpoints.Contains(n.Url));

        // Also when another node fails, and after a restart of the drained one.
        var again = new TestNode(_cluster, _clock);
        again.Ownership.DeclareConnections(connections);
        (await nodes[1].Control.DrainAsync(again.Id, _admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotFoundCode);
        await RunAsync(nodes, 10);
        a.Renewer.Held.ShouldBeEmpty();
        var asked = a.Gate.WaitUntilHeldAsync("reports", Ct).AsTask();
        asked.IsCompleted.ShouldBeFalse("a drained node runs no singleton");

        (await nodes[2].Control.UndrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 2);
        nodes.ShouldAllBe(n => n.Membership.Members.Single(m => m.Id == a.Id).State == NodeState.Active);
        _clock.Advance(_step);
        await asked.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        for (var i = 0; i < 60; i++)
        {
            await RunAsync(nodes, 1);
            await nodes[1].Rebalancer.CheckAsync(Ct);
        }

        connections.ShouldContain(c => a.Ownership.OwnsConnection(c), "the rebalance gives it work again, and what the drain moved does not have to rest");
        Everything(nodes, connections);
        nodes[1].Audited.Select(r => r.Action.Value).ShouldBe(["cluster.nodeDrained"]);
        nodes[2].Audited.Select(r => r.Action.Value).ShouldBe(["cluster.nodeUndrained"]);
    }

    [Fact]
    public async Task CLU_U_070_A_node_that_restarts_while_it_is_drained_takes_nothing()
    {
        var nodes = await StartAsync(2);
        (await nodes[0].Control.DrainAsync(nodes[1].Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 3);

        // Its loops begin again; the orders are not read yet.
        var orders = new Internal.Placement.PlacementOrders(_cluster.Placement, nodes[1].Settings, _clock);
        var restarted = new OwnershipService(nodes[1].Renewer, nodes[1].Leases, nodes[1].Membership, nodes[1].Quorum, nodes[1].Settings, _clock, nodes[1].Logs.CreateLogger("cluster"),
            moves: nodes[1].Moves, orders: orders);
        await nodes[0].Ownership.ReleaseAllAsync(Ct);
        nodes[1].Sync();
        _clock.Advance(TimeSpan.FromSeconds(8));
        await nodes[1].Membership.HeartbeatAsync(Ct);
        await restarted.ReconcileAsync(Ct);
        restarted.OwnedPartitions.ShouldBeEmpty("nobody knows yet whether it may");
        orders.Read(_cluster.Placement.Entries["orders"]);
        await restarted.ReconcileAsync(Ct);
        restarted.OwnedPartitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_071_The_last_node_that_can_do_the_work_is_not_drained_also_when_two_are_ordered_at_once()
    {
        var nodes = await StartAsync(2);
        TestNode a = nodes[0], b = nodes[1];
        (await a.Control.DrainAsync(NodeId.New(), _admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotFoundCode);

        // b has not seen what a has just written.
        (await a.Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        (await b.Control.DrainAsync(b.Id, _admin, Ct)).ShouldFailWith(ClusterErrors.NoOtherActiveCode);
        (await b.Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess(); // ordered already
        b.Audited.ShouldBeEmpty("it changed nothing");

        // Its only possible successor dies before it got anything: the work stays.
        b.Isolated = true;
        a.Sync();
        for (var i = 0; i < 6; i++)
        {
            _clock.Advance(_step);
            await a.Membership.HeartbeatAsync(Ct);
            await a.Renewer.RenewAllAsync(Ct);
            a.Membership.CheckReachability();
        }

        await RunAsync([a], 10);

        a.Ownership.OwnedPartitions.ShouldNotBeEmpty("a drain never stops work");
        a.Membership.State.ShouldBe(NodeState.Draining);
    }

    [Fact]
    public async Task CLU_U_072_Modules_that_hang_delay_a_drain_by_a_minute_in_all_and_not_the_taking_of_free_leases()
    {
        ConnectionId[] connections = [.. Enumerable.Range(0, 60).Select(_ => ConnectionId.New())];
        var nodes = await StartAsync(2, connections);
        TestNode a = nodes[0], b = nodes[1];
        var hanging = 0;
        ((IWorkOwnership)a.Ownership).OnHandover(async (_, ct) =>
        {
            Interlocked.Increment(ref hanging);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, _clock, ct);
            }
            finally
            {
                Interlocked.Decrement(ref hanging);
            }
        });
        var held = a.Renewer.Held.Count;
        held.ShouldBeGreaterThan(50);
        (await b.Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        a.Sync();

        // The connections go first.
        int Left() => a.Renewer.Held.Count(h => h.Key.TryGetConnection(out _)) is > 0 and var first ? first : a.Renewer.Held.Count;

        var started = _clock.GetUtcNow();
        while (a.Renewer.Held.Count > 0 && _clock.GetUtcNow() - started < TimeSpan.FromMinutes(5))
        {
            var round = a.Ownership.HandOverDueAsync(Ct);
            await Eventually.UntilAsync(() => round.IsCompleted || Volatile.Read(ref hanging) == Math.Min(8, Left()), ct: Ct);
            while (!round.IsCompleted)
            {
                // The rest of the node goes on.
                _clock.Advance(TimeSpan.FromSeconds(1));
                await a.Membership.HeartbeatAsync(Ct);
                await a.Renewer.RenewAllAsync(Ct);
                await a.Ownership.ReconcileAsync(Ct);
                await b.TickAsync(Ct);
                a.Sync();
                await Eventually.UntilAsync(() => round.IsCompleted || Volatile.Read(ref hanging) == Math.Min(8, Left()), ct: Ct);
            }

            await round;
            _clock.Advance(TimeSpan.FromSeconds(1));
            await a.Renewer.RenewAllAsync(Ct);
            a.Sync();
        }

        a.Renewer.Held.ShouldBeEmpty();
        (_clock.GetUtcNow() - started).ShouldBeLessThan(TimeSpan.FromSeconds(100), $"{held} pieces of 15 s each");
        b.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_073_A_connection_is_moved_by_hand_and_stays_where_it_is_pinned()
    {
        ConnectionId[] connections = [ConnectionId.New(), ConnectionId.New()];
        var nodes = await StartAsync(3, connections);
        var connection = connections[0];
        var from = nodes.Single(n => n.Ownership.OwnsConnection(connection));
        var (to, third) = (nodes.First(n => n != from), nodes.Last(n => n != from));

        (await third.Control.MoveAsync(ConnectionId.New(), to.Id, false, _admin, Ct)).ShouldFailWith(ClusterErrors.ConnectionNotFoundCode);
        (await third.Control.MoveAsync(connection, NodeId.New(), false, _admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotFoundCode);
        (await third.Control.MoveAsync(connection, to.Id, pin: true, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 2);
        to.Ownership.OwnsConnection(connection).ShouldBeTrue("at once");
        third.Audited.Select(r => r.Action.Value).ShouldBe(["cluster.connectionPinned", "cluster.connectionMoved"]);
        var pin = third.Orders.PinOf(connection)!;
        (pin.Node, pin.By).ShouldBe((to.Id.Value, _admin));

        // Without a new pin it would come back at the next look.
        var refused = await third.Control.MoveAsync(connection, third.Id, pin: false, _admin, Ct);
        refused.ShouldFailWith(ClusterErrors.MoveConstraintCode);
        refused.Error.Args["reason"].ShouldBe("pin");
        third.Audited.Count.ShouldBe(2);

        (await third.Control.UnpinAsync(connection, _admin, Ct)).ShouldBeSuccess();
        (await third.Control.UnpinAsync(connection, _admin, Ct)).ShouldBeSuccess(); // there is none
        third.Orders.Pins.ShouldBeEmpty();
        third.Audited.Select(r => r.Action.Value).Skip(2).ShouldBe(["cluster.connectionUnpinned"]);
        (await third.Control.MoveAsync(connection, third.Id, pin: false, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 2);
        third.Ownership.OwnsConnection(connection).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_074_A_pin_to_a_node_that_does_not_work_does_not_count_and_the_connection_returns_with_the_node()
    {
        var connection = ConnectionId.New();
        var nodes = await StartAsync(3, connection);
        var pinned = nodes[0];
        (await nodes[1].Control.MoveAsync(connection, pinned.Id, pin: true, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 2);
        pinned.Ownership.OwnsConnection(connection).ShouldBeTrue();
        PinCounts(nodes[1]).ShouldBeTrue();

        (await nodes[1].Control.DrainAsync(pinned.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 3);
        Everything(nodes, [connection]);
        pinned.Ownership.OwnsConnection(connection).ShouldBeFalse("it never keeps a connection stopped");
        PinCounts(nodes[1]).ShouldBeFalse();
        (await nodes[1].Control.MoveAsync(connection, pinned.Id, pin: true, _admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotActiveCode);

        (await nodes[1].Control.UndrainAsync(pinned.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 1);
        PinCounts(nodes[1]).ShouldBeTrue();
        for (var i = 0; i < 40; i++)
        {
            await nodes[1].Rebalancer.CheckAsync(Ct);
            await RunAsync(nodes, 1);
        }

        pinned.Ownership.OwnsConnection(connection).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_074_A_connection_goes_to_no_node_without_the_role()
    {
        var connection = ConnectionId.New();
        TestNode a = Node(), b = Node(new HashSet<NodeRole> { NodeRole.Front, NodeRole.Pipeline });
        a.Ownership.DeclareConnections([connection]);
        await RunAsync([a, b], 8);

        var refused = await a.Control.MoveAsync(connection, b.Id, pin: true, _admin, Ct);
        refused.ShouldFailWith(ClusterErrors.MoveConstraintCode);
        refused.Error.Args["reason"].ShouldBe("eligibility");
        a.Orders.Pins.ShouldBeEmpty();
        var last = await b.Control.DrainAsync(a.Id, _admin, Ct);
        last.ShouldFailWith(ClusterErrors.NoOtherActiveCode);
        last.Error.Args["role"].ShouldBe("integration");
    }

    [Fact]
    public async Task CLU_U_071_A_drained_node_that_is_alone_says_so_and_is_let_work_again_without_the_others()
    {
        ConnectionId[] connections = [ConnectionId.New()];
        var nodes = await StartAsync(2, connections);
        TestNode a = nodes[0], b = nodes[1];
        var status = new Internal.Placement.PlacementStatus(a.Orders, new Internal.Placement.LeasePlacement(Internal.Placement.PlacementEngine.Instance, null, a.Orders), a.Membership);
        var changes = 0;
        status.Changed += () => changes++;
        (await a.Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync(nodes, 5);
        (status.IsDrained, status.IsDrainedAlone).ShouldBe((true, false));

        // The other one fails. Whoever works on the machine of a can rely on it: it takes nothing.
        b.Isolated = true;
        changes = 0;
        await RunAsync([a], 20);
        a.Renewer.Held.ShouldBeEmpty();
        (status.IsDrained, status.IsDrainedAlone).ShouldBe((true, true));
        changes.ShouldBeGreaterThan(0);

        (await a.Control.UndrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync([a], 6);
        Everything([a], connections);
        (status.IsDrained, status.IsDrainedAlone).ShouldBe((false, false));
    }

    [Fact]
    public async Task CLU_U_115_A_drain_and_a_node_without_a_licence()
    {
        var connection = ConnectionId.New();
        DateTimeOffset? until = _clock.GetUtcNow().AddDays(14), later = null;
        TestNode a = new(_cluster, _clock, standbyUntil: () => later), b = new(_cluster, _clock, standbyUntil: () => until);
        a.Ownership.DeclareConnections([connection]);
        b.Ownership.DeclareConnections([connection]);
        await RunAsync([a, b], 8);
        (await b.Control.DrainAsync(a.Id, _admin, Ct)).ShouldFailWith(ClusterErrors.NoOtherActiveCode);

        // Both work, a is drained and then loses its licence too: it still shows that it is drained, until when it has time, and takes nothing.
        until = null;
        await RunAsync([a, b], 8);
        (await b.Control.DrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync([a, b], 8);
        until = later = _clock.GetUtcNow().AddDays(14);
        await RunAsync([a, b], 8);
        b.Membership.Members.Single(m => m.Id == a.Id).ShouldSatisfyAllConditions(m => m.State.ShouldBe(NodeState.Drained), m => m.StandbyUntil.ShouldBe(later));
        a.Renewer.Held.ShouldBeEmpty();
        (b.Membership.State, b.Ownership.OwnedPartitions.Count, b.Ownership.OwnsConnection(connection)).ShouldBe((NodeState.Standby, 64, true));
        new Internal.Placement.PlacementStatus(a.Orders, new Internal.Placement.LeasePlacement(Internal.Placement.PlacementEngine.Instance, null, a.Orders), a.Membership)
            .IsDrainedAlone.ShouldBeFalse("the one on standby does the work");

        // Undrained without a licence it is on standby at once, and the work stays where it is.
        (await b.Control.UndrainAsync(a.Id, _admin, Ct)).ShouldBeSuccess();
        await RunAsync([a, b], 8);
        b.Membership.Members.Single(m => m.Id == a.Id).State.ShouldBe(NodeState.Standby);
        (a.Renewer.Held.Count, b.Ownership.OwnedPartitions.Count).ShouldBe((0, 64));
    }

    private static bool PinCounts(TestNode node) => new Internal.Placement.PlacementStatus(
        node.Orders, new Internal.Placement.LeasePlacement(Internal.Placement.PlacementEngine.Instance, null, node.Orders), node.Membership).Pins.Single().Counts;
}
