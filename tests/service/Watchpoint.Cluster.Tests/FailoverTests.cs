using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Failover;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>The failover sequence at the lease level (spec CLU §7, CLU-U-036…040).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class FailoverTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_036_A_lost_owner_is_detected_when_unreachable_and_its_leases_are_taken_only_after_expiry()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var crashedAt = clock.GetUtcNow();

        // A crashes: B ticks alone, one round at a time.
        TimeSpan? detected = null, firstTakeover = null, allTaken = null;
        for (var i = 0; i < 15 && allTaken is null; i++)
        {
            await TestNodes.RunAsync(clock, [b], rounds: 1, _step, Ct);
            var elapsed = clock.GetUtcNow() - crashedAt;
            if (detected is null && b.Failover.InProgress.Contains(a.Id))
            {
                detected = elapsed;
            }

            var taken = ofA.Count(b.Ownership.OwnedPartitions.Contains);
            if (taken > 0 && firstTakeover is null)
            {
                firstTakeover = elapsed;
            }

            if (taken == ofA.Count)
            {
                allTaken = elapsed;
            }
        }

        var settings = b.Settings;
        detected.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(settings.UnreachableAfter);
        firstTakeover.ShouldNotBeNull().ShouldBeGreaterThan(settings.LeaseTtl + settings.MaxClockSkew, "no lease is taken before it expired for the others");
        detected.Value.ShouldBeLessThan(firstTakeover.Value, "the lost owner is known before its leases expire");
        allTaken.ShouldNotBeNull().ShouldBeLessThan(TimeSpan.FromSeconds(30));
        b.Failover.InProgress.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_037_The_placement_proposal_picks_a_live_node_which_acquires_at_once_while_the_others_back_off()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        var c = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b, c], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var gainedAt = new Dictionary<int, (NodeId Node, DateTimeOffset At)>();
        foreach (var node in new[] { b, c })
        {
            ((IWorkOwnership)node.Ownership).Changed += change =>
            {
                if (change.Gained && change.Work.IsPartition)
                {
                    gainedAt[change.Work.Partition] = (node.Id, clock.GetUtcNow());
                }
            };
        }

        await TestNodes.RunAsync(clock, [b, c], rounds: 12, _step, Ct);

        // The proposal is made over the live candidates only: A is unreachable, so every key goes to b or c.
        var live = new[] { b.Identity, c.Identity }.Select(i => Info(i)).ToList();
        var firstTakeover = ofA.Min(p => gainedAt[p].At);
        foreach (var p in ofA)
        {
            var proposed = RendezvousPlacement.Instance.Propose(LeaseKey.Partition(p), live);
            gainedAt[p].Node.ShouldBe(proposed!.Value, $"partition {p} goes to the proposed node");
            gainedAt[p].At.ShouldBe(firstTakeover, $"partition {p}: the proposed node does not wait for the grace");
        }

        ofA.Select(p => gainedAt[p].Node).Distinct().Count().ShouldBe(2, "the proposal spreads the partitions");
        RendezvousPlacement.Instance.Propose(LeaseKey.Partition(0), []).ShouldBeNull();
    }

    [Fact]
    public async Task CLU_U_038_Two_candidates_racing_for_an_expired_lease_produce_one_owner_with_a_newer_token()
    {
        var clock = new TestClock();
        var store = new InMemoryKv();
        var settings = new ClusterSettings();
        var dead = new JetStreamLeaseManager(store, NodeId.New(), settings, clock, NullLogger.Instance);
        var key = LeaseKey.Partition(17);
        var old = (await dead.TryAcquireAsync(key, settings.LeaseTtl, Ct)).Value;
        clock.Advance(settings.LeaseTtl + settings.MaxClockSkew + TimeSpan.FromSeconds(1));

        // Both candidates read the expired lease before either writes: the compare-and-set lets exactly one win.
        var racing = new RacingKv(store, readers: 2);
        var b = new JetStreamLeaseManager(racing, NodeId.New(), settings, clock, NullLogger.Instance);
        var c = new JetStreamLeaseManager(racing, NodeId.New(), settings, clock, NullLogger.Instance);
        var results = await Task.WhenAll(
            Task.Run(async () => await b.TryAcquireAsync(key, settings.LeaseTtl, Ct), Ct),
            Task.Run(async () => await c.TryAcquireAsync(key, settings.LeaseTtl, Ct), Ct));

        results.Count(r => r.IsSuccess).ShouldBe(1);
        var winner = results.Single(r => r.IsSuccess).Value;
        winner.Token.ShouldBeGreaterThan(old.Token);
        var loser = results.Single(r => !r.IsSuccess);
        loser.Error.Code.Value.ShouldBe(ClusterErrors.LeaseHeldCode);
        racing.ConcurrentReads.ShouldBeGreaterThanOrEqualTo(2, "both candidates read the expired lease before either wrote");

        // The old owner's renewal is refused: it lost the lease.
        (await dead.RenewAsync(old, Ct)).Error.Code.Value.ShouldBe(ClusterErrors.LeaseLostCode);
    }

    [Fact]
    public async Task CLU_U_039_A_completed_failover_is_reported_once_with_its_counts_and_duration()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var nodes = new[] { new TestNode(cluster, clock), new TestNode(cluster, clock), new TestNode(cluster, clock) };
        var connections = Enumerable.Range(0, 6).Select(_ => ConnectionId.From(Guid.CreateVersion7())).ToList();
        foreach (var node in nodes)
        {
            node.Ownership.DeclareConnections(connections);
        }

        await TestNodes.RunAsync(clock, nodes, rounds: 6, _step, Ct);
        var lost = nodes.MaxBy(n => n.Ownership.OwnedPartitions.Count)!;
        var survivors = nodes.Where(n => n != lost).ToList();
        var partitions = lost.Ownership.OwnedPartitions.Count;
        var owned = connections.Count(lost.Ownership.OwnsConnection);
        var completed = new List<(NodeId Node, FailoverCompleted Failover)>();
        foreach (var node in survivors)
        {
            node.Failover.Completed += f => completed.Add((node.Id, f));
        }

        await TestNodes.RunAsync(clock, survivors, rounds: 14, _step, Ct);

        var reporter = survivors.MinBy(n => n.Id.Value)!;
        var report = completed.ShouldHaveSingleItem();
        report.Node.ShouldBe(reporter.Id);
        report.Failover.Owner.ShouldBe(lost.Id);
        report.Failover.Partitions.ShouldBe(partitions);
        report.Failover.Connections.ShouldBe(owned);
        report.Failover.Elapsed.ShouldBeGreaterThan(lost.Settings.LeaseTtl);
        report.Failover.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
        var log = reporter.Logs.WithEventId(3520).ShouldHaveSingleItem();
        log.Properties["Partitions"].ShouldBe(partitions);
        log.Properties["Connections"].ShouldBe(owned);
        survivors.Single(n => n != reporter).Logs.WithEventId(3520).ShouldBeEmpty();
        survivors.Sum(n => n.Ownership.OwnedPartitions.Count).ShouldBe(64);
        connections.ShouldAllBe(c => survivors.Count(n => n.Ownership.OwnsConnection(c)) == 1);
    }

    [Fact]
    public async Task CLU_U_040_A_slow_owner_back_before_its_leases_expired_is_not_failed_over()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);
        var ofA = a.Ownership.OwnedPartitions.ToHashSet();
        var tokens = ofA.ToDictionary(p => p, p => a.Ownership.CurrentToken(LeaseKey.Partition(p)));
        var lost = new List<WorkOwnershipChange>();
        ((IWorkOwnership)a.Ownership).Changed += lost.Add;

        // A misses heartbeats for 10 s (B shows it unreachable), but renews its leases in time.
        await TestNodes.RunAsync(clock, [b], rounds: 5, _step, Ct);
        b.Failover.InProgress.ShouldContain(a.Id);
        await a.Renewer.RenewAllAsync(Ct);
        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);

        b.Failover.InProgress.ShouldBeEmpty();
        b.Logs.WithEventId(3520).ShouldBeEmpty();
        a.Ownership.OwnedPartitions.ShouldBe(ofA, ignoreOrder: true);
        ofA.ShouldAllBe(p => a.Ownership.CurrentToken(LeaseKey.Partition(p)) == tokens[p]);
        lost.ShouldBeEmpty();
    }

    private static NodeInfo Info(ClusterNodeIdentity identity) =>
        new(identity.Id, identity.Name, identity.Roles, NodeState.Active, identity.Version, identity.Endpoints, identity.Os,
            DateTimeOffset.UnixEpoch, new NodeLoad(0, 0, 0, 0, 0, 0));

    /// <summary>A store whose reads wait until <c>readers</c> callers read, so that their writes race.</summary>
    private sealed class RacingKv(IClusterKv inner, int readers) : IClusterKv
    {
        private readonly TaskCompletionSource _allRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public int ConcurrentReads => Volatile.Read(ref _reads);

        public string Bucket => inner.Bucket;

        public async ValueTask<KvEntry?> GetAsync(string key, CancellationToken ct)
        {
            var entry = await inner.GetAsync(key, ct);
            if (Interlocked.Increment(ref _reads) >= readers)
            {
                _allRead.TrySetResult();
            }

            await _allRead.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return entry;
        }

        public ValueTask<ulong> CreateAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => inner.CreateAsync(key, value, ct);

        public ValueTask<ulong> UpdateAsync(string key, ReadOnlyMemory<byte> value, ulong expectedRevision, CancellationToken ct) =>
            inner.UpdateAsync(key, value, expectedRevision, ct);

        public ValueTask DeleteAsync(string key, ulong expectedRevision, CancellationToken ct) => inner.DeleteAsync(key, expectedRevision, ct);

        public ValueTask<ulong> PutAsync(string key, ReadOnlyMemory<byte> value, CancellationToken ct) => inner.PutAsync(key, value, ct);

        public IAsyncEnumerable<KvEntry> WatchAsync(string filter, CancellationToken ct) => inner.WatchAsync(filter, ct);
    }
}
