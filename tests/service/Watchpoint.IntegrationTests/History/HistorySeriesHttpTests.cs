using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Reports;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.History;

/// <summary><c>POST /api/v1/history/series</c> through a real host on TimescaleDB (spec HIS §7.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "HIS")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class HistorySeriesHttpTests(ApiNodeFixture node) : IClassFixture<ApiNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(DisplayName = "HIS_I_050: buckets of a recorded number with a gap for the bucket without values; a device outside the right is 'not found' in its line")]
    public async Task HIS_I_050_series()
    {
        using var admin = node.Client(node.AdminToken);
        var devices = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=200", Ct))!["items"]!.AsArray();
        var analogs = devices.Where(d => d!.ToJsonString().Contains("\"generic.analog-input", StringComparison.Ordinal)).Select(d => d!["id"]!.GetValue<Guid>()).ToArray();
        analogs.Length.ShouldBeGreaterThanOrEqualTo(2);
        var door = devices.First(d => d!.ToJsonString().Contains("\"ac.door", StringComparison.Ordinal))!["id"]!.GetValue<Guid>();
        var (seen, hidden) = (analogs[0], analogs[1]);

        // Two days ago, where the simulator has written nothing: two values in the first minute, none in the second, in which
        // the device was not reachable, one in the third.
        var now = DateTimeOffset.UtcNow.AddDays(-2);
        var from = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
        await using (var connection = new NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var seed = new NpgsqlCommand("""
                INSERT INTO wp_history.property_changes (time, device_id, path, v_num, quality, record_id)
                SELECT @from + v.after * interval '1 second', d.id, 'measurement.value', v.value, 0, gen_random_uuid()
                FROM (VALUES (5, 10), (10, 20), (130, 30)) v(after, value), (VALUES (@seen), (@hidden)) d(id);
                INSERT INTO wp_history.value_gaps SELECT id, '', @from + interval '1 minute', @from + interval '2 minutes' FROM (VALUES (@seen), (@hidden)) d(id)
                """, connection);
            seed.Parameters.AddWithValue("from", from);
            seed.Parameters.AddWithValue("seen", seen);
            seed.Parameters.AddWithValue("hidden", hidden);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var partial = await ReportsNodeFixture.UserAsync(node, admin, "series-partial",
            [new { permission = "operate.history.view", scope = new { devices = new[] { seen, door } } }], Ct);
        var none = await ReportsNodeFixture.UserAsync(node, admin, "series-none",
            [new { permission = "operate.events.view", scope = new { everything = true } }], Ct);
        object Body(int bucket) => new
        {
            items = new[] { seen, hidden, door }.Select(device => new { device, property = "measurement.value" }),
            from,
            to = from.AddMinutes(3),
            bucket,
        };

        using var client = node.Client(partial);
        using var read = await client.PostAsJsonAsync("api/v1/history/series", Body(60), Ct);
        var text = await read.Content.ReadAsStringAsync(Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        var lines = JsonNode.Parse(text)!["series"]!.AsArray();
        lines.Select(l => l!["error"]?.GetValue<string>()).ShouldBe([null, "history.series.not_found", "history.series.not_found"]);
        var points = lines[0]!["points"]!.AsArray();
        points.Select(p => p!["time"]!.GetValue<DateTimeOffset>()).ShouldBe([from, from.AddMinutes(2)]);
        (points[0]!["min"]!.GetValue<decimal>(), points[0]!["avg"]!.GetValue<decimal>(), points[0]!["max"]!.GetValue<decimal>(), points[0]!["count"]!.GetValue<int>())
            .ShouldBe((10m, 15m, 20m, 2));
        lines[1]!["points"].ShouldBeNull();

        using var other = node.Client(none);
        using var refused = await other.PostAsJsonAsync("api/v1/history/series", Body(60), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var fine = await client.PostAsJsonAsync("api/v1/history/series", new { items = new[] { new { device = seen, property = "measurement.value" } }, from = from.AddDays(-1), to = from, bucket = 1 }, Ct);
        (await fine.Content.ReadAsStringAsync(Ct)).ShouldContain("history.query.too_many_points");
    }

    [Fact(DisplayName = "HIS_I_058: a bucket without a stored value has the one that held, marked, also the one from before the period; a lost server is a gap, and nothing is said for the time after now")]
    public async Task HIS_I_058_carried()
    {
        using var admin = node.Client(node.AdminToken);
        var devices = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=200", Ct))!["items"]!.AsArray();
        var analogs = devices.Where(d => d!.ToJsonString().Contains("\"generic.analog-input", StringComparison.Ordinal)).ToArray();
        var (seen, server, hidden) = (analogs[^1]!["id"]!.GetValue<Guid>(), analogs[^1]!["serverId"]!.GetValue<Guid>(), analogs[^2]!["id"]!.GetValue<Guid>());
        // On an even hour, where a bucket of two hours begins.
        var now = DateTimeOffset.UtcNow.AddDays(-4);
        var from = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (2 * TimeSpan.TicksPerHour)), TimeSpan.Zero);

        // Gaps are recorded since a day before. One value the day before, one in the second hour; the server is lost from half past the third to half past the fifth.
        await using (var connection = new NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);

            // The node says "nothing is known from before I began" with the first change it records, which may come after it is ready.
            await using var known = new NpgsqlCommand(
                "UPDATE wp_history.value_gaps SET ended = @from - interval '1 day' WHERE entity_id = @everything AND started < @from - interval '1 day'", connection);
            known.Parameters.AddWithValue("from", from);
            known.Parameters.AddWithValue("everything", HistoryGaps.Everything);
            await Eventually.UntilAsync(async () => await known.ExecuteNonQueryAsync(Ct) == 1, because: "the node begins the gaps", ct: Ct);

            await using var seed = new NpgsqlCommand("""
                INSERT INTO wp_history.property_changes (time, device_id, path, v_num, quality, record_id)
                SELECT @from + v.minutes * interval '1 minute', d.id, 'measurement.value', v.value, 0, gen_random_uuid()
                FROM (VALUES (-1000, 10), (70, 20)) v(minutes, value), (VALUES (@seen), (@hidden)) d(id);
                INSERT INTO wp_history.value_gaps VALUES (@server, '', @from + interval '150 minutes', @from + interval '270 minutes');
                """, connection);
            seed.Parameters.AddWithValue("from", from);
            seed.Parameters.AddWithValue("seen", seen);
            seed.Parameters.AddWithValue("hidden", hidden);
            seed.Parameters.AddWithValue("server", server);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        var partial = await ReportsNodeFixture.UserAsync(node, admin, "series-carried", [new { permission = "operate.history.view", scope = new { devices = new[] { seen } } }], Ct);
        using var client = node.Client(partial);
        foreach (var (bucket, expected) in new[]
        {
            (3600, "0:10c 1:20 4:20c 5:20c"),
            (1800, "0:10c 0.5:10c 1:20 1.5:20c 2:20c 4.5:20c 5:20c 5.5:20c"),
            (7200, "0:20 4:20c"),
        })
        {
            using var read = await client.PostAsJsonAsync("api/v1/history/series",
                new { items = new[] { seen, hidden }.Select(device => new { device, property = "measurement.value" }), from, to = from.AddHours(6), bucket }, Ct);
            var text = await read.Content.ReadAsStringAsync(Ct);
            read.StatusCode.ShouldBe(HttpStatusCode.OK, text);
            var lines = JsonNode.Parse(text)!["series"]!.AsArray();
            string.Join(' ', lines[0]!["points"]!.AsArray().Select(p => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{(p!["time"]!.GetValue<DateTimeOffset>() - from).TotalHours:0.#}:{p["avg"]!.GetValue<decimal>():0}{(p["carried"]!.GetValue<bool>() ? "c" : "")}"))).ShouldBe(expected);
            lines[1]!["points"].ShouldBeNull();
        }

        // The period goes on after now.
        using var ahead = await client.PostAsJsonAsync("api/v1/history/series",
            new { items = new[] { new { device = seen, property = "measurement.value" } }, from = DateTimeOffset.UtcNow.AddMinutes(-10), to = DateTimeOffset.UtcNow.AddHours(1), bucket = 60 }, Ct);
        var last = JsonNode.Parse(await ahead.Content.ReadAsStringAsync(Ct))!["series"]![0]!["points"]!.AsArray()[^1]!["time"]!.GetValue<DateTimeOffset>();
        last.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-3), DateTimeOffset.UtcNow);
    }
}
