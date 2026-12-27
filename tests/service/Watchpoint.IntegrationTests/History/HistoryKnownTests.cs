using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary>What history knows while it stores nothing (spec HIS §5.1, §7.1, §10), on TimescaleDB and on plain PostgreSQL.</summary>
[Trait("layer", "I")]
[Trait("spec", "HIS")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class HistoryKnownTests(PostgresContainerFixture postgres, NatsContainerFixture nats) : IAsyncDisposable
{
    private const string Path = "temperature.value";

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    private static readonly HistoryArchiveUse _noArchive = new(Guid.NewGuid(), false, null);

    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The hour that runs.</summary>
    private static DateTimeOffset ThisHour { get; } = Hour(DateTimeOffset.UtcNow);

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Theory(DisplayName = "HIS_I_053: gaps: made once from the log however many nodes write, an old end does not close a newer gap, many short ones are one in five minutes, and they go with the oldest number")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_053_gaps(bool timescale)
    {
        var (store, cs) = await StoreAsync(timescale, ThisHour.AddDays(-3));
        await store.EnsureAggregatesSchemaAsync(Ct);
        var (door, server) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var t = ThisHour.AddDays(-2);
        (await store.BeginGapsAsync(ThisHour.AddDays(-3), Ct)).ShouldSatisfyAllConditions(s => s.Open.ShouldBeEmpty(), s => s.Position.ShouldBe(default));
        HistoryLogPosition At(long sequence, int generation = 0) => new(generation, sequence);

        (await store.WriteGapsAsync(new(default, At(4), [], [new(door, "", t, t.AddMinutes(5)), new(door, "", t.AddMinutes(8), null), new(server, "", t, null), new(door, Path, t, null)]), Ct))
            .ShouldBe([(door, ""), (server, ""), (door, Path)], ignoreOrder: true);

        // A second node that was at the same place comes too late: nothing of it is stored, and it finds what the first one stored.
        (await store.WriteGapsAsync(new(default, At(3), [new(door, "", t.AddMinutes(9))], [new(server, Path, t, null)]), Ct)).ShouldBeNull();
        var state = await store.BeginGapsAsync(ThisHour, Ct);
        state.Position.ShouldBe(At(4));
        state.Open.ShouldBe([(door, ""), (server, ""), (door, Path)], ignoreOrder: true);

        // The node that saw the server return has a clock one second behind. An end from minutes before the door's gap is one of an old copy of the log.
        (await store.WriteGapsAsync(new(At(4), At(1, 1), [new(server, "", t.AddSeconds(-1)), new(door, "", t.AddMinutes(5))], []), Ct)).ShouldBe([(door, "")]);

        // Back, and lost again within five minutes of the last time: one gap. Later than that it is another one.
        (await store.WriteGapsAsync(new(At(1, 1), At(2, 1), [new(door, "", t.AddMinutes(9))], []), Ct)).ShouldBeEmpty();
        (await store.WriteGapsAsync(new(At(2, 1), At(3, 1), [], [new(door, "", t.AddMinutes(12), t.AddMinutes(12.5)), new(door, "", t.AddMinutes(30), null)]), Ct)).ShouldBe([(door, "")]);
        (await GapsAsync(store, [door, server], t.AddMinutes(-1), t.AddHours(1))).ShouldBe(
            [(door, "", 0, 5), (door, "", 8, 12.5), (door, "", 30, null), (server, "", 0, 0), (door, Path, 0, null)], ignoreOrder: true);

        // Only those that touch the period, and only of who was asked for.
        (await GapsAsync(store, [door], t.AddMinutes(5), t.AddMinutes(8))).ShouldBe([(door, Path, 0, null)]);

        // Kept as long as any number of a property, then dropped. One that lasts stays, unless its device is gone for as long.
        await store.ApplyRetentionAsync(Retention(raw: 1, hours: 30), t.AddDays(2), _noArchive, Ct);
        (await CountAsync(cs, "SELECT count(*) FROM wp_history.value_gaps WHERE ended IS NOT NULL")).ShouldBe(4);
        await store.ApplyRetentionAsync(Retention(raw: 1, hours: 30), t.AddDays(31), _noArchive, Ct);
        (await CountAsync(cs, "SELECT count(*) FROM wp_history.value_gaps WHERE ended IS NOT NULL")).ShouldBe(0);
        (await store.BeginGapsAsync(ThisHour, Ct)).Open.Count.ShouldBe(2);
        await store.WriteHomesAsync([new(door, null, false)], t, Ct);
        await store.ApplyRetentionAsync(Retention(raw: 1, hours: 30), t.AddDays(31), _noArchive, Ct);
        (await store.BeginGapsAsync(ThisHour, Ct)).Open.ShouldBeEmpty();
        (await store.GetHomesAsync(Ct)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "HIS_I_054: a site that has history from before gaps were recorded knows nothing of that time, and who is offline now; that is found once, when a node begins to record")]
    public async Task HIS_I_054_first_start()
    {
        var before = ThisHour.AddDays(-3);
        var (store, cs) = await StoreAsync(timescale: true, before);
        var (gone, back) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await ExecuteAsync(cs, $"""
            INSERT INTO wp_history.events (time, id, seq, kind, category, severity, entity_id, origin_type, payload, title_key, title_args)
            SELECT '{before:O}'::timestamptz + n * interval '1 hour', gen_random_uuid(), n, kind, 0, 0, id::uuid, 0, '{"{}"}', '', '{"{}"}'
            FROM (VALUES (1, 'health.wentOffline', '{back}'), (2, 'health.cameOnline', '{back}'), (3, 'health.cameOnline', '{gone}'), (4, 'health.wentOffline', '{gone}')) v(n, kind, id)
            """);
        var request = new HistoryKnownRequest([(back, Path)], [back, gone], before, ThisHour.AddHours(2), _minute);
        (await store.QueryKnownAsync(request, TimeSpan.FromSeconds(10), Ct)).RecordedUntil.ShouldBeNull();

        (await store.BeginGapsAsync(ThisHour, Ct)).Open.ShouldBe([(gone, "")]);
        (await store.WriteGapsAsync(new(default, new(0, 9), [new(gone, "", ThisHour)], []), Ct)).ShouldBeEmpty();
        (await store.BeginGapsAsync(ThisHour.AddHours(1), Ct)).Open.ShouldBeEmpty();

        var known = await store.QueryKnownAsync(request, TimeSpan.FromSeconds(10), Ct);
        known.RecordedUntil.ShouldBe(ThisHour);
        known.Gaps.Select(g => (g.EntityId, g.Started > before, g.Ended)).ShouldBe([(HistoryGaps.Everything, false, ThisHour), (gone, true, ThisHour)]);
    }

    [Fact(DisplayName = "HIS_I_061: of a device that is lost all the time only the gaps over the end of a bucket are read, and those of the newest bucket")]
    public async Task HIS_I_061_gaps_that_matter()
    {
        var (store, cs) = await StoreAsync(timescale: false, ThisHour);
        var door = Guid.CreateVersion7();
        var from = ThisHour.AddDays(-2);
        await store.BeginGapsAsync(ThisHour.AddDays(-3), Ct);

        // Every 5 min for 20 s, once over the end of the fourth hour, once until that of the sixth. History has recorded until half past the tenth.
        await store.WriteGapsAsync(new(default, new(0, 1), [], [.. Enumerable.Range(0, 24 * 12).Select(i => new HistoryGap(door, "", from.AddMinutes(5 * i), from.AddMinutes(5 * i).AddSeconds(20)))]), Ct);
        await ExecuteAsync(cs, $"""
            UPDATE wp_history.value_gaps SET ended = started + interval '6 minutes' WHERE entity_id = '{door}' AND started = '{from.AddMinutes(235):O}';
            UPDATE wp_history.value_gaps SET ended = started + interval '5 minutes' WHERE entity_id = '{door}' AND started = '{from.AddMinutes(355):O}';
            """);
        await store.RecordedAsync(from.AddMinutes(630), from.AddMinutes(630), Ct);

        async Task<List<double>> StartsAsync(DateTimeOffset to) => [.. (await store.QueryKnownAsync(new HistoryKnownRequest([(door, Path)], [door], from, to, TimeSpan.FromHours(1)), TimeSpan.FromSeconds(10), Ct))
            .Gaps.Where(g => g.EntityId == door).Select(g => (g.Started - from).TotalMinutes)];

        (await StartsAsync(from.AddHours(9))).ShouldBe([235, 355]);
        (await StartsAsync(from.AddHours(8.5))).ShouldBe([235, 355, 480, 485, 490, 495, 500, 505]);
        (await StartsAsync(ThisHour)).ShouldBe([235, 355, .. Enumerable.Range(120, 168).Select(i => 5.0 * i)]);
    }

    [Fact(DisplayName = "HIS_I_059: a pause of every node is a gap of everything; a short one, one the log has records of, and a node that ran all the time are none")]
    public async Task HIS_I_059_pauses()
    {
        var (store, _) = await StoreAsync(timescale: false, ThisHour);
        var t = ThisHour.AddDays(-1);
        await store.BeginGapsAsync(t, Ct);
        var tolerance = TimeSpan.FromMinutes(2.5);
        async Task<List<(double, double?)>> PausesAsync() => [.. (await store.QueryKnownAsync(new HistoryKnownRequest([(Guid.NewGuid(), Path)], [], t.AddMinutes(1), t.AddDays(1), _minute), TimeSpan.FromSeconds(10), Ct))
            .Gaps.Select(g => ((g.Started - t).TotalMinutes, (g.Ended - t)?.TotalMinutes))];

        // A restart of two minutes; then a node takes over that has run for long.
        await store.RecordedAsync(t.AddMinutes(10), t.AddMinutes(10), Ct);
        await store.ResumedAsync(t.AddMinutes(12), null, tolerance, Ct);
        await store.RecordedAsync(t.AddMinutes(20), t.AddMinutes(20), Ct);
        await store.ResumedAsync(t.AddMinutes(-90), null, tolerance, Ct);

        // The database was away for the last ten minutes before a restart: the log went on.
        await store.ResumedAsync(t.AddMinutes(31), t.AddMinutes(30), tolerance, Ct);
        (await PausesAsync()).ShouldBeEmpty();

        // Off for an hour, half of which the log knows better.
        await store.RecordedAsync(t.AddMinutes(35), t.AddMinutes(40), Ct);
        await store.ResumedAsync(t.AddMinutes(100), t.AddMinutes(70), tolerance, Ct);
        (await PausesAsync()).ShouldBe([(70, 100)]);

        // An older time does not take it back.
        await store.RecordedAsync(t.AddMinutes(5), t.AddMinutes(5), Ct);
        (await store.QueryKnownAsync(new HistoryKnownRequest([], [], t, ThisHour, _minute), TimeSpan.FromSeconds(10), Ct)).RecordedUntil.ShouldBe(t.AddMinutes(35));
    }

    [Theory(DisplayName = "HIS_I_060: a device that was moved: nothing is known of before, also asked for a later period, and the hour of the move is read from the raw rows")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_060_moved(bool timescale)
    {
        var (store, cs) = await StoreAsync(timescale, ThisHour.AddDays(-3));
        await store.EnsureAggregatesSchemaAsync(Ct);
        var device = DeviceId.New();
        var hour = ThisHour.AddHours(-20);
        var (moved, after) = (hour.AddMinutes(30), hour.AddMinutes(31));
        await store.WritePropertyChangesAsync([Row(device, hour.AddMinutes(10), 1), Row(device, after, 2)], Ct);
        await RefreshAsync(store, cs, timescale, hour.AddHours(2));
        await store.WriteHomesAsync([new(device.Value, Guid.NewGuid(), true)], moved.AddHours(-9), Ct);
        await store.WriteHomesAsync([new(device.Value, Guid.NewGuid(), true)], moved, Ct);

        var known = await store.QueryKnownAsync(new HistoryKnownRequest([(device.Value, Path)], [device.Value], hour.AddHours(5), ThisHour, _minute), TimeSpan.FromSeconds(10), Ct);
        known.Gaps.ShouldHaveSingleItem().Ended.ShouldBe(moved);
        known.Earlier.ShouldBe([new HistoryEarlierValue(device.Value, Path, after, 2)]);
        var read = await store.QuerySeriesAsync(new HistorySeriesRequest(device.Value, Path, hour, hour.AddHours(3), TimeSpan.FromHours(1), 10), TimeSpan.FromSeconds(10), Ct);
        read.ShouldHaveSingleItem().ShouldSatisfyAllConditions(r => r.Count.ShouldBe(2), r => r.Last.ShouldBe(2), r => r.LastAt.ShouldBe(after));
        (await store.GetHomesAsync(Ct)).Keys.ShouldBe([device.Value]);
    }

    [Theory(DisplayName = "HIS_I_055: buckets of an hour or more hold every stored row, also of hours the aggregate does not have, and the last value of each")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_055_hours_missing_in_the_aggregate(bool timescale)
    {
        var (store, cs) = await StoreAsync(timescale, ThisHour.AddDays(-3));
        await store.EnsureAggregatesSchemaAsync(Ct);
        var device = DeviceId.New();
        var start = ThisHour.AddHours(-48);

        // Two values in every second hour, up to now. The aggregate gets them all but the last hours.
        await store.WritePropertyChangesAsync([.. Enumerable.Range(0, 25).SelectMany(h => new[] { Row(device, start.AddHours(2 * h), h), Row(device, start.AddHours(2 * h).AddTicks(10), h + 100) })], Ct);
        await RefreshAsync(store, cs, timescale);

        // Rows that came when their hour had been refreshed for good: history was behind for that long. One of them was not good.
        await store.WritePropertyChangesAsync([Row(device, start.AddHours(3), 50), Row(device, start.AddHours(5), 60) with { Quality = (short)Quality.Uncertain }], Ct);

        // From the second value of the first hour on: that hour counts in part.
        var from = start.AddTicks(10);
        foreach (var hours in new[] { 1, 6, 24 })
        {
            var bucket = TimeSpan.FromHours(hours);
            var read = await store.QuerySeriesAsync(new HistorySeriesRequest(device.Value, Path, from, ThisHour.AddHours(1), bucket, 1000), TimeSpan.FromSeconds(30), Ct);
            var expected = await BucketsAsync(cs, device, from, bucket);
            read.Select(r => (r.Time, r.Min, decimal.Round(r.Avg!.Value, 6), r.Max, r.Count, r.Last)).ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "HIS_I_056: the value before a period is the last stored one however old, or that of the hourly aggregate once its row is gone; one that was not good is none")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HIS_I_056_before_the_period(bool timescale)
    {
        var (store, cs) = await StoreAsync(timescale, ThisHour.AddDays(-80));
        var (old, recent, bad, dropped, none) = (DeviceId.New(), DeviceId.New(), DeviceId.New(), DeviceId.New(), DeviceId.New());
        var from = ThisHour.AddHours(-10).AddMinutes(20);
        await store.WritePropertyChangesAsync(
        [
            Row(old, from.AddDays(-75), 1), Row(recent, from.AddDays(-20), 2), Row(recent, from.AddTicks(-10), 3), Row(recent, from, 4),
            Row(bad, from.AddDays(-2), 5), Row(bad, from.AddDays(-1), 6) with { Quality = (short)Quality.Bad },
            Row(dropped, from.AddHours(-30), 7), Row(dropped, from.AddMinutes(10), 8),
        ], Ct);
        HistoryKnownRequest request = new([.. new[] { old, recent, bad, dropped, none }.Select(d => (d.Value, Path))], [], from, ThisHour, _minute);

        // Before the aggregates are there, as on the first start.
        (await store.QueryKnownAsync(request, TimeSpan.FromSeconds(10), Ct)).Earlier.Count.ShouldBe(4);

        await store.EnsureAggregatesSchemaAsync(Ct);
        await RefreshAsync(store, cs, timescale, from.AddHours(-28));
        await ExecuteAsync(cs, $"DELETE FROM wp_history.property_changes WHERE device_id = '{dropped.Value}'");

        // The hour in which the period begins has a later value too: it says nothing about before.
        (await store.QueryKnownAsync(request, TimeSpan.FromSeconds(10), Ct)).Earlier.Select(e => (e.DeviceId, e.Value)).ShouldBe(
            [(old.Value, 1m), (recent.Value, 3m), (bad.Value, null), (dropped.Value, 7m)], ignoreOrder: true);
    }

    [Fact(DisplayName = "HIS_I_057: health records of the event log become gaps, across a restart, and the time in which the node was off is one of everything")]
    public async Task HIS_I_057_end_to_end()
    {
        await postgres.StartAsync(Ct);
        await nats.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(HIS_I_057_end_to_end), Ct);
        _owned.Add(db);
        var pipeline = await PipelineNode.StartAsync(nats.Url, PipelineNode.OptionsFor(nats.CreateScope(nameof(HIS_I_057_end_to_end))), Ct);
        _owned.Add(pipeline);
        var node = await HistoryNode.CreateAsync(db, pipeline);
        _owned.Add(node);
        var door = node.AddDevice(3);
        var service = await node.StartServiceAsync(ct: Ct);

        await pipeline.Writer.AppendAsync([Health(node, door, Connectivity.Online), Health(node, door, Connectivity.Unknown)], Ct);
        (await node.WaitForCountAsync($"SELECT count(*) FROM wp_history.value_gaps WHERE entity_id = '{door.Value}' AND ended IS NULL", 1, TestTimeouts.Container, Ct)).ShouldBe(1);

        // The batch is acknowledged by then: read again, its records would say that the node ran a moment ago.
        (await node.WaitForCountAsync($"SELECT count(*) FROM wp_history.recorded WHERE alive > '{DateTimeOffset.UtcNow.AddSeconds(1):O}'", 1, TestTimeouts.Container, Ct)).ShouldBe(1);
        await service.StopAsync(Ct);

        // The node was off for an hour.
        await node.ExecuteAsync("UPDATE wp_history.recorded SET seen = now() - interval '1 hour', alive = now() - interval '1 hour'", Ct);
        await node.StartServiceAsync(ct: Ct);
        await pipeline.Writer.AppendAsync([Health(node, door, Connectivity.Online)], Ct);
        (await node.WaitForCountAsync($"SELECT count(*) FROM wp_history.value_gaps WHERE entity_id = '{door.Value}' AND ended >= started", 1, TestTimeouts.Container, Ct)).ShouldBe(1);
        (await node.CountAsync($"SELECT count(*) FROM wp_history.value_gaps WHERE entity_id = '{door.Value}'", Ct)).ShouldBe(1);
        (await node.WaitForCountAsync("SELECT count(*) FROM wp_history.recorded WHERE seen > now() - interval '2 minutes'", 1, TestTimeouts.Container, Ct)).ShouldBe(1);
        (await node.CountAsync($"SELECT count(*) FROM wp_history.value_gaps WHERE entity_id = '{HistoryGaps.Everything}' AND ended - started > interval '59 minutes' AND started > now() - interval '2 hours'", Ct)).ShouldBe(1);
    }

    private static LogEnvelope Health(HistoryNode node, DeviceId device, Connectivity connectivity) => new(
        Guid.CreateVersion7(), RecordKinds.Health, DateTimeOffset.UtcNow, null, Partitioning.Of(device), device, null, RecordOrigin.System, RecordCorrelation.None,
        node.Pipeline.Registry.SerializeBody(RecordKinds.Health, new HealthRecordBody(connectivity, [], null)));

    private static HistoryPropertyRow Row(DeviceId device, DateTimeOffset time, decimal value) => new(time, device.Value, Path, value, null, null, null, 0, null, Guid.CreateVersion7());

    private static DateTimeOffset Hour(DateTimeOffset time) => new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerHour), TimeSpan.Zero);

    private static Dictionary<string, TimeSpan> Retention(int raw, int hours) => new(StringComparer.Ordinal)
    {
        ["property_changes"] = TimeSpan.FromDays(raw),
        [HistoryAggregates.PropertyHourly] = TimeSpan.FromDays(hours),
    };

    private static async Task<List<(Guid, string, double, double?)>> GapsAsync(IHistoryStore store, Guid[] entities, DateTimeOffset from, DateTimeOffset to)
    {
        var zero = ThisHour.AddDays(-2);
        var known = await store.QueryKnownAsync(new HistoryKnownRequest([(entities[0], Path)], entities, from, to, _minute), TimeSpan.FromSeconds(10), Ct);
        return [.. known.Gaps.Where(g => g.EntityId != HistoryGaps.Everything).Select(g => (g.EntityId, g.Path, (g.Started - zero).TotalMinutes, (g.Ended - zero)?.TotalMinutes))];
    }

    /// <summary>The buckets as the raw table alone has them.</summary>
    private static async Task<List<(DateTimeOffset, decimal?, decimal, decimal?, int, decimal?)>> BucketsAsync(string cs, DeviceId device, DateTimeOffset from, TimeSpan bucket)
    {
        List<(DateTimeOffset Time, decimal Value, bool Good)> rows = [];
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"SELECT time, v_num, quality = 0 FROM wp_history.property_changes WHERE device_id = '{device.Value}' AND time >= '{from:O}' ORDER BY time", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero), reader.GetDecimal(1), reader.GetBoolean(2)));
        }

        return
        [
            .. rows.GroupBy(r => new DateTimeOffset(r.Time.UtcTicks - ((r.Time - new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)).Ticks % bucket.Ticks), TimeSpan.Zero))
                .Select(g => (g.Key, (decimal?)g.Min(r => r.Value), decimal.Round(g.Average(r => r.Value), 6), (decimal?)g.Max(r => r.Value), g.Count(), g.Last().Good ? g.Last().Value : (decimal?)null)),
        ];
    }

    private static async Task RefreshAsync(IHistoryStore store, string cs, bool timescale, DateTimeOffset? now = null)
    {
        if (timescale)
        {
            await ExecuteAsync(cs, "CALL refresh_continuous_aggregate('wp_history.property_hourly', NULL, now() - interval '1 hour')");
        }
        else
        {
            await store.RefreshAggregatesAsync(now ?? DateTimeOffset.UtcNow, Ct);
        }
    }

    private static async Task ExecuteAsync(string cs, string sql)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> CountAsync(string cs, string sql)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<(IHistoryStore Store, string ConnectionString)> StoreAsync(bool timescale, DateTimeOffset since)
    {
        await postgres.StartAsync(Ct);
        string cs;
        if (timescale)
        {
            var db = await postgres.CreateDatabaseAsync("known_" + Guid.NewGuid().ToString("N")[..12], Ct);
            _owned.Add(db);
            cs = db.ConnectionString;
        }
        else
        {
            var plain = "t_plain_" + Guid.NewGuid().ToString("N")[..12];
            await ExecuteAsync(postgres.AdminConnectionString, $"CREATE DATABASE \"{plain}\" TEMPLATE template0");
            cs = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = plain }.ConnectionString;
            _owned.Add(new DropDatabase(postgres.AdminConnectionString, plain, cs));
        }

        var storage = new StorageNode(cs);
        _owned.Add(storage);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        await store.EnsureSchemaAsync(since, Ct);
        return (store, cs);
    }
}
