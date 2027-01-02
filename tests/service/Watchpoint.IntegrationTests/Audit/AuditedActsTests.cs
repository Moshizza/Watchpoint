using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.IntegrationTests.Audit.AuditedAccountsTests;

namespace Watchpoint.IntegrationTests.Audit;

/// <summary>A node that takes packages signed with a key of the test.</summary>
public sealed class AuditedActsFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    internal TestKey Key { get; } = new("dev-audit");

    /// <inheritdoc />
    protected override void Configure(Dictionary<string, JsonNode> sections) => Key.WriteDevelopmentKey(Path.Combine(DataDirectory, "integrations", "dev-keys"));

    /// <inheritdoc />
    protected override ValueTask DisposeExtrasAsync()
    {
        Key.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>What people do through the API is in the audit, each once, with who did it and without secrets (spec AUD §4.1, issue #1033).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "AUD")]
public sealed class AuditedActsTests(AuditedActsFixture node) : IClassFixture<AuditedActsFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Admin() => node.Client(node.AdminToken);

    [Fact]
    public async Task AUD_I_017_An_installed_and_a_refused_package_are_in_the_audit_with_their_name_and_version()
    {
        using var admin = Admin();
        (await UploadAsync(admin, new TestPackage("vendor.audited").WithConnector().ToWpkg(node.Key), "vendor.audited.wpkg")).ShouldBe(HttpStatusCode.Created);
        (await UploadAsync(admin, new TestPackage("vendor.unsigned").WithConnector().ToWpkg(null), "vendor.unsigned.wpkg")).ShouldBe(HttpStatusCode.UnprocessableEntity);

        var entries = await EntriesAsync(admin, "integrations.packageInstalled", null, 2);
        entries.Count(e => e["details"]!["package"]!.GetValue<string>() != "vendor.switched").ShouldBe(2, "another test uploads that one");
        var me = await MeAsync(admin);
        var installed = entries.Single(e => e["details"]!["package"]!.GetValue<string>() == "vendor.audited");
        ShouldBe(installed, "success", "sensitive", me);
        installed["details"]!["version"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        ShouldBe(entries.Single(e => e["details"]!["package"]!.GetValue<string>() == "vendor.unsigned"), "failure", "sensitive", me);

        (await SendAsync(admin, HttpMethod.Delete, $"api/v1/packages/vendor.audited/versions/{installed["details"]!["version"]!.GetValue<string>()}")).ShouldBe(HttpStatusCode.NoContent);
        (await EntriesAsync(admin, "integrations.packageRemoved", null, 1)).ShouldHaveSingleItem()["details"]!["package"]!.GetValue<string>().ShouldBe("vendor.audited");
        File.WriteAllBytes(Path.Combine(node.DataDirectory, "packages", "vendor.found.wpkg"), new TestPackage("vendor.found").WithConnector().ToWpkg(node.Key));
        JsonNode? found = null;
        await ApiNodeFixture.PollAsync(async () =>
            (found = (await EntriesAsync(admin, "integrations.packageInstalled", null)).SingleOrDefault(e => e["details"]!["package"]!.GetValue<string>() == "vendor.found")) is not null,
            TestTimeouts.Container, "the package of the folder is in the audit", Ct);
        found!["actor"]!["kind"]!.GetValue<string>().ShouldBe("system");
        found["details"]!["source"]!.GetValue<string>().ShouldBe("folder");
    }

    [Fact]
    public async Task AUD_I_018_A_connection_stopped_and_started_by_hand_is_in_the_audit_when_it_changed()
    {
        using var admin = Admin();
        var id = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        foreach (var act in new[] { "stop", "stop", "start", "start" })
        {
            (await SendAsync(admin, HttpMethod.Post, $"api/v1/connections/{id}/{act}")).ShouldBe(HttpStatusCode.OK);
        }

        (await SendAsync(admin, HttpMethod.Post, $"api/v1/connections/{id}/restart")).ShouldBe(HttpStatusCode.OK);

        var me = await MeAsync(admin);
        ShouldBe(await OnlyAsync(admin, "integrations.connectionRestarted", id), "success", "normal", me);
        ShouldBe(await OnlyAsync(admin, "integrations.connectionDisabled", id), "success", "sensitive", me);
        ShouldBe(await OnlyAsync(admin, "integrations.connectionEnabled", id), "success", "normal", me);
    }

    [Fact]
    public async Task AUD_I_022_A_connection_created_changed_and_deleted_by_hand_is_in_the_audit_with_the_fields_and_no_value()
    {
        using var admin = Admin();
        var seeded = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        var model = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections/" + seeded, Ct))!;
        using var created = await admin.PostAsJsonAsync("api/v1/connections", new
        {
            name = new { @default = "Second" },
            packageId = model["packageId"],
            serverType = model["serverType"],
            settings = model["settings"],
            locationId = model["locationId"],
            autoImport = true,
        }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<string>();
        async Task<JsonNode> DeletionAsync() => JsonNode.Parse(await admin.GetStringAsync($"api/v1/connections/{id}/deletion", Ct))!;
        await ApiNodeFixture.PollAsync(async () => (await DeletionAsync())["devices"]!.GetValue<int>() > 0, TestTimeouts.Container * 3, "its devices are imported", Ct);
        (await SendAsync(admin, HttpMethod.Post, $"api/v1/connections/{id}/stop")).ShouldBe(HttpStatusCode.OK);

        foreach (var name in new[] { "Ann Example", "Ann Example" })
        {
            var version = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections/" + id, Ct))!["version"]!.GetValue<long>();
            using var patch = new HttpRequestMessage(HttpMethod.Patch, "api/v1/connections/" + id) { Content = JsonContent.Create(new { name = new { @default = name } }) };
            patch.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
            using var patched = await admin.SendAsync(patch, Ct);
            patched.StatusCode.ShouldBe(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync(Ct));
        }

        var contents = await DeletionAsync();
        (await SendAsync(admin, HttpMethod.Delete, $"api/v1/connections/{id}?deleteDevices=true")).ShouldBe(HttpStatusCode.NoContent);

        var me = await MeAsync(admin);
        ShouldBe(await OnlyAsync(admin, "integrations.connectionCreated", id), "success", "normal", me);
        var changed = await OnlyAsync(admin, "integrations.connectionUpdated", id);
        ShouldBe(changed, "success", "sensitive", me);
        changed["details"]!.ToJsonString().ShouldBe("""{"fields":["name"],"fieldCount":1}""");
        var deleted = await OnlyAsync(admin, "integrations.connectionDeleted", id);
        ShouldBe(deleted, "success", "sensitive", me);
        foreach (var what in new[] { "servers", "devices" })
        {
            deleted["details"]![what]!.GetValue<int>().ShouldBe(contents[what]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task AUD_I_023_A_package_switched_off_and_on_by_hand_is_in_the_audit_when_it_changed()
    {
        using var admin = Admin();
        (await UploadAsync(admin, new TestPackage("vendor.switched").WithConnector().ToWpkg(node.Key), "vendor.switched.wpkg")).ShouldBe(HttpStatusCode.Created);
        foreach (var act in new[] { "enable", "disable", "disable", "enable" })
        {
            (await SendAsync(admin, HttpMethod.Post, $"api/v1/packages/vendor.switched/versions/1.0.0/{act}")).ShouldBe(HttpStatusCode.OK);
        }

        var me = await MeAsync(admin);
        foreach (var (action, severity) in new[] { ("packageDisabled", "sensitive"), ("packageEnabled", "normal") })
        {
            var entry = (await EntriesAsync(admin, "integrations." + action, null, 1)).ShouldHaveSingleItem();
            ShouldBe(entry, "success", severity, me);
            entry["details"]!["package"]!.GetValue<string>().ShouldBe("vendor.switched");
        }
    }

    [Fact]
    public async Task AUD_I_019_An_export_of_events_is_in_the_audit_without_the_text_that_was_searched()
    {
        using var admin = Admin();
        var (from, to) = (DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var started = await admin.PostAsJsonAsync("api/v1/events/export", new { format = "csv", query = new { from, to, text = "Ann Example", alarms = false, commands = false } }, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        var job = JsonNode.Parse(await started.Content.ReadAsStringAsync(Ct))!["jobId"]!.GetValue<string>();
        await ApiNodeFixture.PollAsync(async () => JsonNode.Parse(await admin.GetStringAsync("api/v1/jobs/" + job, Ct))!["status"]!.GetValue<string>() == "succeeded",
            TestTimeouts.Container, "the export is done", Ct);

        var entry = (await EntriesAsync(admin, "privacy.eventsExported", null, 1)).ShouldHaveSingleItem();
        ShouldBe(entry, "success", "sensitive", await MeAsync(admin));
        entry["details"]!["format"]!.GetValue<string>().ShouldBe("csv");
        entry["details"]!["rows"]!.GetValue<int>().ShouldBe(0);
        entry["details"]!["filters"]!.AsArray().Select(f => f!.GetValue<string>()).ShouldBe(["text"]);
        entry["details"]!["personalData"]!.GetValue<bool>().ShouldBeTrue();
        entry.ToJsonString().ShouldNotContain("Ann");
    }

    [Fact]
    public async Task AUD_I_020_Who_asks_for_the_events_of_a_person_is_in_the_audit_once_in_an_hour()
    {
        var at = DateTimeOffset.UtcNow;
        var (seen, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var storage = new StorageNode(node.ConnectionString))
        {
            HistoryEventRow Event(Guid id, string person) => new(at, id, 1, "accessEvents.granted", 0, 1, at, null, null, null, null, null, null, null, 0, null,
                $$$"""{"holderRef":{"k":"str","v":"{{{person}}}"}}""", """{"holderName":{"k":"str","v":"Ann Example"}}""", [person], "events.x.title", "{}", null, null, null);
            await storage.Provider.CreateHistoryStore(storage.Database).WriteEventsAsync([Event(seen, "holder-1"), Event(other, "holder-2")], Ct);
        }

        using var admin = Admin();
        var range = $"from={Iso(at.AddHours(-1))}&to={Iso(at.AddHours(1))}";
        async Task<string> ReadAsync(HttpClient client, string path)
        {
            using var response = await client.GetAsync("api/v1/events" + path, Ct);
            return await response.Content.ReadAsStringAsync(Ct);
        }

        // A list that shows names because the reader may see them is no question for a person; nor is a name that finds nobody.
        (await ReadAsync(admin, "?" + range)).ShouldContain("Ann Example");
        await ReadAsync(admin, $"?person=Ann%20Example&{range}");

        // Who may not see personal data gets it masked, and nothing was looked at.
        var masked = await PersonAsync(node, admin, "sees-no-names", "operate.events.view", "admin.systemEvents.view");
        using (var client = node.Client(masked.AccessToken))
        {
            (await ReadAsync(client, "/" + seen)).ShouldNotContain("Ann Example");
        }

        for (var i = 0; i < 2; i++)
        {
            (await ReadAsync(admin, $"?person=holder-1&{range}")).ShouldContain("Ann Example");
            (await ReadAsync(admin, "/" + other)).ShouldContain("Ann Example");
        }

        var entries = await EntriesAsync(admin, "privacy.personalDataViewed", null, 2);
        var hours = DateTimeOffset.UtcNow.Hour == at.Hour ? 1 : 2; // a test that runs over the full hour may see each twice
        entries.Count.ShouldBeInRange(2, 2 * hours);
        var me = await MeAsync(admin);
        entries.ShouldAllBe(e => e["actor"]!["id"]!.GetValue<string>() == me);
        entries.ShouldContain(e => e["details"]!["personRef"] != null && e["details"]!["personRef"]!.GetValue<string>() == "holder-1");
        entries.ShouldContain(e => e["objects"]!.AsArray().Any(o => o!["id"]!.GetValue<string>() == other.ToString()));
        string.Concat(entries.Select(e => e.ToJsonString())).ShouldNotContain("Ann");
    }

    [Fact]
    public async Task AUD_I_021_The_end_of_a_maintenance_says_why()
    {
        using var admin = Admin();
        var location = JsonNode.Parse(await admin.GetStringAsync("api/v1/locations?limit=1", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        var ended = await MaintenanceAsync(admin, location);
        (await SendAsync(admin, HttpMethod.Post, $"api/v1/maintenance/{ended}/end")).ShouldBe(HttpStatusCode.OK);
        var replaced = await MaintenanceAsync(admin, location);
        var site = await MaintenanceAsync(admin, null);
        (await SendAsync(admin, HttpMethod.Post, $"api/v1/maintenance/{site}/end")).ShouldBe(HttpStatusCode.OK);

        (await OnlyAsync(admin, "maintenance.ended", ended))["details"]!["reason"]!.GetValue<string>().ShouldBe("manual");
        (await OnlyAsync(admin, "maintenance.ended", replaced))["details"]!["reason"]!.GetValue<string>().ShouldBe("superseded");
    }

    private static async Task<string> MaintenanceAsync(HttpClient admin, string? location)
    {
        object scope = location is null ? new { wholeSite = true } : new { wholeSite = false, locations = new[] { location } };
        using var impact = await admin.PostAsJsonAsync("api/v1/maintenance/impact", new { scope }, Ct);
        var token = JsonNode.Parse(await impact.Content.ReadAsStringAsync(Ct))!;
        impact.IsSuccessStatusCode.ShouldBeTrue(token.ToJsonString());
        using var started = await admin.PostAsJsonAsync("api/v1/maintenance", new
        {
            scope, reason = "test of the audit", expectedEnd = DateTimeOffset.UtcNow.AddHours(1), autoEnd = true, impactConfirmationToken = token["confirmationToken"]!.GetValue<string>(),
        }, Ct);
        var body = await started.Content.ReadAsStringAsync(Ct);
        started.IsSuccessStatusCode.ShouldBeTrue(body);
        return JsonNode.Parse(body)!["id"]!.GetValue<string>();
    }

    private static async Task<HttpStatusCode> UploadAsync(HttpClient admin, byte[] wpkg, string name)
    {
        var file = new ByteArrayContent(wpkg);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var content = new MultipartFormDataContent { { file, "file", name } };
        using var response = await admin.PostAsync("api/v1/packages", content, Ct);
        return response.StatusCode;
    }
}
