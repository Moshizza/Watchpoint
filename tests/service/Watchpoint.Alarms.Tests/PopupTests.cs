using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Live;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>The popups of alarms (spec ALM §8, §9.1, §14).</summary>
public sealed class PopupTests : AlarmRig
{
    private static readonly UserGroupId _operators = UserGroupId.From(Guid.Parse("00000000-0000-0000-0000-0000000000c1"));
    private static readonly WorkstationId _desk = WorkstationId.New();
    private static readonly RuleTrigger _forced = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate());
    private readonly AlarmPopupChannel _actions = new();
    private readonly Registry _sessions = new();
    private readonly FakeTimeProvider _time = new(_t0);
    private readonly Person _member = new();
    private readonly Person _other = new();
    private readonly List<Guid?> _changed = [];
    private readonly AlarmPopups _popups;

    public PopupTests()
    {
        _granted.Groups[_operators] = [_member.UserId];
        _popups = new AlarmPopups(_runtime, () => _rights, _actions, _time, _sessions);
        _popups.Changed += _changed.Add;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AlarmActionSpec Popup(string parameters = "{}", AlarmActionOn on = AlarmActionOn.Raised) => new(on, AlarmActionKind.Popup, JsonDocument.Parse(parameters).RootElement.Clone());

    private static string OfOperators => $$"""{ "userGroups": ["{{_operators.Value}}"] }""";

    private AlarmRule Rule(bool? display = null, params AlarmActionSpec[] actions) =>
        Use(Harness.Rule(_forced, key: "popup") with { Display = new AlarmDisplay(Popup: display), Actions = actions });

    /// <summary>Runs an action as the runner does, and gives what goes into its record.</summary>
    private async Task<Dictionary<string, object?>> Run(Alarm alarm, AlarmRule rule, AlarmActionSpec action)
    {
        var request = new AlarmActionRequest(alarm, rule, action, 0, alarm.RaisedAt);
        (await new PopupActionHandler(_actions).ExecuteAsync(request, Ct)).IsSuccess.ShouldBeTrue();
        return request.Facts;
    }

    private List<(Guid Id, string Occasion)> For(Person person) => [.. _popups.OpenFor(person).Select(p => (p.Id, p.Occasion))];

    [Fact]
    public void ALM_U_066_The_display_of_a_rule_gives_a_popup_to_those_who_see_the_alarm()
    {
        var alarm = Raise(Rule(display: true), Ids.D1);
        _granted.Grants = (user, _, _) => new AlarmRight(user == _member.UserId);

        For(_member).ShouldBe([(alarm.Id.Value, "raised")]);
        For(_other).ShouldBeEmpty("no right for the alarm");
        _popups.OpenFor(_member, alarm.Id.Value).Count.ShouldBe(1);
        _popups.OpenFor(_member, Guid.NewGuid()).ShouldBeEmpty();
        _changed.ShouldBe([alarm.Id.Value]);

        // The rule of another alarm asks for none.
        Raise(Load("quiet"), Ids.D2);
        For(_member).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ALM_U_117_Action_Popup()
    {
        var rule = Rule();
        var alarm = Raise(rule, Ids.D1);
        For(_member).ShouldBeEmpty("the display of the rule asks for none");

        await Run(alarm, rule, Popup(OfOperators));
        For(_member).ShouldBe([(alarm.Id.Value, "raised")]);
        For(_other).ShouldBeEmpty("not in the group");

        await Run(alarm, rule, Popup());
        For(_member).ShouldBe([(alarm.Id.Value, "raised")], "still one");
        For(_other).ShouldBe([(alarm.Id.Value, "raised")], "no group named: everyone who sees the alarm");
    }

    [Fact]
    public async Task ALM_U_281_A_popup_for_groups_and_workstations_goes_to_either_and_its_record_says_how_many_sessions_it_is_for()
    {
        var rule = Rule();
        var alarm = Raise(rule, Ids.D1);
        var atDesk = new Person(_desk.Value.ToString());
        var stranger = UserId.New();
        _granted.Grants = (user, _, _) => new AlarmRight(user != stranger);
        _sessions.SignIn(_member.UserId);
        _sessions.SignIn(_member.UserId, side: SessionSide.Configuration);
        _sessions.SignIn(_other.UserId);
        _sessions.SignIn(_other.UserId, _desk, verified: false);
        _sessions.SignIn(atDesk.UserId, _desk);
        _sessions.SignIn(stranger, _desk);

        var facts = await Run(alarm, rule, Popup($$"""{ "userGroups": ["{{_operators.Value}}"], "workstations": ["{{_desk.Value}}"] }"""));

        facts["sessions"].ShouldBe(2, "the member and who sits at the desk; not a workstation that did not prove itself, nor somebody who may not see the alarm");
        For(_member).Count.ShouldBe(1);
        For(atDesk).Count.ShouldBe(1);
        For(_other).ShouldBeEmpty();
    }

    [Fact]
    public async Task ALM_U_282_A_popup_goes_when_the_alarm_is_acknowledged_or_closed_and_an_escalation_is_another_occasion()
    {
        var rule = Rule(display: true, Popup(on: AlarmActionOn.Escalated));
        var alarm = Raise(rule, Ids.D1);
        await Run(alarm with { EscalationLevel = 2 }, rule, Popup(on: AlarmActionOn.Escalated));
        For(_member).ShouldBe([(alarm.Id.Value, "escalated2")], "the last occasion, one popup");
        _changed.Clear();

        (await _service.AcknowledgeAsync(alarm.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        For(_member).ShouldBeEmpty();
        _changed.ShouldBe([alarm.Id.Value]);

        // Asked for when somebody acknowledges: it stays until the alarm is closed.
        var answered = alarm with { State = AlarmState.Acknowledged };
        _runtime.Partition(alarm.Partition).Load(answered);
        await Run(answered, rule, Popup(on: AlarmActionOn.Acknowledged));
        For(_member).ShouldBe([(alarm.Id.Value, "acknowledged")]);
        var closed = alarm with { State = AlarmState.Closed };
        _runtime.Partition(alarm.Partition).Load(closed);
        _runtime.Publish(Emitter(Ids.D1, 5), [new AlarmTransition("alarm.closed", closed, _op, _t0.AddSeconds(5))]);
        For(_member).ShouldBeEmpty();

        // About a closed alarm: nothing ends it but time.
        await Run(closed, rule, Popup(on: AlarmActionOn.Closed));
        For(_member).ShouldBe([(alarm.Id.Value, "closed")]);
        _time.Advance(AlarmPopups.ClosedFor);
        For(_member).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_156_A_storm_gives_each_alarm_one_popup()
    {
        var template = Raise(Rule(display: true), Ids.D1);
        List<Alarm> alarms = [template];
        for (var i = 0; i < 500; i++)
        {
            var alarm = template with { Id = AlarmId.New() };
            alarms.Add(alarm);
            _runtime.Partition(alarm.Partition).Load(alarm);
            var emitted = new List<LogEnvelope>();
            _runtime.Publish(new FakeEmitter(alarm.Partition, _t0, emitted), [new AlarmTransition("alarm.raised", alarm, AlarmActor.System, _t0)]);
            _runtime.Written(alarm.Partition, emitted.Single());
        }

        For(_member).Select(p => p.Id).ShouldBe(alarms.Select(a => a.Id.Value), ignoreOrder: true);
        _changed.Count.ShouldBe(alarms.Count);
    }

    [Fact]
    public void ALM_U_180_The_rights_are_read_again_each_time()
    {
        Raise(Rule(display: true), Ids.D1);
        For(_member).Count.ShouldBe(1);

        // The right ends by its schedule: nobody tells.
        _granted.Grants = (_, _, _) => new AlarmRight(false);

        For(_member).ShouldBeEmpty();
    }

    [Fact]
    public void ALM_U_194_Popups_of_another_node()
    {
        var rule = Rule(display: null, Popup(OfOperators));

        // The node that runs the partition writes the outcome of the action.
        var written = new List<LogEnvelope>();
        using var owner = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        var emitter = new FakeEmitter(Partitioning.Of(Ids.D1), _t0, written);
        owner.Handle(emitter, [new AlarmRequest.Raise(rule.Id, Ids.D1, _t0, false, 400, "event")]);
        var alarm = owner.Partition(emitter.Partition).All.Single();
        Dictionary<string, object?> Outcome(string outcome, int action = 0) => new() { ["action"] = action, ["on"] = "raised", ["kind"] = "popup", ["outcome"] = outcome };
        owner.RecordAction(emitter, alarm, Outcome("failed"), 1);
        owner.RecordAction(emitter, alarm, Outcome("succeeded", action: 7), 2);
        var sequence = 0;
        foreach (var record in written)
        {
            _runtime.Follow(emitter.Partition, new LogRecord(++sequence, record));
        }

        _changed.ShouldBeEmpty("one that failed, and one of an action the rule does not have");
        written.Clear();
        owner.RecordAction(emitter, alarm, Outcome("succeeded"), 3);
        _runtime.Follow(emitter.Partition, new LogRecord(++sequence, written.Single()));

        For(_member).ShouldBe([(alarm.Id.Value, "raised")]);
        For(_other).ShouldBeEmpty();

        // One this node showed itself, whose record it reads back because the partition went meanwhile: not a second time.
        _changed.Clear();
        var own = new List<LogEnvelope>();
        _runtime.RecordAction(new FakeEmitter(emitter.Partition, _t0.AddSeconds(1), own), alarm, Outcome("succeeded"), 4);
        _runtime.Follow(emitter.Partition, new LogRecord(++sequence, own.Single()));
        _changed.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALM_U_283_A_node_that_starts_again_has_the_popups_of_its_alarms_but_calls_them_restored()
    {
        var rule = Rule(display: true, Popup(OfOperators, AlarmActionOn.Escalated));
        var waits = Raise(rule, Ids.D1);
        var escalated = Raise(rule, Ids.D2) with { EscalationLevel = 1 };
        var acknowledged = Raise(rule, Ids.D3);
        (await _service.AcknowledgeAsync(acknowledged.Id, _op, Ct)).IsSuccess.ShouldBeTrue();

        using var again = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        var popups = new AlarmPopups(again, () => _rights, new AlarmPopupChannel(), _time);
        foreach (var alarm in new[] { waits, escalated, Current(acknowledged.Id) })
        {
            again.Partition(alarm.Partition).Load(alarm);
        }

        again.OnRecovered();

        popups.OpenFor(_member).ShouldBe([new LivePopup(waits.Id.Value, "raised", true), new LivePopup(escalated.Id.Value, "escalated1", true)], ignoreOrder: true);
        popups.OpenFor(_other).ShouldBe([new LivePopup(waits.Id.Value, "raised", true), new LivePopup(escalated.Id.Value, "raised", true)], ignoreOrder: true);

        // The same names as before the restart: no second card for the same alarm.
        For(_member).ShouldContain((waits.Id.Value, "raised"));

        // What is known stays as it is when more partitions are complete, and what is gone goes.
        again.OnRecovered();
        popups.OpenFor(_member).Count.ShouldBe(2);
    }

    private sealed class Person(string? workstation = null) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId { get; } = UserId.New();

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public string? WorkstationId => workstation;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(true);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Registry : ISessionRegistry
    {
        private readonly List<Session> _open = [];

        public void SignIn(UserId user, WorkstationId? workstation = null, bool verified = true, SessionSide side = SessionSide.Operation) => _open.Add(new Session(SessionId.New(), user, ClientKind.Desktop,
            "client", workstation?.Value.ToString(), null, null, null, _t0, _t0, DateTimeOffset.MaxValue, null, null, workstation is not null && verified, side));

        public IReadOnlyList<Session> ListActive(SessionQuery query) => _open;

        public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id) => throw new NotSupportedException();
    }
}
