using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Split brain protection at the lease level (spec CLU §8, CLU-U-046…050).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class SplitBrainTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_046_An_isolated_node_stops_its_work_before_another_node_can_take_its_leases()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var cutAt = clock.GetUtcNow();

        // A loses the JetStream majority but keeps running; B still reaches it.
        a.Isolated = true;
        TimeSpan? stopped = null, takenOver = null;
        for (var i = 0; i < 12; i++)
        {
            await TestNodes.RunAsync(clock, [a, b], rounds: 1, _step, Ct);
            var elapsed = clock.GetUtcNow() - cutAt;
            if (stopped is null && a.Ownership.OwnedPartitions.Count == 0)
            {
                stopped = elapsed;
                a.Membership.HasQuorum.ShouldBeFalse();
            }

            if (takenOver is null && ofA.Any(b.Ownership.OwnedPartitions.Contains))
            {
                takenOver = elapsed;
            }

            // Never two owners of one partition, at any moment.
            a.Ownership.OwnedPartitions.Intersect(b.Ownership.OwnedPartitions).ShouldBeEmpty();
        }

        stopped.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(a.Settings.QuorumLossTimeout + _step);
        takenOver.ShouldNotBeNull().ShouldBeGreaterThan(stopped.Value + a.Settings.MaxClockSkew);
        b.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_047_An_old_owner_coming_back_after_the_takeover_is_fenced_and_does_not_take_its_work_back()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        var stale = ofA.ToDictionary(p => p, p => a.Renewer.Find(LeaseKey.Partition(p))!.Lease);

        a.Isolated = true;
        await TestNodes.RunAsync(clock, [a, b], rounds: 12, _step, Ct);
        b.Ownership.OwnedPartitions.Count.ShouldBe(64);

        // A heals with its stale state: every write with its old lease is refused, and it acquires nothing B holds.
        a.Isolated = false;
        foreach (var (p, lease) in stale)
        {
            (await a.Leases.RenewAsync(lease, Ct)).Error.Code.Value.ShouldBe(ClusterErrors.LeaseLostCode);
            b.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value.ShouldBeGreaterThan(lease.Token);
        }

        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        a.Membership.HasQuorum.ShouldBeTrue();
        a.Ownership.OwnedPartitions.ShouldBeEmpty();
        b.Ownership.OwnedPartitions.Count.ShouldBe(64);
        ((IWorkOwnership)a.Ownership).PartitionFence(ofA[0]).ShouldBeNull();
    }

    [Fact]
    public async Task CLU_U_048_A_node_back_before_anyone_took_its_leases_reacquires_them_with_newer_tokens()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        var before = ofA.ToDictionary(p => p, p => a.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value);

        // Isolated long enough to stop its work (quorum loss), healed before its leases expire for B.
        a.Isolated = true;
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        a.Ownership.OwnedPartitions.ShouldBeEmpty();
        a.Isolated = false;
        await TestNodes.RunAsync(clock, [a, b], rounds: 4, _step, Ct);

        a.Ownership.OwnedPartitions.ShouldBe(ofA, ignoreOrder: true);
        foreach (var p in ofA)
        {
            // A new token: whatever the stopped work was about to write with the old one is rejected.
            a.Ownership.CurrentToken(LeaseKey.Partition(p))!.Value.ShouldBeGreaterThan(before[p]);
        }

        b.Ownership.OwnedPartitions.Intersect(ofA).ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_049_Nodes_pausing_and_resuming_at_random_never_own_a_lease_twice()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var nodes = new[] { new TestNode(cluster, clock), new TestNode(cluster, clock), new TestNode(cluster, clock) };
        var random = new Random(9020);
        var pausedUntil = new int[nodes.Length];
        await TestNodes.RunAsync(clock, nodes, rounds: 6, _step, Ct);

        for (var round = 0; round < 150; round++)
        {
            // At most one node paused or cut at a time, so that a majority stays.
            if (pausedUntil.All(u => u <= round) && random.Next(4) == 0)
            {
                var victim = random.Next(nodes.Length);
                pausedUntil[victim] = round + random.Next(2, 14);
                nodes[victim].Isolated = random.Next(2) == 0;
            }

            clock.Advance(_step);
            for (var i = 0; i < nodes.Length; i++)
            {
                if (pausedUntil[i] <= round)
                {
                    nodes[i].Isolated = false;
                    await nodes[i].TickAsync(Ct);
                }
                else if (nodes[i].Isolated)
                {
                    await nodes[i].TickAsync(Ct); // running but cut off: its writes fail
                }
            }

            var owners = nodes.SelectMany(n => n.Ownership.OwnedPartitions.Select(p => (Partition: p, Node: n.Id))).ToList();
            owners.GroupBy(o => o.Partition).ShouldAllBe(g => g.Count() == 1, $"round {round}: one owner per partition");
        }

        // Once everyone is back, every partition has exactly one owner.
        await TestNodes.RunAsync(clock, nodes, rounds: 12, _step, Ct);
        nodes.Sum(n => n.Ownership.OwnedPartitions.Count).ShouldBe(64);
        nodes.SelectMany(n => n.Ownership.OwnedPartitions).Distinct().Count().ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_050_A_frozen_node_has_its_work_stopped_by_the_local_deadline_before_the_lease_expires()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var handles = a.Renewer.Held.Where(h => h.Key.TryGetPartition(out _)).ToList();
        handles.ShouldNotBeEmpty();
        var frozenAt = clock.GetUtcNow();
        var stoppedAt = new List<TimeSpan>();
        foreach (var handle in handles)
        {
            handle.Lost.Register(() => stoppedAt.Add(clock.GetUtcNow() - frozenAt));
        }

        // A runs no code at all (a long pause); only its timers fire. B keeps going.
        TimeSpan? takeover = null;
        var keys = handles.Select(h => h.Key).ToHashSet();
        for (var i = 0; i < 12 && takeover is null; i++)
        {
            await TestNodes.RunAsync(clock, [b], rounds: 1, _step, Ct);
            if (keys.Any(k => b.Renewer.Find(k) is not null))
            {
                takeover = clock.GetUtcNow() - frozenAt;
            }
        }

        stoppedAt.Count.ShouldBe(handles.Count);
        // The local deadline (TTL − skew after the last renewal, seen on the next 2 s tick) comes before the expiry for the others.
        stoppedAt.ShouldAllBe(t => t <= a.Settings.LocalValidity + _step && t < a.Settings.LeaseTtl);
        takeover.ShouldNotBeNull().ShouldBeGreaterThan(a.Settings.LeaseTtl + a.Settings.MaxClockSkew);
        stoppedAt.Max().ShouldBeLessThan(takeover.Value);
        a.Logs.WithEventId(3512).Count().ShouldBe(handles.Count);
    }
}
