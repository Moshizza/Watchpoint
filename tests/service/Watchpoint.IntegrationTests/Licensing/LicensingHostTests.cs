using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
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
        await using var node = await IdentityIntegrationTests.NodeAsync(database, configure: services =>
        {
            services.AddWatchpointLicensing(o => o.DataDirectory = folder);

            // Sign-ins end with a session, also the administrator's, without a second factor to enrol.
            services.Replace(ServiceDescriptor.Singleton(new MfaOptions(MfaRequirement.None)));

            // The product's validator, trusting the key of this run and reading no real hardware or registry.
            services.Replace(ServiceDescriptor.Singleton(sp =>
            {
                var factory = sp.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
                var time = sp.GetRequiredService<TimeProvider>();
                var usage = new UsageCalculator(new FakeRegistryReader(), new FakeLicenceClassResolver(), sp.GetRequiredService<ISessionRegistry>(),
                    new FakeMobileUserSightings(), new FakeRemoteHostsSource(), new FakeFeatureUsageSource(), time);
                return new LicenceValidator(factory, new FakeFootprintCollector(), new ClockGuard(factory, Path.Combine(folder, "guard.json"), time), usage,
                    new InstallationIdProvider(Guid.Empty, Path.Combine(folder, "installation-id")), new TodayReleaseDateProvider(time), time,
                    NullLogger<LicenceValidator>.Instance, keys: LicenceDbFixtures.Trusted);
            }));
        });
        var factory = node.Services.GetRequiredService<IDbContextFactory<LicensingDbContext>>();
        await LicenceDbFixtures.InsertCurrentAsync(factory,
            LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(quotasJson: """{"desktopSeats":2,"webSeats":1}""")));
        await node.Services.GetRequiredService<LicenceValidator>().ValidateAsync(Ct);
        var users = node.Services.GetRequiredService<IUserDirectory>();
        foreach (var (login, administrator) in new[] { ("operator", false), ("boss", true) })
        {
            (await users.CreateAsync(new NewUser(Login: login, DisplayName: login, Administrator: administrator), Password,
                new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        }

        var authentication = node.Services.GetRequiredService<IAuthenticationService>();
        var next = 0;
        async Task<Result<SignInOutcome>> SignInAsync(string login, ClientKind kind) => await authentication.SignInLocalAsync(
            new SignInRequest(login, Password, new ClientContext(kind, "client-" + (++next).ToString(CultureInfo.InvariantCulture))), Ct);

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
    }
}
