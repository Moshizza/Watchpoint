using Shouldly;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Records of a device that another node created and this one does not know yet (spec PIP §7.6).</summary>
public sealed class RecordsAsideTests
{
    [Fact]
    public async Task PIP_U_121_Records_of_a_device_that_is_not_known_yet_wait_and_the_others_of_the_partition_go_on()
    {
        var state = new RecordingSubscriber("state", 100);
        await using var h = new IngestHarness(null, state);
        var partition = Partitioning.Of(h.Door);
        var fresh = h.AddDoor(77, partition);
        h.Unknown.Add(fresh.Value);
        var compared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.CatchUp.HasOtherNodes = true;
        await h.StartAsync();
        h.CatchUp.Compare = () => compared.Task;

        // The reporter gets its answer: the records are in the log. The door next to it is not held up.
        (await h.IngestAsync(h.PositionOf(fresh, "open"), h.Event(fresh), h.PositionOf(h.Door, "open"))).Counts().Accepted.ShouldBe(3);
        (await h.IngestAsync(h.PositionOf(fresh, "closed"), h.PositionOf(h.Door, "closed"))).Counts().Accepted.ShouldBe(2);
        state.Records.Select(r => r.Envelope.Dev).ShouldBe([h.Door, h.Door]);
        h.Aside.Any(partition).ShouldBeTrue();
        h.Aside.Any((partition + 1) % Partitioning.PartitionCount).ShouldBeFalse();
        h.Aside.Count.ShouldBe(3);

        // The registry has it now: what waited comes in its order, and what follows comes after it.
        lock (h.Unknown)
        {
            h.Unknown.Clear();
        }

        await h.IngestAsync(h.PositionOf(fresh, "heldOpen"));
        compared.SetResult();
        await IngestHarness.UntilAsync(() => h.Aside.Count == 0 && state.Records.Count == 6, "the records that waited are handed out");
        var log = h.Records();
        state.Records.Where(r => r.Envelope.Dev == fresh).Select(r => r.Sequence)
            .ShouldBe(log.Where(r => r.Envelope.Dev == fresh).Select(r => r.Sequence));

        await h.IngestAsync(h.PositionOf(fresh, "open"));
        state.Records[^1].Envelope.Dev.ShouldBe(fresh);
        h.Aside.Dropped.ShouldBe(0);
    }

    [Fact]
    public async Task PIP_U_122_Records_of_a_device_that_does_not_exist_go_on_after_one_comparison_and_alone_nothing_waits()
    {
        var state = new RecordingSubscriber("state", 100);
        await using var h = new IngestHarness(null, state);
        var gone = h.AddDoor(77);
        h.Unknown.Add(gone.Value);
        await h.StartAsync();

        // A node on its own: what it does not know does not exist.
        await h.IngestAsync(h.PositionOf(gone, "open"));
        state.Records.Count.ShouldBe(1);
        h.CatchUp.Calls.ShouldBe(0);

        // In a cluster the registry is compared once for everything that waits, then the subscribers decide as always.
        var compared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.CatchUp.HasOtherNodes = true;
        h.CatchUp.Compare = () => compared.Task;
        for (var i = 0; i < 100; i++)
        {
            await h.IngestAsync(h.Event(gone));
        }

        h.CatchUp.Calls.ShouldBe(1);
        h.CatchUp.Compare = () => Task.CompletedTask;
        compared.SetResult();
        await IngestHarness.UntilAsync(() => h.Aside.Count == 0 && state.Records.Count == 101, "they go on");
        h.CatchUp.Calls.ShouldBeLessThanOrEqualTo(2);
        state.Records.Select(r => r.Sequence).ShouldBeInOrder();
    }

    [Fact]
    public async Task PIP_U_127_What_waited_while_the_log_was_replaced_does_not_raise_a_position_past_the_new_log()
    {
        var state = new RecordingSubscriber("state", 100);
        await using var h = new IngestHarness(null, state);
        var fresh = h.AddDoor(77);
        h.Unknown.Add(fresh.Value);
        h.CatchUp.HasOtherNodes = true;
        await h.StartAsync();
        var compared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.CatchUp.Compare = () => compared.Task;
        for (var i = 0; i < 6; i++)
        {
            await h.IngestAsync(h.Event(fresh));
        }

        h.Identity.Replaced(1, 4);
        compared.SetResult();
        await IngestHarness.UntilAsync(() => h.Aside.Count == 0 && state.Records.Count == 6, "they are handed out");
        state.Records.Select(r => r.Sequence).ShouldBe([1, 2, 3, 3, 3, 3]);
    }

    [Fact]
    public async Task PIP_U_123_Without_the_database_the_records_wait_and_old_values_give_way_before_events()
    {
        var state = new RecordingSubscriber("state", 100);
        await using var h = new IngestHarness(null, state);
        var partition = Partitioning.Of(h.Door);
        var fresh = h.AddDoor(77, partition);
        h.Unknown.Add(fresh.Value);
        h.CatchUp.HasOtherNodes = true;
        await h.StartAsync();
        h.CatchUp.Compare = () => Task.FromException(new InvalidOperationException("no database"));

        await h.IngestAsync(h.Event(fresh), h.Property(fresh, IngestHarness.Tampered, WpValue.Bool(true)));
        for (var i = 0; i < RecordsAside.Capacity + 50; i += 100)
        {
            await h.IngestAsync([.. Enumerable.Range(i, 100).Select(n => h.PositionOf(fresh, n % 2 == 0 ? "open" : "closed"))]);
        }

        // The newest positions, and what happened once, are still there: a value gave way to a newer one of its property.
        h.Aside.Count.ShouldBe(RecordsAside.Capacity);
        h.Aside.Dropped.ShouldBeGreaterThan(0);
        h.Logs.WithEventId(1683).Count().ShouldBe(1);
        h.Aside.IsFull.ShouldBeTrue();
        h.Aside.WaitingSince.ShouldBe(h.Time.GetUtcNow());
        state.Records.ShouldBeEmpty();

        // It asks again on its own when the database is back.
        lock (h.Unknown)
        {
            h.Unknown.Clear();
        }

        h.CatchUp.Compare = () => Task.CompletedTask;
        await IngestHarness.UntilAsync(
            () =>
            {
                h.Time.Advance(RecordsAside.RetryDelay);
                return h.Aside.Count == 0;
            },
            "the records go on");
        await IngestHarness.UntilAsync(() => state.Records.Count == RecordsAside.Capacity, "every record that waited is handed out");
        state.Records.ShouldContain(r => r.Envelope.Kind == RecordKinds.Event);
        state.Records.ShouldContain(r => r.Envelope.Kind == RecordKinds.Property && h.PropertyBody(r).Path == IngestHarness.Tampered.Value);
        state.Records[^1].Sequence.ShouldBe(h.Records()[^1].Sequence);
        state.Records.Select(r => r.Sequence).ShouldBeInOrder();
        h.Logs.WithEventId(1684).Count().ShouldBe(1);
        (h.Aside.IsFull, h.Aside.WaitingSince).ShouldBe((false, null));
    }
}
