using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Audience;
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
    private readonly Directory _directory = new();
    private readonly Clock _clock = new(_t0);
    private readonly AudienceResolver _audience;
    private readonly AlarmQuery _visible;

    public AudienceTests()
    {
        _audience = new AudienceResolver(_directory, _clock);
        _visible = new AlarmQuery(_runtime, _h.Facts, _bands, _audience);
    }

    private sealed class Directory : IAlarmViewerDirectory
    {
        public Dictionary<UserId, AlarmViewer> Viewers { get; } = [];

        public int Calls { get; private set; }

        public AlarmViewer Viewer(UserId user)
        {
            Calls++;
            return Viewers.GetValueOrDefault(user, AlarmViewer.Unrestricted);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static AlarmViewer Viewer(params UserGroupId[] groups) => new(groups.ToHashSet());

    private bool Sees(Alarm alarm, UserId user, IVisibleScope? scope = null, WorkstationId? workstation = null) =>
        _visible.Matches(alarm, AlarmFilter.All with { ForUser = user, Workstation = workstation }, scope ?? new Scope());

    [Fact]
    public void ALM_U_094_An_alarm_with_a_group_audience_is_visible_only_to_members()
    {
        var alarm = Raise(Load(), Ids.D1) with { Audience = new AlarmAudience([_guards], []) };
        var guard = UserId.New();
        var tech = UserId.New();
        _directory.Viewers[guard] = Viewer(_guards);
        _directory.Viewers[tech] = Viewer(_techs);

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
            var user = new Reader(session);
            AlarmsTopic.Parse(filter, user).Value.Workstation.ShouldBe(expected);
            AlarmEndpoints.Bind(http, user).Value.Workstation.ShouldBe(expected);
        }
    }

    private sealed class Reader(string? workstation) : ICurrentUser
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
        var tech = UserId.New();
        _directory.Viewers[tech] = Viewer(_techs);

        Sees(alarm, tech, workstation: _desk).ShouldBeTrue();
        Sees(alarm, tech, workstation: WorkstationId.New()).ShouldBeFalse();
        Sees(alarm, tech).ShouldBeFalse("a session without a workstation");
    }

    [Fact]
    public void ALM_U_096_Scope_priority_audience_and_system_alarms_combine()
    {
        var alarm = Raise(Load(priority: 300), Ids.D1) with { Audience = new AlarmAudience([_guards], []) };
        var user = UserId.New();
        _directory.Viewers[user] = new AlarmViewer(new HashSet<UserGroupId> { _guards }, MinPriority: 200, MaxPriority: 500);

        Sees(alarm, user).ShouldBeTrue();
        Sees(alarm, user, new Scope(Ids.D2)).ShouldBeFalse("the source is outside the RGT scope");
        Sees(alarm with { Priority = 100 }, user).ShouldBeFalse("above the user's priority range");
        Sees(alarm with { Priority = 600 }, user).ShouldBeFalse("below the user's priority range");
        Sees(alarm with { Audience = new AlarmAudience([_techs], []) }, user).ShouldBeFalse();

        var system = alarm with { Source = AlarmSource.System, Audience = AlarmAudience.Everyone };
        Sees(system, user, new Scope(Ids.D1)).ShouldBeFalse("a restricted scope needs the system right");
        Sees(system, user).ShouldBeTrue("an unrestricted scope sees system alarms");
        var admin = UserId.New();
        _directory.Viewers[admin] = AlarmViewer.Unrestricted with { SystemAlarms = true };
        Sees(system, admin, new Scope(Ids.D1)).ShouldBeTrue();
        _visible.GetActive(AlarmFilter.All with { ForUser = user }, new Scope()).ShouldHaveSingleItem("the stored alarm has no audience and is in range");
    }

    [Fact]
    public void ALM_U_097_Viewers_are_cached_invalidated_on_rights_changes_and_expire()
    {
        var alarm = Raise(Load(), Ids.D1) with { Audience = new AlarmAudience([_guards], []) };
        var user = UserId.New();
        _directory.Viewers[user] = Viewer(_techs);
        Sees(alarm, user).ShouldBeFalse();

        _directory.Viewers[user] = Viewer(_guards);
        Sees(alarm, user).ShouldBeFalse("cached");
        _directory.Calls.ShouldBe(1);

        ((IAlarmAudienceCache)_audience).Invalidate([user]);
        Sees(alarm, user).ShouldBeTrue("invalidated by the rights change");
        _directory.Calls.ShouldBe(2);

        _directory.Viewers[user] = Viewer(_techs);
        _clock.Now = _t0 + AudienceResolver.Lifetime;
        Sees(alarm, user).ShouldBeFalse("expired after the lifetime");

        _directory.Viewers[user] = Viewer(_guards);
        ((IAlarmAudienceCache)_audience).Invalidate(null);
        Sees(alarm, user).ShouldBeTrue("a global invalidation clears every user");
    }

    [Fact]
    public void ALM_U_189_The_history_of_alarms_is_searched_within_what_the_viewer_may_see()
    {
        AlarmRule Rule(AlarmAudience audience) => Load() with { Id = AlarmRuleId.New(), Audience = audience };
        var open = Rule(AlarmAudience.Everyone);
        var guards = Rule(new AlarmAudience([_guards], []));
        var desk = Rule(new AlarmAudience([], [_desk]));
        AlarmRule[] rules = [open, guards, desk];
        var query = new AlarmHistoryQuery(_t0, _t0.AddDays(1));

        // Everything visible: the rules of other audiences are hidden; those of a deleted rule are not.
        var admin = AlarmHistoryEndpoints.Restrict(query, new Scope(), Viewer(), null, rules).ShouldNotBeNull();
        admin.Scope.ShouldBeNull();
        admin.VisibleRules.ShouldBeNull();
        admin.HiddenRules!.ShouldBe([guards.Id.Value, desk.Id.Value], ignoreOrder: true);
        admin.MinPriority.ShouldBeNull();
        admin.MaxPriority.ShouldBeNull();

        // A restricted scope: only rules that exist and admit the viewer, by group or by workstation; system alarms only with their right.
        var guard = AlarmHistoryEndpoints.Restrict(query, new Scope(Ids.D1), Viewer(_guards), null, rules).ShouldNotBeNull();
        guard.Scope!.VisibleDevices!.ShouldBe([Ids.D1]);
        guard.Scope.WithoutSource.ShouldBeFalse();
        guard.VisibleRules!.ShouldBe([open.Id.Value, guards.Id.Value], ignoreOrder: true);
        AlarmHistoryEndpoints.Restrict(query, new Scope(Ids.D1), Viewer() with { SystemAlarms = true }, _desk, rules)!.VisibleRules!
            .ShouldBe([open.Id.Value, desk.Id.Value], ignoreOrder: true);
        AlarmHistoryEndpoints.Restrict(query, new Scope(Ids.D1), Viewer() with { SystemAlarms = true }, _desk, rules)!.Scope!.WithoutSource.ShouldBeTrue();

        // The priority range of the grant narrows what was asked for; nothing in common is nothing.
        var ranged = Viewer() with { MinPriority = 100, MaxPriority = 500 };
        var narrowed = AlarmHistoryEndpoints.Restrict(query with { MinPriority = 200, MaxPriority = 900 }, new Scope(), ranged, null, rules)!;
        (narrowed.MinPriority, narrowed.MaxPriority).ShouldBe((200, 500));
        AlarmHistoryEndpoints.Restrict(query with { MinPriority = 501 }, new Scope(), ranged, null, rules).ShouldBeNull();
    }
}
