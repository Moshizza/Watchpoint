using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.Thresholds;
using Watchpoint.History.Internal.Queries;
using Watchpoint.History.Internal.Retention;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>History on real PostgreSQL (with and without TimescaleDB) and NATS (spec HIS §14, T2.13).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class HistoryIntegrationTests(PostgresContainerFixture postgres, NatsContainerFixture nats) : IAsyncDisposable
{
    private static readonly HistoryArchiveUse _noArchive = new(Guid.NewGuid(), false, null);

    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeSpan Wait => TestTimeouts.Container;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    private static DateTimeOffset Now()
    {
        var now = TimeProvider.System.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private async Task<HistoryNode> StartAsync(string name, HistorySettings? settings = null)
    {
        await postgres.StartAsync(Ct);
        await nats.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(name, Ct);
        _owned.Add(db);
        var pipeline = await PipelineNode.StartAsync(nats.Url, PipelineNode.OptionsFor(nats.CreateScope(name)), Ct);
        _owned.Add(pipeline);
        var node = await HistoryNode.CreateAsync(db, pipeline, settings);
        _owned.Add(node);
        return node;
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync(Ct))!, typeof(T), CultureInfo.InvariantCulture);
    }

    private static async Task<Dictionary<string, string>> PairsAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var result = new Dictionary<string, string>();
        while (await reader.ReadAsync(Ct))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    private static HistoryEventRow EventRow(DateTimeOffset time, Guid? entity = null, string kind = "door.forced", Guid? location = null) => new(
        time, Guid.CreateVersion7(), 0, kind, 0, 5, null, entity, 0, null, location, null, null, null, 0, null, "{}", null, null, "k", "{}", null, null, null);

    private static LogEnvelope Envelope<T>(HistoryNode node, string kind, T body, DeviceId? device, DateTimeOffset? ts = null, RecordOrigin? origin = null, bool global = false) => new(
        Guid.CreateVersion7(), kind, ts ?? Now(), null, global || device is null ? 0 : Partitioning.Of(device.Value), global ? null : device, null,
        origin ?? new RecordOrigin(RecordOriginType.Connection, Guid.CreateVersion7()), RecordCorrelation.None, node.Pipeline.Registry.SerializeBody(kind, body));

    private static EventRecordBody Forced(int n) => new("doorPosition.forced", new Dictionary<string, WpValue> { ["n"] = WpValue.Int(n) }, Severity.Alarm);

    [Fact]
    public async Task HIS_I_001_Schema_is_created_as_hypertables_when_TimescaleDB_is_present()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_001_Schema_is_created_as_hypertables_when_TimescaleDB_is_present), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);

        // Two nodes starting together create the schema once, and starting again changes nothing.
        await Task.WhenAll(store.EnsureSchemaAsync(Now(), Ct), store.EnsureSchemaAsync(Now(), Ct));
        await store.EnsureSchemaAsync(Now(), Ct);

        var intervals = await PairsAsync(
            db.ConnectionString,
            "SELECT hypertable_name::text, time_interval::text FROM timescaledb_information.dimensions WHERE hypertable_schema = 'wp_history'");
        intervals.ShouldBe(new Dictionary<string, string>
        {
            ["events"] = "1 day",
            ["alarms"] = "7 days",
            ["alarm_timeline"] = "7 days",
            ["commands"] = "7 days",
            ["property_changes"] = "1 day",
        });
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM pg_partitioned_table p JOIN pg_class c ON c.oid = p.partrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'wp_history'")).ShouldBe(0);
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM pg_indexes WHERE schemaname = 'wp_history' AND indexname LIKE 'events_%'")).ShouldBeGreaterThanOrEqualTo(4);
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'wp_history' AND table_name = 'policy_overrides'")).ShouldBe(1);

        // A write through the store works on hypertables, and the same row twice is one row.
        var row = EventRow(Now());
        (await store.WriteEventsAsync([row], Ct)).ShouldBe(1);
        (await store.WriteEventsAsync([row], Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task HIS_I_002_Schema_is_created_as_partitioned_tables_without_TimescaleDB()
    {
        await postgres.StartAsync(Ct);
        var plain = "t_plain_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(postgres.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{plain}\" TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var cs = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = plain }.ConnectionString;
        _owned.Add(new DropDatabase(postgres.AdminConnectionString, plain, cs));
        var storage = new StorageNode(cs);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();

        await store.EnsureSchemaAsync(now, Ct);
        await store.EnsureSchemaAsync(now, Ct);

        (await ScalarAsync<int>(cs, "SELECT count(*) FROM pg_extension WHERE extname = 'timescaledb'")).ShouldBe(0);
        (await ScalarAsync<int>(cs, "SELECT count(*) FROM pg_partitioned_table p JOIN pg_class c ON c.oid = p.partrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'wp_history'")).ShouldBe(5);

        // The month before, the current month and three months ahead, plus the default partition that takes anything else.
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var expected = Enumerable.Range(-1, 5).Select(i => "events_p" + month.AddMonths(i).ToString("yyyyMM", CultureInfo.InvariantCulture)).Append("events_default").Order();
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent WHERE p.relname = 'events' ORDER BY 1", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var names = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                names.Add(reader.GetString(0));
            }

            names.ShouldBe(expected);
        }

        // Rows in the covered months and far outside them are all stored (the default partition), once.
        var rows = new[] { EventRow(now), EventRow(now.AddMonths(2)), EventRow(now.AddYears(15)), EventRow(now.AddYears(-3)) };
        (await store.WriteEventsAsync(rows, Ct)).ShouldBe(4);
        (await store.WriteEventsAsync(rows, Ct)).ShouldBe(0);
        (await ScalarAsync<int>(cs, "SELECT count(*) FROM wp_history.events")).ShouldBe(4);
        (await ScalarAsync<int>(cs, "SELECT count(*) FROM wp_history.events_default")).ShouldBe(2);
    }

    [Fact]
    public async Task HIS_I_003_Events_are_written_end_to_end_and_stay_single_after_a_restart_and_a_lost_acknowledgement()
    {
        var node = await StartAsync(nameof(HIS_I_003_Events_are_written_end_to_end_and_stay_single_after_a_restart_and_a_lost_acknowledgement), new HistorySettings { MaxWait = TimeSpan.FromMilliseconds(200), LagWarning = TimeSpan.FromHours(1) });
        var door = node.AddDevice(3);
        var writer = node.Pipeline.Writer;
        const string Count = "SELECT count(*) FROM wp_history.events";

        // Device events, a system event and an operator note, device-bound and global.
        var first = Enumerable.Range(1, 40).Select(n => Envelope(node, RecordKinds.Event, Forced(n), door)).ToList();
        await writer.AppendAsync(first, Ct);
        await writer.AppendGlobalAsync(
            LogStream.Sys,
            Envelope(node, HistoryRecordKinds.SysEvent, new SysEventBody("identity.accountLocked", new Dictionary<string, WpValue> { ["user"] = WpValue.String("jdoe") }, Severity.Warning, ["user"]), null, global: true),
            Ct);
        await writer.AppendGlobalAsync(
            LogStream.Sys,
            Envelope(node, HistoryRecordKinds.OperatorNote, new OperatorNoteBody("Checked the door"), null, origin: new RecordOrigin(RecordOriginType.User, Guid.CreateVersion7()), global: true),
            Ct);

        var service = await node.StartServiceAsync(ct: Ct);
        (await node.WaitForCountAsync(Count, 42, Wait, Ct)).ShouldBe(42);
        await service.StopAsync(Ct);

        // Restart: only the records after the last acknowledged one are read, and nothing is stored twice.
        var second = Enumerable.Range(41, 10).Select(n => Envelope(node, RecordKinds.Event, Forced(n), door)).ToList();
        await writer.AppendAsync(second, Ct);
        var restarted = await node.StartServiceAsync(ct: Ct);
        (await node.WaitForCountAsync(Count, 52, Wait, Ct)).ShouldBe(52);
        node.Logs.WithEventId(3201).Any(l => Equals(l.Properties["Consumer"], "his-events") && Equals(l.Properties["Sequence"], 41L)).ShouldBeTrue("the restarted consumer must resume after the last acknowledged record");

        // Rows: log sequence for WP_LOG, 0 for WP_SYS; denormalised source; personal fields split.
        (await node.CountAsync("SELECT count(*) FROM wp_history.events WHERE seq = 0 AND category IN (2, 3)", Ct)).ShouldBe(2);
        (await node.CountAsync("SELECT count(*) FROM wp_history.events WHERE seq > 0 AND source_name = 'Door' AND location_names = ARRAY['Site', 'Floor']", Ct)).ShouldBe(50);
        (await node.CountAsync("SELECT count(*) FROM wp_history.events WHERE kind = 'identity.accountLocked' AND personal ? 'user' AND NOT payload ? 'user'", Ct)).ShouldBe(1);

        // The process dies between the commit and the acknowledgement: the records come again and are stored once. It is the only reader, as the lease says.
        await restarted.StopAsync(Ct);
        var third = Enumerable.Range(51, 25).Select(n => Envelope(node, RecordKinds.Event, Forced(n), door)).ToList();
        await writer.AppendAsync(third, Ct);
        using var crashed = new CancellationTokenSource();
        var dying = await node.StartServiceAsync(c => new CrashBeforeAckFactory(c, () => crashed.Cancel()), ct: Ct);
        (await node.WaitForCountAsync(Count, 77, Wait, Ct)).ShouldBe(77);
        await dying.StopAsync(Ct);
        var survivor = await node.StartServiceAsync(ct: Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        (await node.CountAsync(Count, Ct)).ShouldBe(77);
        (await node.CountAsync("SELECT count(DISTINCT id) FROM wp_history.events", Ct)).ShouldBe(77);
        await survivor.StopAsync(Ct);

        // The journal reads them back, newest first, in pages.
        var from = Now().AddHours(-1);
        var page = (await node.Queries.QueryEventsAsync(new EventQuery(from, Now().AddHours(1), Kinds: ["doorPosition.*"]), new PageRequest(30), Ct)).ShouldBeSuccess();
        page.Items.Count.ShouldBe(30);
        page.NextCursor.ShouldNotBeNull();
        page.Items.Select(e => e.ReceivedTime).ShouldBe(page.Items.Select(e => e.ReceivedTime).OrderDescending());
    }

    /// <summary>Two nodes on one log and one database; the leases go back and forth while records come, and for a moment both read.</summary>
    [Fact]
    public async Task HIS_I_051_Two_nodes_take_turns_and_each_record_is_stored_once()
    {
        var node = await StartAsync(nameof(HIS_I_051_Two_nodes_take_turns_and_each_record_is_stored_once), new HistorySettings { MaxWait = TimeSpan.FromMilliseconds(50), LagWarning = TimeSpan.FromHours(1) });
        var door = node.AddDevice(3);
        TestLeaseGate a = new(), b = new();
        string[] consumers = ["his-events", "his-properties"];
        await node.StartServiceAsync(ct: Ct, gate: a);
        await node.StartServiceAsync(ct: Ct, gate: b);
        Array.ForEach(consumers, a.Gain);
        TestLeaseGate reads = a, waits = b;
        var sent = 0;
        async Task SendAsync()
        {
            for (var i = 0; i < 20; i++)
            {
                await node.Pipeline.Writer.AppendAsync(
                    [
                        Envelope(node, RecordKinds.Event, Forced(++sent), door),
                        Envelope(node, RecordKinds.Property, new PropertyRecordBody("temperature.value", WpValue.Int(sent), Quality.Good, null), door),
                    ],
                    Ct);
            }
        }

        for (var turn = 0; turn < 6; turn++)
        {
            await SendAsync();
            if (turn % 2 == 0)
            {
                // The next one begins before the last one has stopped.
                Array.ForEach(consumers, waits.Gain);
                await SendAsync();
                Array.ForEach(consumers, reads.Lose);
            }
            else
            {
                Array.ForEach(consumers, reads.Lose);
                Array.ForEach(consumers, waits.Gain);
            }

            (reads, waits) = (waits, reads);
        }

        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events", sent, Wait, Ct)).ShouldBe(sent);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.property_changes", sent, Wait, Ct)).ShouldBe(sent);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        (await node.CountAsync("SELECT count(*) FROM wp_history.events", Ct)).ShouldBe(sent);
        (await node.CountAsync("SELECT count(DISTINCT record_id) FROM wp_history.property_changes", Ct)).ShouldBe(sent);
    }

    private static AlarmTransitionBody Alarm(Guid id, AlarmHistoryState state, int count, DateTimeOffset raised, Guid? by = null, DateTimeOffset? ack = null, DateTimeOffset? closed = null, int priority = 3) => new(
        id, Guid.CreateVersion7(), "door.forced", 1, state, priority, 3, count, raised, raised.AddSeconds(count), AcknowledgedAt: ack, AcknowledgedBy: ack is null ? null : by,
        ClosedAt: closed, ClosedBy: closed is null ? null : by, Actor: by is null ? null : new AlarmActor(by, null, 1));

    [Fact]
    public async Task HIS_I_004_Alarms_and_their_timeline_end_to_end()
    {
        var node = await StartAsync(nameof(HIS_I_004_Alarms_and_their_timeline_end_to_end));
        var door = node.AddDevice(5);
        var user = Guid.CreateVersion7();
        var one = Guid.CreateVersion7();
        var two = Guid.CreateVersion7();
        var raised = Now();
        var records = new[]
        {
            Envelope(node, "alarm.raised", Alarm(one, AlarmHistoryState.Active, 1, raised), door, raised),
            Envelope(node, "alarm.raised", Alarm(two, AlarmHistoryState.Active, 1, raised.AddSeconds(1)), door, raised.AddSeconds(1)),
            Envelope(node, "alarm.occurred", Alarm(one, AlarmHistoryState.Active, 2, raised), door, raised.AddSeconds(2)),
            Envelope(node, "alarm.acknowledged", Alarm(one, AlarmHistoryState.Acknowledged, 2, raised, user, ack: raised.AddSeconds(3)), door, raised.AddSeconds(3)),
            Envelope(node, "alarm.closed", Alarm(one, AlarmHistoryState.Closed, 2, raised, user, ack: raised.AddSeconds(3), closed: raised.AddSeconds(4), priority: 4), door, raised.AddSeconds(4)),
        };
        await node.Pipeline.Writer.AppendAsync(records, Ct);

        // The crash trick again: the batch is stored, not acknowledged, and read a second time by the next process.
        using var crashed = new CancellationTokenSource();
        var dying = await node.StartServiceAsync(c => new CrashBeforeAckFactory(c, () => crashed.Cancel()), ct: Ct);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.alarm_timeline", 5, Wait, Ct)).ShouldBe(5);
        await dying.StopAsync(Ct);
        await node.StartServiceAsync(ct: Ct);

        // Another alarm record after the restart, for the alarm that is already closed (a late timeline entry must not reopen it).
        var late = Envelope(node, "alarm.commented", Alarm(one, AlarmHistoryState.Closed, 2, raised, user, ack: raised.AddSeconds(3), closed: raised.AddSeconds(4), priority: 4), door, raised.AddSeconds(5));
        await node.Pipeline.Writer.AppendAsync([late], Ct);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.alarm_timeline", 6, Wait, Ct)).ShouldBe(6);

        (await node.CountAsync("SELECT count(*) FROM wp_history.alarms", Ct)).ShouldBe(2);
        var alarms = (await node.Queries.QueryAlarmsAsync(new AlarmHistoryQuery(raised.AddMinutes(-1), raised.AddMinutes(1)), new PageRequest(10), Ct)).ShouldBeSuccess();
        alarms.Items.Count.ShouldBe(2);
        var closed = alarms.Items.Single(a => a.Id == one);
        closed.State.ShouldBe(AlarmHistoryState.Closed);
        closed.Count.ShouldBe(2);
        closed.FinalPriority.ShouldBe(4);
        closed.InitialPriority.ShouldBe(3);
        closed.AcknowledgedBy.ShouldBe(user);
        closed.ClosedAt.ShouldBe(raised.AddSeconds(4));
        closed.SourceName.ShouldBe("Door");
        alarms.Items.Single(a => a.Id == two).State.ShouldBe(AlarmHistoryState.Active);

        var timeline = (await node.Queries.GetAlarmTimelineAsync(AlarmId.From(one), Ct)).ShouldBeSuccess();
        timeline.Select(t => t.Kind).ShouldBe(["alarm.raised", "alarm.occurred", "alarm.acknowledged", "alarm.closed", "alarm.commented"]);
        timeline[2].ActorUser.ShouldBe(user);

        // Filters: state and rule.
        var active = (await node.Queries.QueryAlarmsAsync(new AlarmHistoryQuery(raised.AddMinutes(-1), raised.AddMinutes(1), States: [AlarmHistoryState.Active]), new PageRequest(10), Ct)).ShouldBeSuccess();
        active.Items.Select(a => a.Id).ShouldBe([two]);
    }

    [Fact]
    public async Task HIS_I_005_Commands_end_to_end()
    {
        var node = await StartAsync(nameof(HIS_I_005_Commands_end_to_end));
        var door = node.AddDevice(7);
        var user = Guid.CreateVersion7();
        var requested = Now();
        var id1 = Guid.CreateVersion7();
        var id2 = Guid.CreateVersion7();
        string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        LogEnvelope Rec(string kind, string json, int ms) => Envelope(node, kind, JsonDocument.Parse(json).RootElement.Clone(), door, requested.AddMilliseconds(ms));
        string Request(Guid id, DateTimeOffset at, string reason) => $$"""
            {"id":"{{id}}","target":"{{door.Value}}","path":"openable.open","arguments":{"duration":"PT5S"},"issuer":{"type":"user","userId":"{{user}}"},
             "reason":"{{reason}}","effectiveRisk":"sensitive","priority":"high","requestedAt":"{{Stamp(at)}}","state":"requested"}
            """;
        await node.Pipeline.Writer.AppendAsync(
        [
            Rec("command.requested", Request(id1, requested, "visitor"), 0),
            Rec("command.requested", Request(id2, requested.AddMilliseconds(5), "late"), 5),
            Rec("command.queued", $$"""{"id":"{{id1}}","priority":"high","attempt":1}""", 10),
            Rec("command.dispatched", $$"""{"id":"{{id1}}","attempt":1}""", 20),
            Rec("command.failed", $$$"""{"id":"{{{id2}}}","failure":{"category":"deviceOffline","messageKey":"commands.device_offline"}}""", 25),
            Rec("command.succeeded", $$"""{"id":"{{id1}}","durationMs":10}""", 30),
            Rec("command.verified", $$"""{"id":"{{id1}}","afterMs":10}""", 40),
        ], Ct);

        await node.StartServiceAsync(ct: Ct);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.commands WHERE state IN (6, 10)", 2, Wait, Ct)).ShouldBe(2);

        var page = (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1)), new PageRequest(10), Ct)).ShouldBeSuccess();
        page.Items.Count.ShouldBe(2);
        var done = page.Items.Single(c => c.Id == id1);
        done.State.ShouldBe(CommandHistoryState.Verified);
        done.Path.ShouldBe("openable.open");
        done.Reason.ShouldBe("visitor");
        done.Priority.ShouldBe((short)1);
        done.Risk.ShouldBe((short)1);
        done.IssuerUser.ShouldBe(user);
        done.DeviceName.ShouldBe("Door");
        done.QueuedAt.ShouldBe(requested.AddMilliseconds(10));
        done.DispatchedAt.ShouldBe(requested.AddMilliseconds(20));
        done.CompletedAt.ShouldBe(requested.AddMilliseconds(30));
        done.VerifiedAt.ShouldBe(requested.AddMilliseconds(40));
        done.Attempt.ShouldBe(1);
        done.Arguments.GetProperty("duration").GetString().ShouldBe("PT5S");
        var failed = page.Items.Single(c => c.Id == id2);
        failed.State.ShouldBe(CommandHistoryState.Failed);
        failed.Failure.ShouldNotBeNull().GetProperty("messageKey").GetString().ShouldBe("commands.device_offline");

        // Filters: state, issuer, device scope.
        var onlyFailed = (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1), States: [CommandHistoryState.Failed]), new PageRequest(10), Ct)).ShouldBeSuccess();
        onlyFailed.Items.Select(c => c.Id).ShouldBe([id2]);
        var byIssuer = (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1), IssuerUser: UserId.From(user)), new PageRequest(10), Ct)).ShouldBeSuccess();
        byIssuer.Items.Count.ShouldBe(2);
        foreach (var (issuers, count) in new[] { (new[] { UserId.New(), UserId.From(user) }, 2), ([UserId.New()], 0), ([], 0) })
        {
            (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1), Issuers: issuers), new PageRequest(10), Ct)).ShouldBeSuccess().Items.Count.ShouldBe(count);
        }

        var otherScope = new HistoryScope(null, [DeviceId.New()]);
        (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1), Scope: otherScope), new PageRequest(10), Ct)).ShouldBeSuccess().Items.ShouldBeEmpty();
        var ownScope = new HistoryScope(null, [door]);
        (await node.Queries.QueryCommandsAsync(new CommandHistoryQuery(requested.AddMinutes(-1), requested.AddMinutes(1), Scope: ownScope), new PageRequest(10), Ct)).ShouldBeSuccess().Items.Count.ShouldBe(2);
    }

    [Fact]
    public async Task HIS_I_006_Property_changes_are_stored_with_the_deadband_for_analog_properties()
    {
        var node = await StartAsync(nameof(HIS_I_006_Property_changes_are_stored_with_the_deadband_for_analog_properties));
        var sensor = node.AddDevice(9);
        var plain = node.AddDevice(10);
        node.Devices[plain] = node.Devices[plain] with { TypeRef = new TypeRef(TypeId.FromTrusted("ac.plain"), new SemVersion(1, 0, 0)), TypeId = "ac.plain" };
        await node.Store.EnsureSchemaAsync(Now(), Ct);
        await node.ExecuteAsync("INSERT INTO wp_history.policy_overrides (scope, key, path, policy) VALUES ('type', 'ac.door', 'temperature.value', '{\"mode\":\"deadband\",\"type\":\"absolute\",\"threshold\":2}')", Ct);

        // A random walk with small steps, one quality change in the middle, and a boolean that is stored on every change.
        var random = new Random(1234);
        var t0 = Now().AddMinutes(-10);
        var values = new List<decimal>();
        var value = 20m;
        for (var i = 0; i < 200; i++)
        {
            value += (decimal)(random.NextDouble() - 0.45) * 1.2m;
            values.Add(Math.Round(value, 2));
        }

        var batch = new List<LogEnvelope>();
        for (var i = 0; i < values.Count; i++)
        {
            var quality = i == 100 ? Quality.Uncertain : Quality.Good;
            batch.Add(Envelope(node, RecordKinds.Property, new PropertyRecordBody("temperature.value", WpValue.Decimal(values[i]), quality, null), sensor, t0.AddSeconds(i)));
            batch.Add(Envelope(node, RecordKinds.Property, new PropertyRecordBody("temperature.value", WpValue.Decimal(values[i]), Quality.Good, null), plain, t0.AddSeconds(i)));
        }

        await node.Pipeline.Writer.AppendAsync(batch, Ct);

        // The expected rows by the rule of spec HIS §6: first value, |v - last stored| >= 2, quality change, 1 h without a stored value.
        var expected = new List<decimal>();
        decimal? last = null;
        var lastQuality = Quality.Good;
        for (var i = 0; i < values.Count; i++)
        {
            var quality = i == 100 ? Quality.Uncertain : Quality.Good;
            if (last is null || Math.Abs(values[i] - last.Value) >= 2m || quality != lastQuality)
            {
                expected.Add(values[i]);
                last = values[i];
                lastQuality = quality;
            }
        }

        expected.Count.ShouldBeInRange(2, 150);
        await node.StartServiceAsync(ct: Ct);
        (await node.WaitForCountAsync($"SELECT count(*) FROM wp_history.property_changes WHERE device_id = '{plain.Value}'", values.Count, Wait, Ct)).ShouldBe(values.Count);
        (await node.WaitForCountAsync($"SELECT count(*) FROM wp_history.property_changes WHERE device_id = '{sensor.Value}'", expected.Count, Wait, Ct)).ShouldBe(expected.Count);
        (await node.CountAsync($"SELECT count(*) FROM wp_history.property_changes WHERE device_id = '{sensor.Value}' AND quality = 1", Ct)).ShouldBe(1);

        var series = (await node.Queries.QuerySeriesAsync(new SeriesQuery(sensor, PropertyPath.FromTrusted("temperature.value"), t0.AddMinutes(-1), Now().AddMinutes(1), null), Ct)).ShouldBeSuccess();
        series.Select(p => p.Value!.Value.AsDecimal()).ShouldBe(expected);
    }

    [Fact]
    public async Task HIS_I_007_Throughput_of_5000_records_per_second_sustained_into_history()
    {
        var node = await StartAsync(nameof(HIS_I_007_Throughput_of_5000_records_per_second_sustained_into_history), new HistorySettings { LagWarning = TimeSpan.FromHours(1) });
        var devices = Enumerable.Range(0, 64).Select(p => PipelineNode.DeviceIn(p)).ToList();
        const int Total = 50_000;
        var now = Now();
        for (var chunk = 0; chunk < Total / 1000; chunk++)
        {
            var batch = Enumerable.Range(0, 1000).Select(i =>
            {
                var n = chunk * 1000 + i;
                return Envelope(node, RecordKinds.Property, new PropertyRecordBody("temperature.value", WpValue.Int(n), Quality.Good, null), devices[n % devices.Count], now.AddMilliseconds(n % 1000));
            }).ToList();
            await node.Pipeline.Writer.AppendAsync(batch, Ct);
        }

        var limit = TimingLimits.For(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40));
        var clock = Stopwatch.StartNew();
        await node.StartServiceAsync(ct: Ct);
        var written = await node.WaitForCountAsync("SELECT count(*) FROM wp_history.property_changes", Total, limit * 3, Ct);
        clock.Stop();

        written.ShouldBe(Total);
        var rate = Total / clock.Elapsed.TotalSeconds;
        TestContext.Current.SendDiagnosticMessage($"HIS-I-007: {Total} records in {clock.Elapsed.TotalSeconds:F1} s = {rate:F0} records/s (limit {limit.TotalSeconds:F0} s)");
        clock.Elapsed.ShouldBeLessThan(limit);
    }

    [Fact]
    public async Task HIS_I_008_Journal_query_by_location_subtree_and_scope_is_fast_on_a_million_rows()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_008_Journal_query_by_location_subtree_and_scope_is_fast_on_a_million_rows), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var queries = new Watchpoint.History.Internal.Queries.HistoryQueries(store, new NoTagKeys(), new HistorySettings());
        await store.EnsureSchemaAsync(Now(), Ct);
        const string Load = """
            WITH l AS (SELECT array_agg(gen_random_uuid()) a FROM generate_series(1, 1000))
            INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, location_id, location_ids, origin_type, payload, title_key, title_args)
            SELECT now() - (g % 604800) * interval '1 second', gen_random_uuid(), g, 'door.forced', 0, (g % 7)::smallint, gen_random_uuid(), 0,
                   l.a[1 + g % 1000], ARRAY[l.a[1], l.a[1 + g % 1000]], 0, '{}', 'k', '{}'
            FROM generate_series(1, 1000000) g, l
            """;
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using (var load = new NpgsqlCommand(Load, connection) { CommandTimeout = 600 })
            {
                await load.ExecuteNonQueryAsync(Ct);
            }

            await using var analyze = new NpgsqlCommand("ANALYZE wp_history.events", connection) { CommandTimeout = 600 };
            await analyze.ExecuteNonQueryAsync(Ct);
        }

        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.events")).ShouldBe(1_000_000);
        var location = LocationId.From(await ScalarAsync<Guid>(db.ConnectionString, "SELECT location_id FROM wp_history.events WHERE seq = 2"));
        var to = Now().AddDays(-1);
        var from = to.AddDays(-1);
        var limit = TimingLimits.For(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1));

        async Task<TimeSpan> RunAsync(EventQuery query)
        {
            // One warm-up, then the median of five.
            (await queries.QueryEventsAsync(query, new PageRequest(100), Ct)).ShouldBeSuccess();
            var times = new List<TimeSpan>();
            for (var i = 0; i < 5; i++)
            {
                var clock = Stopwatch.StartNew();
                var page = (await queries.QueryEventsAsync(query, new PageRequest(100), Ct)).ShouldBeSuccess();
                clock.Stop();
                page.Items.ShouldNotBeEmpty();
                times.Add(clock.Elapsed);
            }

            return times.Order().ElementAt(2);
        }

        var subtree = await RunAsync(new EventQuery(from, to, LocationsSubtree: [location]));
        var scoped = await RunAsync(new EventQuery(from, to, Scope: new HistoryScope([location], null)));
        var unfiltered = await RunAsync(new EventQuery(from, to));
        TestContext.Current.SendDiagnosticMessage($"HIS-I-008: subtree {subtree.TotalMilliseconds:F0} ms, scope {scoped.TotalMilliseconds:F0} ms, unfiltered {unfiltered.TotalMilliseconds:F0} ms (limit {limit.TotalMilliseconds:F0} ms)");
        subtree.ShouldBeLessThan(limit);
        scoped.ShouldBeLessThan(limit);
        unfiltered.ShouldBeLessThan(limit);

        // The results really are restricted: every event of the subtree query belongs to the location.
        var page = (await queries.QueryEventsAsync(new EventQuery(from, to, LocationsSubtree: [location]), new PageRequest(100), Ct)).ShouldBeSuccess();
        page.Items.ShouldAllBe(e => e.Source != null && e.Source.LocationId == location.Value);
        (await queries.QueryEventsAsync(new EventQuery(from, to, MinSeverity: Severity.Alarm, LocationsSubtree: [location]), new PageRequest(100), Ct)).ShouldBeSuccess().Items.ShouldAllBe(e => e.Severity >= Severity.Alarm);
    }

    private sealed class NoTagKeys : Watchpoint.History.Internal.IHistoryTagKeys
    {
        public IReadOnlyList<string> KeysOf(IReadOnlyCollection<TagId> tags) => [];
    }

    [Fact]
    public async Task HIS_I_009_Series_raw_and_bucketed()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_009_Series_raw_and_bucketed), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var queries = new Watchpoint.History.Internal.Queries.HistoryQueries(store, new NoTagKeys(), new HistorySettings());
        await store.EnsureSchemaAsync(Now(), Ct);
        var device = DeviceId.New();
        var other = DeviceId.New();
        var path = PropertyPath.FromTrusted("temperature.value");
        var start = new DateTimeOffset(Now().Year, Now().Month, 1, 0, 0, 0, TimeSpan.Zero).AddDays(1);

        // One value per minute for three days: value = minute number.
        var rows = Enumerable.Range(0, 3 * 24 * 60)
            .Select(m => new HistoryPropertyRow(start.AddMinutes(m), device.Value, path.Value, m, null, null, null, 0, null, Guid.CreateVersion7()))
            .Concat([new HistoryPropertyRow(start, other.Value, path.Value, 999, null, null, null, 0, null, Guid.CreateVersion7())])
            .Concat([new HistoryPropertyRow(start.AddMinutes(1), device.Value, "door.state", null, "open", null, null, 0, null, Guid.CreateVersion7())])
            .ToList();
        (await store.WritePropertyChangesAsync(rows, Ct)).ShouldBe(rows.Count);

        var raw = (await queries.QuerySeriesAsync(new SeriesQuery(device, path, start, start.AddDays(3), null), Ct)).ShouldBeSuccess();
        raw.Count.ShouldBe(4320);
        raw.Select(p => p.Time).ShouldBe(raw.Select(p => p.Time).Order());
        raw[61].Value.ShouldBe(WpValue.Decimal(61m));
        raw[61].Count.ShouldBe(1);

        // The range is half open: [from, to).
        (await queries.QuerySeriesAsync(new SeriesQuery(device, path, start.AddMinutes(10), start.AddMinutes(20), null), Ct)).ShouldBeSuccess().Select(p => p.Value!.Value.AsDecimal()).ShouldBe(Enumerable.Range(10, 10).Select(m => (decimal)m));

        // Hourly buckets: 72 of them, 60 values each, with min, average and max of the minute numbers inside.
        var hourly = (await queries.QuerySeriesAsync(new SeriesQuery(device, path, start, start.AddDays(3), TimeSpan.FromHours(1)), Ct)).ShouldBeSuccess();
        hourly.Count.ShouldBe(72);
        hourly.ShouldAllBe(b => b.Count == 60 && b.Value == null);
        hourly[0].Min.ShouldBe(0m);
        hourly[0].Max.ShouldBe(59m);
        hourly[0].Avg.ShouldBe(29.5m);
        hourly[2].Min.ShouldBe(120m);
        hourly[2].Max.ShouldBe(179m);
        hourly[2].Avg.ShouldBe(149.5m);
        hourly[2].Time.ShouldBe(start.AddHours(2));

        // A text property buckets to counts only; another device's values never leak in.
        var text = (await queries.QuerySeriesAsync(new SeriesQuery(device, PropertyPath.FromTrusted("door.state"), start, start.AddDays(1), null), Ct)).ShouldBeSuccess();
        text.Single().Value.ShouldBe(WpValue.String("open"));

        // Over 10,000 raw points: refused, with the way out. The same range in buckets is fine.
        var more = Enumerable.Range(0, 7000).Select(m => new HistoryPropertyRow(start.AddDays(3).AddMinutes(m), device.Value, path.Value, m, null, null, null, 0, null, Guid.CreateVersion7())).ToList();
        await store.WritePropertyChangesAsync(more, Ct);
        var tooMany = (await queries.QuerySeriesAsync(new SeriesQuery(device, path, start, start.AddDays(10), null), Ct)).ShouldFailWith("history.query.too_many_points");
        tooMany.Args["max"].ShouldBe(10_000);
        (await queries.QuerySeriesAsync(new SeriesQuery(device, path, start, start.AddDays(10), TimeSpan.FromHours(1)), Ct)).ShouldBeSuccess().Count.ShouldBeGreaterThan(72);

        // Counts per bucket, with a group and a filter, through the same store.
        var counts = (await queries.CountAsync(
            new CountQuery("events", Now().AddDays(-1), Now().AddDays(1), TimeSpan.FromDays(1), ["kind"], default), Ct)).ShouldBeSuccess();
        counts.ShouldBeEmpty();
    }

    [Fact]
    public async Task HIS_I_010_Database_outage_grows_the_lag_without_losing_records_and_catches_up_after_recovery()
    {
        var node = await StartAsync(nameof(HIS_I_010_Database_outage_grows_the_lag_without_losing_records_and_catches_up_after_recovery));
        var door = node.AddDevice(11);
        var writer = node.Pipeline.Writer;
        await writer.AppendAsync(Enumerable.Range(1, 20).Select(n => Envelope(node, RecordKinds.Event, Forced(n), door)).ToList(), Ct);
        await node.StartServiceAsync(ct: Ct);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events", 20, Wait, Ct)).ShouldBe(20);

        // The database stops accepting connections and drops the ones it has.
        async Task SetAvailableAsync(bool available)
        {
            await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
            await admin.OpenAsync(Ct);
            await using var alter = new NpgsqlCommand($"ALTER DATABASE \"{node.Database.Name}\" WITH ALLOW_CONNECTIONS {(available ? "true" : "false")}", admin);
            await alter.ExecuteNonQueryAsync(Ct);
            if (!available)
            {
                await using var kill = new NpgsqlCommand($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{node.Database.Name}'", admin);
                await kill.ExecuteNonQueryAsync(Ct);
            }
        }

        await SetAvailableAsync(false);
        await writer.AppendAsync(Enumerable.Range(21, 60).Select(n => Envelope(node, RecordKinds.Event, Forced(n), door)).ToList(), Ct);

        // The writer keeps trying; the lag passes the (short) warning limit and is reported as a system event in the log.
        var warned = await WaitForAsync(async () =>
        {
            await foreach (var record in node.Pipeline.Reader.ReadGlobalAsync(LogStream.Sys, 1, Ct))
            {
                if (record.Envelope.Kind == HistoryRecordKinds.SysEvent
                    && record.BodyAs<SysEventBody>(node.Pipeline.Registry).Kind == "history.lagWarning")
                {
                    return true;
                }
            }

            return false;
        });
        warned.ShouldBeTrue("a lag warning must be raised while the database is down");
        node.Logs.WithEventId(3203).ShouldNotBeEmpty();

        // Recovery: everything that arrived meanwhile is stored, nothing twice, and the warning itself ends up in the journal.
        await SetAvailableAsync(true);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events WHERE kind = 'doorPosition.forced'", 80, Wait * 2, Ct)).ShouldBe(80);
        (await node.CountAsync("SELECT count(DISTINCT id) FROM wp_history.events WHERE kind = 'doorPosition.forced'", Ct)).ShouldBe(80);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events WHERE kind = 'history.lagWarning'", 1, Wait, Ct)).ShouldBeGreaterThanOrEqualTo(1);
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = TimeProvider.System.GetUtcNow() + Wait;
        while (TimeProvider.System.GetUtcNow() < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }

        return false;
    }

    private static HistoryAlarmRow AlarmRow(DateTimeOffset time, Guid id, long seq, short state, int priorityFinal, int count, DateTimeOffset lastOccurrence, Guid? sourceId = null, DateTimeOffset? ack = null) => new(
        time, id, seq, Guid.CreateVersion7(), "door.forced", 1, sourceId, 0, null, null, null, null, null, state, 3, priorityFinal, count, lastOccurrence, ack,
        ack is null ? null : Guid.CreateVersion7(), null, null, null, null, null, 0, null, null, null);

    /// <summary>
    /// Stops the TimescaleDB scheduler of this database; call it before the policy exists. A new policy is due at once, so the scheduler
    /// otherwise runs it next to the test's own run, and the slower of the two fails because the chunk is already compressed.
    /// </summary>
    private static async Task StopSchedulerAsync(string connectionString) =>
        (await ScalarAsync<bool>(connectionString, "SELECT _timescaledb_functions.stop_background_workers()")).ShouldBeTrue();

    private static async Task<int> RunJobAsync(string connectionString, string hypertable, string procNameLike)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        int jobId;
        await using (var select = new NpgsqlCommand(
            "SELECT job_id FROM timescaledb_information.jobs WHERE hypertable_name = @table AND proc_name LIKE @proc ORDER BY job_id DESC LIMIT 1",
            connection))
        {
            select.Parameters.AddWithValue("table", hypertable);
            select.Parameters.AddWithValue("proc", procNameLike);
            jobId = (int)(await select.ExecuteScalarAsync(Ct))!;
        }

        await using var call = new NpgsqlCommand($"CALL run_job({jobId})", connection);
        await call.ExecuteNonQueryAsync(Ct);
        return jobId;
    }

    [Fact]
    public async Task HIS_I_025_A_retention_job_that_really_fails_is_reported_by_the_health_item()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync("his_i_025", Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);
        (await store.WriteEventsAsync([EventRow(now.AddDays(-400))], Ct)).ShouldBe(1);

        // A view on the old chunk: dropping it fails, as long as the view is there.
        await ExecuteSqlAsync(db.ConnectionString, """
            DO $$ BEGIN EXECUTE format('CREATE VIEW public.pin AS SELECT * FROM %s', (SELECT c FROM show_chunks('wp_history.events') c LIMIT 1)); END $$
            """);
        await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(7) }, now, _noArchive, Ct);
        await ExecuteSqlAsync(db.ConnectionString, """
            SELECT alter_job(job_id, schedule_interval => INTERVAL '1 second', retry_period => INTERVAL '1 second', next_start => now())
            FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name = 'events'
            """);

        var maintenance = new HistoryMaintenance(store, new HistoryPassLog(new HistorySettings(), TimeProvider.System));
        var source = new Watchpoint.Host.Modules.HistoryModule.HistoryJobsSource(maintenance);
        var collector = new HistoryJobsCollector(source);
        var evaluator = new ThresholdEvaluator(() => ThresholdSet.Defaults);
        HealthReading? retention = null;
        var deadline = Now() + Wait;
        while (retention is null || retention.Metrics.Single(m => m.Metric == "history.jobFailures").Value < 3)
        {
            Now().ShouldBeLessThan(deadline, "the retention job did not fail three times");
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
            retention = (await collector.CollectAsync(Now(), Ct)).Single(r => r.ItemId == "history.retention");
        }

        retention!.Message!.Key.ShouldBe("health.messages.historyJobFailing");
        retention.Message.Args["table"].ShouldBe("events");
        retention.Message.Args["error"].ShouldBe("2BP01");
        var start = Now();
        evaluator.Evaluate([retention], start);
        evaluator.Evaluate([retention], start.AddMinutes(2)).Items.ShouldHaveSingleItem().Status.ShouldNotBe(HealthStatus.Ok);

        // A user who may not read the statistics: Unknown, not an exception and not all good.
        await ExecuteSqlAsync(db.ConnectionString, "REVOKE SELECT ON _timescaledb_internal.bgw_job_stat FROM PUBLIC");
        await ExecuteSqlAsync(db.ConnectionString, "CREATE ROLE his_i_025_reader LOGIN PASSWORD 'reader'; GRANT USAGE ON SCHEMA wp_history TO his_i_025_reader");
        var reader = new StorageNode(new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = "his_i_025_reader", Password = "reader" }.ConnectionString);
        _owned.Add(reader);
        var unreadable = await new HistoryMaintenance(reader.Provider.CreateHistoryStore(reader.Database), new HistoryPassLog(new HistorySettings(), TimeProvider.System)).GetAsync(Ct);
        unreadable.PolicyJobs.ShouldBe(HistoryPolicyJobs.Unreadable);
    }

    private static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task HIS_I_026_A_job_is_not_late_before_it_is_due_nor_for_the_time_the_database_was_off()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync("his_i_026", Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(7) }, now, _noArchive, Ct);
        await store.ApplyCompressionAsync(Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);

        // Every kind is found, with its table; the refresh jobs show under the name of their continuous aggregate.
        var jobs = (await store.GetPolicyJobsAsync(Ct))!;
        string?[] Tables(HistoryJobKind kind) => [.. jobs.Where(j => j.Kind == kind).Select(j => j.Table).Order(StringComparer.Ordinal)];
        Tables(HistoryJobKind.Retention).ShouldBe(["events"]);
        Tables(HistoryJobKind.Compression).ShouldBe([.. HistoryCompression.Tables.Select(c => c.Table).Order(StringComparer.Ordinal)]);
        Tables(HistoryJobKind.Aggregates).ShouldBe([HistoryAggregates.AlarmsDaily, HistoryAggregates.EventsHourly, HistoryAggregates.PropertyHourly]);

        var fresh = (await store.GetPolicyJobsAsync(Ct))!.Single(j => j is { Kind: HistoryJobKind.Retention, Table: "events" });
        (fresh.SinceSuccess, fresh.Late, fresh.ConsecutiveFailures).ShouldBe((null, null, 0));

        // As after an outage of days: the last success and the next start lie before the server started.
        await ExecuteSqlAsync(db.ConnectionString, """
            SELECT alter_job(job_id, next_start => now() - INTERVAL '400 days')
            FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name = 'events';
            UPDATE _timescaledb_internal.bgw_job_stat SET last_successful_finish = now() - INTERVAL '401 days'
            WHERE job_id IN (SELECT job_id FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name = 'events')
            """);

        var back = (await store.GetPolicyJobsAsync(Ct))!.Single(j => j is { Kind: HistoryJobKind.Retention, Table: "events" });
        back.SinceSuccess!.Value.ShouldBeGreaterThan(TimeSpan.FromDays(400));
        var uptime = TimeSpan.FromSeconds((double)await ScalarAsync<decimal>(db.ConnectionString, "SELECT extract(epoch FROM now() - pg_postmaster_start_time())"));
        back.Late!.Value.ShouldBeLessThanOrEqualTo(uptime);
    }

    [Fact]
    public async Task HIS_I_011_Timescale_retention_policy_is_applied_and_drops_old_chunks()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_011_Timescale_retention_policy_is_applied_and_drops_old_chunks), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        var oldRow = EventRow(now.AddDays(-400));
        var recentRow = EventRow(now.AddDays(-1));
        (await store.WriteEventsAsync([oldRow, recentRow], Ct)).ShouldBe(2);

        var result = await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(7) }, now, _noArchive, Ct);
        result.ChunksDropped.ShouldContainKeyAndValue("events", 1);
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.events")).ShouldBe(1);

        // The limit is as before: from now on the job of the policy drops.
        (await store.WriteEventsAsync([EventRow(now.AddDays(-300))], Ct)).ShouldBe(1);
        result = await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(7) }, now, _noArchive, Ct);
        result.ChunksDropped.ShouldContainKeyAndValue("events", 0);
        await RunJobAsync(db.ConnectionString, "events", "%retention%");

        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.events")).ShouldBe(1);
        (await ScalarAsync<long>(db.ConnectionString, $"SELECT count(*) FROM wp_history.events WHERE id = '{recentRow.Id}'")).ShouldBe(1);
    }

    [Fact]
    public async Task HIS_I_052_A_shorter_retention_takes_effect_without_a_background_worker()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync("his_i_052", Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();

        // As on a server whose workers are all busy: no job of this database starts.
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);
        static Dictionary<string, TimeSpan> Limits(int events) => new() { ["events"] = TimeSpan.FromDays(events), ["alarms"] = TimeSpan.FromDays(1095), [HistoryAggregates.EventsHourly] = TimeSpan.FromDays(1095) };
        await store.ApplyRetentionAsync(Limits(365), now, _noArchive, Ct);
        (await store.WriteEventsAsync([EventRow(now.AddDays(-200)), EventRow(now.AddDays(-20)), EventRow(now.AddDays(-1))], Ct)).ShouldBe(3);

        (await store.ApplyRetentionAsync(Limits(100), now, _noArchive, Ct)).ChunksDropped["events"].ShouldBe(1);
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.events")).ShouldBe(2);

        // What cannot be dropped now does not keep the new limit from being set: its job tries again, and reports.
        await ExecuteSqlAsync(db.ConnectionString, """
            DO $$ BEGIN EXECUTE format('CREATE VIEW public.pin AS SELECT * FROM %s', (SELECT c FROM show_chunks('wp_history.events', older_than => INTERVAL '7 days') c LIMIT 1)); END $$
            """);
        (await store.ApplyRetentionAsync(Limits(7), now, _noArchive, Ct)).ChunksDropped["events"].ShouldBe(0);
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.events")).ShouldBe(2);
        (await ScalarAsync<bool>(db.ConnectionString, """
            SELECT (config->>'drop_after')::interval = INTERVAL '7 days' FROM timescaledb_information.jobs WHERE hypertable_name = 'events' AND proc_name = 'policy_retention'
            """)).ShouldBeTrue();
    }

    [Fact]
    public async Task HIS_I_012_Partition_drop_without_TimescaleDB()
    {
        await postgres.StartAsync(Ct);
        var plain = "t_plain_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(postgres.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{plain}\" TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var cs = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = plain }.ConnectionString;
        _owned.Add(new DropDatabase(postgres.AdminConnectionString, plain, cs));
        var storage = new StorageNode(cs);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);

        // A partition from 10 months ago, as if the node had been running that long, with one row in it.
        var oldMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-10);
        var oldName = $"events_p{oldMonth:yyyyMM}";
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync(Ct);
            await using var create = new NpgsqlCommand(
                $"CREATE TABLE wp_history.{oldName} PARTITION OF wp_history.events FOR VALUES FROM ('{oldMonth:yyyy-MM-dd} 00:00:00+00') TO ('{oldMonth.AddMonths(1):yyyy-MM-dd} 00:00:00+00')",
                connection);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var oldRow = EventRow(new DateTimeOffset(oldMonth.AddDays(5), TimeSpan.Zero));
        (await store.WriteEventsAsync([oldRow], Ct)).ShouldBe(1);
        (await ScalarAsync<long>(cs, $"SELECT count(*) FROM wp_history.{oldName}")).ShouldBe(1);

        var result = await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(30) }, now, _noArchive, Ct);
        result.ChunksDropped["events"].ShouldBeGreaterThanOrEqualTo(1);
        (await ScalarAsync<int>(cs, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'wp_history' AND table_name = '{oldName}'")).ShouldBe(0);

        // The current month's partition (just topped up by the same call) is kept and still writable.
        (await store.WriteEventsAsync([EventRow(now)], Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task HIS_I_065_An_event_is_found_by_its_id_also_in_a_compressed_chunk()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_065_An_event_is_found_by_its_id_also_in_a_compressed_chunk), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        var rows = new[] { EventRow(now), EventRow(now.AddHours(-1)), EventRow(now.AddDays(-20)), EventRow(now.AddDays(-20).AddMinutes(1)) };
        (await store.WriteEventsAsync(rows, Ct)).ShouldBe(4);
        await store.ApplyCompressionAsync(Ct);
        await RunJobAsync(db.ConnectionString, "events", "%compress%");
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'events' AND is_compressed")).ShouldBeGreaterThanOrEqualTo(1);
        var queries = new Watchpoint.History.Internal.Queries.HistoryQueries(store, new NoTagKeys(), new HistorySettings());
        var (from, to) = (now.AddDays(-30), now.AddMinutes(1));

        foreach (var row in rows)
        {
            var found = (await queries.QueryEventsAsync(new EventQuery(from, to, Id: row.Id), new PageRequest(), Ct)).ShouldBeSuccess();
            found.Items.ShouldHaveSingleItem().Id.ShouldBe(row.Id);
        }

        (await queries.QueryEventsAsync(new EventQuery(from, to, Id: Guid.NewGuid()), new PageRequest(), Ct)).ShouldBeSuccess().Items.ShouldBeEmpty();
        (await queries.QueryEventsAsync(new EventQuery(from.AddDays(-2), to, Id: rows[0].Id), new PageRequest(), Ct)).IsSuccess.ShouldBeFalse("the limit of the range holds for every query");
    }

    [Fact]
    public async Task HIS_I_013_Compression_is_applied_and_queries_stay_correct_on_a_compressed_chunk()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_013_Compression_is_applied_and_queries_stay_correct_on_a_compressed_chunk), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        var old = now.AddDays(-10);
        var rows = Enumerable.Range(0, 5).Select(i => EventRow(old.AddMinutes(i), kind: "door.forced")).ToList();
        (await store.WriteEventsAsync(rows, Ct)).ShouldBe(5);

        await store.ApplyCompressionAsync(Ct);
        await RunJobAsync(db.ConnectionString, "events", "%compress%");
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'events' AND is_compressed")).ShouldBeGreaterThanOrEqualTo(1);

        var queries = new Watchpoint.History.Internal.Queries.HistoryQueries(store, new NoTagKeys(), new HistorySettings());
        var page = (await queries.QueryEventsAsync(new EventQuery(old.AddMinutes(-1), old.AddMinutes(10)), new PageRequest(10), Ct)).ShouldBeSuccess();
        page.Items.Count.ShouldBe(5);
    }

    [Fact]
    public async Task HIS_I_014_An_alarm_update_on_a_compressed_chunk_merges_correctly()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_014_An_alarm_update_on_a_compressed_chunk_merges_correctly), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        var raised = now.AddDays(-45);
        var id = Guid.CreateVersion7();
        var source = Guid.CreateVersion7();
        (await store.WriteAlarmsAsync([AlarmRow(raised, id, 1, 0, 3, 1, raised, source)], [], Ct)).ShouldBe(1);

        await store.ApplyCompressionAsync(Ct);
        await RunJobAsync(db.ConnectionString, "alarms", "%compress%");
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'alarms' AND is_compressed")).ShouldBeGreaterThanOrEqualTo(1);

        // An acknowledgement arrives after the chunk is compressed: Timescale decompresses what it needs for the UPDATE.
        var ack = raised.AddMinutes(5);
        (await store.WriteAlarmsAsync([AlarmRow(raised, id, 2, 1, 3, 1, raised, source, ack)], [], Ct)).ShouldBe(1);

        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_history.alarms")).ShouldBe(1);
        (await ScalarAsync<int>(db.ConnectionString, $"SELECT state FROM wp_history.alarms WHERE id = '{id}'")).ShouldBe(1);
    }

    [Fact]
    public async Task HIS_I_015_Continuous_aggregates_refresh_and_match_raw_computations()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_015_Continuous_aggregates_refresh_and_match_raw_computations), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(now, Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);
        var location = Guid.CreateVersion7();
        var start = now.AddHours(-6);
        var rows = Enumerable.Range(0, 30)
            .Select(i => EventRow(start.AddMinutes(i * 10), location: location, kind: i % 2 == 0 ? "door.forced" : "door.held"))
            .ToList();
        (await store.WriteEventsAsync(rows, Ct)).ShouldBe(30);

        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var refresh = new NpgsqlCommand("CALL refresh_continuous_aggregate('wp_history.events_hourly', NULL, NULL)", connection);
            await refresh.ExecuteNonQueryAsync(Ct);
        }

        var expected = await PairsAsync(
            db.ConnectionString,
            "SELECT kind, count(*)::text FROM wp_history.events WHERE location_id IS NOT NULL GROUP BY 1 ORDER BY 1");
        var actual = await PairsAsync(
            db.ConnectionString,
            "SELECT kind, sum(count)::text FROM wp_history.events_hourly GROUP BY 1 ORDER BY 1");
        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task HIS_I_016_Fallback_aggregates_without_TimescaleDB_match_raw_computations()
    {
        await postgres.StartAsync(Ct);
        var plain = "t_plain_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = new NpgsqlConnection(postgres.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{plain}\" TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var cs = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = plain }.ConnectionString;
        _owned.Add(new DropDatabase(postgres.AdminConnectionString, plain, cs));
        var storage = new StorageNode(cs);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);

        var device = Guid.CreateVersion7();
        var start = now.AddHours(-2);
        var propertyRows = Enumerable.Range(0, 20)
            .Select(i => new HistoryPropertyRow(start.AddMinutes(i * 5), device, "temperature.value", 10m + i, null, null, null, 0, null, Guid.CreateVersion7()))
            .ToList();
        (await store.WritePropertyChangesAsync(propertyRows, Ct)).ShouldBe(propertyRows.Count);

        var alarmRaised = now.AddHours(-2);
        var alarmId = Guid.CreateVersion7();
        (await store.WriteAlarmsAsync([AlarmRow(alarmRaised, alarmId, 1, 2, 3, 1, alarmRaised, device, ack: alarmRaised.AddMinutes(2))], [], Ct)).ShouldBe(1);

        var written = await store.RefreshAggregatesAsync(now, Ct);
        written[HistoryAggregates.PropertyHourly].ShouldBeGreaterThan(0);
        written[HistoryAggregates.AlarmsDaily].ShouldBeGreaterThan(0);

        var expectedProperty = await PairsAsync(
            cs, $"SELECT date_bin('1 hour', time, TIMESTAMPTZ '2000-01-01')::text, count(*)::text FROM wp_history.property_changes WHERE device_id = '{device}' GROUP BY 1 ORDER BY 1");
        var actualProperty = await PairsAsync(cs, $"SELECT bucket::text, count::text FROM wp_history.property_hourly WHERE device_id = '{device}' ORDER BY bucket");
        actualProperty.ShouldBe(expectedProperty);

        (await ScalarAsync<long>(cs, $"SELECT raised_count FROM wp_history.alarms_daily WHERE rule_key = 'door.forced' AND priority_final = 3")).ShouldBe(1);
        (await ScalarAsync<long>(cs, $"SELECT acknowledged_count FROM wp_history.alarms_daily WHERE rule_key = 'door.forced' AND priority_final = 3")).ShouldBe(1);
    }

    [Fact]
    public async Task HIS_I_017_Counts_API_reads_a_one_year_range_from_the_aggregates()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_017_Counts_API_reads_a_one_year_range_from_the_aggregates), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);

        // Seed the aggregates directly (as a refresh job would have produced over a year) so the query path is tested
        // independent of how long a real refresh over a year of raw data would take.
        var start = new DateTimeOffset(now.Year - 1, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var seed = new NpgsqlCommand(
                """
                INSERT INTO wp_history.events_hourly (bucket, location_id, kind, severity, count)
                SELECT @start + g * interval '1 day', NULL, 'door.forced', 5, 3 FROM generate_series(0, 364) g
                """,
                connection);
            seed.Parameters.Add(new NpgsqlParameter("start", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = start.UtcDateTime });
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var request = new HistoryCountRequest(
            "events", start, start.AddDays(365), TimeSpan.FromDays(1), ["kind"], [], HistoryScopeClause.Unrestricted);
        var rows = await store.CountAsync(request, TimeSpan.FromSeconds(5), Ct);
        rows.Count.ShouldBe(365);
        rows.ShouldAllBe(r => r.Count == 3 && r.Group["kind"] == "door.forced");
    }

    [Fact]
    public async Task HIS_I_018_A_retention_change_updates_the_existing_policy()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_018_A_retention_change_updates_the_existing_policy), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        await store.EnsureSchemaAsync(Now(), Ct);

        async Task<int> DropAfterDaysAsync()
        {
            await using var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                "SELECT count(*), max(extract(day from (config->>'drop_after')::interval)) FROM timescaledb_information.jobs WHERE hypertable_name = 'events' AND proc_name LIKE '%retention%'",
                connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            await reader.ReadAsync(Ct);
            reader.GetInt64(0).ShouldBe(1); // never more than one policy job for the table
            return reader.GetInt32(1);
        }

        await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(10) }, Now(), _noArchive, Ct);
        (await DropAfterDaysAsync()).ShouldBe(10);

        await store.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(20) }, Now(), _noArchive, Ct);
        (await DropAfterDaysAsync()).ShouldBe(20);
    }

    [Fact]
    public async Task HIS_I_019_Table_sizes_are_reported()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_019_Table_sizes_are_reported), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        await store.EnsureSchemaAsync(Now(), Ct);
        (await store.WriteEventsAsync(Enumerable.Range(0, 50).Select(i => EventRow(Now().AddMinutes(-i))).ToList(), Ct)).ShouldBe(50);
        var before = await store.GetTableSizesAsync(Ct);
        (await store.WriteEventsAsync(Enumerable.Range(0, 5000).Select(i => EventRow(Now().AddMinutes(-i))).ToList(), Ct)).ShouldBe(5000);

        // The rows are in chunks: the size of the table alone never changes.
        var sizes = await store.GetTableSizesAsync(Ct);
        sizes["events"].ShouldBeGreaterThan(before["events"] + 500_000);
        sizes.ShouldContainKey("alarms");
        sizes.ShouldContainKey("property_changes");
    }

    [Fact]
    public async Task HIS_I_020_A_slow_query_is_cancelled_at_its_statement_timeout()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_020_A_slow_query_is_cancelled_at_its_statement_timeout), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);
        const string Load = """
            INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, origin_type, payload, title_key, title_args)
            SELECT now() - (g % 86400) * interval '1 second', gen_random_uuid(), g, 'door.forced', 0, 0, gen_random_uuid(), 0, 0,
                   jsonb_build_object('note', repeat('x', 200)), 'k', '{}'
            FROM generate_series(1, 100000) g
            """;
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var load = new NpgsqlCommand(Load, connection) { CommandTimeout = 120 };
            await load.ExecuteNonQueryAsync(Ct);
        }

        var filter = new HistoryEventFilter(now.AddDays(-2), now.AddDays(1), null, null, null, null, null, null, null, null, null, null, "x", HistoryScopeClause.Unrestricted, true, null);
        await Should.ThrowAsync<HistoryQueryTimeoutException>(() => store.QueryEventsAsync(filter, 100, TimeSpan.FromMilliseconds(1), Ct));
    }

    [Fact]
    public async Task HIS_I_021_Nodes_applying_retention_together_do_not_collide_and_an_unchanged_policy_keeps_its_job()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_021_Nodes_applying_retention_together_do_not_collide_and_an_unchanged_policy_keeps_its_job), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(Now(), Ct);
        await store.EnsureAggregatesSchemaAsync(Ct);
        string[] tables =
        [
            "events", "alarms", "alarm_timeline", "commands", "property_changes",
            HistoryAggregates.EventsHourly, HistoryAggregates.AlarmsDaily, HistoryAggregates.PropertyHourly,
        ];

        async Task<Dictionary<string, string>> ApplyOnFourNodesAsync(int days)
        {
            var retention = tables.ToDictionary(t => t, _ => TimeSpan.FromDays(days));

            // A pass gives a table up when another node has it for longer than two seconds, and the node does the pass again (HIS §8). Every other failure is a collision.
            async Task ApplyAsync()
            {
                while (true)
                {
                    try
                    {
                        await store.ApplyRetentionAsync(retention, Now(), _noArchive, Ct);
                        return;
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
                    {
                        TestContext.Current.TestOutputHelper?.WriteLine("A node waited two seconds for another one and applies again.");
                    }
                }
            }

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ApplyAsync()));
            (await ScalarAsync<int>(
                db.ConnectionString,
                $"SELECT count(*) FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND (config->>'drop_after')::interval = INTERVAL '{days} days'")).ShouldBe(tables.Length);
            return await PairsAsync(db.ConnectionString, "SELECT hypertable_name::text, job_id::text FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention'");
        }

        var first = await ApplyOnFourNodesAsync(40);
        first.Keys.ShouldBe(tables, ignoreOrder: true);

        // A replaced job would stop a run in progress and lose its statistics.
        (await ApplyOnFourNodesAsync(40)).ShouldBe(first, ignoreOrder: true);

        var changed = await ApplyOnFourNodesAsync(50);
        changed.Keys.ShouldBe(tables, ignoreOrder: true);
    }

    [Fact]
    public async Task HIS_I_022_A_node_start_does_not_wait_for_a_running_compression_job()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_022_A_node_start_does_not_wait_for_a_running_compression_job), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        await StopSchedulerAsync(db.ConnectionString);
        await store.EnsureSchemaAsync(Now(), Ct);
        await Task.WhenAll(store.ApplyCompressionAsync(Ct), store.ApplyCompressionAsync(Ct));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        await using var job = new NpgsqlConnection(db.ConnectionString);
        await job.OpenAsync(Ct);

        // The lock a compression job holds on the table while it works through the chunks.
        async Task<NpgsqlTransaction> RunningJobAsync()
        {
            var transaction = await job.BeginTransactionAsync(Ct);
            await using var hold = new NpgsqlCommand("LOCK TABLE wp_history.events IN ACCESS SHARE MODE", job, transaction);
            await hold.ExecuteNonQueryAsync(Ct);
            return transaction;
        }

        async Task<Dictionary<string, string>> SegmentByAsync() => await PairsAsync(
            db.ConnectionString,
            "SELECT hypertable_name::text, attname::text FROM timescaledb_information.compression_settings WHERE hypertable_schema = 'wp_history' AND segmentby_column_index = 1");

        var expected = HistoryCompression.Tables.ToDictionary(t => t.Table, t => t.SegmentBy);
        await using (await RunningJobAsync())
        {
            await store.ApplyCompressionAsync(limit.Token);
        }

        (await SegmentByAsync()).ShouldBe(expected, ignoreOrder: true);

        // An upgrade that changes the parameters: the busy table is left for the retry, the free one is done, and recording goes on.
        foreach (var table in new[] { "events", "commands" })
        {
            await using var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var alter = new NpgsqlCommand($"ALTER TABLE wp_history.{table} SET (timescaledb.compress, timescaledb.compress_segmentby = '', timescaledb.compress_orderby = 'time DESC')", connection);
            await alter.ExecuteNonQueryAsync(Ct);
        }

        await using (await RunningJobAsync())
        {
            var pass = store.ApplyCompressionAsync(limit.Token);
            (await store.WriteEventsAsync([EventRow(Now())], limit.Token)).ShouldBe(1);
            (await Should.ThrowAsync<PostgresException>(pass)).SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            var settings = await SegmentByAsync();
            settings.ShouldNotContainKey("events");
            settings["commands"].ShouldBe(expected["commands"]);
        }

        await store.ApplyCompressionAsync(limit.Token);
        (await SegmentByAsync()).ShouldBe(expected, ignoreOrder: true);
        (await ScalarAsync<int>(db.ConnectionString, "SELECT count(*) FROM timescaledb_information.jobs WHERE proc_name = 'policy_compression'")).ShouldBe(HistoryCompression.Tables.Count);
    }

    [Fact]
    public async Task HIS_I_023_A_node_starting_with_changed_compression_parameters_records_while_a_compression_job_runs()
    {
        const string SegmentBy = "SELECT count(*) FROM timescaledb_information.compression_settings WHERE hypertable_name = 'events' AND attname = 'entity_id' AND segmentby_column_index = 1";

        // The pass is repeated with a back-off that doubles while the job runs: on a slow machine the next one could come after the end of the wait below.
        var node = await StartAsync(nameof(HIS_I_023_A_node_starting_with_changed_compression_parameters_records_while_a_compression_job_runs),
            new HistorySettings { RetryDelayMax = TimeSpan.FromSeconds(1) });
        await StopSchedulerAsync(node.Database.ConnectionString);
        await node.Store.EnsureSchemaAsync(Now(), Ct);
        await node.ExecuteAsync("ALTER TABLE wp_history.events SET (timescaledb.compress, timescaledb.compress_segmentby = '', timescaledb.compress_orderby = 'time DESC')", Ct);

        await using var job = new NpgsqlConnection(node.Database.ConnectionString);
        await job.OpenAsync(Ct);
        await using (var running = await job.BeginTransactionAsync(Ct))
        {
            await using var hold = new NpgsqlCommand("LOCK TABLE wp_history.events IN ACCESS SHARE MODE", job, running);
            await hold.ExecuteNonQueryAsync(Ct);

            await node.StartServiceAsync(ct: Ct);
            await node.Pipeline.Writer.AppendAsync([Envelope(node, "event", Forced(1), node.AddDevice(1))], Ct);
            (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events WHERE kind = 'doorPosition.forced'", 1, Wait, Ct)).ShouldBe(1);
            (await node.CountAsync(SegmentBy, Ct)).ShouldBe(0, "the job still holds the table");
        }

        (await node.WaitForCountAsync(SegmentBy, 1, Wait, Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task HIS_I_024_A_node_starts_and_records_while_another_node_holds_the_policy_locks()
    {
        const string Policies = "SELECT count(*) FROM timescaledb_information.jobs WHERE proc_name IN ('policy_compression', 'policy_retention')";
        var node = await StartAsync(nameof(HIS_I_024_A_node_starts_and_records_while_another_node_holds_the_policy_locks));
        await StopSchedulerAsync(node.Database.ConnectionString);

        await using var other = new NpgsqlConnection(node.Database.ConnectionString);
        await other.OpenAsync(Ct);
        await using (var pass = await other.BeginTransactionAsync(Ct))
        {
            await using var hold = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtext('wp_history_compression')), pg_advisory_xact_lock(hashtext('wp_history_retention'))", other, pass);
            await hold.ExecuteNonQueryAsync(Ct);

            await node.StartServiceAsync(ct: Ct);
            await node.Pipeline.Writer.AppendAsync([Envelope(node, "event", Forced(1), node.AddDevice(1))], Ct);

            // Five tables, 2 s each, before the writers start.
            (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.events WHERE kind = 'doorPosition.forced'", 1, Wait * 3, Ct)).ShouldBe(1);
            (await node.CountAsync(Policies, Ct)).ShouldBe(0, "the other node still holds the locks");
        }

        // Compression of five tables, retention of these and of three aggregates.
        (await node.WaitForCountAsync(Policies, 13, Wait * 3, Ct)).ShouldBe(13);
    }

    /// <summary>
    /// The filter of a viewer of 10,000 devices is applied by the database, in one query. The worst case is a viewer whose devices have no
    /// row: the whole range is read. The times go to the test output.
    /// </summary>
    [Fact]
    public async Task HIS_I_027_Rights_over_10000_devices_are_applied_by_the_database()
    {
        await postgres.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_027_Rights_over_10000_devices_are_applied_by_the_database), Ct);
        _owned.Add(db);
        var storage = new StorageNode(db.ConnectionString);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = Now();
        await store.EnsureSchemaAsync(now, Ct);

        // 100,000 alarms and as many commands in 30 days, on devices 1 to 10,000; every tenth alarm is a system alarm; rules 1 and 2.
        static string Uuid(string n) => $"('00000000-0000-7000-8000-' || lpad(({n})::text, 12, '0'))::uuid";
        static Guid Id(int n) => Guid.Parse($"00000000-0000-7000-8000-{n:D12}");
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var seed = new NpgsqlCommand($"""
                INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_id, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level)
                SELECT @now - n * interval '25 seconds', gen_random_uuid(), {Uuid("1 + n % 2")}, 'r', 1, CASE WHEN n % 10 = 0 THEN NULL ELSE {Uuid("1 + n % 10000")} END,
                       4, 300, CASE WHEN n % 4 = 0 THEN 100 ELSE 300 END, 1, @now, 0
                FROM generate_series(1, 100000) n;
                INSERT INTO wp_history.commands (time, id, device_id, path, arguments, issuer, risk, priority, state, attempt)
                SELECT @now - n * interval '25 seconds', gen_random_uuid(), {Uuid("1 + n % 10000")}, 'openable.open', '{"{}"}', '{"{}"}', 0, 2, 5, 1 FROM generate_series(1, 100000) n;
                ANALYZE wp_history.alarms; ANALYZE wp_history.commands;
                """, connection) { CommandTimeout = 120 };
            seed.Parameters.AddWithValue("now", now.UtcDateTime);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var queries = new HistoryQueries(store, new NoTagKeys(), HistoryNode.FastSettings);
        HistoryScope Devices(int first, bool system = false) => new(null, [.. Enumerable.Range(first, 10_000).Select(n => DeviceId.From(Id(n)))], system);
        var alarms = new AlarmHistoryQuery(now.AddDays(-30), now);
        var commands = new CommandHistoryQuery(now.AddDays(-30), now);

        async Task<T> TimedAsync<T>(string what, Func<Task<T>> run)
        {
            var watch = Stopwatch.StartNew();
            var result = await run();
            TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {watch.ElapsedMilliseconds} ms");
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), what);
            return result;
        }

        async Task<IReadOnlyList<AlarmHistoryRow>> AlarmsAsync(string what, AlarmHistoryQuery query) =>
            (await TimedAsync(what, () => queries.QueryAlarmsAsync(query, new PageRequest(1000), Ct))).ShouldBeSuccess().Items;

        // Visible devices with alarms: a full page, no system alarm; with the right to them, they are there too.
        var seen = await AlarmsAsync("alarms, all devices visible", alarms with { Scope = Devices(1) });
        seen.Count.ShouldBe(1000);
        seen.ShouldAllBe(a => a.SourceId != null);
        (await AlarmsAsync("alarms, and system alarms", alarms with { Scope = Devices(1, system: true) })).ShouldContain(a => a.SourceId == null);
        (await AlarmsAsync("alarms, no device visible, system alarms only", alarms with { Scope = new HistoryScope(null, [], true) })).ShouldAllBe(a => a.SourceId == null);

        // Rules and priorities.
        (await AlarmsAsync("alarms, one rule visible", alarms with { Scope = Devices(1), VisibleRules = [Id(1)] })).Select(a => a.RuleId).Distinct().ShouldBe([Id(1)]);
        (await AlarmsAsync("alarms, one rule hidden", alarms with { HiddenRules = [Id(1)] })).Select(a => a.RuleId).Distinct().ShouldBe([Id(2)]);
        (await AlarmsAsync("alarms, urgent only", alarms with { MaxPriority = 100 })).ShouldAllBe(a => a.FinalPriority == 100);

        // One alarm by its id and time, and not for those who may not see it.
        var one = seen[0];
        var single = new AlarmHistoryQuery(one.RaisedAt, one.RaisedAt.AddMilliseconds(1), Id: AlarmId.From(one.Id));
        (await AlarmsAsync("one alarm", single with { Scope = Devices(1) })).ShouldHaveSingleItem().Id.ShouldBe(one.Id);
        (await AlarmsAsync("one alarm, hidden", single with { Scope = Devices(20_000) })).ShouldBeEmpty();

        // The worst case: 10,000 visible devices, none of which has a row.
        (await AlarmsAsync("alarms, devices without any", alarms with { Scope = Devices(20_000) })).ShouldBeEmpty();
        (await TimedAsync("commands, all devices visible", () => queries.QueryCommandsAsync(commands with { Scope = Devices(1) }, new PageRequest(100), Ct))).ShouldBeSuccess().Items.Count.ShouldBe(100);
        (await TimedAsync("commands, devices without any", () => queries.QueryCommandsAsync(commands with { Scope = Devices(20_000) }, new PageRequest(100), Ct))).ShouldBeSuccess().Items.ShouldBeEmpty();

        // The caller's own commands are visible outside the scope.
        var user = UserId.New();
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var own = new NpgsqlCommand("UPDATE wp_history.commands SET issuer_user = @user WHERE device_id = @device", connection);
            own.Parameters.AddWithValue("user", user.Value);
            own.Parameters.AddWithValue("device", Id(7));
            await own.ExecuteNonQueryAsync(Ct);
        }

        var mine = (await TimedAsync("commands, devices without any, and the caller's own",
            () => queries.QueryCommandsAsync(commands with { Scope = Devices(20_000), OwnUser = user }, new PageRequest(100), Ct))).ShouldBeSuccess().Items;
        mine.Count.ShouldBe(10);
        mine.Select(c => c.DeviceId).Distinct().ShouldBe([Id(7)]);
        (await queries.QueryCommandsAsync(commands with { Scope = new HistoryScope(null, []), OwnUser = user }, new PageRequest(100), Ct)).ShouldBeSuccess().Items.Count.ShouldBe(10);
    }
}
