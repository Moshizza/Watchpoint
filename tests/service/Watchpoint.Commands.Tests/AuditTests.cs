using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The commands in the audit trail (spec CMD §6.1, T2.01b).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class AuditTests : IAsyncDisposable
{
    private readonly CommandsHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task CMD_U_103_A_request_is_in_the_audit_with_who_what_and_why_but_no_text_that_was_typed()
    {
        _h.StepUp.Valid.Add(("proof", _h.Session));
        var request = _h.Request(CommandsHarness.UnlockFor, """{"duration":30,"mode":"emergency"}""", _h.User(_h.Supervisor), "fire in hall 3", "proof");
        var id = (await _h.AcceptAsync(request)).Id;

        var record = (await WrittenAsync(1))[0];
        record.Action.Value.ShouldBe("commands.requested");
        record.Outcome.ShouldBe(AuditOutcome.Success);
        record.Severity.ShouldBe(AuditSeverity.Critical);
        record.Actor.ShouldBe(AuditActor.User(_h.Supervisor.Value, "Sam Supervisor", AuditClientKind.Desktop, "ws-1"));
        record.Objects.ShouldBe([new AuditObjectRef("device", _h.Door.Value)]);
        record.Reason.ShouldBe("fire in hall 3");
        record.CorrelationId.ShouldBe(id.Value);
        record.RecordId.ShouldBe(_h.RecordsOf(id)[0].Envelope.Id);
        record.OccurredAt.ShouldBe(_h.RecordsOf(id)[0].Envelope.Ts);
        Details(record).ShouldBe("""{"path":"openable.unlockFor","risk":"Critical","arguments":{"duration":30,"mode":"emergency"}}""");

        // A text may hold a name or a code: only that it was given.
        var typed = _h.Command(id) with { Arguments = new Dictionary<string, WpValue> { ["level"] = WpValue.Decimal(2.5m), ["message"] = WpValue.String("for Mr Smith") } };
        _h.AuditTrail.Requested(typed, _h.RecordsOf(id)[0].Envelope);
        Details((await WrittenAsync(2))[1]).ShouldBe("""{"path":"openable.unlockFor","risk":"Critical","arguments":{"level":2.5},"withheld":["message"]}""");
    }

    [Fact]
    public async Task CMD_U_096_A_refusal_an_approval_and_a_cancellation_name_who_decided_and_the_code()
    {
        var stranger = TestIds.User(9);
        (await _h.Service.RequestAsync(_h.Request(issuer: _h.User(stranger), reason: "let me in"), Ct)).IsSuccess.ShouldBeFalse();
        var refused = (await WrittenAsync(1))[0];
        (refused.Action.Value, refused.Outcome, refused.Severity, refused.Actor.Id, refused.Reason).ShouldBe(
            ("commands.rejected", AuditOutcome.Denied, AuditSeverity.Sensitive, stranger.Value, "let me in"));
        refused.Actor.DisplayName.ShouldBe(stranger.Value.ToString("D"), "a user without a name is still found by the id");
        Details(refused).ShouldBe("""{"code":"common.forbidden","path":"openable.open"}""");

        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        var by = _h.Operator.Value.ToString("D");
        var approved = (await _h.AcceptAsync(_h.Request())).Id;
        (await _h.Service.ApproveAsync(approved, _h.Supervisor, _h.Session, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Service.CancelAsync(approved, _h.User(), Ct)).IsSuccess.ShouldBeTrue();
        var rejected = (await _h.AcceptAsync(_h.Request())).Id;
        (await _h.Service.RejectAsync(rejected, _h.Supervisor, "not now", Ct)).IsSuccess.ShouldBeTrue();
        var late = (await _h.AcceptAsync(_h.Request())).Id;
        _h.Time.Advance(_h.Options.ApprovalWindow);
        await _h.TickAsync();

        var records = (await WrittenAsync(8)).Skip(1).Select(r => (r.Action.Value["commands.".Length..], r.CorrelationId, r.Actor.Id, r.Reason, Details(r))).ToList();
        const string Path = "\"path\":\"openable.open\",\"risk\":\"Normal\"";
        records.ShouldBe(
        [
            ("requested", approved.Value, _h.Operator.Value, null, $$"""{{{Path}},"needsApproval":true}"""),
            ("approved", approved.Value, _h.Supervisor.Value, null, $$"""{{{Path}},"requestedBy":"{{by}}"}"""),
            ("cancelled", approved.Value, _h.Operator.Value, null, $$"""{{{Path}},"requestedBy":"{{by}}","approvedBy":"{{_h.Supervisor.Value:D}}"}"""),
            ("requested", rejected.Value, _h.Operator.Value, null, $$"""{{{Path}},"needsApproval":true}"""),
            ("rejected", rejected.Value, _h.Supervisor.Value, "not now", $$"""{"code":"commands.approval.rejected",{{Path}},"requestedBy":"{{by}}"}"""),
            ("requested", late.Value, _h.Operator.Value, null, $$"""{{{Path}},"needsApproval":true}"""),
            ("rejected", late.Value, null, null, $$"""{"code":"commands.approval.expired",{{Path}},"requestedBy":"{{by}}"}"""),
        ]);
    }

    [Fact]
    public async Task CMD_U_097_What_a_script_an_automation_or_an_alarm_action_does_has_that_as_its_actor()
    {
        var (automation, script, alarm, rule, link) = (TestIds.Of<AutomationId>(1), TestIds.Of<ScriptId>(2), TestIds.Of<AlarmId>(3), TestIds.Of<AlarmRuleId>(4), TestIds.Of<FederationLinkId>(5));
        CommandIssuer[] issuers =
        [
            new CommandIssuer.Automation(automation, TestIds.Of<AutomationRunId>(1), _h.Operator),
            new CommandIssuer.Script(script, _h.Operator, TestIds.Of<ScriptRunId>(7)),
            new CommandIssuer.AlarmAction(alarm, rule, _h.Operator),
            new CommandIssuer.Federation(link, "remote.user", _h.Operator),
        ];
        CommandId last = default;
        foreach (var issuer in issuers)
        {
            last = (await _h.AcceptAsync(_h.Request(issuer: issuer))).Id;
        }

        (await _h.Service.CancelAsync(last, issuers[1], Ct)).IsSuccess.ShouldBeTrue();

        var records = await WrittenAsync(5);
        records.Select(r => (r.Actor.Kind, r.Actor.Id)).ShouldBe(
        [
            (ActorKind.Automation, automation.Value), (ActorKind.Script, script.Value), (ActorKind.AlarmAction, rule.Value), (ActorKind.Federation, _h.Operator.Value),
            (ActorKind.Script, script.Value),
        ]);
        records.Take(4).ShouldAllBe(r => r.Details!.Value.GetProperty("runsAs").GetString() == _h.Operator.Value.ToString("D"));
        records.Take(4).Select(r => r.Details!.Value.TryGetProperty("run", out var run) ? run.GetString() : null).ShouldBe([null, TestIds.Uuid(7).ToString("D"), null, null]);
        records[2].Objects.ShouldContain(new AuditObjectRef("alarm", alarm.Value));
        (records[3].Actor.DisplayName, records[3].Actor.Via).ShouldBe(("remote.user", "federation link " + link.Value.ToString("D")));
    }

    [Fact]
    public async Task CMD_U_098_A_replay_gives_the_same_ids_again_and_a_following_node_writes_nothing()
    {
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        var id = (await _h.AcceptAsync(_h.Request())).Id;
        (await _h.Service.ApproveAsync(id, _h.Supervisor, _h.Session, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Service.RequestAsync(_h.Request(issuer: _h.User(TestIds.User(9))), Ct)).IsSuccess.ShouldBeFalse();
        var written = await WrittenAsync(3);
        written.Select(r => r.RecordId).ShouldBeUnique();

        await using var follower = new CommandsHarness();
        follower.Follow(_h.Log);
        follower.Service.Get(id).IsSuccess.ShouldBeTrue();

        // The owner takes over: what the log has after the last snapshot, in the audit already or not.
        await using var next = new CommandsHarness();
        foreach (var partition in _h.Log.GroupBy(r => r.Envelope.P))
        {
            next.Processor.OnRecords(partition.Key, [.. partition], recovering: true);
        }

        await Eventually.UntilAsync(() => next.Audit.Records.Count == 3, ct: Ct);
        next.Audit.Records.Select(r => (r.RecordId, r.Action, r.CorrelationId, Details(r))).ShouldBe(written.Select(r => (r.RecordId, r.Action, r.CorrelationId, Details(r))));
        await follower.AuditTrail.DisposeAsync();
        follower.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_099_A_group_is_one_record_with_its_number_and_so_are_its_refusals()
    {
        // One door of three is disabled, one is unknown.
        var doors = new[] { _h.Door, _h.AddDoor(TestIds.Device(2)), _h.AddDoor(TestIds.Device(3), enabled: false), _h.AddDoor(TestIds.Device(4), enabled: false) };
        var group = await GroupAsync(doors, "test");

        var records = await WrittenAsync(2);
        records.Select(r => (r.Action.Value, r.CorrelationId, r.Reason)).ShouldBe([("commands.requested", group.Value, "test"), ("commands.rejected", group.Value, "test")]);
        records[0].Objects.Select(o => o.Id).ShouldBe(doors.Select(d => (Guid?)d.Value));
        records[0].RecordId.ShouldBe(group.Value);
        Details(records[0]).ShouldBe("""{"path":"openable.open","risk":"Sensitive","count":4}""");
        records[1].Objects.Select(o => o.Id).ShouldBe([doors[2].Value, doors[3].Value]);
        Details(records[1]).ShouldBe($$"""{"code":"commands.target.disabled","path":"openable.open","group":"{{group.Value:D}}","count":2}""");

        // More than 1,000 devices: the number only. Refused as a whole: no group, one record.
        var many = Enumerable.Range(100, CommandAudit.MaxDevices + 1).Select(i => _h.AddDoor(TestIds.Device(i))).ToList();
        await GroupAsync(many, "test");
        (await _h.Service.RequestAsync(Group(many.Take(3), null, CommandsHarness.Lockdown), Ct)).IsSuccess.ShouldBeFalse();
        records = await WrittenAsync(4);
        records[2].Objects.ShouldBeEmpty();
        records[2].Details!.Value.GetProperty("count").GetInt32().ShouldBe(1_001);
        (records[3].Action.Value, records[3].CorrelationId, records[3].Objects.Count).ShouldBe(("commands.rejected", null, 3));
        Details(records[3]).ShouldBe("""{"code":"commands.reason.required","path":"lockdown.engage","count":3}""");
    }

    [Fact]
    public async Task CMD_U_100_Waiting_commands_of_a_group_that_end_together_are_one_record_and_a_decision_is_one_each()
    {
        _h.Authorizer.Allowed[_h.Operator] = new CommandConstraints(ApprovalRequired: true);
        var doors = Enumerable.Range(1, 5).Select(i => _h.AddDoor(TestIds.Device(i))).ToList();
        var group = await GroupAsync(doors, "test");
        var first = _h.Directory.All(_h.Time.GetUtcNow()).Single(c => c.Target == doors[0]).Id;
        (await _h.Service.ApproveAsync(first, _h.Supervisor, _h.Session, Ct)).IsSuccess.ShouldBeTrue();
        var approval = (await WrittenAsync(2))[1];
        (approval.Action.Value, approval.CorrelationId, approval.Details!.Value.GetProperty("group").GetGuid()).ShouldBe(("commands.approved", first.Value, group.Value));

        _h.Time.Advance(_h.Options.ApprovalWindow);
        foreach (var door in doors)
        {
            await _h.TickAsync(door);
        }

        _h.Audit.Records.Count.ShouldBe(2);
        _h.Time.Advance(CommandAudit.GatherTime);

        var ended = (await WrittenAsync(3))[2];
        ended.Objects.Select(o => o.Id).ShouldBe(doors.Skip(1).Select(d => (Guid?)d.Value), ignoreOrder: true);
        ended.Actor.Kind.ShouldBe(ActorKind.System);
        Details(ended).ShouldBe($$"""{"code":"commands.approval.expired","path":"openable.open","risk":"Normal","requestedBy":"{{_h.Operator.Value:D}}","group":"{{group.Value:D}}","count":4}""");
    }

    [Fact]
    public async Task CMD_U_101_An_audit_that_takes_nothing_stops_no_command_and_gets_the_records_later()
    {
        await using var h = new CommandsHarness(auditCapacity: 2);
        h.Audit.Refuse = true;
        var start = h.Time.GetUtcNow();
        var first = (await h.AcceptAsync(h.Request())).Id;
        await Eventually.UntilAsync(() => h.Logs.WithEventId(2443).Any(), ct: Ct);
        h.Time.Advance(TimeSpan.FromMilliseconds(500));
        for (var i = 0; i < 4; i++)
        {
            await h.AcceptAsync(h.Request());
        }

        // One is being written, two wait, two had no room.
        h.AuditTrail.Read().ShouldBe(new CommandAuditBacklog(3, start, 2));
        h.Logs.WithEventId(2444).Count().ShouldBe(1);

        h.Audit.Refuse = false;
        await Eventually.UntilAsync(() =>
        {
            h.Time.Advance(TimeSpan.FromSeconds(1));
            return h.Audit.Records.Count == 3;
        }, ct: Ct);
        h.Audit.Records.First().CorrelationId.ShouldBe(first.Value);
        await Eventually.UntilAsync(() => h.AuditTrail.Read() == new CommandAuditBacklog(0, null, 2), ct: Ct);
    }

    [Fact]
    public async Task CMD_U_102_A_node_that_stops_hands_on_what_waits_and_waits_for_nothing()
    {
        await using var h = new CommandsHarness();
        h.Audit.Refuse = true;
        await h.AcceptAsync(h.Request());
        await h.AcceptAsync(h.Request());
        await Eventually.UntilAsync(() => h.Logs.WithEventId(2443).Any(), ct: Ct);
        h.Audit.Refuse = false;

        // The clock stands still: the pause before the next try ends with the service.
        await h.AuditTrail.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        h.Audit.Records.Count.ShouldBe(2);
        h.AuditTrail.Read().ShouldBe(new CommandAuditBacklog(0, null, 0));
    }

    private static string Details(AuditRecord record) => record.Details!.Value.GetRawText();

    private CommandRequest Group(IEnumerable<DeviceId> doors, string? reason, CommandPath? path = null) =>
        _h.Request(path, reason: reason, stepUp: null) with { Target = new CommandTargetSpec.Devices([.. doors]) };

    private async Task<CommandId> GroupAsync(IEnumerable<DeviceId> doors, string? reason) => (await _h.AcceptAsync(Group(doors, reason))).Id;

    private async Task<List<AuditRecord>> WrittenAsync(int count)
    {
        await Eventually.UntilAsync(() => _h.Audit.Records.Count >= count, ct: Ct);
        _h.Audit.Records.Count.ShouldBe(count);
        return [.. _h.Audit.Records];
    }
}
