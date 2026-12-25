using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Archive;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Retention;
using Watchpoint.IntegrationTests.Notifications;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>The archive on real PostgreSQL, with and without TimescaleDB, and real files (spec HIS §11, T5.02).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class HistoryArchiveTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private const string Payload = """{"holderRef":{"k":"str","v":"holder-4711"},"direction":{"k":"enum","v":"in"}}""";
    private const string Personal = """{"holderName":{"k":"str","v":"Ann Example"}}""";

    private static readonly string[] _tables = ["events", "alarms", "alarm_timeline", "commands", "property_changes"];

    private static readonly HistoryArchiveUse _on = new(Guid.NewGuid(), true, null);
    private static readonly HistoryArchiveUse _off = _on with { Archives = false };

    private readonly List<IAsyncDisposable> _owned = [];
    private readonly ParquetArchiveFormat _format = new();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("wp-archive-");
    private readonly ServiceProvider _model = new ServiceCollection().AddLogging().AddWatchpointModel()
        .AddWatchpointStorage(new ConfigurationBuilder().Build(), isDevelopment: true).BuildServiceProvider();
    private string _db = "";
    private IHistoryStore _store = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Today => new(TimeProvider.System.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);

    /// <summary>A day that is past every default limit, with its month without TimescaleDB.</summary>
    private static DateTimeOffset Old => Today.AddDays(-1200);

    private HistorySettings Settings => new() { NodeId = _on.Node, ArchivePath = _folder.FullName, PrivacyRestMax = TimeSpan.Zero, ArchiveBatchSize = 3 };

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }

        await _model.DisposeAsync();
        _folder.Delete(recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_036_Old_rows_of_every_table_move_to_files_without_personal_data_and_the_young_ones_stay(bool timescale)
    {
        await StartAsync(timescale);
        await SeedAsync(Old.AddHours(9));
        await SeedAsync(Today.AddDays(-2).AddHours(9));
        if (timescale)
        {
            await _store.ApplyRetentionAsync(Retention(), TimeProvider.System.GetUtcNow(), _off, Ct);
            (await PoliciesAsync()).ShouldBe(5);
        }

        await _store.ApplyRetentionAsync(Retention(), TimeProvider.System.GetUtcNow(), _on, Ct);
        if (timescale)
        {
            (await PoliciesAsync()).ShouldBe(0, "the database would drop rows by itself");
        }

        // The purge comes first: nothing with a name leaves, and what cannot carry one does not wait for it.
        var archiver = Archiver();
        (await archiver.TickAsync(Ct)).ShouldBeTrue();
        (await CountsAsync(old: true)).ShouldBe([5, 0, 5, 0, 5]);
        await PurgeAsync();
        var before = new Dictionary<string, List<string>>();
        foreach (var table in new[] { "events", "alarm_timeline", "property_changes" })
        {
            before[table] = await RowsAsync(table);
        }

        (await archiver.TickAsync(Ct)).ShouldBeTrue();

        (await CountsAsync(old: true)).ShouldBe([0, 0, 0, 0, 0]);
        (await CountsAsync(old: false)).ShouldBe([5, 5, 5, 5, 5]);
        foreach (var table in _tables)
        {
            var path = Path.Combine(_folder.FullName, table, Old.ToString("yyyy", CultureInfo.InvariantCulture), Old.ToString("MM", CultureInfo.InvariantCulture), Old.ToString("dd", CultureInfo.InvariantCulture) + ".parquet");
            var rows = await ReadFileAsync(table, path);
            rows.Count.ShouldBe(5);
            if (before.TryGetValue(table, out var expected))
            {
                rows.Order(StringComparer.Ordinal).ShouldBe(expected.Order(StringComparer.Ordinal), table);
            }

            string.Join('\n', rows).ShouldNotContain("Ann Example");
            string.Join('\n', rows).ShouldNotContain("holder-4711");
        }

        Directory.EnumerateFiles(_folder.FullName, "*.tmp", SearchOption.AllDirectories).ShouldBeEmpty();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.archived_files WHERE rows = 5")).ShouldBe(5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_037_A_pass_cut_at_any_step_is_finished_by_the_next_node_without_a_lost_or_doubled_row(bool timescale)
    {
        await StartAsync(timescale);
        var cuts = 0;
        for (var step = 1; ; step++)
        {
            // Each round has its own months, so that the rounds before do not help it. One table that is purged, one whose rows change.
            var at = Today.AddDays(-1200).AddMonths(-6 * step).AddHours(9);
            await WriteAsync(Seed(at) with { Timeline = [], Commands = [], Properties = [] });
            if (!timescale)
            {
                await DropEmptyPartitionsAsync();
            }

            var ids = await IdsAsync(at);

            // Taken as purged: the purge would walk through every empty day since.
            await ExecuteAsync($"DELETE FROM wp_history.late_days; INSERT INTO wp_history.purged_days VALUES ('events', '{at.UtcDateTime:yyyy-MM-dd}', 0, now())");
            var cut = new Cut(step);
            var done = await Archiver(Cutting<IHistoryStore>.Around(_store, cut), new CuttingFormat(_format, cut)).TickAsync(Ct);
            await AssertNothingLostAsync(at, ids);

            (await Archiver().TickAsync(Ct)).ShouldBeTrue($"after a cut at step {step}, {cut.Where}");

            (await CountsAsync(old: true)).ShouldBe([0, 0, 0, 0, 0], cut.Where);
            foreach (var table in ids.Keys)
            {
                (await ArchivedIdsAsync(table, at)).Order().ShouldBe(ids[table].Order(), $"{table} after a cut at step {step}, {cut.Where}");
            }

            await AssertFilesNotedAsync($"after a cut at step {step}, {cut.Where}");

            if (done)
            {
                cut.Where.ShouldBeNull();
                break;
            }

            cuts++;
        }

        // Seal, count, read, write, read back, note and drop, before and after.
        cuts.ShouldBeGreaterThan(30);
        TestContext.Current.SendDiagnosticMessage($"{cuts} cuts");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_038_Rows_of_an_archived_day_do_not_come_back_and_only_new_ones_get_a_second_file(bool timescale)
    {
        await StartAsync(timescale);
        var at = Old.AddHours(9);
        var seed = Seed(at);
        await WriteAsync(seed);
        await PurgeAsync();
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        // The event log is read again from its start.
        await WriteAsync(seed);
        await WriteAsync(seed);
        (await CountsAsync(old: true)).ShouldBe([0, 0, 0, 0, 0]);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.waiting_events")).ShouldBe(5);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.archived_files")).ShouldBe(5);
        await AssertNothingWaitsAsync();

        // A record that was never seen, and an alarm that was closed since.
        var late = Event(at.AddMinutes(30));
        await _store.WriteEventsAsync([late, seed.Events[0]], Ct);
        var closed = seed.Alarms[0] with { Seq = 99, State = 3, ClosedAt = Today };
        await _store.WriteAlarmsAsync([closed], [], Ct);
        (await CountsAsync(old: true)).ShouldBe([0, 0, 0, 0, 0]);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        var second = await ReadFileAsync("events", FileOf("events", at, ".2"));
        second.ShouldHaveSingleItem().ShouldContain(late.Id.ToString());
        second[0].ShouldNotContain("Ann Example");
        second[0].ShouldNotContain("holder-4711");
        second[0].ShouldContain("pseudonym:");
        (await ReadFileAsync("alarms", FileOf("alarms", at, ".2"))).ShouldHaveSingleItem().ShouldContain(closed.Id.ToString());
        (await CountsAsync(old: true)).ShouldBe([0, 0, 0, 0, 0]);
        await AssertNothingWaitsAsync();

        // One node at a time.
        await using (await _store.Archive.TryBeginArchiveAsync(_on.Node, Ct))
        {
            (await _store.Archive.TryBeginArchiveAsync(_on.Node, Ct)).ShouldBeNull();
        }

        await using (var again = await _store.Archive.TryBeginArchiveAsync(_on.Node, Ct))
        {
            again.ShouldNotBeNull();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_049_An_archived_alarm_closed_in_a_newer_generation_of_the_log_gets_a_further_row(bool timescale)
    {
        await StartAsync(timescale);
        var at = Old.AddHours(9);
        var seed = Seed(at);
        await WriteAsync(seed);
        await PurgeAsync();
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        // The log was replaced: the close has a number that is no higher than what the file holds.
        var closed = seed.Alarms[0] with { Seq = seed.Alarms[0].Seq, Generation = 1, State = 3, ClosedAt = Today };
        await _store.WriteAlarmsAsync([closed], [], Ct);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();

        var row = (await ReadFileAsync("alarms", FileOf("alarms", at, ".2"))).ShouldHaveSingleItem();
        row.ShouldContain(closed.Id.ToString());
        row.ShouldEndWith("|1");
        await AssertNothingWaitsAsync();
    }

    [Fact]
    public async Task HIS_I_039_Events_are_recorded_while_a_large_compressed_day_is_archived()
    {
        await StartAsync(timescale: true);
        const int Rows = 300_000;
        await ExecuteAsync(
            $$$"""
            INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, entity_kind, origin_type, payload, title_key, title_args)
            SELECT date_trunc('day', now(), 'UTC') - INTERVAL '400 days' + (g % 86400) * INTERVAL '1 second', gen_random_uuid(), g, 'doorPosition.opened', 0, 0,
                   md5((g % 200)::text)::uuid, 0, 0, jsonb_build_object('n', g), 'k', '{}'
            FROM generate_series(1, {{{Rows}}}) g
            """);
        await ExecuteAsync("SELECT compress_chunk(c) FROM show_chunks('wp_history.events') c");
        await PurgeAsync();

        var clock = Stopwatch.StartNew();
        var archiver = new HistoryArchiver(
            _store, Settings with { ArchiveBatchSize = 20_000 }, TimeProvider.System, new HistoryPassLog(Settings, TimeProvider.System), NullLogger<HistoryArchiver>.Instance);
        var archive = Task.Run(() => archiver.TickAsync(Ct), Ct);
        List<double> writes = [];
        var late = 0;
        while (!archive.IsCompleted)
        {
            // Also one of the very day, once it is sealed; before that it would send the day back to the purge.
            List<HistoryEventRow> rows = [Event(TimeProvider.System.GetUtcNow())];
            if (late > 0 || await ScalarAsync<long>("SELECT count(*) FROM wp_history.archived_days WHERE table_name = 'events'") > 0)
            {
                rows.Add(Event(Today.AddDays(-400).AddHours(1)));
                late++;
            }

            var started = clock.Elapsed;
            (await _store.WriteEventsAsync(rows, Ct)).ShouldBe(rows.Count);
            writes.Add((clock.Elapsed - started).TotalMilliseconds);
        }

        (await archive).ShouldBeTrue();
        var took = clock.Elapsed;
        TestContext.Current.SendDiagnosticMessage(string.Create(
            CultureInfo.InvariantCulture, $"archive of {Rows} rows {took.TotalSeconds:F1} s, {writes.Count} writes meanwhile, slowest {writes.Max():F0} ms"));

        // The late rows of the day waited, and are archived now.
        late.ShouldBeGreaterThan(2);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events WHERE time < now() - INTERVAL '366 days'")).ShouldBe(0);
        (await ArchivedIdsAsync("events", Today.AddDays(-400))).Count.ShouldBe(Rows + late);
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.events")).ShouldBe(writes.Count);
        writes.Count.ShouldBeGreaterThan(5);
        writes.Max().ShouldBeLessThan(took.TotalMilliseconds / 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_040_Switching_the_archive_off_gives_the_waiting_rows_back_and_retention_drops_again(bool timescale)
    {
        await StartAsync(timescale);
        var at = Old.AddHours(9);
        await SeedAsync(at);
        await PurgeAsync();
        await using (var session = (await _store.Archive.TryBeginArchiveAsync(_on.Node, Ct))!)
        {
            foreach (var part in (await session.PlanAsync(Retention(), TimeProvider.System.GetUtcNow(), Ct)).Parts)
            {
                (await session.SealAsync(part, Ct)).ShouldBeTrue();
            }
        }

        // Sealed but not dropped: the row waits, and is not lost when the archive ends here.
        var late = Event(at.AddMinutes(30));
        await _store.WriteEventsAsync([late], Ct);
        (await CountsAsync(old: true))[0].ShouldBe(5);
        if (timescale)
        {
            await _store.ApplyRetentionAsync(Retention(), TimeProvider.System.GetUtcNow(), _off, Ct);
            (await CountsAsync(old: true))[0].ShouldBe(6);
            (await PoliciesAsync()).ShouldBe(5);
            (await ScalarAsync<long>("SELECT count(*) FROM wp_history.late_days WHERE table_name = 'events'")).ShouldBeGreaterThan(0, "the row has a name");
        }
        else
        {
            // Longer limits: the partitions stay, so that the row can be seen.
            var longer = Retention().ToDictionary(r => r.Key, _ => TimeSpan.FromDays(3650));
            await _store.ApplyRetentionAsync(longer, TimeProvider.System.GetUtcNow(), _off, Ct);
            (await CountsAsync(old: true))[0].ShouldBe(6);
            await _store.ApplyRetentionAsync(Retention(), TimeProvider.System.GetUtcNow(), _off, Ct);
            (await CountsAsync(old: true))[0].ShouldBe(0);
        }

        await AssertNothingWaitsAsync();
        (await ScalarAsync<long>("SELECT count(*) FROM wp_history.archived_days")).ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_041_A_node_without_an_archive_drops_nothing_while_another_node_archives(bool timescale)
    {
        await StartAsync(timescale);
        var at = Old.AddHours(9);
        await SeedAsync(at);
        await PurgeAsync();
        await using (var session = (await _store.Archive.TryBeginArchiveAsync(_on.Node, Ct))!)
        {
            foreach (var part in (await session.PlanAsync(Retention(), TimeProvider.System.GetUtcNow(), Ct)).Parts)
            {
                (await session.SealAsync(part, Ct)).ShouldBeTrue();
            }
        }

        await _store.WriteEventsAsync([Event(at.AddMinutes(30))], Ct);
        var other = new HistoryArchiveUse(Guid.NewGuid(), false, TimeSpan.FromDays(7));
        await KeepsAsync(other);

        // All nodes were off for long, and this one is back first.
        await ExecuteAsync("UPDATE wp_history.archive_nodes SET seen_at = now() - INTERVAL '8 days'");
        await KeepsAsync(other with { Keep = null });
        await ExecuteAsync("UPDATE wp_history.archive_nodes SET seen_at = now() - INTERVAL '6 days'");
        await KeepsAsync(other);

        // The other archives again, as if nothing had happened.
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        (await ArchivedIdsAsync("events", at)).Count.ShouldBe(5);
        (await Archiver().TickAsync(Ct)).ShouldBeTrue();
        (await ArchivedIdsAsync("events", at)).Count.ShouldBe(6);

        // Switched off there too: at once. A node that never came back: after the time.
        (await ApplyAsync(_off)).ShouldBeFalse();
        await AssertDropsAsync();
        (await ApplyAsync(_on)).ShouldBeFalse();
        await KeepsPoliciesAsync();
        await ExecuteAsync("UPDATE wp_history.archive_nodes SET seen_at = now() - INTERVAL '8 days'");
        (await ApplyAsync(other)).ShouldBeFalse();
        await AssertDropsAsync();

        async Task KeepsAsync(HistoryArchiveUse use)
        {
            (await ApplyAsync(use)).ShouldBeTrue();
            (await CountsAsync(old: true)).ShouldBe([5, 5, 5, 5, 5]);
            (await ScalarAsync<long>("SELECT count(*) FROM wp_history.waiting_events")).ShouldBe(1);
            (await ScalarAsync<long>("SELECT count(*) FROM wp_history.archived_days")).ShouldBeGreaterThan(0);
            await KeepsPoliciesAsync();
        }

        async Task KeepsPoliciesAsync()
        {
            if (timescale)
            {
                (await PoliciesAsync()).ShouldBe(0, "the database would drop rows by itself");
            }
        }

        async Task AssertDropsAsync()
        {
            (await ScalarAsync<long>("SELECT count(*) FROM wp_history.archive_nodes")).ShouldBe(0);
            if (timescale)
            {
                (await PoliciesAsync()).ShouldBe(5);
            }
            else
            {
                await _store.EnsureSchemaAsync(at.AddDays(-400), Ct);
                await ApplyAsync(other);
                (await ListAsync("SELECT relname::text FROM pg_class WHERE relname ~ '^events_p[0-9]{6}$'", r => r.GetString(0)))
                    .ShouldAllBe(p => string.CompareOrdinal(p, "events_p" + Today.AddDays(-400).ToString("yyyyMM", CultureInfo.InvariantCulture)) >= 0);
            }
        }

        async Task<bool> ApplyAsync(HistoryArchiveUse use) => (await _store.ApplyRetentionAsync(Retention(), TimeProvider.System.GetUtcNow(), use, Ct)).ArchivedElsewhere;
    }

    [Fact]
    public async Task HIS_I_042_The_size_of_the_history_counts_the_partitions()
    {
        await StartAsync(timescale: false);
        var before = await _store.GetTableSizesAsync(Ct);
        await _store.WriteEventsAsync([.. Enumerable.Range(0, 3000).Select(i => Event(Today.AddSeconds(i)))], Ct);
        (await _store.GetTableSizesAsync(Ct))["events"].ShouldBeGreaterThan(before["events"] + 500_000);
    }

    private static IReadOnlyDictionary<string, TimeSpan> Retention() => HistoryRetentionSettings.Default.ToTableRetention();

    private static HistoryEventRow Event(DateTimeOffset at) => new(
        at, Guid.CreateVersion7(), 7, "accessEvents.granted", 1, 2, at.AddTicks(-1230), Guid.CreateVersion7(), 0, null, Guid.CreateVersion7(), [Guid.CreateVersion7()], "ac.door", ["entrance", "a \"b\""],
        0, null, Payload, Personal, ["holder-4711"], "k", Payload, "Door é", ["Site"], null);

    private static Batch Seed(DateTimeOffset at)
    {
        var n = Enumerable.Range(0, 5).ToList();
        decimal?[] numbers = [0.1m, 12345678901234567890.12345m, -7m, null, 21.5m];
        return new Batch(
            [.. n.Select(i => Event(at.AddMinutes(i)))],
            [.. n.Select(i => new HistoryAlarmRow(at.AddMinutes(i), Guid.CreateVersion7(), i, Guid.CreateVersion7(), "r1", 1, null, null, "Door", null, null, null, ["t"], 1, 2, 3, 1, at, null, null, null, null, null, i == 0 ? "report" : null, null, 0, null, null, i == 1 ? true : null))],
            [.. n.Select(i => new HistoryAlarmTimelineRow(at.AddMinutes(i), Guid.CreateVersion7(), Guid.CreateVersion7(), "alarm.raised", null, null, null, """{"detail":{"titleArg.holderName":"Ann Example","rule":"r1"}}"""))],
            [.. n.Select(i => new HistoryCommandRow(at.AddMinutes(i), Guid.CreateVersion7(), i, null, Guid.CreateVersion7(), "Door", null, "lock.open", "{}", "{}", null, "reason", 1, 1, 2, null, at, null, null, null, 1, null, null))],
            [.. n.Select(i => new HistoryPropertyRow(at.AddMinutes(i), Guid.CreateVersion7(), i == 4 ? "accessEvents.lastAccess" : "t.value", numbers[i], i == 3 ? "" : null, i == 2 ? false : null, i == 4 ? """{"k":"obj","v":{"holderRef":"holder-4711","result":"granted"}}""" : null, 0, null, Guid.CreateVersion7()))]);
    }

    private static string KeyOf(string table) => table is "alarm_timeline" or "property_changes" ? "record_id" : "id";

    private static string Text(Array column, int row) => column.GetValue(row) switch
    {
        null => "∅",
        DateTime time => time.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        var value => value.ToString()!,
    };

    private async Task SeedAsync(DateTimeOffset at) => await WriteAsync(Seed(at));

    private async Task WriteAsync(Batch rows)
    {
        if (await ScalarAsync<long>("SELECT count(*) FROM pg_extension WHERE extname = 'timescaledb'") == 0)
        {
            // As the partitions stood when the rows were young.
            await _store.EnsureSchemaAsync(rows.Events[0].Time, Ct);
        }

        await _store.WriteEventsAsync(rows.Events, Ct);
        await _store.WriteAlarmsAsync(rows.Alarms, rows.Timeline, Ct);
        await _store.WriteCommandsAsync(rows.Commands, Ct);
        await _store.WritePropertyChangesAsync(rows.Properties, Ct);
    }

    private HistoryArchiver Archiver(IHistoryStore? store = null, IArchiveFormat? format = null) => new(
        store ?? _store, Settings, TimeProvider.System, new HistoryPassLog(Settings, TimeProvider.System), NullLogger<HistoryArchiver>.Instance, format ?? _format);

    private async Task PurgeAsync()
    {
        // The empty days count as purged: the purge would walk through each of them.
        foreach (var table in new[] { "events", "alarm_timeline", "property_changes" })
        {
            await ExecuteAsync(
                $"""
                INSERT INTO wp_history.purged_days SELECT '{table}', d::date, 0, now()
                FROM generate_series(now() - INTERVAL '1300 days', now() - INTERVAL '91 days', INTERVAL '1 day') d
                WHERE d::date NOT IN (SELECT DISTINCT (time AT TIME ZONE 'UTC')::date FROM wp_history.{table}) ON CONFLICT DO NOTHING
                """);
        }

        var purger = new PrivacyPurger(
            _store, new PersonalFields(_model.GetRequiredService<ITypeCatalog>()), new PseudonymKeys(new MemoryVault()), Settings, TimeProvider.System, new NoAudit(),
            new HistoryPassLog(Settings, TimeProvider.System), NullLogger<PrivacyPurger>.Instance);
        (await purger.TickAsync(Ct)).ShouldBeTrue();
    }

    private async Task<Dictionary<string, List<Guid>>> IdsAsync(DateTimeOffset at)
    {
        var ids = new Dictionary<string, List<Guid>>();
        foreach (var table in _tables)
        {
            ids[table] = await ListAsync(
                $"SELECT {KeyOf(table)} FROM wp_history.{table} WHERE time >= '{at.UtcDateTime:yyyy-MM-dd} 00:00Z' AND time < '{at.UtcDateTime.AddDays(1):yyyy-MM-dd} 00:00Z'", r => r.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Every row is in the database or in a finished file.</summary>
    private async Task AssertNothingLostAsync(DateTimeOffset at, Dictionary<string, List<Guid>> ids)
    {
        var stored = await IdsAsync(at);
        foreach (var table in _tables)
        {
            var archived = await ArchivedIdsAsync(table, at);
            ids[table].Except(stored[table]).Except(archived).ShouldBeEmpty(table);
        }
    }

    private async Task<List<Guid>> ArchivedIdsAsync(string table, DateTimeOffset at)
    {
        var ids = new List<Guid>();
        var key = new HistoryArchiveColumn(KeyOf(table), HistoryArchiveType.Uuid);
        foreach (var (_, path) in new ArchiveFolder(_folder.FullName, _format).Files(table, DateOnly.FromDateTime(at.UtcDateTime)))
        {
            await using var file = File.OpenRead(path);
            await foreach (var rows in _format.ReadAsync(file, [key], Ct))
            {
                ids.AddRange(((Guid?[])rows.Columns[0]).Select(i => i!.Value));
            }
        }

        return ids;
    }

    /// <summary>Every file has a note, with the hash of what is on the disk.</summary>
    private async Task AssertFilesNotedAsync(string when)
    {
        var notes = await ListAsync("SELECT path, sha256 FROM wp_history.archived_files ORDER BY path", r => (r.GetString(0), r.GetString(1)));
        var files = new List<(string, string)>();
        foreach (var path in Directory.EnumerateFiles(_folder.FullName, "*.parquet", SearchOption.AllDirectories))
        {
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path, Ct)));
            files.Add((Path.GetRelativePath(_folder.FullName, path).Replace('\\', '/'), hash));
        }

        notes.Order().ShouldBe(files.Order(), when);
    }

    private string FileOf(string table, DateTimeOffset at, string number) =>
        Path.Combine(_folder.FullName, table, at.ToString("yyyy", CultureInfo.InvariantCulture), at.ToString("MM", CultureInfo.InvariantCulture), at.ToString("dd", CultureInfo.InvariantCulture) + number + ".parquet");

    private async Task<List<string>> ReadFileAsync(string table, string path)
    {
        var columns = _store.Archive.Tables.Single(t => t.Table == table).Columns;
        columns.ShouldNotContain(c => c.Name == "personal" || c.Name == "person_refs");
        var result = new List<string>();
        await using var file = File.OpenRead(path);
        await foreach (var rows in _format.ReadAsync(file, columns, Ct))
        {
            for (var i = 0; i < rows.Count; i++)
            {
                result.Add(string.Join('|', rows.Columns.Select(c => Text(c, i))));
            }
        }

        return result;
    }

    /// <summary>The old rows as the file must hold them, asked from the database in another way than the archive does.</summary>
    private async Task<List<string>> RowsAsync(string table) => await ListAsync(
        $"SELECT * FROM wp_history.{table} WHERE time < now() - INTERVAL '1100 days'",
        r =>
        {
            var fields = new List<string>();
            for (var i = 0; i < r.FieldCount; i++)
            {
                var name = r.GetName(i);
                if (name is "personal" or "person_refs")
                {
                    continue;
                }

                var number = name == "v_num" && !r.IsDBNull(i) ? r.GetDecimal(i) : (decimal?)null;
                fields.Add(r.IsDBNull(i) ? "∅" : number is { } n ? double.Parse(n.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture) : r.GetValue(i) switch
                {
                    DateTime time => time.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture),
                    Guid[] ids => "[" + string.Join(',', ids.Select(id => $"\"{id}\"")) + "]",
                    string[] texts => "[" + string.Join(',', texts.Select(t => "\"" + t.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"")) + "]",
                    IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
                    var value => value.ToString()!,
                });
                if (name == "v_num")
                {
                    fields.Add(number == 12345678901234567890.12345m ? "12345678901234567890.12345" : "∅");
                }
            }

            return string.Join('|', fields);
        });

    private async Task<long[]> CountsAsync(bool old)
    {
        var counts = new List<long>();
        foreach (var table in _tables)
        {
            counts.Add(await ScalarAsync<long>($"SELECT count(*) FROM wp_history.{table} WHERE time {(old ? "<" : ">=")} now() - INTERVAL '1100 days'"));
        }

        return [.. counts];
    }

    private async Task AssertNothingWaitsAsync()
    {
        foreach (var table in _tables)
        {
            (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.waiting_{table}")).ShouldBe(0, table);
        }
    }

    private async Task DropEmptyPartitionsAsync()
    {
        foreach (var partition in await ListAsync("SELECT relname::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'wp_history' AND relkind = 'r' AND relname ~ '_p[0-9]{6}$'", r => r.GetString(0)))
        {
            if (await ScalarAsync<long>($"SELECT count(*) FROM wp_history.{partition}") == 0)
            {
                await ExecuteAsync($"DROP TABLE wp_history.{partition}");
            }
        }
    }

    private Task<long> PoliciesAsync() => ScalarAsync<long>(
        "SELECT count(*) FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name IN ('events', 'alarms', 'alarm_timeline', 'commands', 'property_changes')");

    private async Task StartAsync(bool timescale)
    {
        await postgres.StartAsync(Ct);
        if (timescale)
        {
            var database = await postgres.CreateDatabaseAsync("HIS_archive", Ct);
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
            // No policy may drop or compress a chunk next to the test.
            await ExecuteAsync("SELECT _timescaledb_functions.stop_background_workers()");
        }

        await _store.EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
        await _store.ApplyCompressionAsync(Ct);
        await _store.EnsureAggregatesSchemaAsync(Ct);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql) => (T)Convert.ChangeType((await ListAsync(sql, r => r.GetValue(0)))[0], typeof(T), CultureInfo.InvariantCulture);

    private async Task<List<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var result = new List<T>();
        while (await reader.ReadAsync(Ct))
        {
            result.Add(read(reader));
        }

        return result;
    }

    private sealed record Batch(
        IReadOnlyList<HistoryEventRow> Events, IReadOnlyList<HistoryAlarmRow> Alarms, IReadOnlyList<HistoryAlarmTimelineRow> Timeline,
        IReadOnlyList<HistoryCommandRow> Commands, IReadOnlyList<HistoryPropertyRow> Properties);

    /// <summary>Ends a pass at its n-th step: a call that is not made, or whose answer never arrives.</summary>
    private sealed class Cut(int step)
    {
        private int _steps;

        public string? Where { get; private set; }

        public void Step(string where)
        {
            if (++_steps == step)
            {
                Where = where;
                throw new IOException("cut " + where);
            }
        }
    }

    /// <summary>Counts a step before and after every call of a store, and of the sessions it gives.</summary>
    [SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives from it")]
    private class Cutting<T> : DispatchProxy
        where T : class
    {
        private T _inner = null!;
        private Cut _cut = null!;

        public static T Around(T inner, Cut cut)
        {
            var proxy = Create<T, Cutting<T>>();
            ((Cutting<T>)(object)proxy)._inner = inner;
            ((Cutting<T>)(object)proxy)._cut = cut;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (typeof(T) == typeof(IHistoryStore) || name is "get_Tables" or "DisposeAsync")
            {
                var plain = targetMethod.Invoke(_inner, args);
                return plain is IHistoryArchiveStore archive && name == "get_Archive" ? Cutting<IHistoryArchiveStore>.Around(archive, _cut) : plain;
            }

            _cut.Step("before " + name);
            return targetMethod.Invoke(_inner, args) switch
            {
                Task<IHistoryArchiveSession?> begun => BeginAsync(begun),
                Task<bool> t => AfterAsync(t, name),
                Task<Guid?> t => AfterAsync(t, name),
                Task<HistoryArchivePlan> t => AfterAsync(t, name),
                Task<HistoryArchivedDay> t => AfterAsync(t, name),
                Task<IReadOnlyList<(DateOnly Day, long Rows)>> t => AfterAsync(t, name),
                Task<IReadOnlyList<(string Table, DateOnly Day)>> t => AfterAsync(t, name),
                Task t => AfterAsync(t, name),
                var other => other,
            };
        }

        private async Task<IHistoryArchiveSession?> BeginAsync(Task<IHistoryArchiveSession?> begun) =>
            await begun is { } session ? Cutting<IHistoryArchiveSession>.Around(session, _cut) : null;

        private async Task<TResult> AfterAsync<TResult>(Task<TResult> call, string name)
        {
            var result = await call;
            _cut.Step("after " + name);
            return result;
        }

        private async Task AfterAsync(Task call, string name)
        {
            await call;
            _cut.Step("after " + name);
        }
    }

    /// <summary>Cuts while a file is written, and before it is read back.</summary>
    private sealed class CuttingFormat(IArchiveFormat inner, Cut cut) : IArchiveFormat
    {
        public string Extension => inner.Extension;

        public async Task WriteAsync(
            Stream file, HistoryArchiveTable table, IReadOnlyDictionary<string, string> metadata, IAsyncEnumerable<HistoryArchiveRows> rows, CancellationToken ct)
        {
            await inner.WriteAsync(file, table, metadata, Steps(rows), ct);
            cut.Step("written " + table.Table);
        }

        public IAsyncEnumerable<HistoryArchiveRows> ReadAsync(Stream file, IReadOnlyList<HistoryArchiveColumn> columns, CancellationToken ct)
        {
            cut.Step("reading back");
            return inner.ReadAsync(file, columns, ct);
        }

        private async IAsyncEnumerable<HistoryArchiveRows> Steps(IAsyncEnumerable<HistoryArchiveRows> rows)
        {
            await foreach (var batch in rows)
            {
                cut.Step("writing");
                yield return batch;
            }
        }
    }

    private sealed class NoAudit : IAuditSink
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
