using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Alarms.Tests;

/// <summary>What people and automations do to alarms, in the audit (spec ALM §7.6). Scripts are in <see cref="ScriptAlarmTests"/>.</summary>
[Trait("layer", "U")]
[Trait("spec", "ALM")]
public sealed class AlarmAuditTests : AlarmRig, IAsyncDisposable
{
    private static readonly AlarmActor _person = new(UserId.New(), SessionId.New(), ClientKind.Web, "0198c0de-0000-7000-8000-000000000001", null);

    private readonly FakeTimeProvider _time = new(_t0);
    private readonly ScriptAlarmTests.Sink _sink = new();
    private readonly AlarmAudit _audit;
    private readonly AlarmRuntime _audited;
    private readonly FakeOperations _operations;
    private readonly AutomationAlarms _alarms;
    private readonly AlarmService _actions;

    public AlarmAuditTests()
    {
        Load();
        _audit = new AlarmAudit(_time, NullLogger<AlarmAudit>.Instance, _sink, new Names());
        _audited = new AlarmRuntime(_rules, new AlarmRecordCodec(_runtime.Registry), _runtime.Registry, audit: _audit);
        _operations = new FakeOperations(new AlarmActionHandler(_audited, _rights, _time), _partitions, new AutomationAlarmHandler(_audited, _granted, _time))
        {
            Kept = record => _audited.Written(record.P, record),
        };
        _alarms = new AutomationAlarms(_audited, _operations, _time);
        _actions = new AlarmService(_audited, _operations, _rights, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AlarmActor Again(AlarmActor actor) => actor with { Request = Guid.NewGuid() };

    private async Task<AlarmId> RaisedAsync() =>
        (await _alarms.RaiseAsync(new AutomationAlarm(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "Gate open", 250, Ids.D1, UserId.New()), Ct)).Value;

    [Fact]
    public async Task ALM_U_304_What_a_person_does_is_in_the_audit_once_with_workstation_and_session_and_without_texts()
    {
        var (first, second) = (await RaisedAsync(), await RaisedAsync());
        _operations.LogRefuses = _ => true;
        (await _actions.AcknowledgeAsync(first, Again(_person), Ct)).IsSuccess.ShouldBeFalse();
        _operations.LogRefuses = _ => false;
        (await _actions.AcknowledgeAsync(first, Again(_person), Ct)).ShouldBeSuccess();
        (await _actions.CommentAsync(first, Again(_person), "words of a person", null, Ct)).ShouldBeSuccess();
        (await _actions.TransferAsync(first, Again(_person), new AlarmOwner(UserId.New(), null), "words of a person", Ct)).ShouldBeSuccess();
        (await _actions.CloseAsync(first, Again(_person), "words of a person", Ct)).ShouldBeSuccess();
        var unknown = _person with { WorkstationId = null, WorkstationName = "Desk 3" };
        (await _actions.ShelveAsync(second, Again(unknown), TimeSpan.FromMinutes(10), "words of a person", Ct)).ShouldBeSuccess();

        // A new owner of the partition reads the same records: the same ids, which the audit stores once.
        var logged = _partitions.Records.ToList();
        logged.ForEach(r => _audited.Replay(r.P, new LogRecord(1, r)));
        await _audit.DisposeAsync();

        string[] actions = ["alarms.acknowledged", "alarms.transferred", "alarms.closed", "alarms.shelved"];
        _sink.Records.Select(r => r.Action.Value).ShouldBe([.. actions, .. actions]);
        _sink.Records.Select(r => r.RecordId).Distinct().Count().ShouldBe(4);
        var acknowledged = _sink.Records.First();
        acknowledged.Actor.ShouldBe(AuditActor.User(_person.User!.Value.Value, "Alice", AuditClientKind.Web, _person.WorkstationId));
        (acknowledged.Outcome, acknowledged.Severity, acknowledged.CorrelationId).ShouldBe((AuditOutcome.Success, AuditSeverity.Normal, first.Value));
        acknowledged.Objects.Select(o => (o.Type, o.Id)).ShouldBe([("alarm", first.Value), ("device", Ids.D1.Value)]);
        var details = acknowledged.Details!.Value;
        (details.GetProperty("session").GetGuid(), details.GetProperty("rule").GetString()).ShouldBe((_person.Session!.Value.Value, "automation.raised"));
        var shelved = _sink.Records.First(r => r.Action.Value == "alarms.shelved");
        (shelved.Actor.Workstation, shelved.Details!.Value.GetProperty("workstationName").GetString()).ShouldBe((null, "Desk 3"), "what the client says is not taken for a known workstation");
        _sink.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("words of a person", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALM_U_305_What_an_automation_does_names_the_automation_its_run_and_its_identity()
    {
        var alarm = await RaisedAsync();
        var (automation, run, identity) = (AutomationId.New(), AutomationRunId.New(), UserId.New());
        (await _actions.FinishAsync(alarm, new AlarmActor(identity, null, ClientKind.Api) { Request = Guid.NewGuid(), Run = run, Automation = automation }, "done", Ct)).ShouldBeSuccess();

        // A record of an earlier version says only which run it was.
        var closed = _partitions.Records.Single(r => r.Kind == "alarm.closed");
        (closed.Origin.Type, closed.Origin.Id).ShouldBe((RecordOriginType.Automation, automation.Value));
        _audit.Logged(closed with { Origin = new RecordOrigin(RecordOriginType.User, identity.Value) }, reportAsked: false);
        await _audit.DisposeAsync();

        _sink.Records.Select(r => (r.Action.Value, r.Actor.Kind, r.Actor.Id)).ShouldBe([
            ("alarms.acknowledged", ActorKind.Automation, automation.Value), ("alarms.closed", ActorKind.Automation, automation.Value), ("alarms.closed", ActorKind.Automation, null)]);
        _sink.Records.ShouldAllBe(r => r.Details!.Value.GetProperty("run").GetGuid() == run.Value && r.Details!.Value.GetProperty("runsAs").GetGuid() == identity.Value);
    }

    [Fact]
    public async Task ALM_U_306_What_the_service_does_by_itself_is_not_in_the_audit()
    {
        var failed = (await _alarms.RaiseAsync(new AutomationAlarm(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "Night check", 200, Ids.D1, Error: "test"), Ct)).Value;
        var ended = _partitions.Records.Last(r => r.Corr.Alarm == failed);
        _audit.Logged(ended with { Kind = "alarm.closed" }, reportAsked: false);
        await _audit.DisposeAsync();
        _sink.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALM_U_307_A_closed_alarm_without_the_report_its_rule_asks_for_stands_out()
    {
        var alarm = await RaisedAsync();
        (await _actions.FinishAsync(alarm, Again(_person), null, Ct)).ShouldBeSuccess();
        var closed = _partitions.Records.Single(r => r.Kind == "alarm.closed");
        _sink.Records.Clear();
        _audit.Logged(closed, reportAsked: true);
        await Eventually.UntilAsync(() => _sink.Records.Any(r => r.Severity == AuditSeverity.Sensitive), ct: Ct);
        _sink.Records.Last().Action.Value.ShouldBe("alarms.closedWithoutReport");
    }

    [Fact]
    public async Task ALM_U_308_The_sound_switched_off_is_one_record_for_one_press_without_an_alarm()
    {
        var press = Again(_person);
        _audit.Muted(press, TimeSpan.FromMinutes(5));
        _audit.Muted(press, TimeSpan.FromMinutes(5));
        await _audit.DisposeAsync();

        _sink.Records.Select(r => r.RecordId).Distinct().ShouldBe([press.Request]);
        var muted = _sink.Records.First();
        (muted.Action.Value, muted.Actor.Id, muted.Actor.Workstation, muted.Objects.Count, muted.CorrelationId).ShouldBe(("alarms.muted", _person.User!.Value.Value, _person.WorkstationId, 0, null));
        var details = muted.Details!.Value;
        (details.GetProperty("until").GetDateTimeOffset(), details.GetProperty("seconds").GetInt64(), details.GetProperty("session").GetGuid())
            .ShouldBe((_t0.AddMinutes(5), 300, _person.Session!.Value.Value));
    }

    public async ValueTask DisposeAsync()
    {
        await _audit.DisposeAsync();
        Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class Names : IUserNames
    {
        public string? NameOf(UserId? id) => id == _person.User ? "Alice" : null;
    }
}
