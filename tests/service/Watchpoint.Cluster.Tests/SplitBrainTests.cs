using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Split brain protection at the lease level (spec CLU §8, CLU-U-046…050, CLU-U-083, CLU-U-084).</summary>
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
    [Fact]
    public void CLU_U_050_The_local_deadline_counts_from_the_stored_renewal_not_from_a_late_answer_or_a_late_timer()
    {
        var settings = new ClusterSettings();
        var clock = new StalledTimers(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var start = clock.Now;
        var key = LeaseKey.Partition(7);
        Lease Stored(DateTimeOffset sentAt) =>
            new(key, NodeId.New(), new FencingToken(1), sentAt + settings.LeaseTtl) { Ttl = settings.LeaseTtl, Revision = 1 };
        using var handle = new Watchpoint.Cluster.Internal.Leases.LeaseHandle(Stored(start), settings.MaxClockSkew, clock);
        handle.Deadline.ShouldBe(start + settings.LocalValidity);

        // A renewal written at +1 s whose answer only arrives at +6 s: the deadline follows the write, not the answer.
        clock.Now = start + TimeSpan.FromSeconds(6);
        handle.Renewed(Stored(start + TimeSpan.FromSeconds(1)));
        handle.Deadline.ShouldBe(start + TimeSpan.FromSeconds(1) + settings.LocalValidity);
        handle.LastRenewal.ShouldBe(start + TimeSpan.FromSeconds(1));

        // The deadline passes while the Lost timer is held up (starved thread pool): the lease is no longer held anyway,
        // still before the earliest takeover by another node (stored expiry + skew).
        clock.Now = handle.Deadline;
        handle.Lost.IsCancellationRequested.ShouldBeFalse("the timer has not run");
        handle.IsHeld.ShouldBeFalse();
        handle.Deadline.ShouldBeLessThan(handle.Lease.ExpiresAt + settings.MaxClockSkew);
    }

    [Fact]
    public async Task CLU_U_046_A_heartbeat_that_never_answers_still_counts_as_failed_and_the_quorum_is_lost_in_time()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        (await a.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();

        // The server stops answering (isolated): each heartbeat gives up after its timeout instead of blocking the loop.
        a.HeartbeatsHang = true;
        var timeout = MembershipService.HeartbeatTimeout(a.Settings);
        timeout.ShouldBeGreaterThanOrEqualTo(a.Settings.HeartbeatInterval);
        var elapsed = TimeSpan.Zero;
        while (a.Quorum.HasQuorum)
        {
            var beat = a.Membership.HeartbeatAsync(Ct);
            beat.IsCompleted.ShouldBeFalse();
            clock.Advance(timeout);
            elapsed += timeout;
            (await beat.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeFalse();
            elapsed.ShouldBeLessThanOrEqualTo(a.Settings.QuorumLossTimeout + timeout, "quorum lost on time");
        }

        elapsed.ShouldBeLessThan(a.Settings.LocalValidity, "before the local deadline (CLU §5)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_083_Conflicts_of_an_isolated_stream_leader_do_not_keep_the_quorum(bool readsUncommitted)
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var cutAt = clock.GetUtcNow();

        // A is cut off together with the leader of wp_leases, which keeps answering its writes with conflicts.
        a.LeaseStore.ReadsUncommitted = readsUncommitted;
        a.IsolatedWithLeader = true;
        for (var i = 0; i < 15; i++)
        {
            await TestNodes.RunAsync(clock, [a, b], rounds: 1, _step, Ct);
            a.Ownership.OwnedPartitions.Intersect(b.Ownership.OwnedPartitions).ShouldBeEmpty("one owner per partition");
            if (clock.GetUtcNow() - cutAt >= a.Settings.QuorumLossTimeout + _step)
            {
                a.Membership.HasQuorum.ShouldBeFalse("no write was committed since the cut");
                a.Ownership.OwnedPartitions.ShouldBeEmpty();
            }
        }

        a.LeaseStore.Conflicts.ShouldBeGreaterThan(0);
        b.Ownership.OwnedPartitions.Count.ShouldBe(64);

        // Healed: a committed write brings the quorum back.
        a.IsolatedWithLeader = false;
        await TestNodes.RunAsync(clock, [a, b], rounds: 1, _step, Ct);
        a.Membership.HasQuorum.ShouldBeTrue();
    }

    [Theory]
    [InlineData("acquire")]
    [InlineData("renew")]
    [InlineData("release")]
    public async Task CLU_U_083_A_conflict_neither_keeps_nor_regains_the_quorum(string operation)
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var key = LeaseKey.Partition(1);
        var lease = (await a.Leases.TryAcquireAsync(key, a.Settings.LeaseTtl, Ct)).ShouldBeSuccess();
        a.IsolatedWithLeader = true;
        await a.Leases.RenewAsync(lease, Ct); // proposed, not acknowledged: every later write conflicts
        clock.Advance(a.Settings.QuorumLossTimeout - TimeSpan.FromSeconds(1));
        var lastCommit = a.Quorum.LastSuccess;

        await WriteAsync();
        a.LeaseStore.Conflicts.ShouldBeGreaterThan(0);
        a.Quorum.LastSuccess.ShouldBe(lastCommit, "a conflict is not a committed write");

        clock.Advance(TimeSpan.FromSeconds(1));
        a.Quorum.Check();
        a.Quorum.HasQuorum.ShouldBeFalse();
        await WriteAsync();
        a.Quorum.HasQuorum.ShouldBeFalse("a conflict does not end the isolation");

        async Task WriteAsync()
        {
            switch (operation)
            {
                case "acquire":
                    (await a.Leases.TryAcquireAsync(key, a.Settings.LeaseTtl, Ct)).IsSuccess.ShouldBeFalse();
                    break;
                case "renew":
                    (await a.Leases.RenewAsync(lease, Ct)).IsSuccess.ShouldBeFalse();
                    break;
                default:
                    await a.Leases.ReleaseAsync(lease, Ct);
                    break;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_084_A_conflict_of_an_isolated_leader_does_not_stretch_the_local_deadline(bool readsUncommitted)
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var handle = (await a.Renewer.AcquireAsync(LeaseKey.Partition(1), Ct)).ShouldBeSuccess();
        var committed = handle.Lease;
        var deadline = handle.Deadline;
        a.LeaseStore.ReadsUncommitted = readsUncommitted;
        a.IsolatedWithLeader = true;

        for (var i = 0; i < 6; i++)
        {
            clock.Advance(_step);
            (await a.Renewer.RenewAllAsync(Ct)).ShouldBe(0, "nothing was committed");
            handle.Lease.ShouldBe(committed);
            handle.Deadline.ShouldBe(deadline);
            handle.IsHeld.ShouldBeTrue("held until the deadline already proven");
            a.Leases.Find(handle.Key).ShouldBe(committed, "the cache does not show the unproven renewal");
        }

        a.LeaseStore.Conflicts.ShouldBeGreaterThan(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.GetUtcNow().ShouldBe(deadline);
        handle.IsHeld.ShouldBeFalse();
    }

    [Fact]
    public async Task CLU_U_084_A_lease_still_held_after_a_short_isolation_is_renewed_by_a_committed_write()
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var handle = (await a.Renewer.AcquireAsync(LeaseKey.Partition(1), Ct)).ShouldBeSuccess();
        var token = handle.Token;
        a.IsolatedWithLeader = true;
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(_step);
            await a.Renewer.RenewAllAsync(Ct);
        }

        a.IsolatedWithLeader = false;
        clock.Advance(_step);
        (await a.Renewer.RenewAllAsync(Ct)).ShouldBe(1);

        handle.Token.ShouldBe(token);
        handle.Deadline.ShouldBe(clock.GetUtcNow() + a.Settings.LocalValidity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_084_A_release_answered_by_an_isolated_leader_ends(bool readsUncommitted)
    {
        var a = new TestNode(new TestCluster(), new TestClock());
        var lease = (await a.Leases.TryAcquireAsync(LeaseKey.Partition(1), a.Settings.LeaseTtl, Ct)).ShouldBeSuccess();
        a.LeaseStore.ReadsUncommitted = readsUncommitted;
        a.IsolatedWithLeader = true;
        await a.Leases.RenewAsync(lease, Ct);

        await a.Leases.ReleaseAsync(lease, Ct);

        a.LeaseStore.Conflicts.ShouldBeInRange(1, 2);
    }

    [Fact]
    public async Task CLU_U_083_A_node_that_only_sees_conflicts_keeps_its_quorum_by_its_heartbeats()
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);

        // A holds nothing and loses every acquisition for three times the quorum loss timeout.
        a.LeaseStore.LosesCreates = true;
        for (var elapsed = TimeSpan.Zero; elapsed < a.Settings.QuorumLossTimeout * 3; elapsed += _step)
        {
            clock.Advance(_step);
            (await a.Leases.TryAcquireAsync(LeaseKey.Partition(1), a.Settings.LeaseTtl, Ct)).ShouldFailWith(ClusterErrors.LeaseHeldCode);
            (await a.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();
            a.Quorum.Check();
            a.Quorum.HasQuorum.ShouldBeTrue("its heartbeat is a committed write");
            a.Quorum.LastSuccess.ShouldBe(clock.GetUtcNow());
        }

        a.Renewer.Held.ShouldBeEmpty();
        a.LeaseStore.Conflicts.ShouldBeGreaterThan(0);
        a.Logs.WithEventId(3502).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_084_The_deadline_counts_from_before_the_write_was_sent(bool retried)
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var handle = (await a.Renewer.AcquireAsync(LeaseKey.Partition(1), Ct)).ShouldBeSuccess();
        if (retried)
        {
            // Stored, but the holder never heard of it: its next renewal conflicts, then goes on from the stored revision.
            (await a.Leases.RenewAsync(handle.Lease, Ct)).ShouldBeSuccess();
        }

        clock.Advance(_step);
        var sentAt = clock.GetUtcNow();
        a.LeaseStore.OnUpdate = () => clock.Advance(TimeSpan.FromMilliseconds(500));
        (await a.Renewer.RenewAllAsync(Ct)).ShouldBe(1);

        clock.GetUtcNow().ShouldBe(sentAt + TimeSpan.FromSeconds(retried ? 2 : 1));
        handle.Deadline.ShouldBe(sentAt + a.Settings.LocalValidity);
    }

    [Fact]
    public async Task CLU_U_084_An_older_holding_of_this_node_does_not_adopt_a_newer_one()
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var old = (await a.Leases.TryAcquireAsync(LeaseKey.Partition(1), a.Settings.LeaseTtl, Ct)).ShouldBeSuccess();
        var current = (await a.Leases.TryAcquireAsync(LeaseKey.Partition(1), a.Settings.LeaseTtl, Ct)).ShouldBeSuccess();
        current.Token.ShouldBeGreaterThan(old.Token);

        (await a.Leases.RenewAsync(old, Ct)).ShouldFailWith(ClusterErrors.LeaseLostCode);
        await a.Leases.ReleaseAsync(old, Ct);

        (await a.Leases.RenewAsync(current, Ct)).ShouldBeSuccess().Token.ShouldBe(current.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CLU_U_084_A_retry_that_fails_or_comes_too_late_leaves_the_deadline(bool tooLate)
    {
        var clock = new TestClock();
        var a = new TestNode(new TestCluster(), clock);
        var handle = (await a.Renewer.AcquireAsync(LeaseKey.Partition(1), Ct)).ShouldBeSuccess();
        var deadline = handle.Deadline;
        var stored = (await a.Leases.RenewAsync(handle.Lease, Ct)).ShouldBeSuccess();
        var calls = 0;
        a.LeaseStore.OnUpdate = () =>
        {
            // 1 = sent, 2 = conflict answered, 3 = retry sent.
            calls++;
            if (tooLate && calls == 2)
            {
                clock.Advance(a.Settings.LocalValidity);
            }

            a.LeaseStore.Unavailable = calls == 3;
        };

        (await a.Leases.RenewAsync(handle.Lease, Ct)).ShouldFailWith(ClusterErrors.NoQuorumCode);

        calls.ShouldBe(tooLate ? 2 : 4, "one retry at most, none after the deadline");
        handle.Deadline.ShouldBe(deadline);
        a.LeaseStore.Unavailable = false;
        (await a.LeaseStore.GetAsync(handle.Key.Value, Ct)).ShouldNotBeNull().Revision.ShouldBe(stored.Revision);
    }

    [Fact]
    public async Task CLU_U_084_A_released_lease_ends_locally_whatever_the_server_answers()
    {
        var a = new TestNode(new TestCluster(), new TestClock());
        var handle = (await a.Renewer.AcquireAsync(LeaseKey.Partition(1), Ct)).ShouldBeSuccess();
        a.IsolatedWithLeader = true;
        await a.Renewer.RenewAllAsync(Ct); // in flight: the release conflicts

        var release = a.Renewer.ReleaseAsync(handle, Ct);

        handle.IsHeld.ShouldBeFalse();
        await release;
        a.Renewer.Find(LeaseKey.Partition(1)).ShouldBeNull();
        a.LeaseStore.Conflicts.ShouldBeGreaterThan(0);
    }

    /// <summary>A clock set by hand whose timers never fire (a starved thread pool, at the extreme).</summary>
    private sealed class StalledTimers(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Never();

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
