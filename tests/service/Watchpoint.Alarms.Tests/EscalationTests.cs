using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Escalation steps (spec ALM §11, ALM-U-079…085).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class EscalationTests : AlarmRig
{
    private static readonly TimeSpan _min = TimeSpan.FromMinutes(1);
    private static readonly UserGroupId _guards = UserGroupId.New();

    private AlarmRule Rule(params EscalationStep[] steps) => Rule(new LifecyclePolicy(), steps);

    private AlarmRule Rule(LifecyclePolicy policy, params EscalationStep[] steps) =>
        Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()), key: "esc." + Guid.NewGuid().ToString("N")[..8]) with
        {
            Lifecycle = policy,
            Escalation = steps,
        });

    private static EscalationStep Step(TimeSpan after, EscalationWhen when, int? priority = null, bool louder = false, int? threshold = null, params UserGroupId[] groups) =>
        new(after, when, priority, groups, louder, threshold);

    private List<string> Kinds() => [.. _partitions.Records.Select(r => r.Kind)];

    private void Resolve(AlarmRule rule, DeviceId device, int s) =>
        _runtime.Handle(Emitter(device, s), [new AlarmRequest.Resolve(rule.Id, device, _t0.AddSeconds(s), false)]);

    private void Acknowledge(Alarm alarm, int s)
    {
        var lifecycle = _runtime.Partition(alarm.Partition);
        _runtime.Publish(Emitter(alarm.Source.Device!.Value, s), lifecycle.Acknowledge(alarm.Id, _op, _t0.AddSeconds(s)).Value);
    }

    [Fact]
    public void ALM_U_079_NotAcknowledged_step_raises_the_priority()
    {
        var rule = Rule(Step(_min, EscalationWhen.NotAcknowledged, priority: 100));
        var alarm = Raise(rule, Ids.D1);
        var acknowledged = Raise(rule, Ids.D2);
        Acknowledge(acknowledged, 10);
        _partitions.Records.Clear();

        Tick(Ids.D1, 30);
        Tick(Ids.D2, 30);
        Kinds().ShouldBeEmpty();
        Tick(Ids.D1, 60);
        Tick(Ids.D2, 60);

        Kinds().ShouldBe(["alarm.priorityChanged", "alarm.escalated"]);
        var escalated = Current(alarm.Id);
        escalated.Priority.ShouldBe(100);
        escalated.InitialPriority.ShouldBe(400);
        escalated.EscalationLevel.ShouldBe(1);
        Current(acknowledged.Id).EscalationLevel.ShouldBe(0);
    }

    [Fact]
    public void ALM_U_163_A_reader_never_sees_half_an_escalation()
    {
        // The step's groups are read while the step fires: whoever reads the alarm then sees it before the step or after it.
        var read = new List<(int Priority, int Level)>();
        AlarmId id = default;
        var groups = new ReadHook(() =>
        {
            if (id != default)
            {
                var alarm = Current(id);
                read.Add((alarm.Priority, alarm.EscalationLevel));
            }
        });
        var rule = Rule(new EscalationStep(_min, EscalationWhen.NotAcknowledged, 100, groups, true, null));
        id = Raise(rule, Ids.D1).Id;

        Tick(Ids.D1, 60);

        read.ShouldNotBeEmpty();
        read.Except([(400, 0), (100, 1)]).ShouldBeEmpty();
        Current(id).EscalationLevel.ShouldBe(1);
    }

    [Fact]
    public void ALM_U_080_NotResolved_step_skips_resolved_alarms()
    {
        var rule = Rule(Step(_min, EscalationWhen.NotResolved));
        var active = Raise(rule, Ids.D1);
        var resolved = Raise(rule, Ids.D2);
        Resolve(rule, Ids.D2, 10);

        Tick(Ids.D1, 60);
        Tick(Ids.D2, 60);

        Current(active.Id).EscalationLevel.ShouldBe(1);
        Current(resolved.Id).State.ShouldBe(AlarmState.ActiveResolved);
        Current(resolved.Id).EscalationLevel.ShouldBe(0);
    }

    [Fact]
    public void ALM_U_081_NotClosed_step_applies_to_any_open_alarm()
    {
        var rule = Rule(new LifecyclePolicy(ReportRequired: true), Step(_min, EscalationWhen.NotClosed, priority: 50));
        var alarm = Raise(rule, Ids.D1);
        Acknowledge(alarm, 5);
        Resolve(rule, Ids.D1, 10);
        Current(alarm.Id).State.ShouldBe(AlarmState.Resolved);     // waits for its report: still open

        Tick(Ids.D1, 60);

        Current(alarm.Id).EscalationLevel.ShouldBe(1);
        Current(alarm.Id).Priority.ShouldBe(50);
    }

    [Fact]
    public void ALM_U_082_RepeatedCount_step_waits_for_the_threshold()
    {
        var rule = Rule(Step(TimeSpan.Zero, EscalationWhen.RepeatedCount, threshold: 3));
        var alarm = Raise(rule, Ids.D1);
        Tick(Ids.D1, 1);
        Current(alarm.Id).EscalationLevel.ShouldBe(0);

        Raise(rule, Ids.D1, s: 2);
        Raise(rule, Ids.D1, s: 3);
        Current(alarm.Id).Count.ShouldBe(3);
        Tick(Ids.D1, 4);

        Current(alarm.Id).EscalationLevel.ShouldBe(1);
    }

    [Fact]
    public void ALM_U_082_RepeatedCount_without_threshold_is_refused_by_validation()
    {
        var rule = Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual())) with
        {
            Escalation = [Step(_min, EscalationWhen.RepeatedCount), Step(2 * _min, EscalationWhen.NotClosed, priority: 0)],
        };

        var problems = _h.Compiler.Compile(rule).Problems;

        problems.Select(p => (p.Code, p.Path)).ShouldBe(
            [(AlarmErrors.RuleEscalationInvalid, "/escalation/0/repeatCountThreshold"), (AlarmErrors.RuleEscalationInvalid, "/escalation/1/raisePriorityTo")], ignoreOrder: true);
    }

    [Fact]
    public void ALM_U_083_Steps_fire_once_and_are_cancelled_when_the_alarm_closes()
    {
        var rule = Rule(Step(_min, EscalationWhen.NotClosed), Step(2 * _min, EscalationWhen.NotClosed));
        var alarm = Raise(rule, Ids.D1);

        Tick(Ids.D1, 60);
        Tick(Ids.D1, 61);
        Current(alarm.Id).EscalationLevel.ShouldBe(1);
        Current(alarm.Id).EscalatedSteps.ShouldBe([0]);

        Acknowledge(alarm, 70);
        Resolve(rule, Ids.D1, 80);
        Current(alarm.Id).State.ShouldBe(AlarmState.Closed);
        _partitions.Records.Clear();
        Tick(Ids.D1, 120);

        Kinds().ShouldBeEmpty();
        Current(alarm.Id).EscalationLevel.ShouldBe(1);
    }

    [Fact]
    public void ALM_U_084_Escalation_asks_for_the_notification_of_its_groups_in_its_record()
    {
        _hook.Policy = "suppress";
        var rule = Rule(Step(_min, EscalationWhen.NotAcknowledged, groups: _guards), Step(2 * _min, EscalationWhen.NotAcknowledged));
        var alarm = Raise(rule, Ids.D1);

        Tick(Ids.D1, 60);
        Tick(Ids.D1, 120);

        var asked = _partitions.Records.Where(r => r.Kind == "alarm.escalated")
            .Select(r => r.Body.Deserialize<Watchpoint.History.Contracts.AlarmTransitionBody>(AlarmJson.Options)!.Notify).ToList();
        asked.Count.ShouldBe(2);
        asked[1].ShouldBeNull("the second step has no groups");
        var notify = asked[0]!.Value.Deserialize(AlarmJson.Info<AlarmNotifications>())!;
        (notify.Alarm.Id, notify.Alarm.EscalationLevel, notify.Policy).ShouldBe((alarm.Id, 1, "suppress"));
        var item = notify.Items.ShouldHaveSingleItem();
        item.Action.ShouldBeNull();
        item.Groups.ShouldBe([_guards]);
    }

    [Fact]
    public void ALM_U_085_Louder_sound_flag_in_the_live_item_and_after_replay()
    {
        var rule = Rule(Step(_min, EscalationWhen.NotAcknowledged), Step(2 * _min, EscalationWhen.NotAcknowledged, louder: true));
        var alarm = Raise(rule, Ids.D1);
        var topic = new AlarmsTopic(_runtime, _query, _bands, new DiscardingNoticeSender());

        Tick(Ids.D1, 60);
        topic.Dto(Current(alarm.Id), "en").LouderSound.ShouldBeFalse();
        Tick(Ids.D1, 120);
        var dto = topic.Dto(Current(alarm.Id), "en");

        dto.LouderSound.ShouldBeTrue();
        dto.EscalationLevel.ShouldBe(2);

        // The escalation records rebuild the flag and the fired steps on replay (no snapshot).
        var replayed = new Watchpoint.Alarms.Internal.Lifecycle.AlarmRuntime(_rules, new Watchpoint.Alarms.Internal.Lifecycle.AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        var partition = Partitioning.Of(Ids.D1);
        foreach (var (envelope, i) in _partitions.Records.Select((e, i) => (e, i)))
        {
            replayed.Replay(partition, new LogRecord(i + 1, envelope));
        }

        var restored = replayed.Find(alarm.Id)!;
        restored.LouderSound.ShouldBeTrue();
        restored.EscalatedSteps.ShouldBe([0, 1]);
        restored.EscalationLevel.ShouldBe(2);
    }

    private sealed class ReadHook(Action onRead) : IReadOnlyList<UserGroupId>
    {
        public int Count => 1;

        public UserGroupId this[int index] => _guards;

        public IEnumerator<UserGroupId> GetEnumerator()
        {
            onRead();
            yield return _guards;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
