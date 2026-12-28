using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Tests.Fakes;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Partition fencing, ownership and failover in a cluster (spec CLU §5–§7, CLU-U-025…027, CLU-U-029, CLU-U-041).</summary>
public sealed class ClusterFencingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_025_The_partition_writer_appends_only_owned_partitions_with_the_fence_and_the_expected_sequence()
    {
        var ownership = new TestWorkOwnership();
        using var harness = new PipelineHarness(ownership: ownership);
        var owned = PipelineHarness.DeviceIn(17);
        var foreign = PipelineHarness.DeviceIn(18);
        ownership.Gain(17, 42);

        var sequences = await harness.Writer.AppendAsync([harness.Envelope(1, owned), harness.Envelope(2, owned)], Ct);
        var refused = await Should.ThrowAsync<PipelineException>(() => harness.Writer.AppendAsync([harness.Envelope(3, foreign)], Ct).AsTask());

        refused.Error.Code.Value.ShouldBe(PipelineErrors.PartitionNotOwnedCode);
        var stored = harness.Broker.Messages(harness.LogStreamName);
        stored.Select(m => m.Sequence).ShouldBe(sequences);
        stored.ShouldAllBe(m => m.Headers[EventLogWriter.FenceHeader] == "42");

        // Ownership lost: the next append is refused before anything is published.
        ownership.Lose(17);
        (await Should.ThrowAsync<PipelineException>(() => harness.Writer.AppendAsync([harness.Envelope(4, owned)], Ct).AsTask()))
            .Error.Code.Value.ShouldBe(PipelineErrors.PartitionNotOwnedCode);
        harness.Broker.Messages(harness.LogStreamName).Count.ShouldBe(2);

        // A single node writes unfenced.
        using var single = new PipelineHarness();
        await single.Writer.AppendAsync([single.Envelope(1, owned)], Ct);
        single.Broker.Messages(single.LogStreamName).Single().Headers.ShouldNotContainKey(EventLogWriter.FenceHeader);
    }

    [Fact]
    public async Task CLU_U_026_A_stale_owner_is_fenced_out_when_another_writer_appended_to_the_partition()
    {
        var a = new TestWorkOwnership();
        var b = new TestWorkOwnership();
        using var harness = new PipelineHarness(ownership: a);
        using var writerB = harness.OtherWriter(b);
        var device = PipelineHarness.DeviceIn(5);
        var other = PipelineHarness.DeviceIn(6);
        a.Gain(5, 10);
        a.Gain(6, 11);
        b.Gain(5, 20);

        await harness.Writer.AppendAsync([harness.Envelope(1, device), harness.Envelope(2, other)], Ct);
        await writerB.AppendAsync([harness.Envelope(3, device) with { Kind = RecordKinds.Health }], Ct);
        var fenced = await Should.ThrowAsync<PipelineException>(() => harness.Writer.AppendAsync([harness.Envelope(4, device)], Ct).AsTask());

        fenced.Error.Code.Value.ShouldBe(PipelineErrors.FencedOutCode);
        a.FencedOut.ShouldBe([5]);
        a.OwnsPartition(5).ShouldBeFalse();
        harness.Broker.Messages(harness.LogStreamName).Where(m => m.Subject.Contains(".05.", StringComparison.Ordinal) || m.Subject.EndsWith(".5", StringComparison.Ordinal))
            .Select(m => m.Headers[EventLogWriter.FenceHeader]).ShouldBe(["10", "20"]);

        // The other partition of A is not affected.
        await harness.Writer.AppendAsync([harness.Envelope(5, other)], Ct);
    }

    [Fact]
    public async Task CLU_U_027_A_new_owner_continues_after_the_previous_owners_records_and_a_lost_acknowledgement_is_stored_once()
    {
        var a = new TestWorkOwnership();
        var b = new TestWorkOwnership();
        using var harness = new PipelineHarness(ownership: a);
        using var writerB = harness.OtherWriter(b);
        var device = PipelineHarness.DeviceIn(9);
        a.Gain(9, 3);
        await harness.Writer.AppendAsync([harness.Envelope(1, device), harness.Envelope(2, device)], Ct);
        a.Lose(9);
        b.Gain(9, 8);
        harness.Broker.PublishFault = (message, attempt) => attempt == 1 && message.Headers.Any(h => h.Value == "8") ? PublishFault.AckLost : PublishFault.None;

        var task = writerB.AppendAsync([harness.Envelope(3, device), harness.Envelope(4, device)], Ct).AsTask();
        await harness.PumpUntilAsync(() => task.IsCompleted);
        var sequences = await task;

        var stored = harness.Broker.Messages(harness.LogStreamName);
        stored.Count.ShouldBe(4);
        stored.Select(m => m.Sequence).ShouldBe([1L, 2L, sequences[0], sequences[1]]);
        b.FencedOut.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_029_Ownership_changes_start_and_stop_partition_workers_and_a_gained_partition_replays_its_tail()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var p = Partitioning.Of(harness.Door);
        var q = (p + 1) % Partitioning.PartitionCount;
        var doorQ = harness.AddDoor(2, q);
        ownership.Gain(p, 7);
        subscriber.Checkpoints[q] = 0;
        await harness.StartAsync();

        (await harness.IngestAsync(harness.PositionOf(harness.Door, "forced"))).Accepted.ShouldBe(1);
        // Nobody has q: what arrives for it waits (PIP §8.1).
        var waiting = harness.IngestAsync(harness.PositionOf(doorQ, "forced"));

        // Another node wrote to q; this node gains q: the tail is replayed to the subscriber, then q runs here.
        var otherNode = new TestWorkOwnership();
        otherNode.Gain(q, 3);
        using (var other = harness.Log.OtherWriter(otherNode))
        {
            await other.AppendAsync([harness.Log.Envelope(1, doorQ)], Ct);
        }

        ownership.Gain(q, 9);
        await harness.Router.OwnershipChangesApplied();
        subscriber.Recovered.ShouldContain(r => r.Partition == q);
        subscriber.Records.ShouldContain(r => r.Envelope.P == q && r.Envelope.Dev == doorQ);
        (await waiting.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
        (await harness.IngestAsync(harness.PositionOf(doorQ, "closed"))).Accepted.ShouldBe(1);
        harness.Records().Count(r => r.Envelope.P == q).ShouldBe(3);

        // p is lost: its worker stops, and what arrives waits for the next owner.
        ownership.Lose(p);
        await harness.Router.OwnershipChangesApplied();
        harness.Router.RunningWorker(p).ShouldBeNull();
        var later = harness.IngestAsync(harness.PositionOf(harness.Door, "closed"));
        ownership.Gain(p, 11);
        (await later.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task CLU_U_069_A_partition_that_is_handed_over_writes_what_it_took_and_takes_nothing_more()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var p = Partitioning.Of(harness.Door);
        ownership.Gain(p, 7);
        await harness.StartAsync();

        // The worker is busy; three observations wait behind it.
        var busy = new TaskCompletionSource();
        var holding = harness.Router.PostAsync(p, _ => new ValueTask(busy.Task), Ct).AsTask();
        List<Task<IngestResult>> taken = [.. Enumerable.Range(0, 3).Select(i => harness.IngestAsync(harness.PositionOf(harness.Door, i % 2 == 0 ? "forced" : "closed")))];
        await Eventually.UntilAsync(() => harness.Router.Worker(p).Queued >= 1, ct: Ct);
        var handover = ownership.HandOverAsync(p, Ct);
        handover.IsCompleted.ShouldBeFalse();
        ownership.OwnsPartition(p).ShouldBeTrue();
        await Should.ThrowAsync<PipelineException>(() => harness.Router.InvokeAsync(p, _ => ValueTask.FromResult(1), Ct).AsTask());

        busy.SetResult();
        await holding;
        await handover.WaitAsync(TestTimeouts.Default, Ct);
        await harness.Router.OwnershipChangesApplied();
        harness.Router.RunningWorker(p).ShouldBeNull();
        var written = harness.Records().Count(r => r.Envelope.P == p);

        // Whatever had not been taken waits for the next owner: nothing is lost, nothing is written twice.
        ownership.Gain(p, 11);
        foreach (var task in taken)
        {
            (await task.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
        }

        written.ShouldBeGreaterThanOrEqualTo(1);
        harness.Records().Count(r => r.Envelope.P == p).ShouldBe(3);
        ownership.FencedOut.ShouldBeEmpty();
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task CLU_U_069_A_partition_that_is_gained_and_given_away_at_once_does_not_start()
    {
        var ownership = new TestWorkOwnership();
        var recovering = new TaskCompletionSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        await harness.StartAsync();
        var p = Partitioning.Of(harness.Door);
        subscriber.OnPartitionsGainedHook = gained =>
        {
            reached.TrySetResult();
            return recovering.Task;
        };

        // Another partition is being recovered; the gain of this one waits behind it, and it is given away meanwhile.
        ownership.Gain((p + 1) % Partitioning.PartitionCount, 3);
        await reached.Task.WaitAsync(TestTimeouts.Default, Ct);
        ownership.Gain(p, 7);
        var others = new TaskCompletionSource();
        ownership.OnHandover((_, _) => others.Task);
        var handover = ownership.HandOverAsync(p, Ct);
        recovering.SetResult();
        await harness.Router.OwnershipChangesApplied().WaitAsync(TestTimeouts.Default, Ct);

        ownership.OwnsPartition(p).ShouldBeTrue("another module still finishes");
        harness.Router.RunningWorker(p).ShouldBeNull();
        await Should.ThrowAsync<PipelineException>(() => harness.Router.InvokeAsync(p, _ => ValueTask.FromResult(1), Ct).AsTask().WaitAsync(TestTimeouts.Default, Ct));

        others.SetResult();
        await handover.WaitAsync(TestTimeouts.Default, Ct);
        ownership.Gain(p, 11);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed")).WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_068_Subscribers_are_told_once_when_the_partitions_recovered_together_are_complete()
    {
        var ownership = new TestWorkOwnership();
        var faulty = new RecordingSubscriber("faulty", 50) { OnPartitionsRecoveredHook = () => throw new InvalidOperationException("bug") };
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, faulty, subscriber);
        var p = Partitioning.Of(harness.Door);
        var gained = Enumerable.Range(1, 5).Select(i => (p + i) % Partitioning.PartitionCount).Order().ToArray();
        var doors = gained.Select((q, i) => harness.AddDoor(i + 2, q)).ToList();
        foreach (var q in gained)
        {
            subscriber.Checkpoints[q] = 0;
        }

        // At the start, also on a node that owns nothing yet: the stored snapshots were restored.
        await harness.StartAsync();
        subscriber.RecoveredTogether.Single().Partitions.ShouldBeEmpty();

        var otherNode = new TestWorkOwnership();
        foreach (var q in gained)
        {
            otherNode.Gain(q, 3);
        }

        using (var other = harness.Log.OtherWriter(otherNode))
        {
            await other.AppendAsync([.. doors.Select((d, i) => harness.Log.Envelope(i + 1, d))], Ct);
        }

        // The changes that arrive while the first is applied are taken together.
        foreach (var q in gained)
        {
            ownership.Gain(q, 9);
        }

        await harness.Router.OwnershipChangesApplied();

        var calls = subscriber.RecoveredTogether.Skip(1).ToList();
        calls.SelectMany(c => c.Partitions).Order().ShouldBe(gained);
        var before = 0;
        foreach (var call in calls)
        {
            // Every partition of the group had completed and its tail was replayed.
            before += call.Partitions.Length;
            call.Completed.ShouldBe(before);
            call.Records.ShouldBe(before);
        }

        // A subscriber that fails does not stop the partitions.
        (await harness.IngestAsync(harness.PositionOf(doors[0], "closed"))).Accepted.ShouldBe(1);

        // A lost partition recovers nothing.
        var count = subscriber.RecoveredTogether.Count;
        ownership.Lose(gained[0]);
        await harness.Router.OwnershipChangesApplied();
        subscriber.RecoveredTogether.Count.ShouldBe(count);
    }

    [Fact]
    public async Task PIP_U_069_A_partition_gained_between_the_recovery_and_the_start_is_recovered_before_it_runs()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var p = Partitioning.Of(harness.Door);
        var q = (p + 1) % Partitioning.PartitionCount;
        var doorQ = harness.AddDoor(2, q);
        ownership.Gain(p, 7);
        subscriber.Checkpoints[p] = 0;
        subscriber.Checkpoints[q] = 0;
        await harness.Router.RecoverAsync(Ct);
        await AppendElsewhereAsync(harness, q, doorQ, 1);

        ownership.Gain(q, 9);
        await harness.Router.OwnershipChangesApplied();
        await harness.StartAsync();
        var accepted = await harness.IngestAsync(harness.PositionOf(doorQ, "closed"));
        await harness.Router.OwnershipChangesApplied();

        // First what the other node wrote, then what arrives here.
        accepted.Accepted.ShouldBe(1);
        await Eventually.UntilAsync(() => subscriber.Records.Count(r => r.Envelope.P == q) == 2, ct: Ct);
        subscriber.Records.Where(r => r.Envelope.P == q).Select(r => r.Sequence).ShouldBeInOrder();
        subscriber.Recovered.Count(r => r.Partition == q).ShouldBe(1);
        subscriber.RecoveredTogether.Select(c => c.Partitions).ShouldBe([[p], [q]]);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "forced"))).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_070_A_partition_lost_between_the_recovery_and_the_start_runs_only_after_a_new_recovery()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var p = Partitioning.Of(harness.Door);
        var q = (p + 1) % Partitioning.PartitionCount;
        var doorQ = harness.AddDoor(2, q);
        ownership.Gain(p, 7);
        ownership.Gain(q, 7);
        subscriber.Checkpoints[p] = 0;
        subscriber.Checkpoints[q] = 0;
        await harness.Router.RecoverAsync(Ct);
        var waiting = harness.IngestAsync(harness.PositionOf(doorQ, "forced"));

        // p comes back after another node wrote to it, q does not.
        ownership.Lose(p);
        ownership.Lose(q);
        await AppendElsewhereAsync(harness, p, harness.Door, 2);
        ownership.Gain(p, 11);
        await harness.Router.OwnershipChangesApplied();
        await harness.StartAsync();
        await harness.Router.OwnershipChangesApplied();

        subscriber.Records.Count(r => r.Envelope.P == p).ShouldBe(2);
        subscriber.Recovered.Count(r => r.Partition == p).ShouldBe(2);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Accepted.ShouldBe(1);

        // What came for q waits for its next owner (PIP §8.1), here this node again.
        subscriber.Recovered.Count(r => r.Partition == q).ShouldBe(1);
        waiting.IsCompleted.ShouldBeFalse();
        ownership.Gain(q, 12);
        (await waiting.WaitAsync(TestTimeouts.Default, Ct)).Accepted.ShouldBe(1);
        subscriber.Recovered.Count(r => r.Partition == q).ShouldBe(2);
    }

    [Fact]
    public async Task PIP_U_143_A_request_that_arrives_at_the_node_that_sent_it_counts_once()
    {
        var ownership = new TestWorkOwnership();
        await using var harness = new IngestHarness(null, null, false, ownership, new RecordingSubscriber("sta", 100));
        var q = Partitioning.Of(harness.Door);
        await harness.StartAsync();

        // Nobody listens when the request leaves: the node that was known to have the partition is gone.
        ownership.HeldElsewhere(q, 11);
        var way = new TaskCompletionSource();
        harness.Transport.OnTheWay = way.Task;
        var waiting = harness.IngestAsync(harness.PositionOf(harness.Door, "forced"));
        await IngestHarness.UntilAsync(() => !harness.Transport.Requests.IsEmpty, "it was sent");

        // The partition comes here, where its worker is busy at first; the request arrives here as well.
        var busy = new TaskCompletionSource();
        var work = harness.Router.Worker(q).InvokeAsync(async _ => { await busy.Task; return true; }, Ct).AsTask();
        ownership.Gain(q, 12);
        await harness.Router.OwnershipChangesApplied();
        await IngestHarness.UntilAsync(() => harness.Transport.Listens(q), "this node listens");
        way.SetResult();
        await IngestHarness.UntilAsync(() => harness.Transport.Answer is not null, "the request is here");
        busy.SetResult();
        await work;

        var result = await waiting.WaitAsync(TestTimeouts.Default, Ct);
        (result.Accepted, result.Unchanged).ShouldBe((1, 0));
        harness.Records().Count.ShouldBe(1);
    }

    private static async Task AppendElsewhereAsync(IngestHarness harness, int partition, DeviceId device, int count)
    {
        var otherNode = new TestWorkOwnership();
        otherNode.Gain(partition, 8);
        using var other = harness.Log.OtherWriter(otherNode);
        await other.AppendAsync([.. Enumerable.Range(1, count).Select(i => harness.Log.Envelope(i, device))], Ct);
    }

    [Fact]
    public async Task PIP_U_073_Subscribers_load_a_gained_partition_before_they_report_its_checkpoint()
    {
        var ownership = new TestWorkOwnership();
        var faulty = new RecordingSubscriber("faulty", 50) { OnPartitionsGainedHook = _ => throw new InvalidOperationException("bug") };
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, faulty, subscriber);
        var q = Partitioning.Of(harness.Door);
        subscriber.Checkpoints[q] = 0;
        var loads = new List<int>();
        subscriber.OnPartitionsGainedHook = async partitions =>
        {
            await Task.Yield();
            loads.AddRange(partitions);
            subscriber.Checkpoints[q] = 1;
        };
        await harness.StartAsync();
        loads.ShouldBeEmpty("the start restores the snapshots itself");
        var otherNode = new TestWorkOwnership();
        otherNode.Gain(q, 3);
        using (var other = harness.Log.OtherWriter(otherNode))
        {
            await other.AppendAsync([harness.Log.Envelope(1, harness.Door), harness.Log.Envelope(2, harness.Door)], Ct);
        }

        ownership.Gain(q, 9);
        await harness.Router.OwnershipChangesApplied();

        loads.ShouldBe([q]);
        subscriber.Records.Select(r => r.Sequence).ShouldBe([2L]);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task PIP_U_074_A_partition_lost_and_gained_back_in_one_batch_of_changes_is_recovered_again()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var p = Partitioning.Of(harness.Door);
        var q = (p + 1) % Partitioning.PartitionCount;
        ownership.Gain(p, 1);
        subscriber.Checkpoints[p] = 0;
        await harness.StartAsync();

        // While another partition is loaded, this one goes to another node, which writes, and comes back.
        var release = new TaskCompletionSource();
        var loading = new TaskCompletionSource();
        subscriber.OnPartitionsGainedHook = async partitions =>
        {
            if (partitions.Contains(q))
            {
                loading.SetResult();
                await release.Task;
            }
        };
        ownership.Gain(q, 2);
        await loading.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        ownership.Lose(p);
        var otherNode = new TestWorkOwnership();
        otherNode.Gain(p, 3);
        using (var other = harness.Log.OtherWriter(otherNode))
        {
            await other.AppendAsync([harness.Log.Envelope(1, harness.Door)], Ct);
        }

        ownership.Gain(p, 4);
        release.SetResult();
        await harness.Router.OwnershipChangesApplied();

        subscriber.Records.Count(r => r.Envelope.P == p).ShouldBe(1);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Accepted.ShouldBe(1);
    }

    [Fact]
    public async Task CLU_U_041_A_partition_gained_back_replays_only_the_other_owners_tail_after_its_checkpoint_then_runs_its_timers()
    {
        var ownership = new TestWorkOwnership();
        var subscriber = new RecordingSubscriber("sta", 100);
        await using var harness = new IngestHarness(null, null, false, ownership, subscriber);
        var q = Partitioning.Of(harness.Door);
        ownership.Gain(q, 4);
        subscriber.Checkpoints[q] = 0;
        await harness.StartAsync();
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "forced"))).Accepted.ShouldBe(1);
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Accepted.ShouldBe(1);
        await Eventually.UntilAsync(() => subscriber.Records.Count(r => r.Envelope.P == q) == 2, ct: Ct);
        var applied = subscriber.Records.Where(r => r.Envelope.P == q).Max(r => r.Sequence);

        // q fails over to another node, which appends three records; this node's last snapshot covers what it applied.
        ownership.Lose(q);
        await harness.Router.OwnershipChangesApplied();
        var otherNode = new TestWorkOwnership();
        otherNode.Gain(q, 6);
        using (var other = harness.Log.OtherWriter(otherNode))
        {
            await other.AppendAsync([harness.Log.Envelope(1, harness.Door), harness.Log.Envelope(2, harness.Door), harness.Log.Envelope(3, harness.Door)], Ct);
        }

        subscriber.Checkpoints[q] = applied;
        var ticks = 0;
        subscriber.OnTickHook = context =>
        {
            if (context.Partition == q)
            {
                Interlocked.Increment(ref ticks);
            }
        };

        ownership.Gain(q, 9);
        await harness.Router.OwnershipChangesApplied();

        // Exactly the tail: no record applied twice, none missing, in log order.
        var ofQ = subscriber.Records.Where(r => r.Envelope.P == q).ToList();
        ofQ.Count.ShouldBe(5);
        ofQ.Select(r => r.Sequence).ShouldBeInOrder();
        ofQ.Select(r => r.Sequence).Distinct().Count().ShouldBe(5);
        subscriber.Recovered.Count(r => r.Partition == q).ShouldBeGreaterThanOrEqualTo(2);

        // Live again: new observations are accepted after the tail, and the partition's timers tick on this node.
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "forced"))).Accepted.ShouldBe(1);
        await Eventually.UntilAsync(() => subscriber.Records.Count(r => r.Envelope.P == q) == 6, ct: Ct);
        subscriber.Records.Where(r => r.Envelope.P == q).Last().Sequence.ShouldBeGreaterThan(ofQ[^1].Sequence);
        for (var i = 0; i < 50 && Volatile.Read(ref ticks) == 0; i++)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, Ct);
        }

        Volatile.Read(ref ticks).ShouldBeGreaterThan(0);
    }
}
