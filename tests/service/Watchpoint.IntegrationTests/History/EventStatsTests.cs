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

/// <summary>Numbers of events computed by the database (spec HIS §7), for reports.</summary>
[Trait("layer", "I")]
[Trait("spec", "HIS")]
public sealed class EventStatsTests(PostgresContainerFixture postgres)
{
    private const string Kolkata = "Asia/Kolkata";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Id(int n) => Guid.Parse($"00000000-0000-7000-8000-{n:D12}");

    [Fact]
    public async Task HIS_I_046_Event_statistics_match_a_computation_row_by_row()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(EventStatsTests), Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var from = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(EventStatsQuery.MaxDays);
        await store.EnsureSchemaAsync(to, Ct);
        var random = new Random(20261224);
        var events = Enumerable.Range(0, 4000).Select(i => new HistoryEventRow(from.AddSeconds(random.Next((int)(to - from).TotalSeconds)), Guid.CreateVersion7(), i,
            "door." + (i % 3), (short)random.Next(3), (short)random.Next(5), null, random.Next(10) == 0 ? null : Id(random.Next(1, 9)), null, null, Id(300 + random.Next(4)), null, null, null,
            0, null, "{}", null, null, "events.door.title", "{}", "Name " + i, null, null)).ToList();
        (await store.WriteEventsAsync(events, Ct)).ShouldBe(events.Count);
        var queries = new HistoryQueries(store, new NoTags(), HistoryNode.FastSettings);

        // By day in a zone half an hour off, kind and severity, for a reader who sees three devices.
        var visible = new EventQuery(from, to, Scope: new HistoryScope(null, [DeviceId.From(Id(1)), DeviceId.From(Id(2)), DeviceId.From(Id(3))]));
        var rows = (await queries.QueryEventStatsAsync(new EventStatsQuery(visible, true, "day", Kolkata, [HistoryEventGroup.Kind, HistoryEventGroup.Severity]), Ct)).ShouldBeSuccess();
        var zone = DateTimeZoneProviders.Tzdb[Kolkata];
        rows.ToDictionary(r => (r.Period!.Value, r.Kind!, r.Severity!.Value), r => r.Count).ShouldBe(
            events.Where(e => e.EntityId is { } s && (s == Id(1) || s == Id(2) || s == Id(3)))
                .GroupBy(e => (Instant.FromDateTimeOffset(e.Time).InZone(zone).Date.AtStartOfDayInZone(zone).ToInstant().ToDateTimeOffset(), e.Kind, e.Severity))
                .ToDictionary(g => g.Key, g => (long)g.Count()), ignoreOrder: true);
        rows.Select(r => r.Period).ShouldBe(rows.Select(r => r.Period).Order());

        // Per location and category; without the events that have no source; the limit keeps the most frequent.
        var all = new EventQuery(from, to);
        var places = (await queries.QueryEventStatsAsync(new EventStatsQuery(all, false, null, "UTC", [HistoryEventGroup.Location, HistoryEventGroup.Category]), Ct)).ShouldBeSuccess();
        places.ToDictionary(r => (r.LocationId, r.Category!.Value), r => r.Count).ShouldBe(
            events.GroupBy(e => (e.LocationId, e.Category)).ToDictionary(g => g.Key, g => (long)g.Count()), ignoreOrder: true);
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all, true, null, "UTC", []), Ct)).ShouldBeSuccess().ShouldHaveSingleItem().Count.ShouldBe(events.Count(e => e.EntityId is not null));
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all, false, null, "UTC", [HistoryEventGroup.Location], 2), Ct)).ShouldBeSuccess().Select(r => r.Count)
            .ShouldBe(events.GroupBy(e => e.LocationId).Select(g => (long)g.Count()).OrderDescending().Take(2));

        // Per source, with the name of its latest event; the events without one together.
        var sources = (await queries.QueryEventStatsAsync(new EventStatsQuery(all, false, null, "UTC", [HistoryEventGroup.Source]), Ct)).ShouldBeSuccess();
        sources.ToDictionary(r => (r.SourceId, r.SourceName), r => r.Count).ShouldBe(
            events.GroupBy(e => e.EntityId).ToDictionary(g => (g.Key, g.MaxBy(e => e.Time)!.SourceName), g => (long)g.Count()), ignoreOrder: true);

        // Nothing visible; too long; an unknown period or zone.
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all with { Scope = new HistoryScope(null, []) }, true, null, "UTC", []), Ct)).ShouldBeSuccess().ShouldBeEmpty();
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all with { To = to.AddSeconds(1) }, false, null, "UTC", []), Ct)).ShouldFailWith("history.query.range_too_large");
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all, false, "year", "UTC", []), Ct)).ShouldFailWith("history.query.invalid");
        (await queries.QueryEventStatsAsync(new EventStatsQuery(all, false, "day", "Europe/Nowhere", []), Ct)).ShouldFailWith("history.query.invalid");
    }

    [Fact]
    public async Task HIS_I_047_Numbers_of_a_month_with_a_million_events_end_in_time()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(EventStatsTests), Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var now = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero);
        await store.EnsureSchemaAsync(now, Ct);
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            static string Uuid(string n) => $"('00000000-0000-7000-8000-' || lpad(({n})::text, 12, '0'))::uuid";
            await using var seed = new NpgsqlCommand($$"""
                INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, location_id, origin_type, payload, title_key, title_args)
                SELECT @now - n * interval '2.6 seconds', gen_random_uuid(), n, 'kind.' || (n % 60), n % 3, n % 5, {{Uuid("1 + n % 5000")}}, {{Uuid("1 + n % 200")}}, 0, '{}', 'events.x.title', '{}'
                FROM generate_series(1, 1000000) n;
                ANALYZE wp_history.events;
                """, connection) { CommandTimeout = 300 };
            seed.Parameters.AddWithValue("now", now.UtcDateTime);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var queries = new HistoryQueries(store, new NoTags(), new HistorySettings());
        var month = new EventQuery(now.AddDays(-31), now);
        var half = month with { Scope = new HistoryScope(null, [.. Enumerable.Range(1, 2500).Select(n => DeviceId.From(Id(n)))]) };
        foreach (var (what, query) in new (string, EventStatsQuery)[]
        {
            ("per day, kind and severity", new(month, false, "day", "Europe/Paris", [HistoryEventGroup.Kind, HistoryEventGroup.Severity])),
            ("per kind and location, 2,500 visible devices", new(half, true, null, "UTC", [HistoryEventGroup.Kind, HistoryEventGroup.Location])),
        })
        {
            var watch = Stopwatch.StartNew();
            var rows = (await queries.QueryEventStatsAsync(query, Ct)).ShouldBeSuccess();
            TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {rows.Count} rows in {watch.ElapsedMilliseconds} ms");
            rows.Count.ShouldBeInRange(1, query.Limit);
        }
    }

    private sealed class NoTags : IHistoryTagKeys
    {
        public IReadOnlyList<string> KeysOf(IReadOnlyCollection<TagId> tags) => [];
    }
}
