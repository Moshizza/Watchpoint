using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Alarms that automations raise, change and close (spec ALM §7.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class AutomationAlarmTests : AlarmRig
{
    private static readonly AutomationId _night = AutomationId.New();
    private static readonly AutomationRunId _run = AutomationRunId.New();
    private static readonly UserId _identity = UserId.New();
    private static readonly AlarmActor _actor = new(_identity, null, ClientKind.Api) { Run = _run };

    private readonly FakeTimeProvider _time = new(_t0);
    private readonly FakeOperations _operations;
    private readonly AutomationAlarms _alarms;
    private readonly AlarmService _actions;

    public AutomationAlarmTests()
    {
        Load();
        _operations = new FakeOperations(new AlarmActionHandler(_runtime, _rights, _time), _partitions, new AutomationAlarmHandler(_runtime, _granted, _time));
        _alarms = new AutomationAlarms(_runtime, _operations, _time);
        _actions = new AlarmService(_runtime, _operations, _rights, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AutomationAlarm Gate(AlarmId? id = null) => new(id ?? AlarmId.New(), _night, _run, "Gate open for 5 min", 250, Ids.D1, _identity);

    private static AutomationAlarm Failure(AutomationId? automation = null) => new(AlarmId.New(), automation ?? _night, _run, "Night check", 200, Error: "aut.step.timed_out");

    private async Task<Alarm> RaisedAsync(AutomationAlarm alarm) => Current((await _alarms.RaiseAsync(alarm, Ct)).Value);

    [Fact]
    public async Task ALM_U_241_An_alarm_of_an_automation_is_raised_once_and_says_where_it_comes_from()
    {
        var asked = Gate();
        _operations.LosesAnswer = _ => true;
        (await _alarms.RaiseAsync(asked, Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _operations.LosesAnswer = _ => false;
        (await _alarms.RaiseAsync(asked, Ct)).Value.ShouldBe(asked.Id);

        var alarm = Current(asked.Id);
        (alarm.State, alarm.Priority, alarm.Source, alarm.Title.Args["name"]).ShouldBe((AlarmState.Active, 250, new AlarmSource(Ids.D1, _night), "Gate open for 5 min"));
        var record = _partitions.Records.Where(r => r.Corr.Alarm == asked.Id).ShouldHaveSingleItem();
        (record.Kind, record.Dev, record.Corr.AutomationRun).ShouldBe(("alarm.raised", Ids.D1, _run));

        new AutomationAlarmHandler(_runtime, _granted, _time).AtOnce.ShouldBeTrue("on one server it does not wait for the log");

        // Another step raises another alarm, also with the same words; one that is closed is not raised again.
        (await RaisedAsync(Gate())).Id.ShouldNotBe(asked.Id);
        (await _actions.FinishAsync(asked.Id, _actor, null, Ct)).IsSuccess.ShouldBeTrue();
        (await RaisedAsync(asked)).State.ShouldBe(AlarmState.Closed);
    }

    [Fact]
    public async Task ALM_U_296_The_next_node_knows_what_was_closed_or_counted_without_a_look_into_the_log()
    {
        _operations.Kept = record => _runtime.Written(record.P, record);
        var closed = Gate();
        await RaisedAsync(closed);
        (await _actions.FinishAsync(closed.Id, _actor, null, Ct)).IsSuccess.ShouldBeTrue();
        var open = await RaisedAsync(Failure() with { Device = Ids.D1 });
        var counted = Failure() with { Device = Ids.D1 };
        (await RaisedAsync(counted)).Count.ShouldBe(2);
        var late = Gate();
        (await _alarms.RaiseAsync(late with { CountedIn = open.Id, CountedInDevice = Ids.D1 }, Ct)).Value.ShouldBe(open.Id);

        // From the stored state, and as a node that showed the partition before it gained it with a stored state that is older.
        var (alarms, evaluation) = Stored(_runtime, open.Partition);
        var stored = Node();
        Load(stored, open.Partition, alarms, evaluation);
        var followed = Node();
        for (var i = 0; i < _partitions.Records.Count; i++)
        {
            followed.Follow(open.Partition, new LogRecord(i + 1, _partitions.Records[i]));
        }

        Load(followed, open.Partition, alarms, []);
        foreach (var next in new[] { stored, followed })
        {
            next.Find(closed.Id).ShouldBeNull("a stored state has no closed alarms");
            Ask(next, closed).ShouldBe((closed.Id, 0));
            Ask(next, counted).ShouldBe((open.Id, 0));
            Ask(next, late).ShouldBe((open.Id, 0), "the next engine does not know that there were too many");
            next.Find(open.Id)!.Count.ShouldBe(3);
            next.Partitions.SelectMany(p => p.All).ShouldHaveSingleItem();
        }
    }

    [Fact]
    public void ALM_U_297_In_a_cluster_an_alarm_the_log_never_got_is_raised_again_by_the_next_node_and_is_one_alarm()
    {
        var asked = Gate();
        var (first, next) = (Node(), Node());
        var (id, _) = Ask(first, asked);
        first.Find(id).ShouldNotBeNull("it is shown at once");
        var partition = Partitioning.Of(Ids.D1);
        var (alarms, evaluation) = Stored(first, partition);
        alarms.ShouldBeEmpty("the next node must not show what the log never got");

        Load(next, partition, alarms, evaluation);
        var written = new List<LogEnvelope>();
        Ask(next, asked, written).ShouldBe((asked.Id, 1));
        next.Written(partition, written.Single());
        Stored(next, partition).Alarms.ShouldHaveSingleItem();

        // The first node follows the partition now: what it raised is not there any more, and what the next one wrote is.
        var lists = 0;
        first.Recovered += () => lists++;
        new RuntimeSink(first).Following(partition);
        first.Find(asked.Id).ShouldBeNull();
        lists.ShouldBe(1, "the open lists are read again");
        first.Follow(partition, new LogRecord(1, written.Single()));
        first.Partitions.SelectMany(p => p.All).ShouldHaveSingleItem().Id.ShouldBe(asked.Id);
    }

    [Fact]
    public void ALM_U_298_A_node_that_gets_the_partition_back_writes_what_it_could_not_write_before()
    {
        // The database does not answer: the node goes on with what it holds.
        var node = Node();
        var (gate, failure, again) = (Gate(), Failure() with { Device = Ids.D1 }, Failure() with { Device = Ids.D1 });
        Ask(node, gate).Records.ShouldBe(1);
        Ask(node, failure).Records.ShouldBe(2);
        Ask(node, again).Records.ShouldBe(2);

        Ask(node, gate).ShouldBe((gate.Id, 1));
        Ask(node, failure).ShouldBe((failure.Id, 2));
        Ask(node, again).ShouldBe((failure.Id, 2));
        node.Partitions.SelectMany(p => p.All).Select(a => (a.Id, a.Count)).ShouldBe([(gate.Id, 1), (failure.Id, 2)], ignoreOrder: true);
    }

    [Fact]
    public void ALM_U_299_What_a_partition_remembers_of_automations_has_a_limit()
    {
        var answered = new AnsweredRaises();
        var ids = Enumerable.Range(0, AnsweredRaises.Limit + 1).Select(_ => Guid.NewGuid()).ToList();
        ids.ForEach(id => answered.Add(new AnsweredRaise(id, _t0)));
        answered.Add(new AnsweredRaise(ids[^1], _t0));

        answered.All.Count.ShouldBe(AnsweredRaises.Limit);
        answered.Of(ids[0]).ShouldBeNull();
        answered.Of(ids[1]).ShouldNotBeNull();
        answered.Since.ShouldBe(_t0, "something of this time is missing");

        answered.Add(new AnsweredRaise(Guid.NewGuid(), _t0 + AlarmRuntime.ClosedCache + TimeSpan.FromSeconds(1)));
        answered.All.Count.ShouldBe(1);
        answered.Of(ids[^1]).ShouldBeNull();
    }

    [Fact]
    public void ALM_U_300_What_an_earlier_version_stored_or_a_full_list_left_out_is_looked_for_in_the_log()
    {
        var partition = Partitioning.Of(Ids.D1);
        var (closed, open) = (Gate(), Failure() with { Device = Ids.D1 });
        var counted = Failure() with { Device = Ids.D1 };
        var (first, written) = (Node(), new List<LogEnvelope>());
        Ask(first, closed, written);
        Ask(first, open, written);
        written.ForEach(r => first.Written(partition, r));
        Ask(first, counted, written);
        written.ForEach(r => first.Written(partition, r));
        var (alarms, evaluation) = Stored(first, partition);
        alarms = [.. alarms.Where(a => a.Key == open.Id.Value)];
        alarms.ShouldHaveSingleItem();
        var recorded = written.Select(r => r.Id).ToHashSet();

        // The version before stored no word of it.
        var item = evaluation.ShouldHaveSingleItem();
        var json = System.Text.Json.Nodes.JsonNode.Parse(item.PayloadJson.Span)!.AsObject();
        json.Remove("answeredSince").ShouldBeTrue();
        json.Remove("answered").ShouldBeTrue();
        var next = Node();
        Knows(next).ShouldBeTrue("nothing is stored: the whole log is read");
        Load(next, partition, alarms, [item with { PayloadJson = System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()) }]);
        Knows(next).ShouldBeFalse();
        Ask(next, closed, recorded: recorded).ShouldBe((closed.Id, 0));
        Ask(next, counted, recorded: recorded).ShouldBe((open.Id, 0));
        Ask(next, counted with { CountedIn = open.Id, CountedInDevice = Ids.D1 }, recorded: recorded).ShouldBe((open.Id, 0));

        // Later nobody repeats what is older than this state.
        _time.Advance(PartitionOperation.Remembered);
        Knows(next).ShouldBeTrue();

        // A full list lost something of this time.
        for (var i = 0; i <= AnsweredRaises.Limit; i++)
        {
            next.Answered(partition).Add(new AnsweredRaise(Guid.NewGuid(), _time.GetUtcNow()));
        }

        Knows(next).ShouldBeFalse();
        var third = Node();
        Load(third, partition, [], Stored(next, partition).Evaluation);
        Knows(third).ShouldBeFalse("the stored state says it too");
        _time.Advance(PartitionOperation.Remembered);
        Knows(third).ShouldBeTrue();

        bool Knows(AlarmRuntime node) => new AutomationAlarmHandler(node, _granted, _time).Knows(partition);
    }

    [Fact]
    public async Task ALM_U_301_In_a_cluster_an_alarm_without_a_device_waits_until_the_system_stream_is_read()
    {
        var node = Node();
        var asked = Failure();
        var partition = AutomationAlarmHandler.PartitionOf(asked);
        var system = new SystemAlarmProcessor(_rules, new AlarmEvaluators(_h.NewEvaluator), node, new FakePartitions(_t0), new Clustered());
        var handler = new AutomationAlarmHandler(node, _granted, _time, ownership: new Clustered(), system: system);
        var request = new PartitionOperation(asked.Id.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(asked, AlarmJson.Info<AutomationAlarm>()));
        var records = new List<LogEnvelope>();

        handler.Run(new FakeEmitter(partition, _t0, records), request).ShouldBeNull("the last owner may have raised it, and somebody closed it");
        records.ShouldBeEmpty();
        node.Partitions.SelectMany(p => p.All).ShouldBeEmpty();

        await system.ReplayFromAsync(Ct);
        await system.CompleteReplayAsync(Ct);
        handler.Run(new FakeEmitter(partition, _t0, records), request).ShouldNotBeNull();
        node.Find(asked.Id).ShouldNotBeNull();
    }

    [Fact]
    public void ALM_U_302_The_next_node_knows_what_a_script_raised_and_leaves_other_scripts_alone()
    {
        var partition = Partitioning.Of(Ids.D1);
        var (doors, lifts) = (new ScriptCause(ScriptId.New(), null, 1), new ScriptCause(ScriptId.New(), null, 1));
        AutomationAlarm Script(ScriptCause cause) => new(AlarmId.New(), null, null, "Forced", 300, Ids.D1, _identity) { Script = cause, ScriptRule = "script.doors" };
        var (first, written) = (Node(), new List<LogEnvelope>());
        var (closed, open, other) = (Script(doors), Script(doors), Script(lifts));
        foreach (var raised in new[] { closed, open, other })
        {
            Ask(first, raised, written);
        }

        var counted = Script(doors) with { CountedIn = open.Id, CountedInDevice = Ids.D1 };
        Ask(first, counted, written).Alarm.ShouldBe(open.Id);
        var actor = new AlarmActor(_identity, null, ClientKind.Api) { Script = doors, Request = Guid.NewGuid() };
        var finish = new AlarmAction(AlarmActionVerb.Finish, [closed.Id], actor);
        new AlarmActionHandler(first, _rights, _time).Run(new FakeEmitter(partition, _t0, written),
            new PartitionOperation(actor.Request!.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(finish, AlarmJson.Info<AlarmAction>())));
        written.ForEach(r => first.Written(partition, r));
        first.Find(closed.Id)!.State.ShouldBe(AlarmState.Closed);

        var (alarms, evaluation) = Stored(first, partition);
        var next = Node();
        Load(next, partition, alarms, evaluation);
        Ask(next, closed).ShouldBe((closed.Id, 0));
        Ask(next, counted).ShouldBe((open.Id, 0));
        Ask(next, other).ShouldBe((other.Id, 0));
        next.Partitions.SelectMany(p => p.All).Select(a => (a.Id, a.Count)).ShouldBe([(open.Id, 2), (other.Id, 1)], ignoreOrder: true);

        // It counts one more, loses the partition before that is written and gets it back: written again, and counted once.
        var more = Script(doors) with { CountedIn = open.Id, CountedInDevice = Ids.D1 };
        Ask(next, more).ShouldBe((open.Id, 1));
        Ask(next, more).ShouldBe((open.Id, 1));
        next.Find(open.Id)!.Count.ShouldBe(3);
        next.Find(other.Id)!.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALM_U_303_The_log_names_the_script_or_the_automation_whose_alarm_is_refused_for_good(bool byScript)
    {
        var script = new ScriptCause(ScriptId.New(), null, 1);
        var alarm = byScript ? new AutomationAlarm(AlarmId.New(), null, null, "Forced", 300, Ids.D1, _identity) { Script = script } : Gate();
        using var logs = new Watchpoint.Testing.Logging.LogCollector();
        using var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs));
        var handler = new AutomationAlarmHandler(Node(), _granted, _time, ownership: new Clustered(), logger: new Microsoft.Extensions.Logging.Logger<AutomationAlarmHandler>(factory));
        var answer = handler.Run(new FakeEmitter(Partitioning.Of(Ids.D1), _t0, []),
            new PartitionOperation(alarm.Id.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(alarm, AlarmJson.Info<AutomationAlarm>())))!;
        answer.Refused!();

        logs.WithEventId(2660).ShouldHaveSingleItem().RenderedMessage.ShouldContain(byScript ? $"script {script.Id.Value}" : $"automation {_night.Value}");
    }

    [Fact]
    public async Task ALM_U_334_A_record_that_is_refused_before_anybody_asks_for_it_is_not_taken_for_a_written_one()
    {
        // Too large, for example: that is known at once, and then the log has nothing of it any more.
        var log = new RefusedAtOnce();
        var node = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, log, time: _time);
        var handler = new AutomationAlarmHandler(node, _granted, _time, log);
        PartitionOperationAnswer Ask(AutomationAlarm alarm) => handler.Run(new FakeEmitter(AutomationAlarmHandler.PartitionOf(alarm), _t0, []),
            new PartitionOperation(alarm.Id.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(alarm, AlarmJson.Info<AutomationAlarm>())))!;

        var raised = Gate() with { Device = null };
        (await Ask(raised).Written.ShouldNotBeNull()).ShouldBeFalse();
        (await Ask(Gate() with { Device = null, CountedIn = raised.Id }).Written.ShouldNotBeNull()).ShouldBeFalse("the same when it is counted");
        Ask(raised).Written.ShouldBeNull("one of before may be of another node: nobody can say that it is missing");
    }

    private sealed class RefusedAtOnce : ISystemAlarmLog
    {
        public void Append(int partition, LogEnvelope record)
        {
        }

        public bool WroteHere(Guid id) => false;

        public Task<bool> WhenWrittenAsync(Guid id) => Task.FromResult(false);

        public void Forget(int partition)
        {
        }
    }

    private AlarmRuntime Node() => new(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, time: _time);

    /// <summary>A node of a cluster that runs the partition is asked for an alarm.</summary>
    private (AlarmId Alarm, int Records) Ask(AlarmRuntime node, AutomationAlarm alarm, List<LogEnvelope>? records = null, IReadOnlySet<Guid>? recorded = null)
    {
        records ??= [];
        var request = new PartitionOperation(alarm.Id.Value, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(alarm, AlarmJson.Info<AutomationAlarm>()), recorded);
        var answer = new AutomationAlarmHandler(node, _granted, _time, ownership: new Clustered()).Run(new FakeEmitter(Partitioning.Of(Ids.D1), _t0, records), request)!;
        return (System.Text.Json.JsonSerializer.Deserialize(answer.Body.Span, AlarmJson.Info<AutomationAlarmOutcome>())!.Alarm!.Value, records.Count);
    }

    private (IReadOnlyList<Watchpoint.Storage.Contracts.StateItem> Alarms, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem> Evaluation) Stored(AlarmRuntime node, int partition)
    {
        var evaluators = new AlarmEvaluators(_h.NewEvaluator);
        return (new AlarmSnapshot(node, evaluators).Collect(partition).Upserts, new AlarmEvaluationSnapshot(evaluators, runtime: node).Collect(partition).Upserts);
    }

    private void Load(AlarmRuntime node, int partition, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem> alarms, IReadOnlyList<Watchpoint.Storage.Contracts.StateItem> evaluation)
    {
        var evaluators = new AlarmEvaluators(_h.NewEvaluator);
        new AlarmSnapshot(node, evaluators).Restore(partition, alarms);
        new AlarmEvaluationSnapshot(evaluators, runtime: node).Restore(partition, evaluation);
    }

    private sealed class Clustered : Watchpoint.Kernel.Cluster.IWorkOwnership
    {
        public bool IsClustered => true;

        public bool OwnsPartition(int partition) => true;

        public ulong? PartitionFence(int partition) => 1;

        public bool OwnsConnection(ConnectionId connection) => true;

        public ulong? ConnectionFence(ConnectionId connection) => 1;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }

        public event Action<Watchpoint.Kernel.Cluster.WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }
    }

    [Fact]
    public async Task ALM_U_242_Nobody_raises_an_alarm_they_could_not_see()
    {
        _granted.Grants = (user, permission, alarm) => new AlarmRight(user == _identity && permission == AlarmPermissions.View && alarm.Source.Device == Ids.D1 && alarm.Priority >= 200);

        (await _alarms.RaiseAsync(Gate() with { Priority = 199 }, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        (await _alarms.RaiseAsync(Gate() with { Device = Ids.D2 }, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        (await _alarms.RaiseAsync(Gate() with { Device = null }, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        _partitions.Records.ShouldBeEmpty();
        (await _alarms.RaiseAsync(Gate(), Ct)).IsSuccess.ShouldBeTrue();

        // That an automation failed is said by the service, whatever its identity may do.
        (await _alarms.RaiseAsync(Failure(), Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_243_The_failures_of_an_automation_are_one_alarm_while_it_is_open()
    {
        var first = await RaisedAsync(Failure());
        (first.State, first.Title.Key, first.Title.Args["name"]).ShouldBe((AlarmState.ActiveResolved, "alarms.automationFailed", "Night check"));
        var again = await RaisedAsync(Failure());
        (again.Id, again.Count, again.State).ShouldBe((first.Id, 2, AlarmState.ActiveResolved));
        (await RaisedAsync(Failure(AutomationId.New()))).Id.ShouldNotBe(first.Id);

        // To acknowledge it is enough; the next failure is a new one.
        (await _actions.AcknowledgeAsync(first.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        Current(first.Id).State.ShouldBe(AlarmState.Closed);
        (await RaisedAsync(Failure())).Id.ShouldNotBe(first.Id);
    }

    [Fact]
    public async Task ALM_U_244_Another_node_shows_it_the_same_way_and_no_node_closes_it_for_want_of_a_rule()
    {
        var gate = await RaisedAsync(Gate());
        var failure = await RaisedAsync(Failure() with { Device = Ids.D1 });
        (await _actions.CommentAsync(gate.Id, _actor, "seen", null, Ct)).IsSuccess.ShouldBeTrue();
        Tick(Ids.D1, 60);
        Current(gate.Id).IsOpen.ShouldBeTrue();

        // From any record, not only the first: the log may have lost that one.
        var other = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        foreach (var alarm in new[] { gate, failure })
        {
            other.Follow(alarm.Partition, new LogRecord(1, _partitions.Records.Last(r => r.Corr.Alarm == alarm.Id)));
            var shown = other.Find(alarm.Id)!;
            (shown.Source, shown.Title.Key, shown.Title.Args["name"], shown.Policy).ShouldBe((alarm.Source, alarm.Title.Key, alarm.Title.Args["name"], alarm.Policy));
        }
    }

    [Fact]
    public async Task ALM_U_245_To_finish_an_alarm_acknowledges_it_when_nobody_has()
    {
        var gate = await RaisedAsync(Gate());
        var before = _partitions.Records.Count;
        _granted.Grants = (_, permission, _) => new AlarmRight(permission != AlarmPermissions.Acknowledge);
        var refused = (await _actions.FinishAsync(gate.Id, _actor, null, Ct)).Error;
        (refused.Code.Value, refused.Args["permission"]).ShouldBe((AlarmErrors.Forbidden, AlarmPermissions.Acknowledge));

        _granted.Grants = (_, _, _) => new AlarmRight(true);
        (await _actions.FinishAsync(gate.Id, _actor, "gate is shut", Ct)).IsSuccess.ShouldBeTrue();
        (await _actions.FinishAsync(gate.Id, _actor, "gate is shut", Ct)).IsSuccess.ShouldBeTrue("closed already");
        var alarm = Current(gate.Id);
        (alarm.State, alarm.AcknowledgedBy, alarm.ClosedBy, alarm.Report).ShouldBe((AlarmState.Closed, _identity, _identity, "gate is shut"));
        var records = _partitions.Records.Skip(before).ToList();
        records.Select(r => (r.Kind, r.Corr.AutomationRun)).ShouldBe([("alarm.acknowledged", _run), ("alarm.closed", _run)]);

        // What still goes on is not closed, and not acknowledged either.
        _runtime.Handle(Emitter(Ids.D1), [new AlarmRequest.Raise(_rules.Index.Rules[0].Rule.Id, Ids.D1, _t0, false, 400, "event")]);
        var lasting = _runtime.Partitions.SelectMany(p => p.All).Single(a => a.IsOpen);
        (await _actions.FinishAsync(lasting.Id, _actor, null, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.CloseWhileActive);
        Current(lasting.Id).State.ShouldBe(AlarmState.Active);
    }

    [Fact]
    public async Task ALM_U_246_Another_priority_needs_the_right_for_the_old_and_the_new_one()
    {
        var gate = await RaisedAsync(Gate());
        _granted.Grants = (_, _, alarm) => new AlarmRight(alarm.Priority is >= 100 and <= 300);

        (await _actions.SetPriorityAsync(gate.Id, _actor, 99, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        (await _actions.SetPriorityAsync(gate.Id, _actor, 100, Ct)).IsSuccess.ShouldBeTrue();
        (await _actions.SetPriorityAsync(gate.Id, _actor, 100, Ct)).IsSuccess.ShouldBeTrue();
        (Current(gate.Id).Priority, Current(gate.Id).InitialPriority).ShouldBe((100, 250));
        _partitions.Records.Count(r => r.Kind == "alarm.priorityChanged").ShouldBe(1);

        // More urgent is as to answer for it, less urgent as to close it.
        _granted.Grants = (_, permission, _) => new AlarmRight(permission is AlarmPermissions.View or AlarmPermissions.Acknowledge);
        (await _actions.SetPriorityAsync(gate.Id, _actor, 90, Ct)).IsSuccess.ShouldBeTrue();
        (await _actions.SetPriorityAsync(gate.Id, _actor, 91, Ct)).Error.Args["permission"].ShouldBe(AlarmPermissions.Close);
        _granted.Grants = (_, _, _) => new AlarmRight(true);
        (await _actions.SetPriorityAsync(gate.Id, _actor, 1001, Ct)).Error.Kind.ShouldBe(ErrorKind.Validation);
    }

    [Fact]
    public async Task ALM_U_247_One_alarm_too_many_is_counted_in_an_open_one_of_the_automation()
    {
        var last = await RaisedAsync(Gate());
        var more = Gate() with { Text = "Gate open again", Device = Ids.D2, CountedIn = last.Id, CountedInDevice = Ids.D1 };
        _operations.LosesAnswer = _ => true;
        (await _alarms.RaiseAsync(more, Ct)).Error.Code.Value.ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        _operations.LosesAnswer = _ => false;
        (await _alarms.RaiseAsync(more, Ct)).Value.ShouldBe(last.Id);
        (Current(last.Id).Count, Current(last.Id).State).ShouldBe((2, AlarmState.Active));
        var record = _partitions.Records[^1];
        (record.Kind, record.Dev, record.Corr.AutomationRun).ShouldBe(("alarm.occurred", Ids.D1, _run));

        // It needs the right to see the alarm it would be, as every other one.
        _granted.Grants = (_, _, alarm) => new AlarmRight(alarm.Source.Device == Ids.D1);
        (await _alarms.RaiseAsync(more with { Id = AlarmId.New() }, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        _granted.Grants = (_, _, _) => new AlarmRight(true);

        // Closed meanwhile: a new alarm, about its own device.
        (await _actions.FinishAsync(last.Id, _actor, null, Ct)).IsSuccess.ShouldBeTrue();
        var next = await RaisedAsync(more with { Id = AlarmId.New() });
        (next.Id == last.Id, next.Source.Device, next.Count).ShouldBe((false, Ids.D2, 1));
    }
}
