using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>Alarms that scripts raise, change and close (spec ALM §7.4, SCR §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class ScriptAlarmTests : AlarmRig, IAsyncDisposable
{
    private static readonly ScriptCause _cause = new(ScriptId.New(), ScriptRunId.New(), 2);
    private static readonly UserId _identity = UserId.New();

    private readonly FakeTimeProvider _time = new(_t0);
    private readonly Sink _sink = new();
    private readonly AlarmAudit _audit;
    private readonly AlarmRuntime _audited;
    private readonly FakeOperations _operations;
    private readonly AutomationAlarms _alarms;
    private readonly AlarmService _actions;

    public ScriptAlarmTests()
    {
        Load();
        _audit = new AlarmAudit(_time, NullLogger<AlarmAudit>.Instance, _sink);
        _audited = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, audit: _audit);
        _operations = new FakeOperations(new AlarmActionHandler(_audited, _rights, _time), _partitions, new AutomationAlarmHandler(_audited, _granted, _time))
        {
            Kept = record => _audited.Written(record.P, record),
        };
        _alarms = new AutomationAlarms(_audited, _operations, _time);
        _actions = new AlarmService(_audited, _operations, _rights, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AlarmActor Actor() => new(_identity, null, ClientKind.Api) { Request = Guid.NewGuid(), Script = _cause };

    private static AutomationAlarm Forced(ScriptCause? cause = null) =>
        new(AlarmId.New(), null, null, "Forced: Lobby door", 300, Ids.D1, _identity) { Script = cause ?? _cause, ScriptRule = "script.doors" };

    private Alarm Shown(AlarmId id) => _audited.Find(id)!;

    private async Task<Alarm> RaisedAsync(AutomationAlarm alarm) => Shown((await _alarms.RaiseAsync(alarm, Ct)).Value);

    [Fact]
    public async Task ALM_U_290_An_alarm_of_a_script_names_its_script_run_and_identity_on_every_node()
    {
        var alarm = await RaisedAsync(Forced());
        (alarm.RuleKey, alarm.Source, alarm.State, alarm.Title.Args["name"]).ShouldBe(("script.doors", new AlarmSource(Ids.D1, null, _cause.Id), AlarmState.Active, "Forced: Lobby door"));
        var record = _partitions.Records.ShouldHaveSingleItem();
        (record.Kind, record.Corr.Script, record.Origin).ShouldBe(("alarm.raised", _cause, new RecordOrigin(RecordOriginType.Script, _cause.Id.Value)));

        // Without the first record too: the log may have lost it.
        (await _actions.CommentAsync(alarm.Id, Actor(), "seen", null, Ct)).IsSuccess.ShouldBeTrue();
        var other = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry);
        other.Follow(alarm.Partition, new LogRecord(1, _partitions.Records[^1]));
        var followed = other.Find(alarm.Id)!;
        (followed.RuleKey, followed.Source, followed.Policy).ShouldBe((alarm.RuleKey, alarm.Source, alarm.Policy));
        Tick(Ids.D1, 60);
        Shown(alarm.Id).IsOpen.ShouldBeTrue("no rule of the site has it, and it stays all the same");
    }

    [Fact]
    public async Task ALM_U_291_A_script_needs_the_right_to_raise_and_the_right_to_see()
    {
        foreach (var missing in new[] { AlarmPermissions.RaiseByScript, AlarmPermissions.View })
        {
            _granted.Grants = (user, permission, alarm) => new AlarmRight(user == _identity && (permission != missing || (alarm.Source.Device == Ids.D1 && alarm.Priority >= 400)));
            var refused = (await _alarms.RaiseAsync(Forced(), Ct)).Error;
            (refused.Code.Value, refused.Args["permission"]).ShouldBe((AlarmErrors.Forbidden, missing));
            (await _alarms.RaiseAsync(Forced() with { Device = null, Priority = 400 }, Ct)).IsSuccess.ShouldBeFalse();
            (await _alarms.RaiseAsync(Forced() with { Priority = 400 }, Ct)).IsSuccess.ShouldBeTrue();
        }

        _partitions.Records.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ALM_U_292_A_script_closes_only_with_both_rights_whoever_acknowledged()
    {
        var alarm = await RaisedAsync(Forced());
        (await _actions.AcknowledgeAsync(alarm.Id, _op, Ct)).IsSuccess.ShouldBeTrue();
        _granted.Grants = (_, permission, _) => new AlarmRight(permission != AlarmPermissions.Acknowledge);

        var refused = (await _actions.FinishAsync(alarm.Id, Actor(), null, Ct)).Error;
        (refused.Code.Value, refused.Args["permission"]).ShouldBe((AlarmErrors.Forbidden, AlarmPermissions.Acknowledge));
        Shown(alarm.Id).State.ShouldBe(AlarmState.Acknowledged);

        // An automation is asked only for what it does.
        (await _actions.FinishAsync(alarm.Id, Actor() with { Script = null }, null, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ALM_U_293_What_a_script_does_is_in_the_audit_once_it_is_in_the_log_and_a_counted_repeat_is_not()
    {
        _operations.LogRefuses = kind => kind == "alarm.raised";
        (await _alarms.RaiseAsync(Forced(), Ct)).IsSuccess.ShouldBeFalse();
        _operations.LogRefuses = _ => false;
        var alarm = await RaisedAsync(Forced());
        (await RaisedAsync(Forced() with { CountedIn = alarm.Id, CountedInDevice = Ids.D1 })).Count.ShouldBe(2);
        (await _actions.CommentAsync(alarm.Id, _op, "a person", null, Ct)).IsSuccess.ShouldBeTrue();
        (await _actions.CommentAsync(alarm.Id, Actor(), "text of the script", null, Ct)).IsSuccess.ShouldBeTrue();
        (await _actions.FinishAsync(alarm.Id, Actor(), null, Ct)).IsSuccess.ShouldBeTrue();

        // A new owner of the partition reads the same records: the same ids, which the audit stores once.
        var logged = _partitions.Records.Where(r => r.Corr.Alarm == alarm.Id).ToList();
        logged.ForEach(r => _audited.Replay(alarm.Partition, new LogRecord(1, r)));
        await _audit.DisposeAsync();

        string[] actions = ["alarms.raised", "alarms.commented", "alarms.acknowledged", "alarms.closed"];
        _sink.Records.Select(r => r.Action.Value).ShouldBe([.. actions, .. actions]);
        _sink.Records.Select(r => r.RecordId).Distinct().ShouldBe(logged.Where(r => r.Corr.Script is not null && r.Kind != "alarm.occurred").Select(r => (Guid?)r.Id));
        var raised = _sink.Records.First();
        (raised.Actor.Kind, raised.Actor.Id, raised.Outcome, raised.CorrelationId).ShouldBe((ActorKind.Script, _cause.Id.Value, AuditOutcome.Success, alarm.Id.Value));
        var details = raised.Details!.Value;
        (details.GetProperty("run").GetGuid(), details.GetProperty("runsAs").GetGuid(), details.GetProperty("rule").GetString()).ShouldBe((_cause.Run!.Value.Value, _identity.Value, "script.doors"));
        raised.Objects.Select(o => (o.Type, o.Id)).ShouldBe([("alarm", alarm.Id.Value), ("device", Ids.D1.Value)]);
        _sink.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("text of the script", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALM_U_294_Asked_for_again_it_is_the_same_alarm_and_another_script_has_its_own()
    {
        var mine = Forced();
        var other = Forced(new ScriptCause(ScriptId.New(), null, 1)) with { ScriptRule = "script.other" };
        (await RaisedAsync(mine)).Id.ShouldBe(mine.Id);
        (await RaisedAsync(other)).Id.ShouldBe(other.Id);
        (await RaisedAsync(mine)).Id.ShouldBe(mine.Id);
        (Shown(mine.Id).Count, Shown(other.Id).Count, _partitions.Records.Count).ShouldBe((1, 1, 2));
    }

    public async ValueTask DisposeAsync()
    {
        await _audit.DisposeAsync();
        Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ALM_U_331_What_an_automation_does_because_of_a_script_names_the_script_as_its_cause_only()
    {
        var run = AutomationRunId.New();
        var alarm = await RaisedAsync(new AutomationAlarm(AlarmId.New(), AutomationId.New(), run, "Stuck", 300, Ids.D1, _identity) { Cause = _cause });
        (alarm.Source.Script, alarm.RuleKey).ShouldBe((null, AutomationRules.Raised.Key));
        var actor = new AlarmActor(_identity, null, ClientKind.Api) { Request = Guid.NewGuid(), Run = run, Cause = _cause };
        (await _actions.CommentAsync(alarm.Id, actor, "seen", null, Ct)).IsSuccess.ShouldBeTrue();
        _partitions.Records.Select(r => (r.Kind, r.Corr.Script, r.Corr.AutomationRun)).ShouldBe([("alarm.raised", _cause, run), ("alarm.commented", _cause, run)]);
        _partitions.Records.ShouldAllBe(r => r.Origin.Type != RecordOriginType.Script);
        await _audit.DisposeAsync();
        _sink.Records.ShouldBeEmpty();
    }

    internal sealed class Sink : IAuditSink
    {
        public ConcurrentQueue<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }
}
