using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Licensing;

/// <summary>A node whose trial ended ten days ago: it is restricted.</summary>
public sealed class RestrictedNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        // The node wrote the trial itself at its first start; it is moved into the past and signed as the node signs it.
        // The earliest record that verifies counts, so the node's file gives way to it.
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            string installation, key;
            DateTimeOffset started;
            await using (var read = new NpgsqlCommand("SELECT installation_id, started_at, signing_key FROM wp_licensing.trial", connection))
            await using (var row = await read.ExecuteReaderAsync(ct))
            {
                (await row.ReadAsync(ct)).ShouldBeTrue();
                (installation, started, key) = (row.GetString(0), row.GetFieldValue<DateTimeOffset>(1).AddDays(-40), row.GetString(2));
            }

            var signature = Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(key),
                Encoding.UTF8.GetBytes(installation + "|" + started.ToString("O", CultureInfo.InvariantCulture))));
            await using var write = new NpgsqlCommand("UPDATE wp_licensing.trial SET started_at = @at, signature = @signature", connection);
            write.Parameters.AddWithValue("at", started);
            write.Parameters.AddWithValue("signature", signature);
            await write.ExecuteNonQueryAsync(ct);
        }

        await RestartHostAsync(ct);
    }
}

[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class RestrictedModeTests(RestrictedNodeFixture node) : IClassFixture<RestrictedNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_I_005_A_restricted_site_supervises_and_refuses_new_configuration_and_old_history()
    {
        using var admin = node.Client(node.AdminToken);
        JsonNode.Parse(await admin.GetStringAsync("api/v1/licensing/status", Ct))!["state"]!.GetValue<string>().ShouldBe("unlicensed");

        // Supervision: a forced door raises its alarm, which is acknowledged.
        await ForceDoorAsync(admin);
        JsonNode? alarm = null;
        await ApiNodeFixture.PollAsync(async () =>
        {
            alarm = JsonNode.Parse(await admin.GetStringAsync("api/v1/alarms", Ct))!.AsArray()
                .FirstOrDefault(a => a!["ruleKey"]!.GetValue<string>() == "std.ac.door.forced");
            return alarm is not null;
        }, TestTimeouts.Container, "the forced door raises its alarm", Ct);
        using var acknowledged = await admin.PostAsJsonAsync($"api/v1/alarms/{alarm!["id"]!.GetValue<string>()}/acknowledge", new { }, Ct);
        acknowledged.IsSuccessStatusCode.ShouldBeTrue(await acknowledged.Content.ReadAsStringAsync(Ct));

        // Configuration: nothing new.
        using var created = await admin.PostAsJsonAsync("api/v1/drafts", new { name = "New hall" }, Ct);
        var draft = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<string>();
        using var put = new HttpRequestMessage(HttpMethod.Put, $"api/v1/drafts/{draft}/entries")
        {
            Content = JsonContent.Create(new
            {
                @ref = new { type = "registry.location", id = Guid.CreateVersion7() },
                operation = "create",
                content = new { name = new { @default = "Hall" }, kind = "zone" },
            }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag!.Tag);
        using var entered = await admin.SendAsync(put, Ct);
        (await entered.Content.ReadAsStringAsync(Ct)).ShouldContain("config.licence.restricted");
        using var publish = await admin.PostAsJsonAsync($"api/v1/drafts/{draft}/publish", new { }, Ct);
        publish.IsSuccessStatusCode.ShouldBeFalse();

        // History: the last days only.
        var now = DateTimeOffset.UtcNow;
        using var old = await admin.GetAsync(Events(now.AddDays(-30), now), Ct);
        old.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await old.Content.ReadAsStringAsync(Ct)).ShouldContain("licensing.restricted.history");
        using var recent = await admin.GetAsync(Events(now.AddDays(-1), now), Ct);
        recent.StatusCode.ShouldBe(HttpStatusCode.OK, await recent.Content.ReadAsStringAsync(Ct));
    }

    private static string Events(DateTimeOffset from, DateTimeOffset to) =>
        $"api/v1/events?from={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}&to={Uri.EscapeDataString(to.ToString("O", CultureInfo.InvariantCulture))}";

    // A changed connection is allowed while restricted: the simulator's scenario is one of its settings.
    private static async Task ForceDoorAsync(HttpClient admin)
    {
        var id = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        var current = JsonNode.Parse(await admin.GetStringAsync($"api/v1/connections/{id}", Ct))!;
        var settings = (JsonObject)current["settings"]!.DeepClone();
        settings["scenario"] = """{"steps":[{"at":"PT2S","device":"door-0001","set":{"doorPosition.position":"forced"}},{"at":"PT2S","device":"door-0001","event":"doorPosition.forced"}]}""";
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"api/v1/connections/{id}") { Content = JsonContent.Create(new { settings }) };
        patch.Headers.TryAddWithoutValidation("If-Match", $"\"{current["version"]!.GetValue<long>()}\"");
        using var patched = await admin.SendAsync(patch, Ct);
        patched.IsSuccessStatusCode.ShouldBeTrue(await patched.Content.ReadAsStringAsync(Ct));
    }
}

[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class SeatTests(ApiNodeFixture node) : IClassFixture<ApiNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_I_006_Web_seats_run_out_with_one_more_for_an_administrator()
    {
        // The trial has the five web seats of its edition; the administrator has one more.
        for (var seat = 1; seat <= 6; seat++)
        {
            await node.SignInAsync("web", Ct);
        }

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => node.SignInAsync("web", Ct));

        refused.Message.ShouldContain("licensing.seats.exhausted");
    }
}
