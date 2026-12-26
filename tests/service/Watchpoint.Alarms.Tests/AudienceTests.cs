using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Alarm audience: groups, workstations, priority range, system alarms and the viewer cache (spec ALM §13, ALM-U-094…097).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class AudienceTests : AlarmRig
{
    private static readonly UserGroupId _guards = UserGroupId.New();
    private static readonly UserGroupId _techs = UserGroupId.New();
    private static readonly WorkstationId _desk = WorkstationId.New();
    private readonly AlarmQuery _visible;

    public AudienceTests() => _visible = new AlarmQuery(_runtime, _h.Facts, _bands, _rights);

    /// <summary>A user in some groups, who may see the alarms of some devices (all without any) within a range of priorities.</summary>
    private UserId Reader(UserGroupId[] groups, int min = 1, int max = 1000, bool system = true, params DeviceId[] devices)
    {
        var user = UserId.New();
        foreach (var group in groups)
        {
            _granted.Groups[group] = [.. _granted.Groups.GetValueOrDefault(group, []), user];
        }

        var others = _granted.Grants;
        _granted.Grants = (who, permission, alarm) => who != user ? others(who, permission, alarm)
            : new AlarmRight(alarm.Priority >= min && alarm.Priority <= max && (alarm.Source.Device is { } d ? devices.Length == 0 || devices.Contains(d) : system));
        return user;
    }

    private bool Sees(Alarm alarm, UserId user, IVisibleScope? scope = null, WorkstationId? workstation = null) =>
        _visible.Matches(alarm, AlarmFilter.All with { ForUser = user, Workstation = workstation }, scope ?? new Scope());

    [Fact]
    public void ALM_U_094_An_alarm_with_a_group_audience_is_visible_only_to_members()
    {
        var alarm = Raise(Load(), Ids.D1) with { Audience = new AlarmAudience([_guards], []) };
        var guard = Reader([_guards]);
        var tech = Reader([_techs]);

        Sees(alarm, guard).ShouldBeTrue();
        Sees(alarm, tech).ShouldBeFalse();
        Sees(alarm with { Audience = AlarmAudience.Everyone }, tech).ShouldBeTrue("an empty audience is everyone in scope");
        _query.Matches(alarm, AlarmFilter.All, new Scope()).ShouldBeTrue("internal callers pass no user");
    }

    [Fact]
    public void ALM_U_187_The_workstation_of_a_reader_is_the_one_of_the_session()
    {
        var other = WorkstationId.New().Value;
        var filter = JsonDocument.Parse($$"""{"workstation":"{{other}}"}""").RootElement;
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Workstation"] = other.ToString();

        foreach (var (session, expected) in new (string?, WorkstationId?)[] { (_desk.Value.ToString(), _desk), (null, null), ("not an id", null) })
        {
            var user = new SessionAt(session);
            AlarmsTopic.Parse(filter, user).Value.Workstation.ShouldBe(expected);
            AlarmEndpoints.Bind(http, user).Value.Workstation.ShouldBe(expected);
        }
    }

    private sealed class SessionAt(string? workstation) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public string? WorkstationId => workstation;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult<IVisibleScope>(EverythingScope.Instance);
    }

    [Fact]
    public void ALM_U_095_An_alarm_with_a_workstation_audience_is_visible_on_that_workstation()
    {
        var alarm = Raise(Load(), Ids.D1) with { Audience = new AlarmAudience([_guards], [_desk]) };
        var tech = Reader([_techs]);

        Sees(alarm, tech, workstation: _desk).ShouldBeTrue();
        Sees(alarm, tech, workstation: WorkstationId.New()).ShouldBeFalse();
        Sees(alarm, tech).ShouldBeFalse("a session without a workstation");
    }

    [Fact]
    public void ALM_U_096_Scope_priority_audience_and_system_alarms_combine()
    {
        var alarm = Raise(Load(priority: 300), Ids.D1) with { Audience = new AlarmAudience([_guards], []) };
        var user = Reader([_guards], 200, 500, system: false);

        Sees(alarm, user).ShouldBeTrue();
        Sees(alarm, user, new Scope(Ids.D2)).ShouldBeFalse("the source is outside the RGT scope");
        Sees(alarm with { Priority = 100 }, user).ShouldBeFalse("above the user's priority range");
        Sees(alarm with { Priority = 600 }, user).ShouldBeFalse("below the user's priority range");
        Sees(alarm with { Audience = new AlarmAudience([_techs], []) }, user).ShouldBeFalse();

        var system = alarm with { Source = AlarmSource.System, Audience = AlarmAudience.Everyone };
        Sees(system, user, new Scope(Ids.D1)).ShouldBeFalse("a restricted scope needs the system right");
        Sees(system, Reader([]), new Scope(Ids.D1)).ShouldBeTrue();
        _visible.Matches(system, AlarmFilter.All, new Scope(Ids.D1)).ShouldBeFalse("without a user there is no right to ask for");
        _visible.GetActive(AlarmFilter.All with { ForUser = user }, new Scope()).ShouldHaveSingleItem("the stored alarm has no audience and is in range");
    }

    [Fact]
    public async Task ALM_U_097_A_change_of_rights_or_groups_counts_for_the_next_read()
    {
        var alarm = Raise(Use(Harness.Rule(new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate())) with { Audience = new AlarmAudience([_guards], []) }), Ids.D1);
        var user = Reader([_techs]);
        var actor = _op with { User = user, Session = SessionId.New() };
        await SameAsync(false);

        _granted.Groups[_guards] = [user];
        await SameAsync(true);
        _granted.Grants = (_, _, _) => default;
        await SameAsync(false);

        // The list, the counters and an action agree: what is not listed is not there for an action either.
        async Task SameAsync(bool sees)
        {
            var filter = AlarmFilter.All with { ForUser = user };
            _visible.GetActive(filter, new Scope()).Count.ShouldBe(sees ? 1 : 0);
            _visible.GetCounters(filter, new Scope()).Active.ShouldBe(sees ? 1 : 0);
            var done = await _service.CommentAsync(alarm.Id, actor, "seen", null, TestContext.Current.CancellationToken);
            (done.IsSuccess ? null : done.Error.Code.Value).ShouldBe(sees ? null : AlarmErrors.NotFound);
        }
    }

    [Fact]
    public void ALM_U_189_The_history_of_alarms_is_searched_within_what_the_viewer_may_see()
    {
        AlarmRule Rule() => Load() with { Id = AlarmRuleId.New() };
        var (open, guards, desk) = (Rule(), Rule(), Rule());
        AlarmRule[] rules = [open, guards, desk];
        var query = new AlarmHistoryQuery(_t0, _t0.AddDays(1));

        // Every device visible: the rules of other audiences are hidden; those of a deleted rule are not.
        var admin = AlarmHistoryReader.Restrict(query, [new AlarmSight(null, true)], rules, r => r == open).ShouldNotBeNull();
        admin.Parts!.ShouldBe([new HistoryPart(null)]);
        admin.VisibleRules.ShouldBeNull();
        admin.HiddenRules!.ShouldBe([guards.Id.Value, desk.Id.Value], ignoreOrder: true);

        // Some devices: only rules that exist and admit the viewer; system alarms only with their right.
        var devices = new HashSet<DeviceId> { Ids.D1 };
        var guard = AlarmHistoryReader.Restrict(query, [new AlarmSight(devices)], rules, r => r != desk).ShouldNotBeNull();
        guard.Parts!.Single().Scope!.VisibleDevices!.ShouldBe([Ids.D1]);
        guard.Parts!.Single().Scope!.WithoutSource.ShouldBeFalse();
        guard.VisibleRules!.ShouldBe([open.Id.Value, guards.Id.Value], ignoreOrder: true);
        guard.HiddenRules.ShouldBeNull();
        AlarmHistoryReader.Restrict(query, [new AlarmSight(devices, true)], rules, _ => true)!.Parts!.Single().Scope!.WithoutSource.ShouldBeTrue();
        AlarmHistoryReader.Restrict(query, [], rules, _ => true).ShouldBeNull();
    }

    [Fact]
    public void ALM_U_240_The_history_keeps_the_priorities_of_each_place()
    {
        var query = new AlarmHistoryQuery(_t0, _t0.AddDays(1));
        AlarmSight[] sight = [new AlarmSight(new HashSet<DeviceId> { Ids.D1 }, false, 1, 299), new AlarmSight(new HashSet<DeviceId> { Ids.D2 })];

        var both = AlarmHistoryReader.Restrict(query, sight, [], _ => true)!;
        both.Parts!.Select(p => (p.Scope!.VisibleDevices!.Single(), p.MinPriority, p.MaxPriority)).ShouldBe([(Ids.D1, null, 299), (Ids.D2, null, null)]);
        both.MinPriority.ShouldBeNull("what was asked for is left as it is");

        // A place without any priority that was asked for is left out; without any place there is nothing.
        AlarmHistoryReader.Restrict(query with { MinPriority = 300 }, sight, [], _ => true)!.Parts!.Single().Scope!.VisibleDevices!.ShouldBe([Ids.D2]);
        AlarmHistoryReader.Restrict(query with { MinPriority = 300 }, sight[..1], [], _ => true).ShouldBeNull();
    }
}
