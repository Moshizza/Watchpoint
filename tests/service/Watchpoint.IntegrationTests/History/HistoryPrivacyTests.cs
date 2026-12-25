using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Retention;
using Watchpoint.IntegrationTests.Notifications;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>The privacy purge on real PostgreSQL, with and without TimescaleDB (spec HIS §12, T5.02).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class HistoryPrivacyTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private const string Name = "Ann Example";
    private const string Holder = "holder-4711";
    private const string Card = "card-0815";

    private const string Payload =
        """{"holderRef":{"k":"str","v":"holder-4711"},"credentialRef":{"k":"str","v":"card-0815"},"direction":{"k":"enum","v":"in"}}""";

    private readonly List<IAsyncDisposable> _owned = [];
    private readonly MemoryVault _vault = new();
    private readonly Audit _audit = new();
    private readonly ServiceProvider _model = new ServiceCollection().AddLogging().AddWatchpointModel()
        .AddWatchpointStorage(new ConfigurationBuilder().Build(), isDevelopment: true).BuildServiceProvider();
    private string _db = "";
    private IHistoryStore _store = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset PeopleDay => Today.AddDays(-40).AddHours(9);

    private static DateTimeOffset Today => new(TimeProvider.System.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }

        await _model.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_028_A_purge_removes_names_and_replaces_references_everywhere_and_keeps_the_rest(bool timescale)
    {
        await StartAsync(timescale);
        var old = Today.AddDays(-100).AddHours(9);
        var door = Guid.CreateVersion7();
        var clear = Payload[..^1] + ""","holderName":{"k":"str","v":"Ann Example"}}""";

        // In order: as written today, as written for an unknown device before, a system event, nothing personal.
        await _store.WriteEventsAsync(
            [
                Event(old, door, "accessEvents.granted", Payload, """{"holderName":{"k":"str","v":"Ann Example"}}""", [Holder, Card]),
                Event(old.AddMinutes(1), null, "accessEvents.granted", clear, null, [Holder, Card]),
                Event(old.AddMinutes(2), null, "identity.accountLocked", """{"n":{"k":"int","v":1}}""", """{"userName":{"k":"str","v":"Ann Example"}}""", null),
                Event(old.AddMinutes(3), door, "doorPosition.forced", """{"holderName":{"k":"str","v":"a field of another event"}}""", null, null),
                Event(Today.AddDays(-20), door, "accessEvents.granted", Payload, """{"holderName":{"k":"str","v":"Ann Example"}}""", [Holder, Card]),
            ],
            Ct);
        await _store.WriteAlarmsAsync(
            [],
            [
                new HistoryAlarmTimelineRow(old, Guid.CreateVersion7(), Guid.CreateVersion7(), "alarm.raised", null, null, null,
                    """{"state":"active","priority":1,"count":1,"detail":{"titleArg.holderName":"Ann Example","titleArg.holderRef":"holder-4711","titleArg.door":"Main","rule":"r1"}}"""),
                new HistoryAlarmTimelineRow(old, Guid.CreateVersion7(), Guid.CreateVersion7(), "alarm.closed", null, null, null, """{"state":"closed","priority":1,"count":1,"detail":null}"""),
            ],
            Ct);
        await _store.WritePropertyChangesAsync(
            [
                Property(old, door, "accessEvents.lastAccess", """{"k":"obj","v":{"holderName":"Ann Example","holderRef":"holder-4711","result":"granted"}}"""),
                Property(old, door, "t.object", """{"k":"obj","v":{"holderName":"a door"}}"""),
                Property(old, door, "t.list", """{"k":"list","v":[1]}"""),
            ],
            Ct);
        if (timescale)
        {
            await ExecuteAsync("SELECT compress_chunk(c) FROM show_chunks('wp_history.events', older_than => INTERVAL '30 days') c");
            await ExecuteAsync("SELECT compress_chunk(c) FROM show_chunks('wp_history.property_changes') c");
        }

        var purger = Purger();
        var preview = await purger.PreviewPurgeAsync(Ct);
        preview.Rows.ShouldBe(new Dictionary<string, long> { ["events"] = 3, ["alarm_timeline"] = 1, ["property_changes"] = 1 }, ignoreOrder: true);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.personal_fields")).ShouldBe(0);

        (await purger.TickAsync(Ct)).ShouldBeTrue();

        // Nothing of the person is left in an old row; the young one still has it all.
        foreach (var table in new[] { "events", "alarm_timeline", "property_changes" })
        {
            (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.{table} t WHERE time < now() - INTERVAL '90 days' AND t::text ~ '{Name}|{Holder}|{Card}'")).ShouldBe(0, table);
        }

        (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.events t WHERE time > now() - INTERVAL '90 days' AND personal IS NOT NULL AND t::text ~ '{Holder}'")).ShouldBe(1);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events")).ShouldBe(5);

        // The same person is still one person, over the tables too.
        var pseudonym = await ScalarAsync<string>("SELECT DISTINCT payload->'holderRef'->>'v' FROM wp_history.events WHERE time < now() - INTERVAL '90 days' AND payload ? 'holderRef'");
        pseudonym.ShouldMatch("^pseudonym:[0-9a-f]{16}$");
        (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.events WHERE '{pseudonym}' = ANY(person_refs) AND cardinality(person_refs) = 2 AND title_args->'holderRef'->>'v' = '{pseudonym}'")).ShouldBe(2);
        (await ScalarAsync<string>("SELECT v_json->'v'->>'holderRef' FROM wp_history.property_changes WHERE path = 'accessEvents.lastAccess'")).ShouldBe(pseudonym);

        // What is not personal stays.
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE payload->'direction'->>'v' = 'in' AND time < now() - INTERVAL '90 days'")).ShouldBe(2);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE payload->'holderName'->>'v' = 'a field of another event'")).ShouldBe(1);
        (await ScalarAsync<string>("SELECT body->>'detail' FROM wp_history.alarm_timeline WHERE kind = 'alarm.raised'")).ShouldBe("""{"rule": "r1", "titleArg.door": "Main"}""");
        (await ScalarAsync<string>("SELECT v_json->'v'->>'result' FROM wp_history.property_changes WHERE path = 'accessEvents.lastAccess'")).ShouldBe("granted");
        (await ScalarAsync<string>("SELECT v_json->'v'->>'holderName' FROM wp_history.property_changes WHERE path = 't.object'")).ShouldBe("a door");
        if (timescale)
        {
            (await ScalarAsync<long>("SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name IN ('events', 'property_changes') AND is_compressed")).ShouldBe(2);
            (await ScalarAsync<long>("SELECT count(*) FROM _timescaledb_catalog.chunk WHERE status > 1")).ShouldBe(0, "a chunk is only partly compressed");
        }

        // The key of the finished month is gone, the audit says counts only, and a second pass has nothing to do.
        var month = new DateOnly(old.Year, old.Month, 1);
        _vault.Names.Contains($"history.pseudonyms.{month:yyyy-MM}").ShouldBe(month.AddMonths(1) > DateOnly.FromDateTime(Today.AddDays(-90).DateTime));
        var record = _audit.Records.ShouldHaveSingleItem();
        record.Details!.Value.GetProperty("rows").GetProperty("events").GetInt64().ShouldBe(3);
        record.Details!.Value.GetRawText().ShouldNotContain("pseudonym");
        (await purger.TickAsync(Ct)).ShouldBeTrue();
        _audit.Records.Count.ShouldBe(1);
        (await purger.PreviewPurgeAsync(Ct)).Rows.Values.Sum().ShouldBe(0);
    }

    [Fact]
    public async Task HIS_I_029_Events_are_recorded_while_a_large_compressed_day_is_purged()
    {
        await StartAsync(timescale: true);
        const int Rows = 300_000;
        await ExecuteAsync(
            $$$"""
            INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, origin_type, payload, personal, person_refs, title_key, title_args)
            SELECT date_trunc('day', now(), 'UTC') - INTERVAL '100 days' + (g % 86400) * INTERVAL '1 second', gen_random_uuid(), g, 'accessEvents.granted', 0, 0,
                   md5((g % 200)::text)::uuid, 0, 0, p, '{"holderName":{"k":"str","v":"Ann Example"}}', ARRAY['h-' || g % 5000], 'k', p
            FROM generate_series(1, {{{Rows}}}) g, LATERAL (SELECT jsonb_build_object('holderRef', jsonb_build_object('k', 'str', 'v', 'h-' || g % 5000)) p) x
            """);
        await ExecuteAsync("SELECT compress_chunk(c) FROM show_chunks('wp_history.events') c");

        var clock = Stopwatch.StartNew();
        var purge = Task.Run(() => Purger().TickAsync(Ct), Ct);
        List<double> writes = [];
        while (!purge.IsCompleted)
        {
            var started = clock.Elapsed;
            (await _store.WriteEventsAsync([Event(TimeProvider.System.GetUtcNow(), Guid.CreateVersion7(), "accessEvents.granted", Payload, null, [Holder])], Ct)).ShouldBe(1);
            writes.Add((clock.Elapsed - started).TotalMilliseconds);
        }

        (await purge).ShouldBeTrue();
        var took = clock.Elapsed;
        TestContext.Current.SendDiagnosticMessage(string.Create(
            CultureInfo.InvariantCulture, $"purge of {Rows} rows {took.TotalSeconds:F1} s, {writes.Count} writes meanwhile, slowest {writes.Max():F0} ms"));

        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE personal IS NOT NULL")).ShouldBe(0);
        (await ScalarAsync<long>("SELECT count(DISTINCT payload->'holderRef'->>'v') FROM wp_history.events WHERE time < now() - INTERVAL '90 days'")).ShouldBe(5000);
        writes.Count.ShouldBeGreaterThan(5);

        // A write that waited for the purge would take about as long as it.
        writes.Max().ShouldBeLessThan(took.TotalMilliseconds / 2);
    }

    [Fact]
    public async Task HIS_I_030_A_purge_cut_in_the_middle_of_a_day_leaves_it_whole_and_the_next_one_finishes_it()
    {
        await StartAsync(timescale: true);
        var old = Today.AddDays(-100).AddHours(9);
        await _store.WriteEventsAsync([.. Enumerable.Range(0, 20).Select(i => Event(old.AddMinutes(i), Guid.CreateVersion7(), "accessEvents.granted", Payload, """{"holderName":{"k":"str","v":"Ann Example"}}""", [Holder, Card]))], Ct);
        await ExecuteAsync("SELECT compress_chunk(c) FROM show_chunks('wp_history.events') c");
        var before = DateOnly.FromDateTime(Today.AddDays(-90).DateTime);

        await using (var session = (await _store.Privacy.TryBeginPurgeAsync(Ct)).ShouldNotBeNull())
        {
            // Another node has to wait for its turn.
            (await _store.Privacy.TryBeginPurgeAsync(Ct)).ShouldBeNull();
            var day = (await session.PlanAsync(before, new Dictionary<string, DateOnly>(), Ct)).Days[0];
            await Should.ThrowAsync<Exception>(() => session.PurgeDayAsync(
                day,
                async (references, ct) =>
                {
                    // The connection of the purge is the one that holds its lock.
                    await ExecuteAsync("SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
                    return references.ToDictionary(r => r, _ => "pseudonym:0000000000000000");
                },
                Ct));
        }

        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE personal IS NOT NULL AND payload->'holderRef'->>'v' = 'holder-4711'")).ShouldBe(20);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.purged_days")).ShouldBe(0);

        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE personal IS NULL AND payload->'holderRef'->>'v' LIKE 'pseudonym:%'")).ShouldBe(20);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_031_Rows_that_come_late_for_a_purged_day_are_purged_too(bool timescale)
    {
        await StartAsync(timescale);
        var old = Today.AddDays(-100).AddHours(9);
        const string Personal = """{"holderName":{"k":"str","v":"Ann Example"}}""";
        const string Left = "SELECT count(*) FROM wp_history.events WHERE personal IS NOT NULL";
        await _store.WriteEventsAsync([Event(old, null, "accessEvents.granted", Payload, Personal, [Holder])], Ct);
        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>(Left)).ShouldBe(0);

        // One for the purged day, one before all rows known until now.
        await _store.WriteEventsAsync(
            [
                Event(old.AddMinutes(1), null, "accessEvents.granted", Payload, Personal, [Holder]),
                Event(old.AddDays(-30), null, "accessEvents.granted", Payload, Personal, [Holder]),
            ],
            Ct);
        (await ScalarAsync<long>(Left)).ShouldBe(2);
        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>(Left)).ShouldBe(0);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.late_days")).ShouldBe(0);

        // Rows of now leave no note.
        await _store.WriteEventsAsync([Event(TimeProvider.System.GetUtcNow(), null, "accessEvents.granted", Payload, Personal, [Holder])], Ct);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.late_days")).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_032_An_erase_removes_one_person_from_young_and_old_rows_and_nobody_else(bool timescale)
    {
        await StartAsync(timescale);
        var now = TimeProvider.System.GetUtcNow();
        await WritePeopleAsync(now);
        if (timescale)
        {
            await ExecuteAsync("SELECT compress_chunk(c) FROM unnest(ARRAY['events', 'property_changes', 'alarm_timeline']) t, show_chunks('wp_history.' || t, older_than => INTERVAL '10 days') c");
        }

        var privacy = Privacy();
        var found = await privacy.FindSubjectAsync(Holder, Ct);
        found.Rows.ShouldBe(new Dictionary<string, long> { ["events"] = 3, ["alarm_timeline"] = 1, ["property_changes"] = 1 }, ignoreOrder: true);
        found.AlarmTitlesByName.ShouldBe(1);
        found.RelatedReferences.ShouldBe([Card]);
        found.First.ShouldBe(PeopleDay);
        found.Last!.Value.ShouldBe(now, TimeSpan.FromMilliseconds(1));
        found.Sample.Count.ShouldBe(3);
        found.Sample[0].Time.ShouldBe(now, TimeSpan.FromMilliseconds(1));
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.personal_fields")).ShouldBe(0, "a search leaves something behind");

        var rows = new List<HistorySubjectRow>();
        await foreach (var row in privacy.ReadSubjectAsync(Holder, Ct))
        {
            rows.Add(row);
        }

        rows.Select(r => r.Table).ShouldBe(["events", "events", "events", "alarm_timeline", "property_changes"]);
        rows.ShouldAllBe(r => r.Json.Contains(Holder) && !r.Json.Contains("Bob"));
        rows.Count(r => r.Json.Contains(Name)).ShouldBe(4);

        var others = await OthersAsync();
        var erased = await privacy.EraseSubjectAsync(Holder, (_, _) => { }, Ct);

        erased.Rows.ShouldBe(new Dictionary<string, long> { ["events"] = 3, ["alarm_timeline"] = 2, ["property_changes"] = 1 }, ignoreOrder: true);
        foreach (var table in new[] { "events", "alarm_timeline", "property_changes" })
        {
            (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.{table} t WHERE t::text ~ '{Name}|{Holder}|{Card}' AND t::text NOT LIKE '%Bob%'")).ShouldBe(0, table);
        }

        (await OthersAsync()).ShouldBe(others);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE payload->'direction'->>'v' = 'in'")).ShouldBe(4);
        (await ScalarAsync<string>("SELECT string_agg(body->'detail'->>'titleArg.door', ',' ORDER BY time) FROM wp_history.alarm_timeline")).ShouldBe("Main,Main,Main,Main");

        // No key is left to undo it, and nothing is left to find.
        _vault.Names.ShouldBeEmpty();
        (await ScalarAsync<long>("SELECT count(DISTINCT payload->'holderRef'->>'v') FROM wp_history.events WHERE payload->'holderRef'->>'v' LIKE 'pseudonym:%'")).ShouldBeGreaterThan(1);
        (await privacy.FindSubjectAsync(Holder, Ct)).Rows.Values.Sum().ShouldBe(0);
        (await privacy.EraseSubjectAsync(Holder, (_, _) => { }, Ct)).Days.ShouldBe(0);
        if (timescale)
        {
            (await ScalarAsync<long>("SELECT count(*) FROM timescaledb_information.chunks WHERE is_compressed AND hypertable_schema = 'wp_history'")).ShouldBeGreaterThanOrEqualTo(3);
            (await ScalarAsync<long>("SELECT count(*) FROM _timescaledb_catalog.chunk WHERE status > 1")).ShouldBe(0, "a chunk is only partly compressed");
        }

        Task<string> OthersAsync() => ScalarAsync<string>(
            """
            SELECT string_agg(x, '|' ORDER BY x) FROM (
              SELECT t::text AS x FROM wp_history.events t WHERE t::text LIKE '%Bob%' UNION ALL SELECT t::text FROM wp_history.alarm_timeline t WHERE t::text LIKE '%Bob%'
              UNION ALL SELECT t::text FROM wp_history.property_changes t WHERE t::text LIKE '%Bob%') y
            """);
    }

    [Fact]
    public async Task HIS_I_033_An_erase_that_was_cut_is_finished_by_the_next_one_also_beside_a_purge()
    {
        await StartAsync(timescale: true);
        var now = TimeProvider.System.GetUtcNow();
        await WritePeopleAsync(now);

        await using (var cut = await _store.Privacy.BeginEraseAsync(Holder, [], Ct))
        {
            // The titles by name are found through the events: these come last.
            cut.Days.Select(d => d.Table).Distinct().ShouldBe(["alarm_timeline", "property_changes", "events"]);
            await cut.EraseDayAsync(cut.Days[0], (r, _) => ValueTask.FromResult<IReadOnlyDictionary<string, string>>(r.ToDictionary(x => x, _ => "pseudonym:0000000000000000")), Ct);
        }

        // Another transaction is at a day of the purge: the erase waits for that day, not for the purge.
        await using var purge = (await _store.Privacy.TryBeginPurgeAsync(Ct)).ShouldNotBeNull();
        var inDay = new TaskCompletionSource();
        var leave = new TaskCompletionSource();
        var purging = purge.PurgeDayAsync(
            new HistoryPurgeDay("events", DateOnly.FromDateTime(PeopleDay.UtcDateTime)),
            async (references, _) =>
            {
                inDay.SetResult();
                await leave.Task;
                return references.ToDictionary(r => r, _ => "pseudonym:1111111111111111");
            },
            Ct);
        await inDay.Task.WaitAsync(Ct);
        var erasing = Privacy().EraseSubjectAsync(Holder, (_, _) => { }, Ct);
        await Eventually.UntilAsync(
            async () => await ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted") > 0, TestTimeouts.Container, "the erase waits", ct: Ct);
        erasing.IsCompleted.ShouldBeFalse();

        leave.SetResult();
        (await purging).ShouldBe(3);
        await erasing;

        foreach (var table in new[] { "events", "alarm_timeline", "property_changes" })
        {
            (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.{table} t WHERE t::text ~ '{Name}|{Holder}|{Card}' AND t::text NOT LIKE '%Bob%'")).ShouldBe(0, table);
        }
    }

    [Fact]
    public async Task HIS_I_035_A_pass_forgets_the_days_that_retention_has_dropped()
    {
        await StartAsync(timescale: false);
        var old = Today.AddDays(-100).AddHours(9);
        await _store.WriteEventsAsync([Event(old, null, "accessEvents.granted", Payload, null, [Holder]), Event(old.AddDays(2), null, "accessEvents.granted", Payload, null, [Holder])], Ct);
        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.purged_days WHERE table_name = 'events'")).ShouldBe(10);
        await _store.WriteEventsAsync([Event(old.AddMinutes(1), null, "accessEvents.granted", Payload, null, [Holder])], Ct);
        await ExecuteAsync("DELETE FROM wp_history.events WHERE time < now() - INTERVAL '99 days'");

        (await Purger().TickAsync(Ct)).ShouldBeTrue();

        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.purged_days WHERE table_name = 'events'")).ShouldBe(8);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.late_days")).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_043_Records_read_again_do_not_bring_a_purged_or_erased_name_back(bool timescale)
    {
        await StartAsync(timescale);
        var old = Today.AddDays(-100).AddHours(9);
        const string Personal = """{"holderName":{"k":"str","v":"Ann Example"}}""";
        const string Named = "SELECT count(*) FROM wp_history.events WHERE personal IS NOT NULL";
        HistoryEventRow[] rows =
        [
            Event(old, null, "accessEvents.granted", Payload, Personal, [Holder, Card]),
            Event(Today.AddDays(-20), null, "accessEvents.granted", Payload, Personal, [Holder, Card]),
        ];
        await _store.WriteEventsAsync(rows, Ct);
        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        await Privacy().EraseSubjectAsync(Holder, (_, _) => { }, Ct);
        (await ScalarAsync<long>(Named)).ShouldBe(0);

        // A replaced event log makes history read its records again (PIP §5.6): the rows that are there stay as they are.
        await _store.WriteEventsAsync(rows, Ct);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events")).ShouldBe(2);
        (await ScalarAsync<long>(Named)).ShouldBe(0);

        // A row that is gone comes back with what the log holds; its day is noted, and the next purge pass takes it.
        await ExecuteAsync("DELETE FROM wp_history.events WHERE time < now() - INTERVAL '99 days'");
        await _store.WriteEventsAsync(rows, Ct);
        (await Purger().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events")).ShouldBe(2);
        (await ScalarAsync<long>(Named)).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_048_A_row_follows_the_newer_generation_of_the_log_whatever_its_numbers(bool timescale)
    {
        await StartAsync(timescale);
        var at = Today.AddDays(-20).AddHours(9);
        var alarm = new HistoryAlarmRow(at, Guid.CreateVersion7(), 100, Guid.CreateVersion7(), "rule", 1, null, null, null, null, null, null, null,
            (short)AlarmHistoryState.Active, 400, 400, 1, at, null, null, null, null, null, null, null, 0, null, null, null);
        var command = new HistoryCommandRow(at, Guid.CreateVersion7(), 90, null, Guid.CreateVersion7(), null, null, "door.open", "{}", "{}", null, null,
            0, 0, (short)CommandHistoryState.Dispatched, null, null, at, null, null, 1, null, null);
        await _store.WriteAlarmsAsync([alarm], [], Ct);
        await _store.WriteCommandsAsync([command], Ct);
        if (timescale)
        {
            await ExecuteAsync("SELECT compress_chunk(c) FROM unnest(ARRAY['alarms', 'commands']) t, show_chunks('wp_history.' || t) c");
        }

        async Task StatesAreAsync(AlarmHistoryState alarmState, CommandHistoryState commandState, long seq, int generation)
        {
            (await ScalarAsync<int>("SELECT state FROM wp_history.alarms")).ShouldBe((int)alarmState);
            (await ScalarAsync<int>("SELECT state FROM wp_history.commands")).ShouldBe((int)commandState);
            (await ScalarAsync<long>("SELECT seq FROM wp_history.alarms")).ShouldBe(seq);
            (await ScalarAsync<long>("SELECT seq FROM wp_history.commands")).ShouldBe(seq);
            (await ScalarAsync<int>("SELECT generation FROM wp_history.alarms")).ShouldBe(generation);
            (await ScalarAsync<int>("SELECT generation FROM wp_history.commands")).ShouldBe(generation);
        }

        // The log was replaced: both are closed by records with lower numbers. A second time changes nothing.
        var closed = alarm with { Seq = 5, Generation = 1, State = (short)AlarmHistoryState.Closed, ClosedAt = at.AddMinutes(1) };
        var done = command with { Seq = 5, Generation = 1, State = (short)CommandHistoryState.Succeeded, CompletedAt = at.AddMinutes(1) };
        for (var i = 0; i < 2; i++)
        {
            await _store.WriteAlarmsAsync([closed], [], Ct);
            await _store.WriteCommandsAsync([done], Ct);
            await StatesAreAsync(AlarmHistoryState.Closed, CommandHistoryState.Succeeded, 5, 1);
        }

        // A writer that is late with what it read from the old stream never wins.
        await _store.WriteAlarmsAsync([alarm with { Seq = 200 }], [], Ct);
        await _store.WriteCommandsAsync([command with { Seq = 200 }], Ct);
        await StatesAreAsync(AlarmHistoryState.Closed, CommandHistoryState.Succeeded, 5, 1);

        // A database of an older version has no generation: its rows are of generation 0.
        await ExecuteAsync(
            "ALTER TABLE wp_history.alarms DROP COLUMN generation; ALTER TABLE wp_history.commands DROP COLUMN generation; "
            + "ALTER TABLE wp_history.waiting_alarms DROP COLUMN generation; ALTER TABLE wp_history.waiting_commands DROP COLUMN generation");
        await _store.EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
        (await ScalarAsync<int>("SELECT generation FROM wp_history.alarms")).ShouldBe(0);
        await _store.WriteAlarmsAsync([alarm with { Seq = 3, Generation = 1, State = (short)AlarmHistoryState.Resolved }], [], Ct);
        (await ScalarAsync<int>("SELECT state FROM wp_history.alarms")).ShouldBe((int)AlarmHistoryState.Resolved);
    }

    /// <summary>The person of the tests, a namesake and another person, 40 days ago and today.</summary>
    private async Task WritePeopleAsync(DateTimeOffset now)
    {
        const string Personal = """{"holderName":{"k":"str","v":"Ann Example"}}""";
        var door = Guid.CreateVersion7();
        var old = PeopleDay;
        await _store.WriteEventsAsync(
            [
                Event(old, door, "accessEvents.granted", Payload, Personal, [Holder, Card]),
                Event(old.AddSeconds(1), null, "accessEvents.granted", Payload[..^1] + ""","holderName":{"k":"str","v":"Ann Example"}}""", null, [Holder, Card]),
                Event(old.AddSeconds(2), door, "accessEvents.granted", Payload.Replace(Holder, "holder-Bob").Replace(Card, "card-Bob"), """{"holderName":{"k":"str","v":"Bob"}}""", ["holder-Bob", "card-Bob"]),
                Event(now, door, "accessEvents.granted", Payload, Personal, [Holder, Card]),
            ],
            Ct);
        await _store.WriteAlarmsAsync(
            [],
            [
                Title(old, """{"titleArg.holderName":"Ann Example","titleArg.holderRef":"holder-4711","titleArg.door":"Main"}"""),
                Title(old.AddSeconds(1), """{"titleArg.holderName":"Ann Example","titleArg.door":"Main"}"""),
                Title(old.AddSeconds(2), """{"titleArg.holderName":"Bob","titleArg.door":"Main"}"""),

                // The same name, but the title says that it is somebody else.
                Title(old.AddSeconds(3), """{"titleArg.holderName":"Ann Example","titleArg.holderRef":"holder-Bob-Ann","titleArg.door":"Main"}"""),
            ],
            Ct);
        await _store.WritePropertyChangesAsync(
            [
                Property(old, door, "accessEvents.lastAccess", """{"k":"obj","v":{"holderRef":"holder-4711","result":"granted"}}"""),
                Property(old, door, "accessEvents.lastAccess", """{"k":"obj","v":{"holderRef":"holder-Bob","result":"granted"}}"""),
            ],
            Ct);

        static HistoryAlarmTimelineRow Title(DateTimeOffset time, string detail) =>
            new(time, Guid.CreateVersion7(), Guid.CreateVersion7(), "alarm.raised", null, null, null, $$"""{"state":"active","priority":1,"count":1,"detail":{{detail}}}""");
    }

    private HistoryPrivacy Privacy() => new(
        _store, new PersonalFields(_model.GetRequiredService<ITypeCatalog>()), Purger(), new HistorySettings { PrivacyRestMax = TimeSpan.Zero }, TimeProvider.System,
        NullLogger<HistoryPrivacy>.Instance);

    private static HistoryEventRow Event(DateTimeOffset time, Guid? entity, string kind, string payload, string? personal, string[]? references) => new(
        time, Guid.CreateVersion7(), 0, kind, 0, 0, null, entity, entity is null ? null : (short)0, null, null, null, null, null, 0, null, payload, personal, references,
        "k", payload, null, null, null);

    private static HistoryPropertyRow Property(DateTimeOffset time, Guid device, string path, string json) =>
        new(time, device, path, null, null, null, json, 0, null, Guid.CreateVersion7());

    private PrivacyPurger Purger()
    {
        var settings = new HistorySettings { PrivacyRestMax = TimeSpan.Zero };
        return new PrivacyPurger(
            _store, new PersonalFields(_model.GetRequiredService<ITypeCatalog>()), new PseudonymKeys(_vault), settings, TimeProvider.System, _audit,
            new HistoryPassLog(settings, TimeProvider.System), NullLogger<PrivacyPurger>.Instance);
    }

    private async Task StartAsync(bool timescale)
    {
        await postgres.StartAsync(Ct);
        if (timescale)
        {
            var database = await postgres.CreateDatabaseAsync("HIS_privacy", Ct);
            _owned.Add(database);
            _db = database.ConnectionString;
        }
        else
        {
            var plain = "t_plain_" + Guid.NewGuid().ToString("N")[..12];
            _db = postgres.AdminConnectionString;
            await ExecuteAsync($"CREATE DATABASE \"{plain}\" TEMPLATE template0");
            _db = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = plain }.ConnectionString;
            _owned.Add(new DropDatabase(postgres.AdminConnectionString, plain, _db));
        }

        var storage = new StorageNode(_db);
        _owned.Add(storage);
        _store = storage.Provider.CreateHistoryStore(storage.Database);
        if (timescale)
        {
            // No policy may compress a chunk next to the test.
            await ExecuteAsync("SELECT _timescaledb_functions.stop_background_workers()");
        }

        await _store.EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
        await _store.ApplyCompressionAsync(Ct);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync(Ct))!, typeof(T), CultureInfo.InvariantCulture);
    }

    private sealed class Audit : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}
