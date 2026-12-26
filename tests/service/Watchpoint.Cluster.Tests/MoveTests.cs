using System.Text;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Moves of work that is held, and its handover (spec CLU §9–§10).</summary>
public sealed class MoveTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs the loops of the nodes, and the look of the one that decides.</summary>
    private static async Task RunAsync(TestClock clock, TestNode[] nodes, int rounds, Rebalancer? decider = null)
    {
        for (var i = 0; i < rounds; i++)
        {
            await TestNodes.RunAsync(clock, nodes, 1, _step, Ct);
            if (decider is not null)
            {
                await decider.CheckAsync(Ct);
            }
        }
    }

    /// <summary>Writes a move of a partition as the node that decides does.</summary>
    private static async Task MoveAsync(TestNode by, int partition, NodeId from, NodeId to)
    {
        var token = by.Leases.Find(LeaseKey.Partition(partition))!.Token.Value;
        (await by.Moves.TryAddAsync([new Internal.MoveValue(LeaseKey.Partition(partition).Value, from.Value, to.Value, token, by.Clock.GetUtcNow())], _ => true, Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_066_A_node_that_joins_later_gets_work_two_moves_a_minute_and_then_nothing_moves()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        await RunAsync(clock, [a], 5, a.Rebalancer);
        a.Ownership.OwnedPartitions.Count.ShouldBe(64);
        a.Moves.All.ShouldBeEmpty("alone");

        var b = new TestNode(cluster, clock);
        await RunAsync(clock, [a, b], 30, a.Rebalancer);
        b.Ownership.OwnedPartitions.Count.ShouldBeInRange(2, 4, "one minute");
        for (var minute = 0; minute < 14; minute++)
        {
            await RunAsync(clock, [a, b], 30, a.Rebalancer);
            (a.Ownership.OwnedPartitions.Count + b.Ownership.OwnedPartitions.Count).ShouldBe(64);
            a.Ownership.OwnedPartitions.Overlaps(b.Ownership.OwnedPartitions).ShouldBeFalse();
        }

        (a.Ownership.OwnedPartitions.Count, b.Ownership.OwnedPartitions.Count).ShouldBe((40, 24));
        var moved = cluster.Placement.Entries["moves"].Revision;
        await RunAsync(clock, [a, b], 200, a.Rebalancer);
        cluster.Placement.Entries["moves"].Revision.ShouldBe(moved, "no swinging");
    }

    [Fact]
    public async Task CLU_U_067_Of_two_nodes_that_decide_at_once_one_writes()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock), c = new(cluster, clock);
        await RunAsync(clock, [a], 5);
        await RunAsync(clock, [a, b, c], 6);

        // Both believe that they hold the singleton, and neither has seen what the other writes.
        (await a.Rebalancer.CheckAsync(Ct)).ShouldBe(2);
        (await b.Rebalancer.CheckAsync(Ct)).ShouldBe(0);
        b.Sync();
        (await b.Rebalancer.CheckAsync(Ct)).ShouldBe(0, "the moves of the other are under way, and count for the minute");
        await RunAsync(clock, [a, b, c], 3);
        (b.Ownership.OwnedPartitions.Count + c.Ownership.OwnedPartitions.Count).ShouldBe(2);
        (await b.Rebalancer.CheckAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public void CLU_U_067_The_newest_entry_stays_when_the_watch_and_the_writer_come_at_once()
    {
        var clock = new TestClock();
        var moves = new PlacementMoves(new InMemoryKv(), new ClusterSettings(), clock);
        KvEntry Entry(ulong revision) => new(
            "moves", Encoding.UTF8.GetBytes($$"""{"moves":[{"key":"partition.1","from":"{{Guid.Empty}}","to":"{{Guid.Empty}}","token":{{revision}},"at":"2026-01-01T00:00:00Z"}]}"""), revision, false);

        for (ulong revision = 1; revision < 4000; revision += 2)
        {
            var (older, newer) = (Entry(revision), Entry(revision + 1));
            Parallel.Invoke(() => moves.Apply(newer), () => moves.Apply(older));
            moves.All.ShouldHaveSingleItem().Token.ShouldBe(revision + 1);
        }
    }

    [Fact]
    public async Task CLU_U_069_The_owner_finishes_and_releases_and_the_node_named_takes_the_lease_at_once()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock), c = new(cluster, clock);
        await RunAsync(clock, [a, b, c], 6);
        var p = a.Ownership.OwnedPartitions.First();
        var before = a.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value;
        var order = new List<string>();
        ((IWorkOwnership)a.Ownership).OnHandover((work, _) =>
        {
            work.Partition.ShouldBe(p);
            a.Ownership.OwnsPartition(p).ShouldBeTrue("what is queued is still written");
            order.Add("finished");
            return Task.CompletedTask;
        });
        ((IWorkOwnership)a.Ownership).Changed += change => order.Add("lost " + a.Ownership.OwnsPartition(p) + change.Gained);
        ((IWorkOwnership)c.Ownership).Changed += change => order.Add("gained by the named");

        await MoveAsync(b, p, a.Id, c.Id);
        await RunAsync(clock, [a, b, c], 1);

        order.ShouldBe(["finished", "lost FalseFalse", "gained by the named"]);
        c.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value.ShouldBeGreaterThan(before);
        b.Ownership.OwnsPartition(p).ShouldBeFalse();
        await RunAsync(clock, [a, b, c], 10);
        c.Ownership.OwnsPartition(p).ShouldBeTrue("the move is done: nobody carries it out again");
    }

    [Fact]
    public async Task CLU_U_069_A_released_lease_is_taken_also_when_the_replica_that_is_asked_is_behind()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock);
        await RunAsync(clock, [a, b], 6);
        var p = a.Ownership.OwnedPartitions.First();
        var key = LeaseKey.Partition(p).Value;
        var held = cluster.Leases.Entries[key];
        b.LeaseStore.BehindBy = k => k == key ? held : null;

        await MoveAsync(a, p, a.Id, b.Id);
        await RunAsync(clock, [a, b], 1);
        b.Ownership.OwnsPartition(p).ShouldBeTrue("the watch showed the release, whatever the replica says");
    }

    [Fact]
    public async Task CLU_U_099_A_lease_released_during_its_renewal_is_gone_also_when_the_replica_that_is_asked_is_behind()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock);
        await RunAsync(clock, [a, b], 6);
        var key = LeaseKey.Partition(a.Ownership.OwnedPartitions.First());
        var held = cluster.Leases.Entries[key.Value];
        a.LeaseStore.BehindBy = k => k == key.Value ? held : null;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.LeaseStore.AnswersAfter = k =>
        {
            if (k != key.Value)
            {
                return null;
            }

            stored.TrySetResult();
            return answer.Task;
        };

        var renewal = a.Renewer.RenewAllAsync(Ct);
        await stored.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        cluster.Leases.Entries[key.Value].Revision.ShouldBeGreaterThan(held.Revision, "the renewal is stored, its answer is on the way");
        var release = a.Renewer.ReleaseAsync(a.Renewer.Find(key)!, Ct).AsTask();
        a.Ownership.CurrentToken(key).ShouldBeNull("the work has stopped");
        answer.SetResult();
        await Task.WhenAll(renewal, release).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        cluster.Leases.Entries[key.Value].Deleted.ShouldBeTrue("nobody has to wait until it expires");
    }

    [Fact]
    public async Task CLU_U_070_A_module_that_does_not_finish_or_fails_does_not_keep_the_work()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock);
        await RunAsync(clock, [a, b], 6);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (hangs, fails) = (a.Ownership.OwnedPartitions.First(), a.Ownership.OwnedPartitions.Last());
        ((IWorkOwnership)a.Ownership).OnHandover((work, _) =>
        {
            if (work.Partition != hangs)
            {
                throw new InvalidOperationException("planned");
            }

            asked.TrySetResult();
            return new TaskCompletionSource().Task;
        });

        await MoveAsync(a, fails, a.Id, b.Id);
        await RunAsync(clock, [a, b], 1);
        b.Ownership.OwnsPartition(fails).ShouldBeTrue();
        a.Logs.WithEventId(3533).ShouldNotBeEmpty();

        await MoveAsync(a, hangs, a.Id, b.Id);
        var round = a.Ownership.HandOverDueAsync(Ct);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        round.IsCompleted.ShouldBeFalse();
        clock.Advance(Internal.Ownership.OwnershipService.HandoverLimit);
        await round.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        a.Ownership.OwnsPartition(hangs).ShouldBeFalse();
        a.Logs.WithEventId(3532).ShouldNotBeEmpty();
        await RunAsync(clock, [a, b], 2);
        b.Ownership.OwnsPartition(hangs).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_071_Nothing_is_given_to_a_node_that_is_gone_and_a_target_that_dies_leaves_the_work_to_the_others()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock), c = new(cluster, clock);
        await RunAsync(clock, [a, b, c], 6);
        var p = a.Ownership.OwnedPartitions.First();
        await MoveAsync(a, p, a.Id, NodeId.New());
        await RunAsync(clock, [a, b, c], 3);
        a.Ownership.OwnsPartition(p).ShouldBeTrue("nobody would take it");

        // C dies right after A gave the partition away.
        await MoveAsync(a, p, a.Id, c.Id);
        await RunAsync(clock, [a, b], 1);
        a.Ownership.OwnsPartition(p).ShouldBeFalse();
        await RunAsync(clock, [a, b], 8);
        (a.Ownership.OwnsPartition(p) ^ b.Ownership.OwnsPartition(p)).ShouldBeTrue();
    }

    [Fact]
    public async Task CLU_U_072_A_connection_is_lost_before_it_stops_and_released_after()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        TestNode a = new(cluster, clock), b = new(cluster, clock);
        var connection = ConnectionId.From(Guid.CreateVersion7());
        a.Ownership.DeclareConnections([connection]);
        b.Ownership.DeclareConnections([connection]);
        await RunAsync(clock, [a, b], 6);
        var (from, to) = a.Ownership.OwnsConnection(connection) ? (a, b) : (b, a);
        var key = LeaseKey.Connection(connection);
        var stopped = new TaskCompletionSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = 0;
        ((IWorkOwnership)from.Ownership).Changed += change => lost += change.Gained ? 0 : 1;
        ((IWorkOwnership)from.Ownership).OnHandover((_, _) =>
        {
            asked.TrySetResult();
            return stopped.Task;
        });
        (await a.Moves.TryAddAsync([new Internal.MoveValue(key.Value, from.Id.Value, to.Id.Value, from.Leases.Find(key)!.Token.Value, clock.GetUtcNow())], _ => true, Ct)).ShouldBeTrue();
        from.Sync();

        var round = from.Ownership.HandOverDueAsync(Ct);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        lost.ShouldBe(1);
        from.Ownership.OwnsConnection(connection).ShouldBeFalse("no command goes to it any more");
        round.IsCompleted.ShouldBeFalse();
        to.Sync();
        await to.Ownership.ReconcileAsync(Ct);
        to.Ownership.OwnsConnection(connection).ShouldBeFalse("it still stops on the other node");

        stopped.SetResult();
        await round;
        lost.ShouldBe(1);
        await RunAsync(clock, [a, b], 1);
        to.Ownership.OwnsConnection(connection).ShouldBeTrue();
    }
}
