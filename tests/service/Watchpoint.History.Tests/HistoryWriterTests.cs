using System.Text.Json;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Queries;
using Watchpoint.History.Internal.Writers;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.History.Tests;

[Trait("layer", "U")]
[Trait("spec", "HIS")]
public sealed class HistoryWriterTests : IDisposable
{
    private readonly HistoryHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void HIS_U_001_Event_record_maps_to_row_with_personal_split_and_person_refs()
    {
        var payload = new Dictionary<string, WpValue>
        {
            ["name"] = WpValue.String("Ann Example"),
            ["holderRef"] = WpValue.String("holder-42"),
            ["credentialRef"] = WpValue.String("cred-7"),
            ["reader"] = WpValue.String("R1"),
        };
        var correlation = new RecordCorrelation(CommandId.From(Watchpoint.Testing.Ids.TestIds.Uuid(900)),
            Script: new ScriptCause(ScriptId.From(Watchpoint.Testing.Ids.TestIds.Uuid(901)), ScriptRunId.From(Watchpoint.Testing.Ids.TestIds.Uuid(902)), 3));
        var record = _h.Record(
            41, RecordKinds.Event, new EventRecordBody("credential.rejected", payload, Severity.Warning), ts: _h.Time.GetUtcNow(),
            origin: new RecordOrigin(RecordOriginType.Connection, Watchpoint.Testing.Ids.TestIds.Uuid(5)), correlation: correlation, source: _h.Time.GetUtcNow().AddSeconds(-2));

        var row = _h.EventMapper().Map(record, LogStream.Log).ShouldNotBeNull();

        row.Id.ShouldBe(record.Envelope.Id);
        row.Seq.ShouldBe(41);
        row.Time.ShouldBe(record.Envelope.Ts);
        row.Kind.ShouldBe("credential.rejected");
        row.Category.ShouldBe((short)EventCategory.Device);
        row.Severity.ShouldBe((short)Severity.Warning);
        row.SourceTime.ShouldBe(record.Envelope.Src);
        row.EntityId.ShouldBe(HistoryHarness.Door.Value);
        row.EntityKind.ShouldBe((short)0);
        row.ServerId.ShouldBe(HistoryHarness.Server.Value);
        row.LocationId.ShouldBe(HistoryHarness.LocationFloor);
        row.LocationIds.ShouldBe([HistoryHarness.LocationRoot, HistoryHarness.LocationFloor]);
        row.LocationNames.ShouldBe(["Site", "Floor 1"]);
        row.TagKeys.ShouldBe(["entrance", "vip"]);
        row.TypeId.ShouldBe("ac.door");
        row.SourceName.ShouldBe("Main door");
        row.OriginType.ShouldBe((short)RecordOriginType.Connection);
        row.OriginId.ShouldBe(Watchpoint.Testing.Ids.TestIds.Uuid(5));

        // Personal fields leave the payload and the title arguments; their references are searchable.
        using var open = JsonDocument.Parse(row.PayloadJson);
        open.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["reader"]);
        using var personal = JsonDocument.Parse(row.PersonalJson!);
        personal.RootElement.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["credentialRef", "holderRef", "name"]);
        row.PersonRefs.ShouldNotBeNull().Order().ShouldBe(["cred-7", "holder-42"]);
        row.TitleKey.ShouldBe("capabilities.credential.events.rejected.title");
        using var title = JsonDocument.Parse(row.TitleArgsJson);
        title.RootElement.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["device", "reader"]);
        row.PayloadJson.ShouldNotContain("Ann");
        row.TitleArgsJson.ShouldNotContain("Ann");
        row.CorrelationJson.ShouldNotBeNull().ShouldContain(correlation.Command!.Value.Value.ToString("D"));
        HistoryQueries.Correlation(row.CorrelationJson).ShouldBe(correlation);

        // A health event of the pipeline is a health event; an event without personal fields has none stored.
        var health = _h.Record(42, RecordKinds.Event, new EventRecordBody("health.wentOffline", new Dictionary<string, WpValue>(), Severity.Offline));
        var healthRow = _h.EventMapper().Map(health, LogStream.Log).ShouldNotBeNull();
        healthRow.Category.ShouldBe((short)EventCategory.Health);
        healthRow.PersonalJson.ShouldBeNull();
        healthRow.PersonRefs.ShouldBeNull();
    }

    [Fact]
    public void HIS_U_103_The_title_of_an_event_of_a_script_is_the_text_of_its_author_and_carries_no_field()
    {
        var body = new SysEventBody("script.doors.roomFull", new Dictionary<string, WpValue> { ["count"] = WpValue.Int(12), ["guest"] = WpValue.String("Ana") }, Severity.Warning, ["guest"], "Room is full");
        var script = Watchpoint.Testing.Ids.TestIds.Uuid(67);

        var row = _h.EventMapper().Map(_h.Record(80, HistoryRecordKinds.SysEvent, body, global: true, origin: new RecordOrigin(RecordOriginType.Script, script)), LogStream.Sys).ShouldNotBeNull();

        (row.Kind, row.TitleKey).ShouldBe(("script.doors.roomFull", "events.script.title"));
        row.TitleArgsJson.ShouldContain("Room is full");
        row.TitleArgsJson.ShouldNotContain("12");
        row.PayloadJson.ShouldContain("12");
        row.PayloadJson.ShouldNotContain("Ana");
        row.PersonalJson.ShouldNotBeNull().ShouldContain("Ana");
    }

    [Fact]
    public void HIS_U_002_System_events_and_notes_from_WP_SYS_get_sequence_zero()
    {
        var body = new SysEventBody(
            "identity.accountLocked",
            new Dictionary<string, WpValue> { ["user"] = WpValue.String("jdoe"), ["reason"] = WpValue.String("tries") },
            Severity.Warning,
            ["user"]);
        var record = _h.Record(77, HistoryRecordKinds.SysEvent, body, global: true, origin: new RecordOrigin(RecordOriginType.System, null));

        var sys = _h.EventMapper().Map(record, LogStream.Sys).ShouldNotBeNull();
        sys.Seq.ShouldBe(0);
        sys.Kind.ShouldBe("identity.accountLocked");
        sys.Category.ShouldBe((short)EventCategory.System);
        sys.Severity.ShouldBe((short)Severity.Warning);
        sys.EntityId.ShouldBeNull();
        sys.LocationIds.ShouldBeNull();
        sys.TitleKey.ShouldBe("events.identity.accountLocked.title");
        sys.PersonalJson.ShouldNotBeNull().ShouldContain("jdoe");
        sys.PayloadJson.ShouldNotContain("jdoe");

        // The same kind in a device-bound partition keeps its log sequence and the device.
        var bound = _h.Record(78, HistoryRecordKinds.SysEvent, body with { Severity = null });
        var boundRow = _h.EventMapper().Map(bound, LogStream.Log).ShouldNotBeNull();
        boundRow.Seq.ShouldBe(78);
        boundRow.EntityId.ShouldBe(HistoryHarness.Door.Value);
        boundRow.Severity.ShouldBe((short)Severity.Normal);

        var author = Watchpoint.Testing.Ids.TestIds.Uuid(66);
        var note = _h.Record(79, HistoryRecordKinds.OperatorNote, new OperatorNoteBody("Door repaired"), global: true, origin: new RecordOrigin(RecordOriginType.User, author));
        var noteRow = _h.EventMapper().Map(note, LogStream.Sys).ShouldNotBeNull();
        noteRow.Seq.ShouldBe(0);
        noteRow.Category.ShouldBe((short)EventCategory.Operator);
        noteRow.OriginId.ShouldBe(author);
        noteRow.TitleKey.ShouldBe("events.operator.note");
        noteRow.PayloadJson.ShouldContain("Door repaired");

        // Other kinds are not events.
        _h.EventMapper().Map(_h.Property(80, "t.temp", WpValue.Int(1)), LogStream.Log).ShouldBeNull();
    }

    private static readonly Guid _alarm = Watchpoint.Testing.Ids.TestIds.Uuid(500);

    private AlarmTransitionBody Alarm(AlarmHistoryState state, int count, Guid? alarm = null, int priority = 3, DateTimeOffset? ack = null, DateTimeOffset? closed = null,
        DateTimeOffset? resolved = null, string? report = null, Guid? by = null, AlarmActor? actor = null, JsonElement? detail = null) => new(
        alarm ?? _alarm, Watchpoint.Testing.Ids.TestIds.Uuid(501), "door.forced", 2, state, priority, 3, count, _raised, _raised.AddMinutes(count),
        AcknowledgedAt: ack, AcknowledgedBy: ack is null ? null : by, ResolvedAt: resolved, ClosedAt: closed, ClosedBy: closed is null ? null : by, Report: report,
        Actor: actor, Detail: detail);

    private readonly DateTimeOffset _raised = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HIS_U_003_Alarm_transitions_fold_into_one_row_with_monotonic_merge()
    {
        var user1 = Watchpoint.Testing.Ids.TestIds.Uuid(61);
        var user2 = Watchpoint.Testing.Ids.TestIds.Uuid(62);
        var records = new[]
        {
            _h.Record(10, "alarm.raised", Alarm(AlarmHistoryState.Active, 1)),
            _h.Record(11, "alarm.occurred", Alarm(AlarmHistoryState.Active, 2)),
            _h.Record(12, "alarm.acknowledged", Alarm(AlarmHistoryState.Acknowledged, 2, ack: _raised.AddMinutes(3), by: user1)),

            // A later record repeats the acknowledgement with another time and user: the first one stays.
            _h.Record(13, "alarm.priorityChanged", Alarm(AlarmHistoryState.Acknowledged, 2, priority: 5, ack: _raised.AddMinutes(9), by: user2)),
            _h.Record(14, "alarm.resolved", Alarm(AlarmHistoryState.Resolved, 2, priority: 5, ack: _raised.AddMinutes(3), resolved: _raised.AddMinutes(4), by: user1)),
            _h.Record(15, "alarm.closed", Alarm(AlarmHistoryState.Closed, 2, priority: 5, ack: _raised.AddMinutes(3), resolved: _raised.AddMinutes(4), closed: _raised.AddMinutes(5), report: "false alarm", by: user2)),
            _h.Record(16, "alarm.raised", Alarm(AlarmHistoryState.Active, 1, alarm: Watchpoint.Testing.Ids.TestIds.Uuid(502))),
        };

        var (alarms, timeline) = _h.AlarmFolder().Fold(records);

        alarms.Count.ShouldBe(2);
        var row = alarms.Single(a => a.Id == _alarm);
        row.Time.ShouldBe(_raised);
        row.Seq.ShouldBe(15);
        row.State.ShouldBe((short)AlarmHistoryState.Closed);
        row.PriorityInitial.ShouldBe(3);
        row.PriorityFinal.ShouldBe(5);
        row.Count.ShouldBe(2);
        row.LastOccurrenceAt.ShouldBe(_raised.AddMinutes(2));
        row.AcknowledgedAt.ShouldBe(_raised.AddMinutes(3));
        row.AcknowledgedBy.ShouldBe(user1);
        row.ResolvedAt.ShouldBe(_raised.AddMinutes(4));
        row.ClosedAt.ShouldBe(_raised.AddMinutes(5));
        row.ClosedBy.ShouldBe(user2);
        row.Report.ShouldBe("false alarm");
        row.SourceId.ShouldBe(HistoryHarness.Door.Value);
        row.SourceName.ShouldBe("Main door");
        row.LocationIds.ShouldBe([HistoryHarness.LocationRoot, HistoryHarness.LocationFloor]);
        row.TypeId.ShouldBe("ac.door");
        timeline.Count.ShouldBe(7);
    }

    [Fact]
    public void HIS_U_071_Records_of_a_newer_generation_win_over_higher_numbers_of_an_older_one()
    {
        var old = _h.Record(100, "alarm.raised", Alarm(AlarmHistoryState.Active, 1)) with { Generation = 0 };
        var closed = _h.Record(5, "alarm.closed", Alarm(AlarmHistoryState.Closed, 1, closed: _raised.AddMinutes(5), report: "done")) with { Generation = 1 };

        var row = _h.AlarmFolder().Fold([old, closed]).Alarms.ShouldHaveSingleItem();
        (row.State, row.Seq, row.Generation).ShouldBe(((short)AlarmHistoryState.Closed, 5L, 1));

        // The same when a late writer of the old stream comes after.
        var late = AlarmFolder.Merge(row, _h.AlarmFolder().Fold([old]).Alarms.Single());
        (late.State, late.Seq, late.Generation, late.Report).ShouldBe(((short)AlarmHistoryState.Closed, 5L, 1, "done"));
    }

    [Fact]
    public void HIS_U_004_Out_of_order_redelivery_does_not_regress_alarm_state()
    {
        var closed = _h.Record(15, "alarm.closed", Alarm(AlarmHistoryState.Closed, 3, priority: 5, closed: _raised.AddMinutes(5), report: "done", by: Watchpoint.Testing.Ids.TestIds.Uuid(61)));
        var acknowledged = _h.Record(12, "alarm.acknowledged", Alarm(AlarmHistoryState.Acknowledged, 2, ack: _raised.AddMinutes(3), by: Watchpoint.Testing.Ids.TestIds.Uuid(62)));
        var raised = _h.Record(10, "alarm.raised", Alarm(AlarmHistoryState.Active, 1));

        // The newest record arrives first, older ones after it.
        var (rows, _) = _h.AlarmFolder().Fold([closed, acknowledged, raised]);
        var row = rows.ShouldHaveSingleItem();
        row.State.ShouldBe((short)AlarmHistoryState.Closed);
        row.PriorityFinal.ShouldBe(5);
        row.Count.ShouldBe(3);
        row.Seq.ShouldBe(15);
        row.Report.ShouldBe("done");
        row.AcknowledgedAt.ShouldBe(_raised.AddMinutes(3));

        // A batch redelivered after the row was stored (the database merges it with the same rule): nothing changes.
        var (again, _) = _h.AlarmFolder().Fold([acknowledged, raised]);
        var merged = AlarmFolder.Merge(row, again.Single());
        merged.ShouldBe(row);
        AlarmFolder.Merge(row, row).ShouldBe(row);

        // An older record merged into a newer row fills what the row lacks but never moves state, priority or report back.
        var older = again.Single() with { Report = "stale", PriorityFinal = 1 };
        var after = AlarmFolder.Merge(row, older);
        after.State.ShouldBe(row.State);
        after.PriorityFinal.ShouldBe(5);
        after.Report.ShouldBe("done");
    }

    [Fact]
    public void HIS_U_005_Timeline_has_one_entry_per_transition_with_the_actor()
    {
        var user = Watchpoint.Testing.Ids.TestIds.Uuid(61);
        var session = Watchpoint.Testing.Ids.TestIds.Uuid(71);
        var comment = JsonDocument.Parse("""{"text":"checked on site"}""").RootElement.Clone();
        var raised = _h.Record(10, "alarm.raised", Alarm(AlarmHistoryState.Active, 1), ts: _raised);
        var ack = _h.Record(11, "alarm.acknowledged", Alarm(AlarmHistoryState.Acknowledged, 1, ack: _raised.AddMinutes(1), by: user, actor: new AlarmActor(user, session, 2)), ts: _raised.AddMinutes(1));
        var commented = _h.Record(12, "alarm.commented", Alarm(AlarmHistoryState.Acknowledged, 1, ack: _raised.AddMinutes(1), by: user, actor: new AlarmActor(user, session, 2), detail: comment), ts: _raised.AddMinutes(2));

        var (_, timeline) = _h.AlarmFolder().Fold([raised, ack, commented]);

        timeline.Select(t => t.Kind).ShouldBe(["alarm.raised", "alarm.acknowledged", "alarm.commented"]);
        timeline.Select(t => t.RecordId).ShouldBe([raised.Envelope.Id, ack.Envelope.Id, commented.Envelope.Id]);
        timeline.Select(t => t.Time).ShouldBe([_raised, _raised.AddMinutes(1), _raised.AddMinutes(2)]);
        timeline.ShouldAllBe(t => t.AlarmId == _alarm);
        timeline[0].ActorUser.ShouldBeNull();
        timeline[1].ActorUser.ShouldBe(user);
        timeline[1].ActorSession.ShouldBe(session);
        timeline[1].ClientKind.ShouldBe((short)2);
        using var body = JsonDocument.Parse(timeline[2].BodyJson);
        body.RootElement.GetProperty("state").GetString().ShouldBe("acknowledged");
        body.RootElement.GetProperty("detail").GetProperty("text").GetString().ShouldBe("checked on site");

        // The same records again produce the same timeline rows (the database ignores rows whose record id exists).
        var (_, again) = _h.AlarmFolder().Fold([raised, ack, commented]);
        again.ShouldBe(timeline);
    }

    [Fact]
    public void HIS_U_058_Timeline_entry_keeps_the_workstation_of_the_actor_when_the_record_has_one()
    {
        var user = Watchpoint.Testing.Ids.TestIds.Uuid(61);
        var with = _h.Record(20, "alarm.acknowledged", Alarm(AlarmHistoryState.Acknowledged, 1, actor: new AlarmActor(user, null, 2, "WKS-7")), ts: _raised);
        var without = _h.Record(21, "alarm.commented", Alarm(AlarmHistoryState.Acknowledged, 1, actor: new AlarmActor(user, null, 2)), ts: _raised);

        var (_, timeline) = _h.AlarmFolder().Fold([with, without]);

        using var first = JsonDocument.Parse(timeline[0].BodyJson);
        using var second = JsonDocument.Parse(timeline[1].BodyJson);
        first.RootElement.GetProperty("workstation").GetString().ShouldBe("WKS-7");
        (second.RootElement.TryGetProperty("workstation", out var none) && none.ValueKind != JsonValueKind.Null).ShouldBeFalse();
    }

    [Fact]
    public void HIS_U_065_Timeline_entry_keeps_the_unverified_name_of_the_workstation()
    {
        var record = _h.Record(20, "alarm.acknowledged", Alarm(AlarmHistoryState.Acknowledged, 1, actor: new AlarmActor(null, null, 2, WorkstationName: "OPS-PC-01")), ts: _raised);

        var (_, timeline) = _h.AlarmFolder().Fold([record]);

        using var body = JsonDocument.Parse(timeline[0].BodyJson);
        body.RootElement.GetProperty("workstationName").GetString().ShouldBe("OPS-PC-01");
        (body.RootElement.TryGetProperty("workstation", out var id) && id.ValueKind != JsonValueKind.Null).ShouldBeFalse();
    }

    private static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static Task<IReadOnlyDictionary<Guid, DateTimeOffset>> NoStoredCommands(IReadOnlyList<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DateTimeOffset>>(new Dictionary<Guid, DateTimeOffset>());

    [Fact]
    public async Task HIS_U_006_Command_lifecycle_folds_into_one_row()
    {
        var requested = _raised;
        var id = Watchpoint.Testing.Ids.TestIds.Uuid(800);
        var user = Watchpoint.Testing.Ids.TestIds.Uuid(61);
        var corr = new RecordCorrelation(CommandId.From(id));
        var ct = TestContext.Current.CancellationToken;

        LogRecord Rec(long seq, string kind, string body, int seconds) => _h.Raw(seq, kind, body, ts: requested.AddSeconds(seconds), correlation: corr);
        var request = $$"""
            {"id":"{{id}}","target":"{{HistoryHarness.Door.Value}}","path":"openable.open","arguments":{"duration":"PT5S"},
             "issuer":{"type":"user","userId":"{{user}}","sessionId":"{{Watchpoint.Testing.Ids.TestIds.Uuid(71)}}"},"reason":"visitor",
             "effectiveRisk":"sensitive","priority":"high","requestedAt":"{{Stamp(requested)}}","state":"requested"}
            """;
        var records = new[]
        {
            Rec(30, "command.requested", request, 0),
            Rec(31, "command.queued", $$"""{"id":"{{id}}","priority":"normal","attempt":1}""", 1),
            Rec(32, "command.dispatched", $$"""{"id":"{{id}}","attempt":1}""", 2),
            Rec(33, "command.failed", $$$"""{"id":"{{{id}}}","failure":{"category":"timeout","messageKey":"x"}}""", 3),
            Rec(34, "command.dispatched", $$"""{"id":"{{id}}","attempt":2}""", 4),
            Rec(35, "command.succeeded", $$"""{"id":"{{id}}","durationMs":120}""", 5),
            Rec(36, "command.verified", $$"""{"id":"{{id}}","afterMs":2000}""", 7),
        };

        // The request is in the batch: no lookup of the stored time is needed.
        var row = (await _h.CommandFolder().FoldAsync(records, (_, _) => throw new InvalidOperationException("no lookup expected"), null, ct)).ShouldHaveSingleItem();

        row.Id.ShouldBe(id);
        row.Time.ShouldBe(requested);
        row.DeviceId.ShouldBe(HistoryHarness.Door.Value);
        row.DeviceName.ShouldBe("Main door");
        row.Path.ShouldBe("openable.open");
        row.ArgumentsJson.ShouldContain("PT5S");
        row.IssuerUser.ShouldBe(user);
        row.Reason.ShouldBe("visitor");
        row.Risk.ShouldBe((short)1);
        row.Priority.ShouldBe((short)2);
        row.State.ShouldBe((short)CommandHistoryState.Verified);
        row.QueuedAt.ShouldBe(requested.AddSeconds(1));
        row.DispatchedAt.ShouldBe(requested.AddSeconds(2));
        row.CompletedAt.ShouldBe(requested.AddSeconds(3));
        row.VerifiedAt.ShouldBe(requested.AddSeconds(7));
        row.Attempt.ShouldBe(2);
        row.FailureJson.ShouldNotBeNull().ShouldContain("timeout");
        row.Seq.ShouldBe(36);
        row.CorrelationJson.ShouldNotBeNull().ShouldContain(id.ToString("D"));

        // Records without the request (a later batch): the request time comes from the stored row; the request arriving afterwards merges.
        _h.Store.CommandTimes[id] = requested;
        var late = (await _h.CommandFolder().FoldAsync(records[1..], _h.Store.GetCommandTimesAsync, null, ct)).Single();
        _h.Store.CommandTimeLookups.ShouldHaveSingleItem().ShouldBe([id]);
        late.Time.ShouldBe(requested);
        late.Path.ShouldBeEmpty();
        late.Risk.ShouldBe((short)-1);
        var first = (await _h.CommandFolder().FoldAsync(records[..1], NoStoredCommands, null, ct)).Single();
        var merged = CommandFolder.Merge(late, first);
        merged.Path.ShouldBe("openable.open");
        merged.Risk.ShouldBe((short)1);
        merged.State.ShouldBe((short)CommandHistoryState.Verified);
        merged.Priority.ShouldBe((short)2);
        merged.ShouldBe(row);

        // Approval and rejection: the decision is kept; a refused approval ends as rejected.
        var approvalId = Watchpoint.Testing.Ids.TestIds.Uuid(801);
        var approvalRequest = request.Replace(id.ToString("D"), approvalId.ToString("D"), StringComparison.Ordinal);
        var approved = (await _h.CommandFolder().FoldAsync(
        [
            _h.Raw(40, "command.requested", approvalRequest),
            _h.Raw(41, "command.awaitingApproval", $$"""{"id":"{{approvalId}}","requestExpiresAt":"{{Stamp(requested.AddMinutes(5))}}"}"""),
            _h.Raw(42, "command.approvalRejected", $$"""{"id":"{{approvalId}}","by":"{{user}}","reason":"not now"}"""),
        ], NoStoredCommands, null, ct)).Single();
        approved.State.ShouldBe((short)CommandHistoryState.Rejected);
        approved.ApprovalJson.ShouldNotBeNull().ShouldContain("not now");
        approved.CompletedAt.ShouldNotBeNull();

        // Unusable records are skipped with a reason: no device, no id, unknown kind, a request that history never saw.
        var skipped = new List<string>();
        var none = await _h.CommandFolder().FoldAsync(
        [
            _h.Record(50, "alarm.raised", Alarm(AlarmHistoryState.Active, 1)) with { },
            _h.Raw(51, "command.requested", "{}"),
            _h.Raw(52, "command.mystery", $$"""{"id":"{{id}}"}"""),
            _h.Raw(53, "command.queued", $$"""{"id":"{{Watchpoint.Testing.Ids.TestIds.Uuid(999)}}","priority":"normal"}"""),
        ], NoStoredCommands, (_, why) => skipped.Add(why), ct);
        none.ShouldBeEmpty();
        skipped.Count.ShouldBe(4);
        skipped.ShouldContain("the request of the command is not in history");
    }

    [Fact]
    public void HIS_U_007_Values_map_to_columns_for_every_kind()
    {
        ValueColumns.From(WpValue.Bool(true)).ShouldBe(new ValueColumns(null, null, true, null));
        ValueColumns.From(WpValue.Bool(false)).Bool.ShouldBe(false);
        ValueColumns.From(WpValue.Int(-42)).ShouldBe(new ValueColumns(-42m, null, null, null));
        ValueColumns.From(WpValue.Decimal(21.5m)).ShouldBe(new ValueColumns(21.5m, null, null, null));
        ValueColumns.From(WpValue.Enum("heldOpen")).ShouldBe(new ValueColumns(null, "heldOpen", null, null));
        ValueColumns.From(WpValue.String("héllo")).ShouldBe(new ValueColumns(null, "héllo", null, null));
        ValueColumns.From(WpValue.Timestamp(new DateTimeOffset(2026, 1, 5, 9, 30, 15, 250, TimeSpan.Zero))).Text.ShouldBe("2026-01-05T09:30:15.250Z");
        ValueColumns.From(WpValue.Duration(TimeSpan.FromMinutes(2.5))).ShouldBe(new ValueColumns(150m, null, null, null));
        ValueColumns.From(WpValue.Duration(TimeSpan.FromMilliseconds(1500))).Num.ShouldBe(1.5m);
        ValueColumns.From(WpValue.Null).ShouldBe(default);

        var geo = ValueColumns.From(WpValue.Geo(48.85, 2.35));
        geo.Json.ShouldNotBeNull().ShouldContain("48.85");
        geo.Num.ShouldBeNull();
        var list = ValueColumns.From(WpValue.List([WpValue.Int(1), WpValue.Int(2)]));
        list.Json.ShouldNotBeNull();
        using (var parsed = JsonDocument.Parse(list.Json))
        {
            parsed.RootElement.ToString().ShouldContain("1");
        }

        var obj = ValueColumns.From(WpValue.Object(JsonDocument.Parse("""{"a":1}""").RootElement));
        obj.Json.ShouldNotBeNull().ShouldContain("\"a\"");
        obj.Text.ShouldBeNull();

        // The JSON column reads back to the value written.
        JsonSerializer.Deserialize(list.Json, Internal.HistoryJson.Info<WpValue>()).ShouldBe(WpValue.List([WpValue.Int(1), WpValue.Int(2)]));
    }

    [Fact]
    public void HIS_U_062_Old_records_with_closed_and_shelved_exchanged_are_stored_with_the_right_state()
    {
        HistoryAlarmRow Row(AlarmTransitionBody body) => new AlarmFolder(_h.Registry, _h.Enrichment).Fold([_h.Record(10, "alarm.commented", body)]).Alarms.Single();

        Row(Alarm(AlarmHistoryState.Shelved, 1, closed: _raised.AddMinutes(1))).State.ShouldBe((short)AlarmHistoryState.Closed);
        Row(Alarm(AlarmHistoryState.Closed, 1, closed: _raised.AddMinutes(1))).State.ShouldBe((short)AlarmHistoryState.Closed);
        Row(Alarm(AlarmHistoryState.Closed, 1)).State.ShouldBe((short)AlarmHistoryState.Shelved);
        Row(Alarm(AlarmHistoryState.Shelved, 1)).State.ShouldBe((short)AlarmHistoryState.Shelved);
    }
}
