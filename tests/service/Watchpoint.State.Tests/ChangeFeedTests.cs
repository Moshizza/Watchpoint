using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.State.Internal;
using Watchpoint.State.Tests.Support;
using Xunit;

namespace Watchpoint.State.Tests;

public sealed class ChangeFeedTests
{
    [Fact]
    public void STA_U_024_Fanout_delivers_changes_in_sequence_order()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        using var listener = fixture.Fanout.Subscribe("test", 100);

        foreach (var value in new[] { "open", "closed", "forced", "closed", "open" })
        {
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, WpValue.Enum(value)));
        }

        var sequences = new List<long>();
        while (listener.Changes.TryRead(out var change))
        {
            sequences.Add(change.Sequence);
        }

        sequences.Count.ShouldBe(5);
        sequences.ShouldBe([.. sequences.OrderBy(s => s)]);
        sequences.Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public void STA_U_025_Slow_listener_overflows_without_blocking_writer()
    {
        var fixture = new StateFixture();
        fixture.Types.Add(TestTypes.Door());
        var device = TestEntities.Door();
        fixture.Registry.CreateDevice(device);
        using var listener = fixture.Fanout.Subscribe("slow", 10);

        for (var i = 0; i < 100; i++)
        {
            fixture.Apply(fixture.Records.Property(device.Id, null, TestTypes.Position, i % 2 == 0 ? WpValue.Enum("open") : WpValue.Enum("closed")));
        }

        listener.Overflowed.ShouldBeTrue();
        fixture.Store.Get(device.Id.Value).Value.Properties[TestTypes.Position].Value.ShouldBe(WpValue.Enum("closed"));
    }

    [Fact]
    public void STA_U_026_Changes_since_sequence()
    {
        var full = new RecentChangesRing(1000);
        for (var i = 0; i < 1000; i++)
        {
            full.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch);
        }

        full.GetSince(900, 1000)!.Count.ShouldBe(100);

        var trimmed = new RecentChangesRing(500);
        for (var i = 0; i < 1000; i++)
        {
            trimmed.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch);
        }

        trimmed.GetSince(0, 10).ShouldBeNull();
    }

    [Fact]
    public void STA_U_054_Changes_since_a_sequence_beyond_the_ring_resyncs_instead_of_throwing()
    {
        // The ring is in memory: a client resuming from a sequence this process never produced is routine after a
        // restart (API_I_019), not just "evicted" - it must resync (null), not throw (it used to: a negative List
        // capacity).
        var ring = new RecentChangesRing(1000);
        for (var i = 0; i < 10; i++)
        {
            ring.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch);
        }

        ring.GetSince(1000, 100).ShouldBeNull();
    }

    [Fact]
    public void STA_U_055_Change_feed_epoch_starts_above_the_log_and_never_numbers_a_change_below_its_record()
    {
        // A new process starts above the log position the state restarts from (STA §6.5, §8.2): an earlier epoch's
        // sequences are not resumable, and the snapshot stamp is the epoch base.
        var ring = new RecentChangesRing(1000);
        ring.StartAbove(500);
        ring.LastSequence.ShouldBe(500);
        ring.GetSince(500, 10).ShouldBeEmpty();
        ring.GetSince(499, 10).ShouldBeNull();
        ring.GetSince(67, 10).ShouldBeNull();

        // Each change is above the previous one and at least its record's log sequence; a lagging partition's record
        // (550 after 600) still gets the next sequence, so no delta hides below a snapshot stamp.
        ring.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch).Sequence.ShouldBe(501);
        ring.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch, floor: 600).Sequence.ShouldBe(600);
        ring.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch, floor: 550).Sequence.ShouldBe(601);
        ring.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch).Sequence.ShouldBe(602);
        ring.GetSince(500, 10)!.Select(c => c.Sequence).ShouldBe([501L, 600L, 601L, 602L]);
        ring.GetSince(600, 10)!.Select(c => c.Sequence).ShouldBe([601L, 602L]);

        // The base never lowers the counter.
        ring.StartAbove(100);
        ring.LastSequence.ShouldBe(602);

        // Concurrent partitions: distinct, increasing sequences, the last one the highest.
        var concurrent = new RecentChangesRing(100_000);
        var sequences = new System.Collections.Concurrent.ConcurrentBag<long>();
        Parallel.For(0, 20_000, i => sequences.Add(concurrent.Append(Guid.NewGuid(), [], false, null, DateTimeOffset.UnixEpoch, floor: i % 7 == 0 ? i : 0).Sequence));
        sequences.Distinct().Count().ShouldBe(20_000);
        concurrent.LastSequence.ShouldBe(sequences.Max());
    }

    [Fact]
    public async Task STA_U_057_Changes_of_concurrent_partitions_reach_a_listener_in_sequence_order()
    {
        // A server that becomes unavailable updates its devices on many partition workers at once (STA §6.1). A client
        // ignores a delta at or below the last sequence it applied (API §8.4), so a change overtaken on its way to the
        // listener would be lost for good: numbering and publishing are one step (STA §6.5).
        const int Workers = 32;
        const int ChangesPerWorker = 2_000;
        var ring = new RecentChangesRing(1_000);
        var fanout = new ChangeFanout(ring, NullLogger<ChangeFanout>.Instance);
        using var listener = fanout.Subscribe("test", Workers * ChangesPerWorker);
        using var start = new Barrier(Workers);

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Factory.StartNew(
            () =>
            {
                var entity = Guid.NewGuid();
                start.SignalAndWait();
                for (var i = 0; i < ChangesPerWorker; i++)
                {
                    fanout.Append(entity, [], true, null, DateTimeOffset.UnixEpoch);
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)));

        var received = 0;
        var overtaken = 0;
        long last = 0;
        while (listener.Changes.TryRead(out var change))
        {
            received++;
            overtaken += change.Sequence <= last ? 1 : 0;
            last = Math.Max(last, change.Sequence);
        }

        received.ShouldBe(Workers * ChangesPerWorker);
        overtaken.ShouldBe(0);
    }
}
