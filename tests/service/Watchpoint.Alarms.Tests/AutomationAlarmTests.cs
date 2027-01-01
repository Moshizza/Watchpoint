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
