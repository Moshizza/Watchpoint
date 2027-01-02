using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Identity;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.UsageCalculation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Licensing;

/// <summary>A node whose trial ended ten days ago: it is restricted.</summary>
public sealed class RestrictedNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        // The earliest start of the trial counts. A node that has none of its own files reads those of an older version, which signed them with a key beside it.
        var started = DateTimeOffset.UtcNow.AddDays(-40);
        var key = RandomNumberGenerator.GetBytes(32);
        var trial = new TrialFileRecord("site", started, Convert.ToBase64String(HMACSHA256.HashData(key,
            Encoding.UTF8.GetBytes("site|" + started.ToString("O", CultureInfo.InvariantCulture)))), Convert.ToBase64String(key));
        await File.WriteAllTextAsync(Path.Combine(DataDirectory, "licensing", "trial.json"), JsonSerializer.Serialize(trial, LicensingJsonContext.Default.TrialFileRecord), ct);
        LicensingFiles.Forget(DataDirectory);
        await RestartHostAsync(ct);
    }
}

internal static class LicensingFiles
{
    /// <summary>The node loses its own copies of the licence record; the one in the database stays.</summary>
    public static void Forget(string data)
    {
        File.Delete(Path.Combine(data, "licensing", "record.json"));
        var path = Path.Combine(data, "secrets", "bootstrap.json");
        var secrets = JsonNode.Parse(File.ReadAllText(path))!;
        var items = secrets["items"]!.AsObject();
        items.Remove(RecordKeys.LocalRecord).ShouldBeTrue();
        items.Remove(RecordKeys.LocalKey).ShouldBeTrue();
        File.WriteAllText(path, secrets.ToJsonString());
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

        // A restricted site still asks for a licence: the real vault makes the installation key and signs the file.
        using var preview = await admin.PostAsJsonAsync("api/v1/licensing/requests", new { kind = "activation", activationCode = "ORDER-1" }, Ct);
        preview.IsSuccessStatusCode.ShouldBeTrue(await preview.Content.ReadAsStringAsync(Ct));
        var request = JsonNode.Parse(await preview.Content.ReadAsStringAsync(Ct))!;
        using var saved = await admin.PostAsync($"api/v1/licensing/requests/{request["id"]!.GetValue<string>()}/file", null, Ct);
        saved.IsSuccessStatusCode.ShouldBeTrue(await saved.Content.ReadAsStringAsync(Ct));
        var signed = LicenceRequestFile.Verify(await saved.Content.ReadAsStringAsync(Ct));
        signed.IsSuccess.ShouldBeTrue();
        signed.Value.Document.ShouldBe(request["document"]!.GetValue<string>());

        // Who may manage the licence is told: here the administrator, the only person there is.
        await ApiNodeFixture.PollAsync(async () =>
        {
            await using var connection = new NpgsqlConnection(node.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var told = new NpgsqlCommand("SELECT count(*) FROM wp_notifications.requests WHERE kind = 'licence.due'", connection);
            return await told.ExecuteScalarAsync(Ct) is 1L;
        }, TestTimeouts.Container, "the end of the trial is told", Ct);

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

    [Fact]
    public async Task LIC_I_016_A_script_that_was_published_runs_after_a_restart_of_a_restricted_site_and_a_new_one_is_refused()
    {
        static string Script(string key) => JsonSerializer.Serialize(new
        {
            key,
            name = new { @default = key },
            enabled = true,
            identity = Guid.CreateVersion7(),
            entry = "main.js",
            files = new Dictionary<string, string> { ["main.js"] = "export function ping() { return 1; }" },
        });

        // As it was published during the trial.
        await using (var connection = new NpgsqlConnection(node.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var insert = new NpgsqlCommand("INSERT INTO wp_scripting.scripts (id, key, document, version, published_at) VALUES ($1, 'doors', $2::jsonb, 1, now())", connection);
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            insert.Parameters.Add(new NpgsqlParameter { Value = Script("doors") });
            await insert.ExecuteNonQueryAsync(Ct);
        }

        await node.RestartHostAsync(Ct);
        using var admin = node.Client(node.AdminToken);
        JsonNode.Parse(await admin.GetStringAsync("api/v1/licensing/status", Ct))!["state"]!.GetValue<string>().ShouldBe("unlicensed");
        await ApiNodeFixture.PollAsync(() =>
        {
            node.Host.Output.ShouldNotContain("scr.licence.missing");
            return Task.FromResult(node.Host.Output.Contains("Script doors v1 deployed", StringComparison.Ordinal));
        }, TestTimeouts.Container, "the script runs", Ct);

        using var created = await admin.PostAsJsonAsync("api/v1/drafts", new { name = "New script" }, Ct);
        var draft = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<string>();
        using var put = new HttpRequestMessage(HttpMethod.Put, $"api/v1/drafts/{draft}/entries")
        {
            Content = JsonContent.Create(new { @ref = new { type = "scripts.script", id = Guid.CreateVersion7() }, operation = "create", content = JsonNode.Parse(Script("windows")) }),
        };
        put.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag!.Tag);
        using var entered = await admin.SendAsync(put, Ct);
        var problems = await entered.Content.ReadAsStringAsync(Ct);
        problems.ShouldContain("config.licence.restricted");
        problems.ShouldNotContain("scr.licence.missing", Case.Sensitive, "one reason is enough");
    }

    [Fact]
    public async Task LIC_I_014_A_restricted_site_warns_an_outside_contact_once_by_mail()
    {
        await using var mailpit = await MailpitContainer.StartAsync(null, Ct);
        using var admin = node.Client(node.AdminToken);
        async Task<JsonNode> PostAsync(string path, object? body)
        {
            using var answer = await admin.PostAsJsonAsync(path, body, Ct);
            answer.IsSuccessStatusCode.ShouldBeTrue(await answer.Content.ReadAsStringAsync(Ct));
            return JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct) is { Length: > 0 } text ? text : "{}")!;
        }

        await PostAsync("api/v1/notification-channels", new
        {
            document = new
            {
                instanceId = "email-default",
                kind = "email",
                email = new { host = mailpit.Host, port = mailpit.SmtpPort, from = "wp@example.com", security = "none", allowInsecure = true },
            },
        });
        var contact = (await PostAsync("api/v1/notification-contacts", new { name = "Office", email = "office@example.com" }))["id"]!.GetValue<string>();

        using var before = await admin.GetAsync("api/v1/licensing/warnings", Ct);
        var settings = JsonNode.Parse(await before.Content.ReadAsStringAsync(Ct))!["settings"]!.DeepClone();
        settings["recipients"] = new JsonArray(new JsonObject { ["kind"] = "contact", ["id"] = contact });
        using var put = new HttpRequestMessage(HttpMethod.Put, "api/v1/licensing/warnings") { Content = JsonContent.Create(settings) };
        put.Headers.TryAddWithoutValidation("If-Match", before.Headers.ETag!.Tag);
        using var saved = await admin.SendAsync(put, Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));

        async Task<List<JsonNode?>> MailsAsync() => [.. (await mailpit.MessagesAsync(Ct)).Where(m => m!["To"]![0]!["Address"]!.GetValue<string>() == "office@example.com")];

        // A node looks when it starts, and then every minute.
        await node.RestartHostAsync(Ct);
        await ApiNodeFixture.PollAsync(async () => (await MailsAsync()).Count == 1, TestTimeouts.Container, "the contact is warned of the restriction", Ct);
        (await MailsAsync())[0]!["Subject"]!.GetValue<string>().ShouldContain("restricted because of the licence");

        await node.RestartHostAsync(Ct);
        using var again = node.Client(await node.SignInAsync("desktop", Ct));
        using var test = await again.PostAsync("api/v1/licensing/warnings/test", null, Ct);
        test.StatusCode.ShouldBe(HttpStatusCode.NoContent, await test.Content.ReadAsStringAsync(Ct));
        await ApiNodeFixture.PollAsync(async () => (await MailsAsync()).Count == 2, TestTimeouts.Container, "the test arrives", Ct);
        (await MailsAsync()).Count(m => m!["Subject"]!.GetValue<string>().Contains("restricted", StringComparison.Ordinal)).ShouldBe(1);
        await ApiNodeFixture.PollAsync(async () => JsonNode.Parse(await again.GetStringAsync("api/v1/licensing/warnings", Ct))!["people"]![0]!["channels"]![0]! is var reach
            && reach["warning"]!["status"]!.GetValue<string>() == "sent" && reach["test"]?["status"]?.GetValue<string>() == "sent", TestTimeouts.Container, "the page shows both", Ct);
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

/// <summary>
/// Real sign-ins against a licence with a seat limit. In process, because only a test can have a licence of its own: a
/// built product trusts its release keys alone, and the trial has no seat limit.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "LIC")]
public sealed class SeatTests(PostgresContainerFixture postgres)
{
    private const string Password = "Qv7#mK2!pL9@wZ4r";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LIC_I_006_Desktop_and_web_seats_run_out_with_one_more_for_an_administrator()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(SeatTests), Ct);
        var folder = Directory.CreateTempSubdirectory("wp-lic-seats-").FullName;
        await using var node = await NodeAsync(database, folder, """{"desktopSeats":2,"webSeats":1}""");
        var next = 0;
        Task<Result<SignInOutcome>> SignInAsync(string login, ClientKind kind) => SeatTests.SignInAsync(node, login, kind, "client-" + (++next).ToString(CultureInfo.InvariantCulture));

        foreach (var (kind, seats) in new[] { (ClientKind.Desktop, 2), (ClientKind.Web, 1) })
        {
            for (var seat = 0; seat < seats; seat++)
            {
                (await SignInAsync("operator", kind)).Value.ShouldBeOfType<SignInOutcome.Signed>();
            }

            var refused = await SignInAsync("operator", kind);
            refused.Error.Code.Value.ShouldBe(LicensingErrors.SeatsExhausted);
            (await SignInAsync("boss", kind)).Value.ShouldBeOfType<SignInOutcome.Signed>();
            (await SignInAsync("boss", kind)).Error.Code.Value.ShouldBe(LicensingErrors.SeatsExhausted);
        }

        // All of them were let in on purpose: no overuse.
        (await node.Services.GetRequiredService<LicenceValidator>().ValidateAsync(Ct)).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LIC_I_015_A_new_mobile_user_above_the_limit_is_refused_until_a_place_is_free()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(SeatTests), Ct);
        await using var node = await NodeAsync(database, Directory.CreateTempSubdirectory("wp-lic-mobile-").FullName, """{"mobileUsers":1}""");
        var validator = node.Services.GetRequiredService<LicenceValidator>();
        var factory = node.Services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        (await SignInAsync(node, "operator", ClientKind.Mobile, "phone")).Value.ShouldBeOfType<SignInOutcome.Signed>();
        (await validator.ValidateAsync(Ct)).Usage.MobileUsers.ShouldBe(1);

        (await SignInAsync(node, "boss", ClientKind.Mobile, "tablet")).Error.Code.Value.ShouldBe(LicensingErrors.MobileUsersExhausted);
        (await SignInAsync(node, "operator", ClientKind.Mobile, "tablet")).Value.ShouldBeOfType<SignInOutcome.Signed>();
        (await SignInAsync(node, "boss", ClientKind.Web, "browser")).Value.ShouldBeOfType<SignInOutcome.Signed>();

        // A time that was written while the clock was ahead becomes now.
        await using (var db = await factory.CreateDbContextAsync(Ct))
        {
            var ahead = DateTimeOffset.UtcNow.AddDays(400);
            (await db.MobileSightings.ExecuteUpdateAsync(set => set.SetProperty(m => m.LastSeenAt, ahead), Ct)).ShouldBe(1);
            await validator.ValidateAsync(Ct);
            (await db.MobileSightings.SingleAsync(Ct)).LastSeenAt.ShouldBeLessThan(DateTimeOffset.UtcNow.AddHours(2));
        }

        var users = node.Services.GetRequiredService<IUserDirectory>();
        var known = users.FindByLogin("operator").Value;
        (await users.UpdateAsync(known.Id, new UserUpdate(Enabled: false), known.Version, new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        (await SignInAsync(node, "boss", ClientKind.Mobile, "tablet")).Value.ShouldBeOfType<SignInOutcome.Signed>();
        (await validator.ValidateAsync(Ct)).ShouldSatisfyAllConditions(s => s.Usage.MobileUsers.ShouldBe(1), s => s.Issues.ShouldBeEmpty());
    }

    private static async Task<Result<SignInOutcome>> SignInAsync(IdentityIntegrationTests.IdentityNode node, string login, ClientKind kind, string client) =>
        await node.Services.GetRequiredService<IAuthenticationService>().SignInLocalAsync(new SignInRequest(login, Password, new ClientContext(kind, client)), Ct);

    private static async Task<IdentityIntegrationTests.IdentityNode> NodeAsync(PostgresDatabase database, string folder, string quotas)
    {
        var node = await IdentityIntegrationTests.NodeAsync(database, configure: services =>
        {
            services.AddWatchpointLicensing(o => o.DataDirectory = folder);

            // Sign-ins end with a session, also the administrator's, without a second factor to enrol.
            services.Replace(ServiceDescriptor.Singleton(new MfaOptions(MfaRequirement.None)));

            services.Replace(ServiceDescriptor.Singleton(sp => new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), sp.GetRequiredService<ISessionRegistry>(),
                sp.GetRequiredService<IMobileUserSightings>(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), sp.GetRequiredService<TimeProvider>(),
                users: sp.GetRequiredService<IUserDirectory>())));

            // The product's validator, trusting the key of this run and reading no real hardware or registry.
            services.Replace(ServiceDescriptor.Singleton(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
                var time = sp.GetRequiredService<TimeProvider>();
                return new LicenceValidator(factory, new FakeFootprintCollector(), LicenceDbFixtures.Records(factory, folder, time), sp.GetRequiredService<UsageCalculator>(),
                    new InstallationIdProvider(LicenceDbFixtures.Site, Path.Combine(folder, "installation-id")), new TodayReleaseDateProvider(time), time,
                    NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted, trial: false);
            }));
        });
        var factory = node.Services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        await LicenceDbFixtures.InsertCurrentAsync(factory,
            LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: quotas)));
        await node.Services.GetRequiredService<LicenceValidator>().ValidateAsync(Ct);
        var users = node.Services.GetRequiredService<IUserDirectory>();
        foreach (var (login, administrator) in new[] { ("operator", false), ("boss", true) })
        {
            (await users.CreateAsync(new NewUser(Login: login, DisplayName: login, Administrator: administrator), Password,
                new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        }

        return node;
    }
}
