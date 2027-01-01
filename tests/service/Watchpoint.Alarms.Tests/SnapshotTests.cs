using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Persistence of the active state (spec ALM §9, ALM-U-067…069).</summary>
public sealed class SnapshotTests : AlarmRig
{
    private readonly AlarmEvaluators _evaluators;
    private readonly AlarmSnapshot _alarms;
    private readonly AlarmEvaluationSnapshot _evaluation;

    public SnapshotTests()
    {
        _evaluators = new AlarmEvaluators(_h.NewEvaluator);
        _alarms = new AlarmSnapshot(_runtime, _evaluators);
        _evaluation = new AlarmEvaluationSnapshot(_evaluators);
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_067_Snapshot_serialises_open_alarms_and_evaluation_state()
    {
        var rule = Load(start: TimeSpan.FromSeconds(30));
        var alarm = Raise(rule, Ids.D1);
        await _service.TakeOwnershipAsync(alarm.Id, _op, TestContext.Current.CancellationToken);
        _h.Evaluator.Process(Harness.Event("doorPosition.forced", Ids.D2));
        _evaluators.For(0).Import(_h.Evaluator.Export());
        _evaluators.Advance(alarm.Partition, 42);

        var contribution = _alarms.Collect(alarm.Partition);
        var eval = _evaluation.Collect(0);

        contribution.Upserts.Single().Kind.ShouldBe("alarm");
        contribution.Upserts.Single().Sequence.ShouldBe(42);
        eval.Upserts.Single().Kind.ShouldBe("alarm-eval");
        _evaluation.Collect(0).Upserts.ShouldBeEmpty();
        _alarms.Collect(alarm.Partition).Upserts.ShouldBeEmpty();
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_068_Recovery_restores_alarms_before_replay_and_replay_is_idempotent()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        await _service.AcknowledgeAsync(alarm.Id, _op, TestContext.Current.CancellationToken);
        await _service.TakeOwnershipAsync(alarm.Id, _op, TestContext.Current.CancellationToken);
        var items = _alarms.Collect(alarm.Partition).Upserts;
        var records = _partitions.Records;

        var other = Restored(_rules, rule, items, alarm.Partition);
        other.Find(alarm.Id)!.State.ShouldBe(AlarmState.Acknowledged);
        other.Find(alarm.Id)!.Owner!.User.ShouldBe(_op.User);

        // replaying the records after the checkpoint leaves the same alarm
        foreach (var record in records.Select((e, i) => new LogRecord(i + 1, e)))
        {
            other.Replay(alarm.Partition, record);
        }

        other.Partitions.SelectMany(p => p.All).Count(a => a.IsOpen).ShouldBe(1);
        other.Find(alarm.Id)!.State.ShouldBe(AlarmState.Acknowledged);
        other.Find(alarm.Id)!.Count.ShouldBe(1);
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_289_A_node_that_stops_keeps_an_alarm_but_not_what_a_person_did_when_that_is_not_in_the_log()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        var closing = Raise(Load("closing"), Ids.D1);
        _alarms.Collect(alarm.Partition);
        var emitter = new FakeEmitter(alarm.Partition, _t0, _partitions.Records);
        var lifecycle = _runtime.Partition(alarm.Partition);
        _runtime.Publish(emitter, lifecycle.Acknowledge(alarm.Id, _op, _t0).Value, operation: Guid.NewGuid());
        var acknowledged = _partitions.Records[^1];
        _runtime.Publish(emitter, lifecycle.Comment(alarm.Id, _op, "on my way", null, _t0).Value, operation: Guid.NewGuid());
        var commented = _partitions.Records[^1];
        _runtime.Handle(emitter, [new AlarmRequest.Resolve(closing.RuleId, Ids.D1, _t0, false)]);
        _runtime.Publish(emitter, lifecycle.Finish(closing.Id, _op, null, _t0).Value, operation: Guid.NewGuid());

        // The alarm itself is worth more than its record: it stays when the log does not have it.
        _runtime.Handle(emitter, [new AlarmRequest.Raise(Load("raised").Id, Ids.D1, _t0, false, 400, "event")]);

        var restarted = Restored(_rules, rule, _alarms.Collect(alarm.Partition).Upserts, alarm.Partition);
        restarted.Partitions.SelectMany(p => p.All).Where(a => a.IsOpen).Select(a => (a.RuleKey, a.AcknowledgedBy)).ShouldBe(
            [("forced", null), ("closing", null), ("raised", null)], ignoreOrder: true);

        // What the log has by the next time is kept, up to there.
        _runtime.Written(alarm.Partition, acknowledged);
        _alarms.Collect(alarm.Partition).Upserts.Count.ShouldBe(2);
        _runtime.Written(alarm.Partition, commented);
        var last = _alarms.Collect(alarm.Partition).Upserts;
        Restored(_rules, rule, last, alarm.Partition).Find(alarm.Id)!.AcknowledgedBy.ShouldBe(_op.User);
        _alarms.Collect(alarm.Partition).Deletes.ShouldBeEmpty("the closing is not in the log");
    }

    [Fact]
    [Trait("layer", "U")]
    public async Task ALM_U_069_Closed_alarms_are_removed_from_snapshots()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        _alarms.Collect(alarm.Partition).Upserts.Count.ShouldBe(1);
        await _service.AcknowledgeAsync(alarm.Id, _op, TestContext.Current.CancellationToken);
        _runtime.Handle(new FakeEmitter(alarm.Partition, _t0, _partitions.Records), [new AlarmRequest.Resolve(rule.Id, Ids.D1, _t0.AddSeconds(5), false)]);

        var contribution = _alarms.Collect(alarm.Partition);

        contribution.Upserts.ShouldBeEmpty();
        contribution.Deletes.Single().Key.ShouldBe(alarm.Id.Value);
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_171_A_snapshot_replaces_the_alarms_a_running_node_holds_for_a_gained_partition()
    {
        var rule = Load();
        var alarm = Raise(rule, Ids.D1);
        _evaluators.Advance(alarm.Partition, 7);

        // The other node resolved and removed it: nothing is stored for the partition any more.
        _alarms.Restore(alarm.Partition, []);
        _alarms.RestoreCheckpoint(alarm.Partition, 5);

        _runtime.Find(alarm.Id).ShouldBeNull();
        _runtime.Partition(alarm.Partition).All.ShouldBeEmpty();
        _evaluators.Sequence(alarm.Partition).ShouldBe(5);
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_172_The_position_of_the_alarms_in_memory_and_in_a_snapshot_has_both_streams()
    {
        var snapshot = new AlarmEvaluationSnapshot(_evaluators);
        _evaluators.Advance(3, 7);
        _evaluators.For(3).SystemSequence = 4;
        var stored = snapshot.Collect(3).Upserts;
        _evaluators.Advance(3, 9);
        _evaluators.For(3).SystemSequence = 6;

        snapshot.Position(3).ShouldBe(new SnapshotPosition(9, 6));
        snapshot.StoredPosition(7, stored).ShouldBe(new SnapshotPosition(7, 4));
        snapshot.StoredPosition(0, []).ShouldBe(default);
    }

    [Fact]
    [Trait("layer", "U")]
    public void ALM_U_185_After_a_reset_the_alarms_apply_the_records_of_the_new_stream()
    {
        var snapshot = new AlarmEvaluationSnapshot(_evaluators);
        _evaluators.For(3).SystemSequence = 900;
        _evaluators.Advance(3, 800);
        var stored = snapshot.Collect(3).Upserts;

        snapshot.Restore(3, stored);
        snapshot.RestoreCheckpoint(3, 0);
        snapshot.GoOn(3, new SnapshotPosition(0, 0, 7), reset: true);

        _evaluators.Sequence(3).ShouldBe(0);
        _evaluators.For(3).SystemSequence.ShouldBe(0, "a system event of the new stream is not skipped");
        _evaluators.For(3).Export().SystemStream.ShouldBe(7);
    }
}
