using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Lease manager against a real JetStream server (spec CLU §5, CLU-U-013…022).</summary>
public sealed class LeaseManagerTests(NatsFixture nats)
{
    private static readonly ClusterSettings _settings = new();
    private static readonly TimeSpan _ttl = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_013_Acquire_creates_the_lease_with_the_revision_as_token()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, _) = Node(kv);

        var lease = (await a.TryAcquireAsync(LeaseKey.Partition(17), _ttl, Ct)).ShouldBeSuccess();

        lease.Owner.ShouldBe(a.Self);
        lease.Token.Value.ShouldBeGreaterThan(0UL);
        lease.Token.Value.ShouldBe(lease.Revision);
        lease.ExpiresAt.ShouldBe(TestClock.DefaultStart + _ttl);
        a.Find(LeaseKey.Partition(17)).ShouldBe(lease);
        var stored = await kv.GetAsync("partition.17", Ct);
        stored.ShouldNotBeNull().Revision.ShouldBe(lease.Revision);
    }

    [Fact]
    public async Task CLU_U_014_Another_node_takes_over_an_expired_lease_with_a_compare_and_set()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, _) = Node(kv);
        var (b, clockB) = Node(kv);
        var key = LeaseKey.Singleton("scheduler");
        var held = (await a.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();

        var refused = await b.TryAcquireAsync(key, _ttl, Ct);
        refused.ShouldFailWith(ClusterErrors.LeaseHeldCode);
        b.Find(key).ShouldNotBeNull().Owner.ShouldBe(a.Self);

        clockB.Advance(_ttl + _settings.MaxClockSkew + TimeSpan.FromMilliseconds(1));
        var taken = (await b.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();

        taken.Owner.ShouldBe(b.Self);
        taken.Token.ShouldBeGreaterThan(held.Token);
        (await a.RenewAsync(held, Ct)).ShouldFailWith(ClusterErrors.LeaseLostCode);
    }

    [Fact]
    public async Task CLU_U_015_Renewal_extends_the_lease_and_keeps_its_token()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, clock) = Node(kv);
        var lease = (await a.TryAcquireAsync(LeaseKey.Partition(3), _ttl, Ct)).ShouldBeSuccess();

        clock.Advance(TimeSpan.FromSeconds(2));
        var renewed = (await a.RenewAsync(lease, Ct)).ShouldBeSuccess();

        renewed.Token.ShouldBe(lease.Token);
        renewed.Revision.ShouldBeGreaterThan(lease.Revision);
        renewed.ExpiresAt.ShouldBe(lease.ExpiresAt + TimeSpan.FromSeconds(2));
        var stored = JetStreamLeaseManager.Decode(lease.Key, (await kv.GetAsync(lease.Key.Value, Ct))!);
        stored.ShouldNotBeNull().Token.ShouldBe(lease.Token);
    }

    [Fact]
    public async Task CLU_U_016_Release_deletes_the_lease_and_another_node_acquires_it_at_once()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, _) = Node(kv);
        var (b, _) = Node(kv);
        var key = LeaseKey.Connection(ConnectionId.From(Guid.CreateVersion7()));
        var lease = (await a.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();

        await a.ReleaseAsync(lease, Ct);

        (await kv.GetAsync(key.Value, Ct)).ShouldNotBeNull().Deleted.ShouldBeTrue();
        a.Find(key).ShouldBeNull();
        var next = (await b.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();
        next.Token.ShouldBeGreaterThan(lease.Token);

        // A release with a stale copy leaves the other node's lease alone.
        await a.ReleaseAsync(lease, Ct);
        (await kv.GetAsync(key.Value, Ct)).ShouldNotBeNull().Deleted.ShouldBeFalse();
    }

    [Fact]
    public async Task CLU_U_017_Fencing_tokens_strictly_increase_per_key_across_owners()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var clock = new TestClock();
        var (a, _) = Node(kv, clock);
        var (b, _) = Node(kv, clock);
        var key = LeaseKey.Partition(9);
        var tokens = new List<FencingToken>();
        for (var round = 0; round < 6; round++)
        {
            var node = round % 2 == 0 ? a : b;
            var lease = (await node.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();
            tokens.Add(lease.Token);
            lease = (await node.RenewAsync(lease, Ct)).ShouldBeSuccess();
            if (round % 3 == 0)
            {
                await node.ReleaseAsync(lease, Ct);
            }
            else
            {
                // Let it expire for the other node.
                clock.Advance(_ttl + _settings.MaxClockSkew + TimeSpan.FromSeconds(1));
            }
        }

        tokens.ShouldBe(tokens.Order().ToList());
        tokens.Distinct().Count().ShouldBe(tokens.Count);
    }

    [Fact]
    public async Task CLU_U_018_An_expired_lease_is_not_taken_within_the_clock_skew_allowance()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, _) = Node(kv);
        var (b, clockB) = Node(kv);
        var key = LeaseKey.Partition(30);
        await a.TryAcquireAsync(key, _ttl, Ct);

        clockB.Advance(_ttl + _settings.MaxClockSkew - TimeSpan.FromMilliseconds(1));
        (await b.TryAcquireAsync(key, _ttl, Ct)).ShouldFailWith(ClusterErrors.LeaseHeldCode);

        clockB.Advance(TimeSpan.FromMilliseconds(2));
        (await b.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess().Owner.ShouldBe(b.Self);
    }

    [Fact]
    public async Task CLU_U_019_Watch_gives_the_current_leases_then_every_change_of_the_prefix()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, _) = Node(kv);
        var (observer, _) = Node(kv);
        var first = (await a.TryAcquireAsync(LeaseKey.Partition(1), _ttl, Ct)).ShouldBeSuccess();
        await a.TryAcquireAsync(LeaseKey.Singleton("scheduler"), _ttl, Ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var changes = new List<LeaseChange>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = Task.Run(async () =>
        {
            await foreach (var change in observer.WatchAsync(LeaseKey.PartitionPrefix, cts.Token))
            {
                changes.Add(change);
                started.TrySetResult();
                observer.Apply(change);
                if (changes.Count == 3)
                {
                    break;
                }
            }
        }, Ct);

        await started.Task.WaitAsync(cts.Token);
        var second = (await a.TryAcquireAsync(LeaseKey.Partition(2), _ttl, Ct)).ShouldBeSuccess();
        await a.ReleaseAsync(first, Ct);
        await watching;

        changes.Select(c => c.Key).ShouldBe([LeaseKey.Partition(1), LeaseKey.Partition(2), LeaseKey.Partition(1)]);
        changes[0].Current.ShouldNotBeNull().Token.ShouldBe(first.Token);
        changes[1].Current.ShouldNotBeNull().Owner.ShouldBe(a.Self);
        changes[2].Current.ShouldBeNull();
        observer.Find(LeaseKey.Partition(2)).ShouldNotBeNull().Token.ShouldBe(second.Token);
        observer.Find(LeaseKey.Partition(1)).ShouldBeNull();
    }

    [Fact]
    public async Task CLU_U_020_The_renewer_renews_every_held_lease_in_one_round()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, clock) = Node(kv);
        var renewer = new LeaseRenewer(a, _settings with { RenewalConcurrency = 16 }, clock, NullLogger.Instance);
        for (var p = 0; p < 300; p++)
        {
            (await renewer.AcquireAsync(new LeaseKey("bulk." + p), Ct)).ShouldBeSuccess();
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        (await renewer.RenewAllAsync(Ct)).ShouldBe(300);

        renewer.Held.Count.ShouldBe(300);
        renewer.Held.ShouldAllBe(h => h.IsHeld && h.LastRenewal == clock.GetUtcNow() && h.Lease.ExpiresAt == clock.GetUtcNow() + _ttl);
    }

    [Fact]
    public async Task CLU_U_021_Without_renewal_the_owner_stops_at_its_local_deadline_before_the_lease_expires()
    {
        var kv = new SwitchableKv(await nats.NewBucketAsync(Ct));
        var (a, clock) = Node(kv);
        var renewer = new LeaseRenewer(a, _settings, clock, NullLogger.Instance);
        var lost = new List<LeaseKey>();
        renewer.Lost += h => lost.Add(h.Key);
        var handle = (await renewer.AcquireAsync(LeaseKey.Partition(5), Ct)).ShouldBeSuccess();
        var expiresAt = handle.Lease.ExpiresAt;

        kv.Unavailable = true;
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            await renewer.RenewAllAsync(Ct);
            handle.IsHeld.ShouldBeTrue();
        }

        clock.Advance(TimeSpan.FromSeconds(1));

        // Local deadline = last renewal + TTL − skew = 13 s, 2 s before the lease expires for the other nodes.
        handle.IsHeld.ShouldBeFalse();
        clock.GetUtcNow().ShouldBe(expiresAt - _settings.MaxClockSkew);
        lost.ShouldBe([LeaseKey.Partition(5)]);
        renewer.Find(LeaseKey.Partition(5)).ShouldBeNull();
    }

    [Fact]
    public async Task CLU_U_022_A_stored_renewal_without_acknowledgement_is_adopted_and_a_taken_lease_is_dropped()
    {
        var kv = await nats.NewBucketAsync(Ct);
        var (a, clockA) = Node(kv);
        var (b, clockB) = Node(kv);
        var key = LeaseKey.Partition(11);
        var lease = (await a.TryAcquireAsync(key, _ttl, Ct)).ShouldBeSuccess();

        // The first renewal was stored but A kept the old copy (lost acknowledgement): the next renewal continues from its
        // revision with a write of its own, the only proof that a majority stored it (T9.02c).
        var stored = (await a.RenewAsync(lease, Ct)).ShouldBeSuccess();
        var adopted = (await a.RenewAsync(lease, Ct)).ShouldBeSuccess();
        adopted.Revision.ShouldBeGreaterThan(stored.Revision);
        (await kv.GetAsync(key.Value, Ct)).ShouldNotBeNull().Revision.ShouldBe(adopted.Revision);
        adopted.Token.ShouldBe(lease.Token);

        // B takes the lease after expiry: A's renewer drops it at the next round.
        var renewer = new LeaseRenewer(a, _settings, clockA, NullLogger.Instance);
        var handle = (await renewer.AcquireAsync(LeaseKey.Partition(12), Ct)).ShouldBeSuccess();
        clockB.Advance(_ttl + _settings.MaxClockSkew + TimeSpan.FromSeconds(1));
        (await b.TryAcquireAsync(LeaseKey.Partition(12), _ttl, Ct)).ShouldBeSuccess();

        await renewer.RenewAllAsync(Ct);

        handle.IsHeld.ShouldBeFalse();
    }

    private static (JetStreamLeaseManager Manager, TestClock Clock) Node(IClusterKv kv, TestClock? clock = null)
    {
        clock ??= new TestClock();
        return (new JetStreamLeaseManager(kv, NodeId.New(), _settings, clock, NullLogger.Instance), clock);
    }
}
