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
        private readonly DeviceFieldTests.World _world = new() { Type = WithAccess() };
        private readonly AlarmSnapshot _alarms;
        private readonly AlarmEvaluationSnapshot _evaluation;

        public Node(RecoveryReplayTests test)
        {
            _test = test;
            var registry = test._runtime.Registry;
            Runtime = new AlarmRuntime(test._rules, new AlarmRecordCodec(registry), registry, procedures: test._procedures, time: Time);
            var evaluators = new AlarmEvaluators(test._h.NewEvaluator);
            _subscriber = new AlarmSubscriber(evaluators, registry, new RuntimeSink(Runtime), _world, new PersonalData(_world));
            _alarms = new AlarmSnapshot(Runtime, evaluators);
            Runtime.Transitioned += t => Announced.Add(t.Kind);
            Runtime.Recovered += () => Refreshed++;
            Runtime.Raised += alarm => Popups.Add(alarm.Id);
            _evaluation = new AlarmEvaluationSnapshot(evaluators);
        }

        public AlarmRuntime Runtime { get; }

        /// <summary>The transitions the live lists got.</summary>
        public List<string> Announced { get; } = [];

        /// <summary>The clock of the node; it stands still unless a test moves it.</summary>
        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; } = new();

        /// <summary>The alarms for which this node may show a popup.</summary>
        public List<AlarmId> Popups { get; } = [];

        /// <summary>How often the live lists had to be read again.</summary>
        public int Refreshed { get; private set; }

        /// <summary>The records after the last one this node shows, written by another node.</summary>
        public void Follow(bool recovering = false)
        {
            var records = _test._log.Where(r => r.Sequence > _subscriber.GetFollowedPosition(_partition)).ToList();
            var context = new PartitionContext(_partition, null) { IsRecovering = recovering, Now = _t0 };
            _subscriber.OnFollowed(context, records);
            _subscriber.OnFollowing([_partition]);
            (context.TakeFollowUps() ?? []).ShouldBeEmpty("the other node writes");
        }

        public void FollowedTick(TimeSpan at) => _subscriber.OnFollowedTick(new PartitionContext(_partition, null) { Now = _t0 + at });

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
            Regain(batchSize);
        }

        /// <summary>The recovery of the partition from what the node has in memory: the log after its checkpoint.</summary>
        public void Regain(int batchSize)
        {
            foreach (var batch in _test._log.Where(r => r.Sequence > _subscriber.GetRecoveryCheckpoint(_partition)).ToList().Chunk(batchSize))
            {
                var context = new PartitionContext(_partition, null) { IsRecovering = true, Now = _t0.AddHours(1) };
                _subscriber.OnRecords(context, batch);
                (context.TakeFollowUps() ?? []).ShouldBeEmpty("a replay writes no alarm record");
            }

            ((IPartitionSubscriber)_subscriber).OnRecoveryCompleted(_partition, _test._log.Count);
            _subscriber.OnPartitionsRecovered([_partition]);
        }

        private void Run(Action<PartitionContext> call, int s = 0)
        {
            var context = new PartitionContext(_partition, null) { Now = _t0.AddSeconds(s) };
            call(context);
            while (context.TakeFollowUps() is { } followUps)
            {
                var records = _test.Append([.. followUps]);
                if (!_test._loseFollowUps && !_test._stopsAfterAppend)
                {
                    _subscriber.OnRecords(context, records);
                }
            }
        }
    }

    [Fact]
    public void ALM_U_287_The_clearing_of_personal_data_evaluates_no_rule()
    {
        Rule(WhileForced);
        var node = new Node(this);
        var forced = Position("forced", 2);

        node.Input(Record(RecordKinds.PropertyCleared, 1, new PropertyClearedBody(_position.ToString(), _t0, WpValue.Enum("forced"))));
        node.Open.ShouldBeEmpty();

        node.Input(forced);
        node.Open.ShouldHaveSingleItem();
    }

    [Fact]
    public void ALM_U_191_A_node_shows_the_alarms_of_a_partition_of_another_node()
    {
        Rule(ForcedUntilClosed);
        var owner = new Node(this);
        var other = new Node(this);
        void Same() => other.Open.Select(Essentials).ShouldBe(owner.Open.Select(Essentials));

        owner.Input(Forced(1));
        other.Follow();
        Same();
        other.Announced.ShouldBe(["alarm.raised"]);
        owner.Operator(l => l.Acknowledge(owner.Open.Single().Id, _op, _t0.AddSeconds(2)).Value);
        owner.Input(Forced(3));
        other.Follow();
        Same();
        owner.Input(Event("doorPosition.closedAgain", 4));
        other.Follow();
        Same();
        other.Announced.ShouldBe(_log.Select(r => r.Envelope.Kind).Where(k => k.StartsWith("alarm.", StringComparison.Ordinal)));
        other.Refreshed.ShouldBe(0);

        // It forgets the closed alarm after the time of every node, and keeps no list of changes: the owner writes them.
        other.Runtime.Partition(_partition).All.ShouldHaveSingleItem();
        other.FollowedTick(TimeSpan.FromSeconds(4) + AlarmRuntime.ClosedCache + TimeSpan.FromSeconds(1));
        other.Runtime.Partition(_partition).All.ShouldBeEmpty();
        var (upserts, deletes) = other.Runtime.Partition(_partition).TakeChanges();
        (upserts.Count, deletes.Count).ShouldBe((0, 0));
    }

    [Fact]
    public void ALM_U_192_A_node_that_gains_a_followed_partition_without_the_database_goes_on_evaluating_from_the_log()
    {
        Rule(WhileForced, start: TimeSpan.FromSeconds(30), key: "delayed");
        Rule(ForcedUntilClosed, key: "counted", created: -900);
        var owner = new Node(this);
        var other = new Node(this);
        owner.Input(Position("forced", 1), Forced(1));
        other.Follow();
        other.Open.Select(a => (a.RuleKey, a.Count)).ShouldBe([("counted", 1)]);

        // The owner dies while the delay runs.
        other.Regain(500);
        other.Input(Forced(2));
        other.Open.Single().Count.ShouldBe(2);
        other.Tick(40);
        other.Open.Select(a => a.RuleKey).Order().ShouldBe(["counted", "delayed"]);
        other.Input(Event("doorPosition.closedAgain", 41));
        other.Open.Single(a => a.RuleKey == "counted").ConditionActive.ShouldBeFalse();
    }

    [Fact]
    public void ALM_U_193_Alarms_older_than_the_node_are_shown_without_being_announced()
    {
        Rule(ForcedUntilClosed);
        var owner = new Node(this);
        owner.Input(Forced(1), Forced(2));
        var other = new Node(this);
        other.Follow(recovering: true);
        other.Open.Select(Essentials).ShouldBe(owner.Open.Select(Essentials));
        other.Announced.ShouldBeEmpty();
        other.Refreshed.ShouldBe(1);

        owner.Input(Forced(3));
        other.Follow();
        other.Announced.ShouldBe(["alarm.occurred"]);
        other.Refreshed.ShouldBe(1);
    }

    [Fact]
    public void ALM_U_196_A_popup_goes_out_once_on_every_node_when_the_partition_moves_before_the_alarm_is_in_the_log()
    {
        Rule(ForcedUntilClosed);
        var a = new Node(this);
        var b = new Node(this);
        b.Follow();
        a.Input(Forced(1));
        b.Follow();
        var first = a.Open.Single().Id;
        (a.Popups.Single(), b.Popups.Single()).ShouldBe((first, first));
        a.Input(Event("doorPosition.closedAgain", 2));
        a.Operator(l => l.Acknowledge(first, _op, _t0.AddSeconds(3)).Value);
        b.Follow();
        var before = a.Refreshed;

        // A applies this event, but it loses the partition before the alarm is in the log. B finds the event and raises the alarm.
        _loseFollowUps = true;
        a.Input(Forced(4));
        _loseFollowUps = false;
        a.Open.ShouldHaveSingleItem();
        a.Popups.Count.ShouldBe(1, "the next node raises it");
        b.Regain(500);
        b.Tick(5);
        a.Follow();
        var second = b.Open.Single().Id;
        a.Popups.ShouldBe([first, second]);
        b.Popups.ShouldBe([first, second]);
        a.Open.Select(Essentials).ShouldBe(b.Open.Select(Essentials));

        // What A applied last and never wrote is taken back, and its open lists hear of it.
        _loseFollowUps = true;
        b.Operator(l => l.Acknowledge(second, _op, _t0.AddSeconds(6)).Value);
        _loseFollowUps = false;
        b.Open.Single().State.ShouldBe(AlarmState.Acknowledged);
        b.Follow();
        b.Open.Single().State.ShouldBe(AlarmState.Active);
        b.Open.Select(Essentials).ShouldBe(a.Open.Select(Essentials));
        b.Refreshed.ShouldBeGreaterThan(before);
    }

    [Fact]
    public void ALM_U_197_An_alarm_written_just_before_the_partition_goes_gives_one_popup_and_one_that_never_was_leaves_the_list()
    {
        Rule(ForcedUntilClosed);
        var a = new Node(this);
        _stopsAfterAppend = true;
        a.Input(Forced(1));
        _stopsAfterAppend = false;
        a.Popups.ShouldBeEmpty();
        a.Follow();
        a.Follow();
        a.Popups.ShouldBe([a.Open.Single().Id]);

        // The event itself is not in the log either: nobody else has this alarm.
        var owner = new Node(this);
        Rule(new RuleTrigger.OnEvent(["accessEvents.denied"], null, new EndMode.Immediate()), key: "other", created: -900);
        _loseFollowUps = true;
        owner.Input(Event("accessEvents.denied", 2));
        _loseFollowUps = false;
        owner.Open.Select(o => o.RuleKey).ShouldContain("other");
        owner.Follow();
        owner.Open.Select(o => o.RuleKey).ShouldNotContain("other");
        owner.Refreshed.ShouldBe(1);
        owner.Popups.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALM_U_278_An_alarm_a_node_first_sees_when_it_takes_the_partition_over_gives_one_popup(bool stored)
    {
        Rule(ForcedUntilClosed);
        var owner = new Node(this);
        var other = new Node(this);
        other.Recover(null, 500);
        other.Follow();
        owner.Input(Forced(1));
        var snapshot = stored ? owner.Snapshot() : (((List<StateItem>, List<StateItem>, long)?)null);

        // The owner dies before the other node has read the record.
        void TakeOver()
        {
            if (stored)
            {
                other.Recover(snapshot, 500);
            }
            else
            {
                other.Regain(500);
            }
        }

        TakeOver();
        other.Popups.ShouldBe([other.Open.Single().Id]);
        other.Announced.ShouldBeEmpty("the lists are read again");

        TakeOver();
        other.Input(Forced(2));
        other.Open.Single().Count.ShouldBe(2);
        other.Popups.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("ended")]
    [InlineData("shelved")]
    [InlineData("followed")]
    [InlineData("start")]
    public void ALM_U_279_A_takeover_gives_no_popup_for_what_is_over_or_known_and_a_start_gives_none(string what)
    {
        Rule(ForcedUntilClosed);
        var owner = new Node(this);
        var other = new Node(this);
        if (what != "start")
        {
            other.Recover(null, 500);
        }

        owner.Input(Forced(1));
        var id = owner.Open.Single().Id;
        if (what == "followed")
        {
            other.Follow();
            other.Popups.ShouldBe([id]);
            other.Popups.Clear();
        }

        // Nothing of this is read before the takeover.
        switch (what)
        {
            case "acknowledged":
                owner.Operator(l => l.Acknowledge(id, _op, _t0.AddSeconds(2)).Value);
                break;
            case "ended":
                owner.Input(Event("doorPosition.closedAgain", 2));
                break;
            case "shelved":
                owner.Operator(l => l.Shelve(id, _op, TimeSpan.FromMinutes(30), "works", _t0.AddSeconds(2)).Value);
                break;
            default:
                owner.Input(Forced(2));
                break;
        }

        other.Regain(500);
        other.Open.Single().State.ShouldBe(owner.Open.Single().State);
        other.Popups.ShouldBeEmpty();
        other.Recover(owner.Snapshot(), 500);
        other.Popups.ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_199_A_popup_does_not_wait_longer_than_two_seconds_for_the_log_and_comes_once()
    {
        Rule(ForcedUntilClosed);
        var a = new Node(this);
        var b = new Node(this);

        // The log takes the record late.
        _stopsAfterAppend = true;
        a.Input(Forced(1));
        _stopsAfterAppend = false;
        a.Time.Advance(TimeSpan.FromSeconds(1.9));
        a.Popups.ShouldBeEmpty();
        a.Time.Advance(TimeSpan.FromSeconds(0.1));
        var first = a.Open.Single().Id;
        a.Popups.ShouldBe([first]);
        a.Follow();
        a.Time.Advance(TimeSpan.FromMinutes(1));
        a.Popups.ShouldBe([first], "the record that comes later shows none");

        // The next owner raises an alarm that A has shown already.
        b.Follow();
        a.Input(Event("doorPosition.closedAgain", 2));
        a.Operator(l => l.Acknowledge(first, _op, _t0.AddSeconds(3)).Value);
        b.Follow();
        _loseFollowUps = true;
        a.Input(Forced(4));
        _loseFollowUps = false;
        a.Time.Advance(TimeSpan.FromSeconds(2));
        var second = a.Open.Single().Id;
        a.Popups.ShouldBe([first, second]);
        a.Follow();
        a.Open.ShouldNotContain(o => o.Id == second && o.State == AlarmState.Active, "it is not in the log");
        b.Regain(500);
        b.Tick(5);
        a.Follow();
        a.Time.Advance(TimeSpan.FromMinutes(1));
        a.Popups.ShouldBe([first, second]);
        b.Popups.ShouldBe([first, second]);
    }

    [Fact]
    public void ALM_U_200_Only_the_live_lists_listen_to_the_transitions()
    {
        // They come from partitions of other nodes too, whose owner acts on them (spec ALM §9.1).
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(root!.FullName, "src", "service")))
        {
            root = root.Parent;
        }

        Directory.EnumerateFiles(Path.Combine(root.FullName, "src", "service"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadLines(f).Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"\bTransitioned\s*\+=")))
            .Select(f => Path.GetFileName(f)).ShouldBe(["AlarmPopups.cs", "AlarmsTopic.cs"], ignoreOrder: true);
    }

    [Fact]
    public void ALM_U_284_The_text_of_an_alarm_never_has_personal_data_of_its_event()
    {
        // The condition decides with the name; the title, which e-mails and messages carry too, does without.
        Use(Harness.Rule(new RuleTrigger.OnEvent(["accessEvents.granted"], "event.payload.holderName == 'Ann Example'", new EndMode.Immediate()), "access") with
        {
            Display = new AlarmDisplay(TitleKey: "alarms.access", TitleArgs: ["holderName", "direction"]),
        });
        var node = new Node(this);

        node.Input(Record(RecordKinds.Event, 1, new EventRecordBody("accessEvents.granted",
            new Dictionary<string, WpValue> { ["holderName"] = WpValue.String("Ann Example"), ["direction"] = WpValue.String("in") }, Severity.Warning)));

        var title = node.Open.ShouldHaveSingleItem().Title;
        title.Args["direction"].ShouldBe("in");
        title.Args["holderName"].ShouldBeNull();
        _log.ShouldAllBe(r => r.Envelope.Kind == RecordKinds.Event || !r.Envelope.Body.GetRawText().Contains("Ann Example", StringComparison.Ordinal));
    }

    private static DeviceTypeDefinition WithAccess()
    {
        var granted = EventPath.FromTrusted("accessEvents.granted");
        return Types.DoorType() with
        {
            Events = new Dictionary<EventPath, EventDefinition>
            {
                [granted] = new(granted, Severity.Normal, new Watchpoint.Model.Documents.ParameterSchema(System.Text.Json.JsonDocument.Parse("{}").RootElement), ["holderName"]),
            },
        };
    }

    /// <summary>The records of the alarms reach the log, but not the node that made them any more.</summary>
    private bool _stopsAfterAppend;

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
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands);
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

    /// <summary>A list of all the alarms of a node, opened now.</summary>
    private async Task<(LiveClientModel Client, Watchpoint.Api.Contracts.Live.ILiveSubscription Subscription)> OpenListAsync(Node node)
    {
        var ct = TestContext.Current.CancellationToken;
        var topic = new AlarmsTopic(node.Runtime, new AlarmQuery(node.Runtime, _h.Facts, _bands), _bands);
        var client = new LiveClientModel(i => ((AlarmDto)i).Id.ToString(), i => ((AlarmDto)i).Removed);
        var subscription = (await topic.CreateAsync(new LiveOrderTests.User(), System.Text.Json.JsonDocument.Parse("{}").RootElement, null, client, ct)).Value;
        await subscription.StartAsync(ct);
        return (client, subscription);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALM_U_164_Alarms_restored_by_a_recovery_reach_a_list_that_is_already_open(bool stored)
    {
        Rule(ForcedUntilClosed);
        Rule(WhileForced, key: "state");
        var live = new Node(this);
        live.Input(Forced(1), Position("forced", 1));
        var node = new Node(this);
        var (client, subscription) = await OpenListAsync(node);
        await using var _ = subscription;
        client.View.ShouldBeEmpty();

        node.Recover(stored ? live.Snapshot() : null, 1);

        await subscription.SettledAsync();
        client.View.Values.Cast<AlarmDto>().Select(a => a.RuleKey).ShouldBe(["test.rule", "state"], ignoreOrder: true);
        client.Snapshots.ShouldBe(2, "one when the list was opened, one for the recovery");

        // The list goes on with the changes.
        node.Input(Forced(200));
        await subscription.SettledAsync();
        client.View.Values.Cast<AlarmDto>().Single(a => a.RuleKey == "test.rule").Count.ShouldBe(2);
        client.Overtaken.ShouldBe(0);
        client.Snapshots.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_164_Recoveries_that_wait_together_give_one_snapshot()
    {
        Rule(ForcedUntilClosed);
        var live = new Node(this);
        live.Input(Forced(1));
        var node = new Node(this);
        var (client, subscription) = await OpenListAsync(node);
        await using var _ = subscription;

        using var held = client.HoldNextSnapshot();
        node.Recover(null, 500);
        await held.ReachedAsync();
        node.Runtime.OnRecovered();
        node.Input(Forced(200));
        node.Runtime.OnRecovered();
        node.Runtime.OnRecovered();
        held.Release();

        await subscription.SettledAsync();
        client.Snapshots.ShouldBe(3, "when opened, for the first recovery, and one for the three that waited");
        client.View.Values.Cast<AlarmDto>().Single().Count.ShouldBe(2);
        client.Overtaken.ShouldBe(0);
    }

    [Fact]
    public async Task ALM_U_165_An_alarm_closed_on_another_node_leaves_the_open_list_when_the_partition_comes_back()
    {
        Rule(ForcedUntilClosed);
        var first = new Node(this);
        first.Input(Forced(1));
        var (client, subscription) = await OpenListAsync(first);
        await using var _ = subscription;
        client.View.Count.ShouldBe(1);

        // The partition moves to another node, which closes the alarm, then it comes back.
        var other = new Node(this);
        other.Recover(null, 500);
        other.Operator(l => l.Acknowledge(other.Open.Single().Id, _op, _t0.AddSeconds(2)).Value);
        other.Input(Event("doorPosition.closedAgain", 3));
        other.Open.ShouldBeEmpty();
        first.Regain(500);

        await subscription.SettledAsync();
        first.Open.ShouldBeEmpty();
        client.View.ShouldBeEmpty();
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
