using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Alarm lifecycle transitions (spec ALM §7, ALM-U-036…057).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class LifecycleTests
{
    private static readonly RuleTrigger _trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private static readonly DateTimeOffset _t0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly AlarmActor _op = new(UserId.New(), SessionId.New(), ClientKind.Web);
    private readonly AlarmLifecycle _life = new(3);
    private readonly DeviceId _door = DeviceId.New();

    private static AlarmRule Rule(LifecyclePolicy? policy = null) => Harness.Rule(_trigger) with { Lifecycle = policy ?? new LifecyclePolicy() };

    private static DateTimeOffset T(int s) => _t0.AddSeconds(s);

    private Alarm Raise(AlarmRule rule, int s = 0) => _life.Raise(new RaiseSpec(rule), new AlarmSource(_door), 400, T(s), Guid.NewGuid())[^1].Alarm;

    private static IReadOnlyList<AlarmTransition> Ok(Result<IReadOnlyList<AlarmTransition>> r) => r.TryGetValue(out var v, out var e) ? v : throw new ShouldAssertException(e!.Code.Value);

    private static string Code(Result<IReadOnlyList<AlarmTransition>> r) => r.TryGetValue(out _, out var e) ? "ok" : e!.Code.Value;

    [Fact]
    public void ALM_U_036_Raise_creates_an_active_alarm()
    {
        var rule = Rule();
        var t = _life.Raise(new RaiseSpec(rule), new AlarmSource(_door), 400, T(0), Guid.NewGuid()).Single();

        t.Kind.ShouldBe("alarm.raised");
        t.Alarm.State.ShouldBe(AlarmState.Active);
        t.Alarm.Priority.ShouldBe(400);
        t.Alarm.Title.Key.ShouldBe("alarms.title");
        t.Alarm.Partition.ShouldBe(3);
        t.Alarm.RuleKey.ShouldBe(rule.Key);
    }

    [Fact]
    public void ALM_U_037_Counter_mode_increments_the_count()
    {
        var rule = Rule();
        var first = Raise(rule);
        var again = _life.Raise(new RaiseSpec(rule), new AlarmSource(_door), 400, T(5), Guid.NewGuid()).Single();

        again.Kind.ShouldBe("alarm.occurred");
        again.Alarm.Id.ShouldBe(first.Id);
        again.Alarm.Count.ShouldBe(2);
        again.Alarm.LastOccurrenceAt.ShouldBe(T(5));
    }

    [Fact]
    public void ALM_U_038_NewAlarm_mode_creates_separate_alarms()
    {
        var rule = Rule(new LifecyclePolicy(Repeat: RepeatBehaviour.NewAlarm));
        var a = Raise(rule);
        var b = Raise(rule, 5);

        b.Id.ShouldNotBe(a.Id);
        _life.All.Count(x => x.IsOpen).ShouldBe(2);
    }

    [Fact]
    public void ALM_U_039_One_open_alarm_per_rule_and_source()
    {
        var rule = Rule();
        Raise(rule);
        Raise(rule, 1);
        _life.Raise(new RaiseSpec(rule), new AlarmSource(DeviceId.New()), 400, T(2), Guid.NewGuid());

        _life.All.Count(x => x.IsOpen).ShouldBe(2);
    }

    [Fact]
    public void ALM_U_040_Acknowledge_active()
    {
        var a = Raise(Rule());
        var t = Ok(_life.Acknowledge(a.Id, _op, T(1))).Single();

        t.Kind.ShouldBe("alarm.acknowledged");
        t.Alarm.State.ShouldBe(AlarmState.Acknowledged);
        t.Alarm.AcknowledgedBy.ShouldBe(_op.User);
    }

    [Fact]
    public void ALM_U_041_Acknowledge_active_resolved_closes_automatically()
    {
        var a = Raise(Rule());
        _life.Resolve(a.RuleId, new AlarmSource(_door), T(1)).Single().Alarm.State.ShouldBe(AlarmState.ActiveResolved);
        var ts = Ok(_life.Acknowledge(a.Id, _op, T(2)));

        ts.Select(t => t.Kind).ShouldBe(["alarm.acknowledged", "alarm.closed"]);
        ts[0].Alarm.State.ShouldBe(AlarmState.Resolved);
        ts[1].Alarm.State.ShouldBe(AlarmState.Closed);
        ts[1].Actor.User.ShouldBeNull();
    }

    [Fact]
    public void ALM_U_042_Resolve_active_gives_active_resolved()
    {
        var a = Raise(Rule());
        var t = _life.Resolve(a.RuleId, new AlarmSource(_door), T(1)).Single();

        t.Kind.ShouldBe("alarm.resolved");
        t.Alarm.State.ShouldBe(AlarmState.ActiveResolved);
        t.Alarm.ConditionActive.ShouldBeFalse();
    }

    [Fact]
    public void ALM_U_043_Resolve_acknowledged_closes_automatically()
    {
        var a = Raise(Rule());
        Ok(_life.Acknowledge(a.Id, _op, T(1)));
        var ts = _life.Resolve(a.RuleId, new AlarmSource(_door), T(2));

        ts.Select(t => t.Kind).ShouldBe(["alarm.resolved", "alarm.closed"]);
        _life.Find(a.Id)!.State.ShouldBe(AlarmState.Closed);
    }

    [Fact]
    public void ALM_U_044_Report_required_keeps_the_alarm_resolved()
    {
        var a = Raise(Rule(new LifecyclePolicy(ReportRequired: true)));
        Ok(_life.Acknowledge(a.Id, _op, T(1)));
        _life.Resolve(a.RuleId, new AlarmSource(_door), T(2));

        _life.Find(a.Id)!.State.ShouldBe(AlarmState.Resolved);
        var closed = Ok(_life.Close(a.Id, _op, "checked the door", T(3))).Single();
        closed.Alarm.Report.ShouldBe("checked the door");
        closed.Alarm.ClosedBy.ShouldBe(_op.User);
    }

    [Fact]
    public void ALM_U_045_Close_without_report_is_refused()
    {
        var a = Raise(Rule(new LifecyclePolicy(ReportRequired: true)));
        Ok(_life.Acknowledge(a.Id, _op, T(1)));
        _life.Resolve(a.RuleId, new AlarmSource(_door), T(2));

        Code(_life.Close(a.Id, _op, " ", T(3))).ShouldBe(AlarmErrors.CloseReportRequired);
        Code(_life.Close(a.Id, _op, null, T(3), mayCloseWithoutReport: true)).ShouldBe("ok");
    }

    [Fact]
    public void ALM_U_046_Close_while_condition_active_needs_the_policy()
    {
        var refused = Raise(Rule());
        Ok(_life.Acknowledge(refused.Id, _op, T(1)));
        Code(_life.Close(refused.Id, _op, null, T(2))).ShouldBe(AlarmErrors.CloseWhileActive);

        var allowedRule = Harness.Rule(_trigger, key: "other.rule") with { Lifecycle = new LifecyclePolicy(AllowCloseWhileActive: true) };
        var allowed = Raise(allowedRule);
        Ok(_life.Acknowledge(allowed.Id, _op, T(1)));
        Code(_life.Close(allowed.Id, _op, null, T(2))).ShouldBe("ok");
    }

    [Fact]
    public void ALM_U_047_Repeat_after_resolve_returns_to_the_open_states()
    {
        var rule = Rule(new LifecyclePolicy(ReportRequired: true));
        var a = Raise(rule);
        _life.Resolve(a.RuleId, new AlarmSource(_door), T(1));
        _life.Raise(new RaiseSpec(rule), new AlarmSource(_door), 400, T(2), Guid.NewGuid()).Single().Alarm.State.ShouldBe(AlarmState.Active);

        Ok(_life.Acknowledge(a.Id, _op, T(3)));
        _life.Resolve(a.RuleId, new AlarmSource(_door), T(4));
        _life.Find(a.Id)!.State.ShouldBe(AlarmState.Resolved);
        _life.Raise(new RaiseSpec(rule), new AlarmSource(_door), 400, T(5), Guid.NewGuid()).Single().Alarm.State.ShouldBe(AlarmState.Acknowledged);
    }

    [Fact]
    public void ALM_U_048_Without_acknowledgement_resolve_closes()
    {
        var a = Raise(Rule(new LifecyclePolicy(AcknowledgeRequired: false)));
        var ts = _life.Resolve(a.RuleId, new AlarmSource(_door), T(1));

        ts.Select(t => t.Kind).ShouldBe(["alarm.resolved", "alarm.closed"]);
        _life.Find(a.Id)!.State.ShouldBe(AlarmState.Closed);
    }

    [Fact]
    public void ALM_U_049_Second_acknowledgement_reports_by_and_at()
    {
        var a = Raise(Rule());
        Ok(_life.Acknowledge(a.Id, _op, T(1)));
        var second = _life.Acknowledge(a.Id, new AlarmActor(UserId.New(), null, ClientKind.Web), T(2));

        second.TryGetValue(out _, out var e).ShouldBeFalse();
        e!.Code.Value.ShouldBe(AlarmErrors.AlreadyAcknowledged);
        e.Args["by"].ShouldBe(_op.User!.Value.ToString());
    }

    [Fact]
    public void ALM_U_051_Comment_length_and_attachments()
    {
        var a = Raise(Rule());
        var file = FileId.New();

        var t = Ok(_life.Comment(a.Id, _op, "seen", [file], T(1))).Single();
        t.Kind.ShouldBe("alarm.commented");
        ((IEnumerable<string>)t.Detail!["attachments"]!).ShouldBe([file.Value.ToString()]);
        Code(_life.Comment(a.Id, _op, "", null, T(1))).ShouldBe(AlarmErrors.CommentLength);
        Code(_life.Comment(a.Id, _op, new string('x', 2001), null, T(1))).ShouldBe(AlarmErrors.CommentLength);
        Code(_life.Comment(a.Id, _op, new string('x', 2000), null, T(1))).ShouldBe("ok");
    }

    [Fact]
    public void ALM_U_052_Transfer_to_a_user_or_a_group()
    {
        var a = Raise(Rule());

        Ok(_life.Transfer(a.Id, _op, new AlarmOwner(UserId.New(), null), "yours", T(1))).Single().Alarm.Owner!.User.ShouldNotBeNull();
        Ok(_life.Transfer(a.Id, _op, new AlarmOwner(null, UserGroupId.New()), null, T(2))).Single().Alarm.Owner!.Group.ShouldNotBeNull();
        Code(_life.Transfer(a.Id, _op, new AlarmOwner(null, null), null, T(3))).ShouldBe(AlarmErrors.TransferTarget);
        Code(_life.Transfer(a.Id, _op, new AlarmOwner(UserId.New(), UserGroupId.New()), null, T(3))).ShouldBe(AlarmErrors.TransferTarget);
    }

    [Fact]
    public void ALM_U_053_Take_ownership()
    {
        var a = Raise(Rule());

        Ok(_life.TakeOwnership(a.Id, _op, T(1))).Single().Alarm.Owner.ShouldBe(new AlarmOwner(_op.User, null));
    }

    [Fact]
    public void ALM_U_054_Shelve_within_the_maximum()
    {
        var a = Raise(Rule(new LifecyclePolicy(MaxShelve: TimeSpan.FromHours(2))));

        Code(_life.Shelve(a.Id, _op, TimeSpan.FromHours(3), "noisy", T(1))).ShouldBe(AlarmErrors.ShelveTooLong);
        Code(_life.Shelve(a.Id, _op, TimeSpan.FromHours(1), "noisy", T(1), actorMax: TimeSpan.FromMinutes(30))).ShouldBe(AlarmErrors.ShelveTooLong);
        var t = Ok(_life.Shelve(a.Id, _op, TimeSpan.FromHours(2), "noisy", T(1))).Single();
        t.Alarm.State.ShouldBe(AlarmState.Shelved);
        t.Alarm.ShelvedUntil.ShouldBe(T(1).AddHours(2));
    }

    [Fact]
    public void ALM_U_055_Shelve_expiry_restores_the_state_when_the_condition_holds()
    {
        var a = Raise(Rule());
        Ok(_life.Acknowledge(a.Id, _op, T(1)));
        Ok(_life.Shelve(a.Id, _op, TimeSpan.FromMinutes(10), "x", T(2)));

        _life.ExpireShelving(T(2).AddMinutes(9)).ShouldBeEmpty();
        var ts = _life.ExpireShelving(T(2).AddMinutes(10));
        ts.Single().Kind.ShouldBe("alarm.unshelved");
        ts.Single().Alarm.State.ShouldBe(AlarmState.Acknowledged);
    }

    [Fact]
    public void ALM_U_056_Shelve_expiry_closes_or_resolves_when_the_condition_is_normal()
    {
        var plain = Raise(Rule());
        Ok(_life.Shelve(plain.Id, _op, TimeSpan.FromMinutes(10), "x", T(1)));
        _life.Resolve(plain.RuleId, new AlarmSource(_door), T(2)).ShouldBeEmpty();
        _life.ExpireShelving(T(20).AddMinutes(10)).Single().Alarm.State.ShouldBe(AlarmState.Resolved);

        var info = Harness.Rule(_trigger, key: "info.rule") with { Lifecycle = new LifecyclePolicy(AcknowledgeRequired: false) };
        var informational = Raise(info);
        Ok(_life.Shelve(informational.Id, _op, TimeSpan.FromMinutes(10), "x", T(1)));
        _life.Resolve(informational.RuleId, new AlarmSource(_door), T(2));
        _life.ExpireShelving(T(20).AddMinutes(10)).Select(t => t.Kind).ShouldBe(["alarm.unshelved", "alarm.closed"]);
    }

    [Fact]
    public void ALM_U_057_Manual_unshelve()
    {
        var a = Raise(Rule());
        Ok(_life.Shelve(a.Id, _op, TimeSpan.FromHours(1), "x", T(1)));

        var t = Ok(_life.Unshelve(a.Id, _op, T(2))).Single();
        t.Alarm.State.ShouldBe(AlarmState.Active);
        t.Alarm.ShelvedUntil.ShouldBeNull();
        Code(_life.Unshelve(a.Id, _op, T(3))).ShouldBe(AlarmErrors.InvalidState);
    }

    [Fact]
    public void ALM_U_202_A_later_record_alone_tells_the_title_of_an_alarm()
    {
        var rule = Rule() with { Display = new AlarmDisplay(TitleKey: "alarms.door", TitleArgs: ["holderName"]) };
        var args = new Dictionary<string, string> { ["holderName"] = "Ann" };
        var raised = _life.Raise(new RaiseSpec(rule, TitleArgs: args), new AlarmSource(_door), 400, T(0), Guid.NewGuid())[^1].Alarm;
        var acknowledged = Ok(_life.Acknowledge(raised.Id, _op, T(1))).Single();

        // A node that reads a log without the raise (lost or restored, spec PIP §5.6).
        var other = new AlarmLifecycle(3);
        other.Replay(AlarmRecordCodec.Body(acknowledged), rule, acknowledged.Kind, acknowledged.At);

        var title = other.Find(raised.Id)!.Title;
        title.Key.ShouldBe("alarms.door");
        title.Args!["holderName"].ShouldBe("Ann");
    }
}
