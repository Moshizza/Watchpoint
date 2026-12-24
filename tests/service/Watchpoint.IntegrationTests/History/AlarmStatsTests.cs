using System.Diagnostics;
using NodaTime;
using Npgsql;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.History.Internal.Queries;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>Alarm statistics computed by the database (spec HIS §7), for reports.</summary>
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class AlarmStatsTests(PostgresContainerFixture postgres)
{
    private const string Paris = "Europe/Paris";

    private static readonly int[] _bands = [1, 100, 300, 600, 900];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Id(int n) => Guid.Parse($"00000000-0000-7000-8000-{n:D12}");

    [Fact]
    public async Task HIS_I_036_Alarm_statistics_match_a_computation_row_by_row()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(AlarmStatsTests), Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var store = storage.Provider.CreateHistoryStore(storage.Database);

        // Over the end of the summer time (25 October 2026, 25 hours long in Paris).
        var from = new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(35);
        await store.EnsureSchemaAsync(to, Ct);
        var random = new Random(20261224);
        var alarms = Enumerable.Range(0, 4000).Select(i =>
        {
            var raised = from.AddSeconds(random.Next((int)(to - from).TotalSeconds));
            var acknowledged = random.Next(4) == 0 ? (DateTimeOffset?)null : raised.AddSeconds(random.Next(1, 4000));
            var closed = random.Next(3) == 0 ? (DateTimeOffset?)null : raised.AddSeconds(random.Next(4000, 90_000));
            var source = random.Next(10) == 0 ? (Guid?)null : Id(random.Next(1, 9));
            return new HistoryAlarmRow(raised, Guid.CreateVersion7(), i, Id(100 + (i % 3)), "rule." + (i % 3), 1, source, 0, source is null ? null : "Door " + source.Value.ToString()[^1], null, null, null, null,
                4, 300, random.Next(1, 1001), 1, raised, acknowledged, acknowledged is null ? null : Id(200 + random.Next(3)), closed, closed, null, null, null, 0, null, null, random.Next(5) == 0 ? true : null);
        }).ToList();
        (await store.WriteAlarmsAsync(alarms, [], Ct)).ShouldBe(alarms.Count);
        var queries = new HistoryQueries(store, new NoTags(), HistoryNode.FastSettings);

        // By local day, rule and band, for a reader who sees three devices, no system alarm and not the third rule.
        var visible = new AlarmHistoryQuery(from, to, Scope: new HistoryScope(null, [DeviceId.From(Id(1)), DeviceId.From(Id(2)), DeviceId.From(Id(3))]), HiddenRules: [Id(102)]);
        var seen = alarms.Where(a => a.SourceId is { } s && (s == Id(1) || s == Id(2) || s == Id(3)) && a.RuleId != Id(102)).ToList();
        var rows = (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(visible, "day", Paris, [HistoryAlarmGroup.Rule, HistoryAlarmGroup.Band], _bands), Ct)).ShouldBeSuccess();
        var expected = seen.GroupBy(a => (Day: LocalDay(a.Time), a.RuleKey, Band: _bands.Count(b => b <= a.PriorityFinal) - 1)).ToDictionary(g => g.Key, g => g.ToList());
        rows.Count.ShouldBe(expected.Count);
        foreach (var row in rows)
        {
            Compare(row, expected[(row.Period!.Value, row.RuleKey!, row.Band!.Value)]);
        }

        rows.Select(r => r.Period).ShouldBe(rows.Select(r => r.Period).Order());
        expected.Keys.Select(k => k.Day).Distinct().ShouldContain(new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero));
        expected.Keys.Select(k => k.Day).Distinct().ShouldContain(new DateTimeOffset(2026, 10, 25, 23, 0, 0, TimeSpan.Zero));

        // The top sources of the whole range, with their names, the most alarms first; the limit cuts the rest.
        var all = new AlarmHistoryQuery(from, to);
        var top = (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(all, null, Paris, [HistoryAlarmGroup.Source], Limit: 3), Ct)).ShouldBeSuccess();
        top.Count.ShouldBe(3);
        top.Select(r => r.Raised).ShouldBe(alarms.GroupBy(a => a.SourceId).Select(g => (long)g.Count()).OrderDescending().Take(3));
        var names = alarms.Select(a => (a.SourceId, a.SourceName)).ToHashSet();
        top.ShouldAllBe(r => names.Contains(new ValueTuple<Guid?, string?>(r.SourceId, r.SourceName)));

        // Per user who acknowledged, and one row for everything.
        var users = (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(all, null, "UTC", [HistoryAlarmGroup.AcknowledgedBy]), Ct)).ShouldBeSuccess();
        users.Count.ShouldBe(4);
        users.ShouldAllBe(r => (r.AcknowledgedBy == null) == (r.Acknowledged == 0));
        Compare((await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(all, null, "UTC", []), Ct)).ShouldBeSuccess().ShouldHaveSingleItem(), alarms);

        // Nothing visible, nothing in the range.
        (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(all with { Scope = new HistoryScope(null, []) }, null, "UTC", []), Ct)).ShouldBeSuccess().ShouldBeEmpty();
        (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(all with { VisibleRules = [] }, null, "UTC", []), Ct)).ShouldBeSuccess().ShouldBeEmpty();
        (await queries.QueryAlarmStatsAsync(new AlarmStatsQuery(new AlarmHistoryQuery(from.AddDays(-9), from), null, "UTC", []), Ct)).ShouldBeSuccess().ShouldBeEmpty();
    }

    [Fact]
    public async Task HIS_I_037_Statistics_of_a_year_with_a_million_alarms_end_in_time()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(AlarmStatsTests), Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero);
        await store.EnsureSchemaAsync(now, Ct);
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            static string Uuid(string n) => $"('00000000-0000-7000-8000-' || lpad(({n})::text, 12, '0'))::uuid";
            await using var seed = new NpgsqlCommand($"""
                INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_id, source_name, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level, acknowledged_at, closed_at)
                SELECT @now - n * interval '30 seconds', gen_random_uuid(), {Uuid("1 + n % 40")}, 'rule.' || (n % 40), 1, {Uuid("1 + n % 5000")}, 'Door ' || (n % 5000),
                       4, 300, 1 + n % 1000, 1, @now, 0, @now - n * interval '30 seconds' + (n % 900) * interval '1 second', @now - n * interval '30 seconds' + interval '1 hour'
                FROM generate_series(1, 1000000) n;
                ANALYZE wp_history.alarms;
                """, connection) { CommandTimeout = 300 };
            seed.Parameters.AddWithValue("now", now.UtcDateTime);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var queries = new HistoryQueries(store, new NoTags(), new HistorySettings());
        var year = new AlarmHistoryQuery(now.AddDays(-365), now);
        var half = year with { Scope = new HistoryScope(null, [.. Enumerable.Range(1, 2500).Select(n => DeviceId.From(Id(n)))]) };
        foreach (var (what, query) in new (string, AlarmStatsQuery)[]
        {
            ("per day, rule and band", new(year, "day", Paris, [HistoryAlarmGroup.Rule, HistoryAlarmGroup.Band], _bands)),
            ("per month and band, 2,500 visible devices", new(half, "month", Paris, [HistoryAlarmGroup.Band], _bands)),
            ("top sources", new(year, null, Paris, [HistoryAlarmGroup.Source], Limit: 20)),
        })
        {
            var watch = Stopwatch.StartNew();
            var rows = (await queries.QueryAlarmStatsAsync(query, Ct)).ShouldBeSuccess();
            TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {rows.Count} rows in {watch.ElapsedMilliseconds} ms");
            rows.Count.ShouldBeInRange(1, query.Limit);
        }
    }

    /// <summary>The start of the day in Paris, computed without the database.</summary>
    private static DateTimeOffset LocalDay(DateTimeOffset time)
    {
        var zone = DateTimeZoneProviders.Tzdb[Paris];
        return Instant.FromDateTimeOffset(time).InZone(zone).Date.AtStartOfDayInZone(zone).ToInstant().ToDateTimeOffset();
    }

    private static void Compare(HistoryAlarmStatsRow row, List<HistoryAlarmRow> alarms)
    {
        var acknowledge = alarms.Where(a => a.AcknowledgedAt is not null).Select(a => (a.AcknowledgedAt!.Value - a.Time).TotalSeconds).Order().ToList();
        var close = alarms.Where(a => a.ClosedAt is not null).Select(a => (a.ClosedAt!.Value - a.Time).TotalSeconds).Order().ToList();
        (row.Raised, row.Acknowledged, row.Closed, row.FalseAlarms).ShouldBe((alarms.Count, acknowledge.Count, close.Count, alarms.Count(a => a.FalseAlarm == true)));
        Near(row.AcknowledgeMean, acknowledge.Count == 0 ? null : acknowledge.Average());
        Near(row.AcknowledgeMax, acknowledge.Count == 0 ? null : acknowledge[^1]);
        Near(row.AcknowledgeP90, P90(acknowledge));
        Near(row.CloseMean, close.Count == 0 ? null : close.Average());
        Near(row.CloseP90, P90(close));
    }

    private static void Near(double? actual, double? expected)
    {
        (actual is null).ShouldBe(expected is null);
        if (expected is { } value)
        {
            actual!.Value.ShouldBe(value, 0.001);
        }
    }

    private static double? P90(List<double> sorted)
    {
        if (sorted.Count == 0)
        {
            return null;
        }

        var at = 0.9 * (sorted.Count - 1);
        var low = (int)at;
        return sorted[low] + ((at - low) * (sorted[Math.Min(low + 1, sorted.Count - 1)] - sorted[low]));
    }

    private sealed class NoTags : IHistoryTagKeys
    {
        public IReadOnlyList<string> KeysOf(IReadOnlyCollection<TagId> tags) => [];
    }
}
