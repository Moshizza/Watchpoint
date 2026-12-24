using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Live;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>
/// A partition after a hard kill (spec ALM §9, ALM-U-143…151, ALM-U-155): a node processes records, stops without a last snapshot, and a second node
/// restores the last snapshot and replays the log after its checkpoint, in batches cut elsewhere than the first time.
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class RecoveryReplayTests : AlarmRig
{
    private static readonly int _partition = Partitioning.Of(Ids.D1);
    private static readonly PropertyPath _position = new(CapabilityId.FromTrusted("doorPosition"), MemberId.FromTrusted("position"));

    private readonly List<LogRecord> _log = [];

    /// <summary>One run of the node: the alarm engine of the partition over the shared rules, registry and log.</summary>
    private sealed class Node
    {
        private readonly RecoveryReplayTests _test;
        private readonly AlarmSubscriber _subscriber;
        private readonly AlarmSnapshot _alarms;
        private readonly AlarmEvaluationSnapshot _evaluation;

        public Node(RecoveryReplayTests test)
        {
            _test = test;
            var registry = test._runtime.Registry;
            Runtime = new AlarmRuntime(test._rules, new AlarmRecordCodec(registry), registry, procedures: test._procedures);
            var evaluators = new AlarmEvaluators(test._h.NewEvaluator);
            _subscriber = new AlarmSubscriber(evaluators, registry, new RuntimeSink(Runtime));
            _alarms = new AlarmSnapshot(Runtime, evaluators);
            _evaluation = new AlarmEvaluationSnapshot(evaluators);
        }

        public AlarmRuntime Runtime { get; }

        public IReadOnlyList<Alarm> Open => [.. Runtime.Partition(_partition).All.Where(a => a.IsOpen).OrderBy(a => a.RaisedAt)];

        /// <summary>Appends a batch of input and processes it, then its follow-ups, as the partition worker does.</summary>
        public void Input(params LogEnvelope[] batch) => Run(context => _subscriber.OnRecords(context, _test.Append(batch)));

        public void Tick(int s) => Run(_subscriber.OnTick, s);

        public void Operator(Func<AlarmLifecycle, IReadOnlyList<AlarmTransition>> work) =>
            Run(context => Runtime.Publish(new PartitionEmitter(context), work(Runtime.Partition(_partition))));

        public (List<StateItem> Alarms, List<StateItem> Evaluation, long Checkpoint) Snapshot() =>
            ([.. _alarms.Collect(_partition).Upserts], [.. _evaluation.Collect(_partition).Upserts], _test._log.Count);

        public void Recover((List<StateItem> Alarms, List<StateItem> Evaluation, long Checkpoint)? snapshot, int batchSize)
        {
            _alarms.Restore(_partition, snapshot?.Alarms ?? []);
            _evaluation.Restore(_partition, snapshot?.Evaluation ?? []);
            _alarms.RestoreCheckpoint(_partition, snapshot?.Checkpoint ?? 0);
            foreach (var batch in _test._log.Where(r => r.Sequence > _subscriber.GetRecoveryCheckpoint(_partition)).ToList().Chunk(batchSize))
            {
                var context = new PartitionContext(_partition, null) { IsRecovering = true, Now = _t0.AddHours(1) };
                _subscriber.OnRecords(context, batch);
                (context.TakeFollowUps() ?? []).ShouldBeEmpty("a replay writes no alarm record");
            }

            ((IPartitionSubscriber)_subscriber).OnRecoveryCompleted(_partition, _test._log.Count);
        }

        private void Run(Action<PartitionContext> call, int s = 0)
        {
            var context = new PartitionContext(_partition, null) { Now = _t0.AddSeconds(s) };
            call(context);
            while (context.TakeFollowUps() is { } followUps)
            {
                var records = _test.Append([.. followUps]);
                if (!_test._loseFollowUps)
                {
                    _subscriber.OnRecords(context, records);
                }
            }
        }
    }

    private bool _loseFollowUps;

    private List<LogRecord> Append(IReadOnlyList<LogEnvelope> envelopes)
    {
        var records = envelopes.Select((e, i) => new LogRecord(_log.Count + i + 1, e)).ToList();
        if (!_loseFollowUps || !envelopes.Any(e => e.Kind.StartsWith("alarm.", StringComparison.Ordinal)))
        {
            _log.AddRange(records);
        }

        return records;
    }

    private LogEnvelope Record<T>(string kind, int s, T body)
        where T : notnull =>
        new(Guid.CreateVersion7(), kind, _t0.AddSeconds(s), null, _partition, Ids.D1, null, RecordOrigin.System, default(RecordCorrelation)!, _runtime.Registry.SerializeBody(kind, body));

    private LogEnvelope Event(string kind, int s) => Record(RecordKinds.Event, s, new EventRecordBody(kind, new Dictionary<string, WpValue>(), Severity.Warning));

    private LogEnvelope Forced(int s) => Event("doorPosition.forced", s);

    private LogEnvelope Position(string value, int s)
    {
        _h.Devices.Position(Ids.D1, value);
        return Record(RecordKinds.Property, s, new PropertyRecordBody(_position.ToString(), WpValue.Enum(value), Quality.Good, null));
    }

    private AlarmRule Rule(RuleTrigger trigger, TimeSpan? start = null, string key = "test.rule", int created = -1000) =>
        Use(Harness.Rule(trigger, key, start: start) with { Id = AlarmRuleId.From(Guid.CreateVersion7(_t0.AddSeconds(created))) });

    private static RuleTrigger ForcedUntilClosed => new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"]));

    private static RuleTrigger WhileForced => new RuleTrigger.OnState("device.doorPosition.position == 'forced'");

    private static object Essentials(Alarm a) => (a.Id, a.State, a.Count, a.RaisedAt, a.LastOccurrenceAt, a.ConditionActive, a.AcknowledgedBy, a.ResolvedAt, a.EscalationLevel,
        (a.ShelvedUntil, a.ShelvedBy, a.ShelveReason, a.StateBeforeShelve), (a.Procedure, a.ProcedureVersion, string.Join(",", a.ProcedureAnswers.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)))));

    /// <summary>Kills <paramref name="live"/>, recovers another node and checks that its alarms and the log are the same, also after it ran a while.</summary>
    private Node Killed(Node live, int batchSize, (List<StateItem>, List<StateItem>, long)? snapshot = null)
    {
        var expected = live.Open.Select(Essentials).ToList();
        var length = _log.Count;
        var node = new Node(this);
        node.Recover(snapshot, batchSize);
        node.Tick(100);
        node.Tick(101);
        node.Open.Select(Essentials).ShouldBe(expected);
        _log.Skip(length).Select(r => r.Envelope.Kind).ShouldBeEmpty();
        return node;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(500)]
    public void ALM_U_143_Replayed_events_do_not_count_as_new_occurrences(int batchSize)
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        live.Open.Single().Count.ShouldBe(1);
        live.Operator(l => l.Acknowledge(live.Open.Single().Id, _op, _t0.AddSeconds(2)).Value);
        Killed(live, batchSize);

        // The first alarm is acknowledged, so its end closes it; the next events raise a second one.
        live.Input(Event("doorPosition.closedAgain", 3));
        live.Input(Forced(4), Forced(4), Event("doorPosition.closedAgain", 5), Forced(6));
        live.Open.Single().Count.ShouldBe(3);
        var node = Killed(live, batchSize);

        // The engine goes on: a new event counts, its end resolves.
        node.Input(Forced(200));
        node.Open.Single().Count.ShouldBe(4);
        node.Input(Event("doorPosition.closedAgain", 201));
        node.Open.Single().ConditionActive.ShouldBeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public void ALM_U_143_Replay_after_a_snapshot_counts_neither_what_is_in_it_nor_what_follows(int batchSize)
    {
        Rule(ForcedUntilClosed);
        Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, TimeSpan.FromSeconds(30), false, new EndMode.Manual()), key: "burst");
        var live = new Node(this);
        live.Input(Forced(1), Event("accessEvents.denied", 1), Event("accessEvents.denied", 2));
        var snapshot = live.Snapshot();
        live.Input(Forced(3), Event("accessEvents.denied", 3));
        live.Open.Select(a => a.Count).ShouldBe([2, 1]);

        Killed(live, batchSize, snapshot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(500)]
    public void ALM_U_144_Replayed_state_changes_neither_repeat_nor_duplicate_an_alarm(int batchSize)
    {
        // The state seen while replaying is the one after the replayed batch, not the one of the first evaluation.
        Rule(WhileForced);
        var live = new Node(this);
        live.Input(Position("closed", 1));
        live.Input(Position("open", 2));
        live.Input(Position("forced", 3));
        live.Open.Single().RaisedAt.ShouldBe(_t0.AddSeconds(3));
        Killed(live, batchSize);

        live.Input(Position("closed", 4));
        live.Input(Position("forced", 5));
        live.Open.Single().Count.ShouldBe(2);
        var node = Killed(live, batchSize);

        node.Input(Position("closed", 200));
        node.Open.Single().ConditionActive.ShouldBeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public void ALM_U_145_Alarms_raised_by_the_passing_of_time_are_not_raised_again(int batchSize)
    {
        // No tick is in the log: the recorded alarm tells the evaluation that the delay or window ended.
        Rule(ForcedUntilClosed, TimeSpan.FromSeconds(10), "delayed.event");
        Rule(WhileForced, TimeSpan.FromSeconds(10), "delayed.state");
        Rule(new RuleTrigger.OnSequence([new SequenceStep(["doorPosition.forced"], null, false), new SequenceStep(["accessEvents.granted"], null, true)],
            TimeSpan.FromSeconds(10), false, new EndMode.Manual()), key: "sequence");
        var live = new Node(this);
        live.Input(Position("forced", 1), Forced(1));
        live.Tick(5);
        live.Open.ShouldBeEmpty();
        live.Tick(12);
        live.Open.Count.ShouldBe(3);

        var node = Killed(live, batchSize);

        node.Input(Position("closed", 200), Event("doorPosition.closedAgain", 200));
        node.Open.Count(a => a.ConditionActive).ShouldBe(1, "only the sequence waits for the operator");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public void ALM_U_146_A_transition_the_log_lost_is_applied_once_after_the_replay(int batchSize)
    {
        Rule(ForcedUntilClosed);
        Rule(WhileForced, key: "state");
        var live = new Node(this);
        live.Input(Forced(1));
        _loseFollowUps = true;
        live.Input(Position("forced", 2), Forced(2));
        _loseFollowUps = false;
        _log.Count.ShouldBe(4);

        var node = new Node(this);
        node.Recover(null, batchSize);
        node.Tick(100);
        node.Tick(101);

        node.Open.Select(a => (a.RuleKey, a.Count)).ShouldBe([("test.rule", 2), ("state", 1)]);
        _log.Skip(4).Select(r => r.Envelope.Kind).ShouldBe(["alarm.raised", "alarm.occurred"], ignoreOrder: true);
        Killed(node, batchSize);
    }

    [Fact]
    public async Task ALM_U_159_Transitions_applied_after_the_replay_reach_an_open_list_in_order()
    {
        Rule(ForcedUntilClosed);
        Rule(WhileForced, key: "state");
        var live = new Node(this);
        live.Input(Forced(1));
        _loseFollowUps = true;
        live.Input(Position("forced", 2), Forced(2));
        _loseFollowUps = false;
        var node = new Node(this);
        node.Recover(null, 500);
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands, new DiscardingNoticeSender());
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        await using var subscription = (await topic.CreateAsync(new LiveOrderTests.User(), System.Text.Json.JsonDocument.Parse("{}").RootElement, null, client, TestContext.Current.CancellationToken)).Value;
        await subscription.StartAsync(TestContext.Current.CancellationToken);
        client.View.Count.ShouldBe(1);

        node.Tick(100);
        node.Tick(101);

        await subscription.SettledAsync();
        client.Overtaken.ShouldBe(0);
        client.DeltaSizes.ShouldBe([1, 1]);
        client.View.Values.Cast<AlarmDto>().Select(a => (a.RuleKey, a.Count)).ShouldBe([("test.rule", 2), ("state", 1)], ignoreOrder: true);
    }

    [Fact]
    public void ALM_U_147_Alarms_restored_from_the_log_are_in_the_next_snapshot()
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        var node = Killed(live, 500);

        // Killed again after a snapshot whose checkpoint is past the records of the alarm.
        var snapshot = node.Snapshot();
        snapshot.Alarms.Count.ShouldBe(1);
        snapshot.Checkpoint.ShouldBe(_log.Count);
        Killed(node, 500, snapshot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(500)]
    public void ALM_U_149_A_shelved_alarm_comes_back_at_its_time_after_a_kill(int batchSize)
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        var id = live.Open.Single().Id;
        live.Operator(l => l.Shelve(id, _op, TimeSpan.FromSeconds(150), "works", _t0.AddSeconds(50)).Value);
        live.Operator(l => l.Comment(id, _op, "until noon", null, _t0.AddSeconds(51)).Value);
        live.Input(Forced(52));
        var node = Killed(live, batchSize);
        var shelved = node.Open.Single();
        shelved.ShelvedUntil.ShouldBe(_t0.AddSeconds(200));
        shelved.ShelvedBy.ShouldBe(_op.User);
        shelved.ShelveReason.ShouldBe("works");

        node.Tick(199);
        node.Open.Single().State.ShouldBe(AlarmState.Shelved);
        node.Tick(200);
        node.Open.Single().State.ShouldBe(AlarmState.Active);
        node.Open.Single().ShelvedUntil.ShouldBeNull();
        Killed(node, batchSize);
    }

    [Fact]
    public void ALM_U_149_A_condition_that_ends_and_starts_again_while_shelved_is_restored()
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        live.Operator(l => l.Shelve(live.Open.Single().Id, _op, TimeSpan.FromMinutes(30), "works", _t0.AddSeconds(2)).Value);
        live.Input(Event("doorPosition.closedAgain", 3));
        live.Open.Single().ConditionActive.ShouldBeFalse();
        Killed(live, 500);

        live.Input(Forced(4));
        live.Open.Single().ConditionActive.ShouldBeTrue();
        Killed(live, 500);
        Killed(live, 1);
    }

    [Fact]
    public void ALM_U_150_A_shelving_without_an_end_is_over_at_the_next_tick()
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        live.Operator(l => l.Shelve(live.Open.Single().Id, _op, TimeSpan.FromMinutes(30), "works", _t0.AddSeconds(2)).Value);

        // As left behind by the recoveries that did not restore the end.
        var node = new Node(this);
        node.Runtime.Partition(_partition).Load(live.Open.Single() with { ShelvedUntil = null });
        node.Tick(3);

        node.Open.Single().State.ShouldBe(AlarmState.Active);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task ALM_U_151_The_procedure_and_its_answers_are_restored(int batchSize)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = System.Text.Json.JsonDocument.Parse("""{ "type": "text" }""").RootElement;
        var procedure = (await _procedures.SaveAsync(new Procedure(default, LocalizedName.Of("Forced door"),
            [
                new ProcedureStep("intruder", ProcedureStepKind.Input, LocalizedName.Of("Intruder?"), true, text), new ProcedureStep("guard", ProcedureStepKind.Input, LocalizedName.Of("Guard?"), true, text),
            ], 0),
            create: true, ct)).Value;
        _h.Environment.Procedures.Add(procedure.Id);
        Use(Harness.Rule(ForcedUntilClosed) with { Procedure = procedure.Id });
        var live = new Node(this);
        live.Input(Forced(1));
        var id = live.Open.Single().Id;
        live.Operator(l => l.AnswerProcedureStep(id, _op, "intruder", new ProcedureAnswer("no", FalseAlarm: true), _t0.AddSeconds(2)).Value);
        live.Operator(l => l.Acknowledge(id, _op, _t0.AddSeconds(3)).Value);

        var node = Killed(live, batchSize);
        node.Open.Single().ProcedureAnswers["intruder"].ShouldBe(new ProcedureAnswer("no", true));

        // The step still to answer keeps the alarm open, as before the kill.
        node.Input(Event("doorPosition.closedAgain", 200));
        node.Open.Single().State.ShouldBe(AlarmState.Resolved);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public void ALM_U_155_A_rule_does_not_raise_for_replayed_events_older_than_itself(int batchSize)
    {
        Rule(ForcedUntilClosed, key: "old");
        var live = new Node(this);
        live.Input(Forced(1), Event("accessEvents.denied", 1));
        live.Input(Event("accessEvents.denied", 2));
        Rule(ForcedUntilClosed, key: "new", created: 3);
        Rule(new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, TimeSpan.FromSeconds(30), false, new EndMode.Manual()), key: "burst", created: 3);
        live.Input(Event("accessEvents.denied", 4));
        live.Open.Select(a => a.RuleKey).ShouldBe(["old"]);

        var node = Killed(live, batchSize);

        node.Input(Forced(200));
        node.Open.Select(a => (a.RuleKey, a.Count)).ShouldBe([("old", 2), ("new", 1)]);
    }
}
