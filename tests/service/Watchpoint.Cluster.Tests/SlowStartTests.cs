using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>
/// Nodes whose KV buckets open late (spec CLU §4, §6, T9.02e): the settle delay and the quorum loss count from the join, not
/// from the start of the process. Until its buckets are open, every KV call of a node fails.
/// </summary>
public sealed class SlowStartTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_085_Nodes_whose_buckets_open_after_the_settle_delay_still_split_the_partitions()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock) { Isolated = true };
        var b = new TestNode(cluster, clock) { Isolated = true };

        // Opening the buckets takes longer than the settle delay; A joins two seconds before B.
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        a.Isolated = false;
        await TestNodes.RunAsync(clock, [a, b], rounds: 2, _step, Ct);
        a.Ownership.OwnedPartitions.ShouldBeEmpty("A has just joined: it does not know the other members yet");
        b.Isolated = false;
        await TestNodes.RunAsync(clock, [a, b], rounds: 10, _step, Ct);

        a.Ownership.OwnedPartitions.Count.ShouldBeInRange(16, 48);
        a.Ownership.OwnedPartitions.Overlaps(b.Ownership.OwnedPartitions).ShouldBeFalse();
        (a.Ownership.OwnedPartitions.Count + b.Ownership.OwnedPartitions.Count).ShouldBe(64);
        a.Ownership.OwnedPartitions.ShouldAllBe(p => Rendezvous.Preferred(LeaseKey.Partition(p).Value, new[] { a.Id, b.Id }) == a.Id);
    }

    [Fact]
    public async Task CLU_U_086_The_settle_delay_starts_once_the_members_were_read()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a], rounds: 1, _step, Ct);

        // B's heartbeats are stored, but its watch of wp_members has not delivered anything: it would think it is alone.
        var b = new TestNode(cluster, clock) { WatchesStalled = true };
        await TestNodes.RunAsync(clock, [b], rounds: 10, _step, Ct);
        b.Membership.State.ShouldBe(NodeState.Active);
        b.Ownership.OwnedPartitions.ShouldBeEmpty();

        b.WatchesStalled = false;
        await TestNodes.RunAsync(clock, [a, b], rounds: 10, _step, Ct);
        a.Ownership.OwnedPartitions.Count.ShouldBeInRange(16, 48);
        b.Ownership.OwnedPartitions.Count.ShouldBe(64 - a.Ownership.OwnedPartitions.Count);
    }

    [Fact]
    public async Task CLU_U_088_The_takeover_grace_of_a_node_that_has_just_joined_starts_after_its_settle_delay()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var settings = new ClusterSettings { TakeoverGrace = TimeSpan.FromSeconds(1) };
        var a = new TestNode(cluster, clock, settings);
        var b = new TestNode(cluster, clock, settings);

        // B joins 3 s after A: A settles while B still waits, and must leave B's partitions alone.
        await TestNodes.RunAsync(clock, [a], rounds: 3, _step, Ct);
        await TestNodes.RunAsync(clock, [a, b], rounds: 10, _step, Ct);
        var ofB = b.Ownership.OwnedPartitions;
        ofB.Count.ShouldBeInRange(16, 48);
        ofB.ShouldBe(Enumerable.Range(0, 64).Where(p => Rendezvous.Preferred(LeaseKey.Partition(p).Value, new[] { a.Id, b.Id }) == b.Id), ignoreOrder: true);

        // A joined node that never acts does not keep its work free for ever.
        var c = new TestNode(cluster, clock, settings);
        await b.Ownership.ReleaseAllAsync(Ct);
        await c.Membership.HeartbeatAsync(Ct);
        await TestNodes.RunAsync(clock, [a], rounds: 6, _step, Ct);
        a.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_087_A_start_longer_than_the_quorum_timeout_is_not_reported_as_a_quorum_loss()
    {
        var clock = new TestClock();
        var node = new TestNode(new TestCluster(), clock) { Isolated = true };

        await TestNodes.RunAsync(clock, [node], rounds: 15, _step, Ct);

        // Without a majority the node refuses writes, but it lost nothing: one warning of its own instead of 3502.
        node.Membership.HasQuorum.ShouldBeFalse();
        node.Membership.State.ShouldBe(NodeState.Joining);
        node.Logs.WithEventId(3502).ShouldBeEmpty();
        node.Logs.WithEventId(3507).Count().ShouldBe(1);

        node.Isolated = false;
        await TestNodes.RunAsync(clock, [node], rounds: 8, _step, Ct);
        node.Membership.HasQuorum.ShouldBeTrue();
        node.Membership.State.ShouldBe(NodeState.Active);
        node.Ownership.OwnedPartitions.Count.ShouldBe(64);
        node.Logs.WithEventId(3503).ShouldBeEmpty("nothing was regained: it is the first quorum");

        // From now on a loss is a loss.
        node.Isolated = true;
        await TestNodes.RunAsync(clock, [node], rounds: 11, _step, Ct);
        node.Logs.WithEventId(3502).Count().ShouldBe(1);
        node.Logs.WithEventId(3507).Count().ShouldBe(1);
        node.Membership.State.ShouldBe(NodeState.Isolated);
        node.Isolated = false;
        await TestNodes.RunAsync(clock, [node], rounds: 1, _step, Ct);
        node.Logs.WithEventId(3503).Count().ShouldBe(1);
    }
}
