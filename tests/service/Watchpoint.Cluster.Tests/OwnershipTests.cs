using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Ownership of partitions, connections and singletons (spec CLU §6, CLU-U-031…035).</summary>
public sealed class OwnershipTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_031_A_singleton_runs_on_one_node_and_moves_when_its_owner_stops_renewing()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 2, _step, Ct);
        var gateA = a.Gate;
        var gateB = b.Gate;

        var heldByA = await gateA.WaitUntilHeldAsync("registry-outbox", Ct);
        b.Sync();
        var waitingB = gateB.WaitUntilHeldAsync("registry-outbox", Ct).AsTask();
        a.Ownership.IsSingletonOwner("registry-outbox").ShouldBeTrue();
        b.Ownership.IsSingletonOwner("registry-outbox").ShouldBeFalse();

        // A stops renewing (crash): its local deadline cancels its token first, then B takes the lease after expiry.
        for (var i = 0; i < 10 && !waitingB.IsCompleted; i++)
        {
            await clock.WaitForTimersAsync(1, Ct);
            clock.Advance(_step);
            await b.TickAsync(Ct);
            await Task.Yield();
        }

        heldByA.IsCancellationRequested.ShouldBeTrue();
        var heldByB = await waitingB.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        heldByB.IsCancellationRequested.ShouldBeFalse();
        b.Ownership.IsSingletonOwner("registry-outbox").ShouldBeTrue();
        b.Ownership.CurrentToken(LeaseKey.Singleton("registry-outbox")).ShouldNotBeNull();
    }

    [Fact]
    public async Task CLU_U_033_Partitions_are_split_between_pipeline_nodes_without_overlap()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var nodes = new[] { new TestNode(cluster, clock), new TestNode(cluster, clock), new TestNode(cluster, clock) };

        await TestNodes.RunAsync(clock, nodes, rounds: 6, _step, Ct);

        var owned = nodes.Select(n => n.Ownership.OwnedPartitions).ToList();
        owned.Sum(o => o.Count).ShouldBe(64);
        owned.SelectMany(o => o).Distinct().Count().ShouldBe(64);
        owned.ShouldAllBe(o => o.Count >= 10); // rendezvous spreads them
        foreach (var node in nodes)
        {
            foreach (var p in node.Ownership.OwnedPartitions)
            {
                Rendezvous.Preferred(LeaseKey.Partition(p).Value, nodes.Select(n => n.Id)).ShouldBe(node.Id);
                ((IWorkOwnership)node.Ownership).PartitionFence(p).ShouldNotBeNull();
            }
        }
    }

    [Fact]
    public async Task CLU_U_034_When_an_owner_disappears_the_other_nodes_take_its_partitions_after_expiry_with_newer_tokens()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var oldTokens = ofA.ToDictionary(p => p, p => a.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value);
        var gained = new List<WorkOwnershipChange>();
        ((IWorkOwnership)b.Ownership).Changed += gained.Add;

        // A crashes. B is not the preferred node of A's partitions: it waits for expiry (15 s + 2 s skew) and the grace.
        await TestNodes.RunAsync(clock, [b], rounds: 8, _step, Ct);
        b.Ownership.OwnedPartitions.Count.ShouldBe(64 - ofA.Count);
        await TestNodes.RunAsync(clock, [b], rounds: 4, _step, Ct);

        b.Ownership.OwnedPartitions.Count.ShouldBe(64);
        foreach (var p in ofA)
        {
            b.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value.ShouldBeGreaterThan(oldTokens[p]);
        }

        gained.Where(c => c.Gained).Select(c => c.Work.Partition).Order().ShouldBe(ofA.Order());
        gained.ShouldAllBe(c => c.Fence != null);
    }

    [Fact]
    public async Task CLU_U_035_Declared_connections_run_on_integration_nodes_and_are_released_when_removed()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var integration = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Integration });
        var front = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Front, NodeRole.Pipeline });
        var c1 = ConnectionId.From(Guid.CreateVersion7());
        var c2 = ConnectionId.From(Guid.CreateVersion7());
        var work = integration.Ownership;
        var other = front.Ownership;
        work.DeclareConnections([c1, c2]);
        other.DeclareConnections([c1, c2]);

        await TestNodes.RunAsync(clock, [integration, front], rounds: 4, _step, Ct);

        work.OwnsConnection(c1).ShouldBeTrue();
        work.OwnsConnection(c2).ShouldBeTrue();
        other.OwnsConnection(c1).ShouldBeFalse();
        other.ConnectionFence(c1).ShouldBe(work.ConnectionFence(c1)); // known from the watched leases
        work.ConnectionFence(c1).ShouldNotBeNull();
        integration.Ownership.OwnedPartitions.ShouldBeEmpty();

        var lost = new List<WorkOwnershipChange>();
        ((IWorkOwnership)work).Changed += lost.Add;
        work.DeclareConnections([c1]);
        await TestNodes.RunAsync(clock, [integration, front], rounds: 1, _step, Ct);

        work.OwnsConnection(c2).ShouldBeFalse();
        lost.ShouldContain(c => !c.Gained && c.Work.Connection == c2);
        cluster.Leases.Entries[LeaseKey.Connection(c2).Value].Deleted.ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_032_A_single_node_without_the_cluster_module_owns_everything_unfenced()
    {
        var single = new SingleNodeWorkOwnership();
        single.IsClustered.ShouldBeFalse();
        Enumerable.Range(0, 64).ShouldAllBe(p => single.OwnsPartition(p) && single.PartitionFence(p) == null);
        single.OwnsConnection(ConnectionId.From(Guid.CreateVersion7())).ShouldBeTrue();
        var token = await new AlwaysHeldLeaseGate().WaitUntilHeldAsync("scheduler", Ct);
        token.CanBeCanceled.ShouldBeFalse();

        // A cluster of one node also owns all partitions once settled.
        var clock = new TestClock();
        var node = new TestNode(new TestCluster(), clock);
        await TestNodes.RunAsync(clock, [node], rounds: 3, _step, Ct); // joined at the first, settled 4 s later
        node.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }
}
