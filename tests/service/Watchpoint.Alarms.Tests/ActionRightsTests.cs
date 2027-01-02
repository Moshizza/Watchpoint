using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Internal.Storage;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Each action on an alarm asks for its right (spec ALM §7.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class ActionRightsTests : AlarmRig
{
    private static readonly string[] _all = ["alarms.view", "alarms.acknowledge", "alarms.comment", "alarms.transfer", "alarms.shelve", "alarms.close", "alarms.closeWithoutReport"];
    private static readonly UserId _me = _op.User!.Value;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Result> DoAsync(AlarmActionVerb action, AlarmId id, AlarmActor? actor = null, AlarmOwner? to = null) => action switch
    {
        AlarmActionVerb.Acknowledge => _service.AcknowledgeAsync(id, actor ?? _op, Ct),
        AlarmActionVerb.Comment => _service.CommentAsync(id, actor ?? _op, "seen", null, Ct),
        AlarmActionVerb.Transfer => _service.TransferAsync(id, actor ?? _op, to ?? new AlarmOwner(UserId.New(), null), null, Ct),
        AlarmActionVerb.Take => _service.TakeOwnershipAsync(id, actor ?? _op, Ct),
        AlarmActionVerb.Shelve => _service.ShelveAsync(id, actor ?? _op, TimeSpan.FromMinutes(5), "works", Ct),
        AlarmActionVerb.Unshelve => _service.UnshelveAsync(id, actor ?? _op, Ct),
        AlarmActionVerb.Close => _service.CloseAsync(id, actor ?? _op, "done", Ct),
        _ => _service.AnswerProcedureStepAsync(id, actor ?? _op, "step", new ProcedureAnswer("done"), Ct),
    };

    private AlarmRule For(AlarmAudience audience, string key = "forced") =>
        Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate()), key: key) with { Audience = audience });

    private void Hold(params string[] permissions) => _granted.Grants = (_, permission, _) => new AlarmRight(permissions.Contains(permission));

    [Fact]
    public void ALM_U_337_Who_reads_records_sees_the_alarms_that_the_list_would_show()
    {
        var guards = UserGroupId.New();
        var (guard, other, lord) = (UserId.New(), UserId.New(), UserId.New());
        _granted.Groups[guards] = [guard];
        _granted.Sights[guard] = _granted.Sights[other] = [new AlarmSight(new HashSet<DeviceId> { Ids.D1 }, false, 1, 500)];
        _granted.Sights[lord] = [new AlarmSight(null, true)];
        var rule = For(new AlarmAudience([guards], []));
        var alarm = Raise(rule, Ids.D1);
        using var rules = new AlarmRuleService(new InMemoryAlarmRuleStore(), _h.Compiler, new RuleSet(), _h.Overrides);
        var visibility = new AlarmVisibility(new AlarmQuery(_runtime, _h.Facts, _bands), rules, _granted, _rights);

        visibility.ViewOf(guard).Sees(alarm.Id, rule.Id, Ids.D1, 500).ShouldBeTrue();
        visibility.ViewOf(guard).Sees(alarm.Id, rule.Id, Ids.D1, 501).ShouldBeFalse("not with this priority");
        visibility.ViewOf(guard).Sees(alarm.Id, rule.Id, Ids.D2, 500).ShouldBeFalse("not at this place");
        visibility.ViewOf(guard).Sees(alarm.Id, rule.Id, null, 500).ShouldBeFalse("not for the system");
        visibility.ViewOf(other).Sees(alarm.Id, rule.Id, Ids.D1, 500).ShouldBeFalse("not in the group");

        // Another group, and the same view is another one.
        var before = visibility.ViewOf(guard);
        visibility.ViewOf(guard).IsSame(before).ShouldBeTrue();
        _granted.Sights[guard] = [new AlarmSight(new HashSet<DeviceId> { Ids.D1, Ids.D2 }, false, 1, 500)];
        visibility.ViewOf(guard).IsSame(before).ShouldBeFalse();

        // Over, and its rule is deleted: nobody knows the audience any more.
        visibility.ViewOf(guard).Sees(AlarmId.New(), AlarmRuleId.New(), Ids.D1, 500).ShouldBeFalse();
        visibility.ViewOf(lord).Sees(AlarmId.New(), AlarmRuleId.New(), Ids.D1, 500).ShouldBeTrue();
    }

    [Theory]
    [InlineData(nameof(AlarmActionVerb.Acknowledge), "alarms.acknowledge")]
    [InlineData(nameof(AlarmActionVerb.Comment), "alarms.comment")]
    [InlineData(nameof(AlarmActionVerb.Transfer), "alarms.transfer")]
    [InlineData(nameof(AlarmActionVerb.Take), "alarms.transfer")]
    [InlineData(nameof(AlarmActionVerb.Shelve), "alarms.shelve")]
    [InlineData(nameof(AlarmActionVerb.Unshelve), "alarms.shelve")]
    [InlineData(nameof(AlarmActionVerb.Close), "alarms.close")]
    [InlineData(nameof(AlarmActionVerb.AnswerStep), "alarms.acknowledge")]
    public async Task ALM_U_230_Each_action_needs_its_own_right_on_the_alarm(string action, string permission)
    {
        var verb = Enum.Parse<AlarmActionVerb>(action);
        var alarm = Raise(Load(), Ids.D1);
        var records = _partitions.Records.Count;

        // Every other right is not enough, and the refusal names the one that is missing.
        Hold([.. _all.Where(p => p != permission)]);
        var refused = (await DoAsync(verb, alarm.Id)).Error;
        (refused.Kind, refused.Code.Value, refused.Args["permission"]).ShouldBe((ErrorKind.Forbidden, AlarmErrors.Forbidden, permission));

        // An alarm the person may not see is as one that does not exist, whatever else they hold.
        Hold(permission);
        var hidden = (await DoAsync(verb, alarm.Id)).Error;
        (hidden.Kind, hidden.Code.Value, hidden.Args["id"]).ShouldBe((ErrorKind.NotFound, AlarmErrors.NotFound, alarm.Id.ToString()));
        _partitions.Records.Count.ShouldBe(records, "nothing was done");

        // With both, only the state of the alarm decides.
        Hold("alarms.view", permission);
        var outcome = await DoAsync(verb, alarm.Id);
        (outcome.IsSuccess ? null : outcome.Error.Code.Value).ShouldNotBeOneOf(AlarmErrors.Forbidden, AlarmErrors.NotFound);
    }

    [Fact]
    public async Task ALM_U_231_Who_is_not_in_the_audience_of_an_alarm_does_nothing_to_it()
    {
        var guards = UserGroupId.New();
        var desk = WorkstationId.New();
        var alarm = Raise(For(new AlarmAudience([guards], [desk])), Ids.D1);

        (await DoAsync(AlarmActionVerb.Comment, alarm.Id)).Error.Code.Value.ShouldBe(AlarmErrors.NotFound);
        (await DoAsync(AlarmActionVerb.Comment, alarm.Id, _op with { WorkstationId = desk.Value.ToString() })).IsSuccess.ShouldBeTrue("at a workstation of the audience");
        (await DoAsync(AlarmActionVerb.Comment, alarm.Id, _op with { WorkstationName = desk.Value.ToString() })).IsSuccess.ShouldBeFalse("a name is not verified");
        _granted.Groups[guards] = [_me];
        (await DoAsync(AlarmActionVerb.Comment, alarm.Id)).IsSuccess.ShouldBeTrue("in a group of the audience");
    }

    [Fact]
    public async Task ALM_U_232_A_batch_does_what_is_allowed_and_says_why_not_for_each_of_the_others()
    {
        var rule = Load();
        var allowed = Raise(rule, Ids.D1);
        var refused = Raise(rule, Ids.D2);
        var hidden = Raise(Load("other"), Ids.D1);
        _granted.Grants = (_, permission, alarm) => new AlarmRight(alarm.Id != hidden.Id && (permission == AlarmPermissions.View || alarm.Id != refused.Id));

        var result = (await _service.AcknowledgeManyAsync([hidden.Id, refused.Id, allowed.Id], _op, Ct)).Value;

        result.Items.Select(i => i.Error?.Code.Value).ShouldBe([AlarmErrors.NotFound, AlarmErrors.Forbidden, null]);
        new[] { hidden, refused, allowed }.Select(a => Current(a.Id).State).ShouldBe([AlarmState.Active, AlarmState.Active, AlarmState.Acknowledged]);
    }

    [Fact]
    public async Task ALM_U_233_Shelving_lasts_at_most_as_long_as_the_grant_allows()
    {
        var alarm = Raise(Load(policy: new LifecyclePolicy { MaxShelve = TimeSpan.FromHours(8) }), Ids.D1);
        _granted.Grants = (_, permission, _) => new AlarmRight(true, permission == AlarmPermissions.Shelve ? TimeSpan.FromHours(2) : null);

        (await _service.ShelveAsync(alarm.Id, _op, TimeSpan.FromHours(3), "works", Ct)).Error.Code.Value.ShouldBe(AlarmErrors.ShelveTooLong);
        (await _service.ShelveAsync(alarm.Id, _op, TimeSpan.FromHours(2), "works", Ct)).IsSuccess.ShouldBeTrue();

        // Without a limit of the grant the limit of the rule is left.
        _granted.Grants = (_, _, _) => new AlarmRight(true);
        var other = Raise(Load("other", new LifecyclePolicy { MaxShelve = TimeSpan.FromHours(8) }), Ids.D1);
        (await _service.ShelveAsync(other.Id, _op, TimeSpan.FromHours(9), "works", Ct)).Error.Code.Value.ShouldBe(AlarmErrors.ShelveTooLong);
        (await _service.ShelveAsync(other.Id, _op, TimeSpan.FromHours(3), "works", Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_234_Closing_without_the_report_of_the_rule_needs_a_right_of_its_own()
    {
        var alarm = Raise(Load(policy: new LifecyclePolicy { ReportRequired = true, AllowCloseWhileActive = true }), Ids.D1);
        (await _service.AcknowledgeAsync(alarm.Id, _op, Ct)).IsSuccess.ShouldBeTrue();

        Hold("alarms.view", "alarms.close");
        (await _service.CloseAsync(alarm.Id, _op, null, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.CloseReportRequired);
        Hold("alarms.view", "alarms.close", "alarms.closeWithoutReport");
        (await _service.CloseAsync(alarm.Id, _op, null, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_235_An_alarm_goes_only_to_somebody_who_may_see_it()
    {
        var alarm = Raise(Load(), Ids.D1);
        var (sees, blind) = (UserId.New(), UserId.New());
        var (mixed, blinds, empty) = (UserGroupId.New(), UserGroupId.New(), UserGroupId.New());
        _granted.Groups[mixed] = [blind, sees];
        _granted.Groups[blinds] = [blind];
        _granted.Grants = (user, _, _) => new AlarmRight(user != blind);

        foreach (var to in new[] { new AlarmOwner(blind, null), new AlarmOwner(null, blinds), new AlarmOwner(null, empty) })
        {
            var refused = (await DoAsync(AlarmActionVerb.Transfer, alarm.Id, to: to)).Error;
            (refused.Kind, refused.Code.Value).ShouldBe((ErrorKind.Unprocessable, AlarmErrors.TransferTargetCannotSee));
            Current(alarm.Id).Owner.ShouldBeNull();
        }

        (await DoAsync(AlarmActionVerb.Transfer, alarm.Id, to: new AlarmOwner(null, null))).Error.Code.Value.ShouldBe(AlarmErrors.TransferTarget);
        foreach (var to in new[] { new AlarmOwner(sees, null), new AlarmOwner(null, mixed) })
        {
            (await DoAsync(AlarmActionVerb.Transfer, alarm.Id, to: to)).IsSuccess.ShouldBeTrue();
            Current(alarm.Id).Owner.ShouldBe(to);
        }

        // The audience counts too; at one of its workstations everybody with the right sees the alarm.
        var guards = Raise(For(new AlarmAudience([mixed], []), "guards"), Ids.D2);
        _granted.Groups[mixed] = [_me];
        (await DoAsync(AlarmActionVerb.Transfer, guards.Id, to: new AlarmOwner(sees, null))).Error.Code.Value.ShouldBe(AlarmErrors.TransferTargetCannotSee);
        var desk = Raise(For(new AlarmAudience([mixed], [WorkstationId.New()]), "desk"), Ids.D2);
        (await DoAsync(AlarmActionVerb.Transfer, desk.Id, to: new AlarmOwner(sees, null))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_236_The_identity_of_an_automation_is_checked_as_a_person()
    {
        var automation = new AlarmActor(UserId.New(), null, ClientKind.Api);
        var alarm = Raise(Load(), Ids.D1);
        _granted.Grants = (user, permission, _) => new AlarmRight(user == automation.User && permission is "alarms.view" or "alarms.comment");

        (await DoAsync(AlarmActionVerb.Comment, alarm.Id, automation)).IsSuccess.ShouldBeTrue();
        (await DoAsync(AlarmActionVerb.Close, alarm.Id, automation)).Error.Code.Value.ShouldBe(AlarmErrors.Forbidden);
        _granted.Clients.ShouldAllBe(c => c == null, "it has no client");
        _granted.Grants = (_, _, _) => new AlarmRight(true);
        await DoAsync(AlarmActionVerb.Comment, alarm.Id);
        _granted.Clients[^1].ShouldBe(ClientKind.Web);
    }

    [Fact]
    public async Task ALM_U_237_A_right_taken_away_while_the_action_is_on_its_way_counts()
    {
        var there = new FakeRights();
        var time = new FakeTimeProvider(_t0);
        var alarms = new AlarmService(_runtime, new FakeOperations(new AlarmActionHandler(_runtime, new AlarmActionRights(there), time), _partitions), _rights, time);
        var rule = Load(policy: new LifecyclePolicy { ReportRequired = true, AllowCloseWhileActive = true, MaxShelve = TimeSpan.FromHours(8) });
        var (a, b) = (Raise(rule, Ids.D1), Raise(rule, Ids.D2));

        // The node that runs the partition knows it already, for one of two alarms.
        there.Grants = (_, permission, alarm) => new AlarmRight(permission == AlarmPermissions.View || alarm.Id != a.Id);
        (await alarms.AcknowledgeManyAsync([a.Id, b.Id], _op, Ct)).Value.Items.Select(i => i.Error?.Code.Value).ShouldBe([AlarmErrors.Forbidden, null]);

        // Of the limits the stricter one counts, whichever node knows it.
        AlarmRight Limited(string permission, int hours) => new(permission != AlarmPermissions.CloseWithoutReport, TimeSpan.FromHours(hours));
        foreach (var (here, owner) in new[] { (1, 4), (4, 1) })
        {
            _granted.Grants = (_, permission, _) => Limited(permission, here);
            there.Grants = (_, permission, _) => Limited(permission, owner);
            (await alarms.ShelveAsync(b.Id, _op, TimeSpan.FromHours(2), "works", Ct)).Error.Code.Value.ShouldBe(AlarmErrors.ShelveTooLong);
        }

        foreach (var (here, owner) in new[] { (true, false), (false, true) })
        {
            _granted.Grants = (_, permission, _) => new AlarmRight(here || permission != AlarmPermissions.CloseWithoutReport);
            there.Grants = (_, permission, _) => new AlarmRight(owner || permission != AlarmPermissions.CloseWithoutReport);
            (await alarms.CloseAsync(b.Id, _op, null, Ct)).Error.Code.Value.ShouldBe(AlarmErrors.CloseReportRequired);
        }
    }

    [Fact]
    public async Task ALM_U_238_While_the_rights_are_not_read_people_wait_and_automations_go_on()
    {
        var alarm = Raise(Load(), Ids.D1);
        _granted.Unconfirmed = Error.Create(ErrorKind.Unavailable, "rights.unconfirmed");

        var refused = (await DoAsync(AlarmActionVerb.Comment, alarm.Id)).Error;
        (refused.Kind, refused.Code.Value).ShouldBe((ErrorKind.Unavailable, "rights.unconfirmed"));
        (await DoAsync(AlarmActionVerb.Comment, alarm.Id, new AlarmActor(_me, null, ClientKind.Api))).IsSuccess.ShouldBeTrue();
    }
}
