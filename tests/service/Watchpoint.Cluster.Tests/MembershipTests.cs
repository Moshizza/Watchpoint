using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Membership, join tokens, secrets bundle and quorum (spec CLU §4, CLU-U-001…012, CLU-U-081).</summary>
public sealed class MembershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_001_Heartbeats_are_written_every_interval_with_roles_state_version_and_load()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = node.Membership.RunAsync(cts.Token);

        await Eventually.UntilAsync(() => cluster.Members.Entries.Count == 1, ct: Ct);
        var first = cluster.Members.Entries.Values.Single();
        for (var i = 1; i <= 3; i++)
        {
            await clock.WaitForTimersAsync(1, Ct);
            clock.Advance(node.Settings.HeartbeatInterval);
            var expected = first.Revision + (ulong)i;
            await Eventually.UntilAsync(() => cluster.Members.Entries.Values.Single().Revision >= expected, ct: Ct);
        }

        var stored = MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(node.Id)]).ShouldNotBeNull();
        stored.Id.ShouldBe(node.Id);
        stored.Roles.ShouldBe(Enum.GetValues<NodeRole>().ToHashSet());
        stored.State.ShouldBe(NodeState.Active);
        stored.Version.ShouldBe("1.2.3");
        stored.LastHeartbeat.ShouldBe(clock.GetUtcNow());
        stored.Load.ShouldBe(NodeLoad.Empty);
        stored.SiteId.ShouldBe(cluster.SiteId);
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(loop);
    }

    [Fact]
    public void CLU_U_107_The_clock_of_another_node_is_measured_by_its_youngest_heartbeats()
    {
        var clock = new TestClock();
        var clocks = new PeerClocks(new ClusterSettings(), clock);
        var peer = NodeId.New();
        void Beat(double ahead, double late, NodeState state = NodeState.Active)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            var now = clock.GetUtcNow();
            clocks.Seen(new NodeInfo(peer, "b", new HashSet<NodeRole>(), state, "1", [], "linux", now.AddSeconds(ahead - late), NodeLoad.Empty), now);
        }

        double? Offset() => clocks.Offsets.SingleOrDefault()?.Offset.TotalSeconds;

        // Old heartbeats at the start of the watch say nothing, slow moments neither.
        Beat(ahead: 3, late: 1);
        Beat(3, 0.9);
        Beat(3, 0);
        Beat(3, 1);
        Offset().ShouldBeNull();
        Beat(3, 1);
        Offset()!.Value.ShouldBe(3, 0.001);
        for (var i = 0; i < PeerClocks.Window; i++)
        {
            Beat(-4, i % 5);
        }

        Offset()!.Value.ShouldBe(-4, 0.001, "set back: measured anew");

        // The same heartbeat again, after a cut, changes nothing.
        var before = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 20; i++)
        {
            clocks.Seen(new NodeInfo(peer, "b", new HashSet<NodeRole>(), NodeState.Active, "1", [], "linux", before.AddSeconds(-4 - ((PeerClocks.Window - 1) % 5)), NodeLoad.Empty), clock.GetUtcNow());
        }

        Offset()!.Value.ShouldBe(-4, 0.001);
        clock.Advance(TimeSpan.FromSeconds(5));
        Offset().ShouldBeNull("not seen for 10 s");
        for (var i = 0; i < PeerClocks.Needed; i++)
        {
            Beat(0, 0);
        }

        Offset()!.Value.ShouldBe(0, 0.001);
        Beat(0, 0, NodeState.Left);
        Offset().ShouldBeNull();
    }

    [Fact]
    public async Task CLU_U_002_A_member_not_seen_for_10_s_is_shown_unreachable_and_comes_back_with_its_next_heartbeat()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        var changes = new List<MembershipChange>();
        a.Membership.Changed += changes.Add;
        await b.TickAsync(Ct);
        await b.TickAsync(Ct); // the first heartbeat says Joining, the second Active
        await a.TickAsync(Ct);
        changes.ShouldContain(c => c.Node.Id == b.Id && c.Kind == MembershipChangeKind.Joined);

        clock.Advance(TimeSpan.FromSeconds(9));
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Active);

        clock.Advance(TimeSpan.FromSeconds(1));
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Unreachable);
        changes.Count(c => c.Node.Id == b.Id && c.Kind == MembershipChangeKind.Unreachable).ShouldBe(1);

        await b.TickAsync(Ct);
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Active);
        changes.Last(c => c.Node.Id == b.Id).Kind.ShouldBe(MembershipChangeKind.Updated);
    }

    [Fact]
    public async Task CLU_U_003_Roles_decide_which_work_a_member_can_take()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var front = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Front });
        var pipeline = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Pipeline, NodeRole.History });

        await TestNodes.RunAsync(clock, [front, pipeline], rounds: 6, TimeSpan.FromSeconds(2), Ct);

        var members = front.Membership.Members;
        members.Single(m => m.Id == front.Id).CanWork(NodeRole.Pipeline).ShouldBeFalse();
        members.Single(m => m.Id == pipeline.Id).CanWork(NodeRole.Pipeline).ShouldBeTrue();
        members.Single(m => m.Id == pipeline.Id).CanWork(NodeRole.Integration).ShouldBeFalse();
        front.Ownership.OwnedPartitions.ShouldBeEmpty();
        pipeline.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_004_A_node_is_joining_until_its_first_heartbeat_is_stored_then_active_and_left_after_leaving()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        cluster.Unavailable = true;
        (await a.Membership.HeartbeatAsync(Ct)).ShouldBeFalse();
        a.Membership.State.ShouldBe(NodeState.Joining);

        cluster.Unavailable = false;
        (await a.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();
        a.Membership.State.ShouldBe(NodeState.Active);
        MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(a.Id)])!.State.ShouldBe(NodeState.Joining);
        await a.Membership.HeartbeatAsync(Ct);
        MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(a.Id)])!.State.ShouldBe(NodeState.Active);

        var changes = new List<MembershipChange>();
        b.Membership.Changed += changes.Add;
        b.Sync();
        await a.Membership.LeaveAsync(Ct);
        b.Sync();
        changes.Select(c => c.Kind).ShouldBe([MembershipChangeKind.Joined, MembershipChangeKind.Left]);
        b.Membership.Members.Single(m => m.Id == a.Id).State.ShouldBe(NodeState.Left);
    }

    [Fact]
    public async Task CLU_U_009_Without_a_successful_write_for_10_s_the_node_is_isolated()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        var quorum = new List<bool>();
        node.Membership.QuorumChanged += quorum.Add;
        await node.TickAsync(Ct);
        node.Membership.State.ShouldBe(NodeState.Active);

        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 4, TimeSpan.FromSeconds(2), Ct);
        node.Membership.HasQuorum.ShouldBeTrue(); // 8 s: a leader failover (≤ 7.5 s, ADR-001) does not isolate

        await TestNodes.RunAsync(clock, [node], rounds: 1, TimeSpan.FromSeconds(2), Ct);
        node.Membership.HasQuorum.ShouldBeFalse();
        node.Membership.State.ShouldBe(NodeState.Isolated);
        node.Membership.Members.Single(m => m.Id == node.Id).State.ShouldBe(NodeState.Isolated);
        quorum.ShouldBe([false]);
    }

    [Fact]
    public async Task CLU_U_010_Isolation_stops_all_owned_work()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [node], rounds: 3, TimeSpan.FromSeconds(2), Ct);
        node.Ownership.OwnedPartitions.Count.ShouldBe(64);
        var singleton = await node.Gate.WaitUntilHeldAsync("scheduler", Ct);
        var lost = new List<OwnershipChange>();
        node.Ownership.Changed += lost.Add;

        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 5, TimeSpan.FromSeconds(2), Ct);

        node.Membership.HasQuorum.ShouldBeFalse();
        node.Ownership.OwnedPartitions.ShouldBeEmpty();
        node.Ownership.IsSingletonOwner("scheduler").ShouldBeFalse();
        singleton.IsCancellationRequested.ShouldBeTrue();
        lost.Count(c => !c.Gained).ShouldBe(65);

        // An isolated node acquires nothing, and its leases are still in the store: they expire for the others.
        await TestNodes.RunAsync(clock, [node], rounds: 2, TimeSpan.FromSeconds(2), Ct);
        node.Ownership.OwnedPartitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_012_The_node_recovers_by_itself_when_writes_succeed_again()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [node], rounds: 3, TimeSpan.FromSeconds(2), Ct);
        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 6, TimeSpan.FromSeconds(2), Ct);
        node.Membership.State.ShouldBe(NodeState.Isolated);
        var quorum = new List<bool>();
        node.Membership.QuorumChanged += quorum.Add;

        cluster.Unavailable = false;
        await TestNodes.RunAsync(clock, [node], rounds: 1, TimeSpan.FromSeconds(2), Ct);

        quorum.ShouldBe([true]);
        node.Membership.State.ShouldBe(NodeState.Active);
        node.Ownership.OwnedPartitions.Count.ShouldBe(64); // its own old leases are taken over with new tokens
    }

    [Fact]
    public async Task CLU_U_081_A_node_with_a_foreign_site_id_does_not_join()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var good = new TestNode(cluster, clock);
        var mismatched = new TestNode(cluster, clock, joinBlocked: () => "siteId");
        var foreign = new TestNode(cluster, clock, siteId: Guid.CreateVersion7());

        await TestNodes.RunAsync(clock, [good, mismatched], rounds: 4, TimeSpan.FromSeconds(2), Ct);
        (await foreign.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();
        good.Sync();

        mismatched.Membership.BlockedReason.ShouldBe("siteId");
        mismatched.Membership.State.ShouldBe(NodeState.Joining);
        cluster.Members.Entries.ShouldNotContainKey(MembershipService.Key(mismatched.Id));
        mismatched.Ownership.OwnedPartitions.ShouldBeEmpty();
        good.Membership.Members.Select(m => m.Id).ShouldBe([good.Id]); // the other site's heartbeat is ignored
        good.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_116_A_node_waits_for_its_registry_without_an_error()
    {
        string? blocked = ClusterModule.RegistryNotLoaded;
        var node = new TestNode(new TestCluster(), new TestClock(), joinBlocked: () => blocked);

        (await node.Membership.HeartbeatAsync(Ct)).ShouldBeFalse();
        (await node.Membership.HeartbeatAsync(Ct)).ShouldBeFalse();
        blocked = null;
        (await node.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();

        node.Logs.Entries.Count(e => e.EventId == 3563).ShouldBe(1);
        node.Logs.Entries.ShouldNotContain(e => e.Level >= LogLevel.Warning);
    }
}
