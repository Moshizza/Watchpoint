using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Tests.Fakes;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Partition fencing and ownership in a cluster (spec CLU §5–§6, CLU-U-025…027, CLU-U-029).</summary>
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
        var refused = await harness.IngestAsync(harness.PositionOf(doorQ, "forced"));
        refused.Rejected.Single().Error.Code.Value.ShouldBe(PipelineErrors.PartitionNotOwnedCode);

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
        (await harness.IngestAsync(harness.PositionOf(doorQ, "closed"))).Accepted.ShouldBe(1);

        // p is lost: its worker stops and new observations are refused.
        ownership.Lose(p);
        await harness.Router.OwnershipChangesApplied();
        (await harness.IngestAsync(harness.PositionOf(harness.Door, "closed"))).Rejected.Single().Error.Code.Value
            .ShouldBe(PipelineErrors.PartitionNotOwnedCode);
        await Eventually.UntilAsync(() => harness.Records().Count(r => r.Envelope.P == q) == 2, ct: Ct);
    }
}
