using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Activation;
using Watchpoint.Licensing.Internal.Footprints;
using Watchpoint.Licensing.Internal.Notices;
using Watchpoint.Licensing.Internal.Portal;
using Watchpoint.Licensing.Internal.Requests;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Licensing.Tests.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Activation;

public sealed class LicensingApiTests : IAsyncLifetime
{
    private readonly ImportHarness _node = new();
    private readonly Guid _nodeId = Guid.CreateVersion7();
    private readonly FakeFootprintCollector _hardware = new();
    private readonly Tokens _tokens = new();
    private readonly Permissions _permissions = new();
    private readonly Portal.FakePortal _portal = new();
    private readonly Notices.FakeWarningPort _warnings = new();
    private Uri? _address = Portal.FakePortal.Address;
    private WebApplication _app = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(_node.Time);
        services.AddSingleton<ITokenService>(_tokens);
        services.AddSingleton<ISessionRegistry>(new UsageCalculation.FakeSessionRegistry());
        services.AddSingleton<IPermissionEvaluator>(_permissions);
        services.AddSingleton<IDbContextFactory<LicensingDbContext>>(_node.Database);
        services.AddSingleton<IFootprintCollector>(_hardware);
        services.AddSingleton<IChip>(new FakeChip { Key = FakeChip.NewKey("api") });
        services.AddSingleton<ChipKeys>();
        services.AddSingleton<ILicenceGate>(new LicenceGate(_node.Validator, _node.Time));
        services.AddSingleton(_node.Importer);
        services.AddSingleton(new NodeFootprints(_node.Database, _hardware, _node.Time, new LicensingOptions { NodeId = _nodeId.ToString() }));
        services.AddSingleton(_node.Validator);
        services.AddSingleton<IReleaseDateProvider>(new CommitReleaseDate());
        services.AddSingleton(sp => new LicenceRequests(_node.Database,
            sp.GetRequiredService<NodeFootprints>(),
            new UsageCalculator(new UsageCalculation.FakeRegistryReader(), new UsageCalculation.FakeLicenceClassResolver(),
                new UsageCalculation.FakeSessionRegistry(), new UsageCalculation.FakeMobileUserSightings(),
                new UsageCalculation.FakeRemoteHostsSource(), new UsageCalculation.FakeFeatureUsageSource(), _node.Time),
            new InstallationIdProvider(ImportHarness.Site, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
            new UsageCalculation.FakeRegistryReader(), new InstallationKey(_node.Database, new Requests.FakeSecretVault(), _node.Audit), _node.Audit, _node.Time));
        services.AddSingleton(sp => new PortalClient(_address, _portal));
        services.AddSingleton(sp => new OnlineRequests(_node.Database, sp.GetRequiredService<PortalClient>(),
            new InstallationKey(_node.Database, new Requests.FakeSecretVault(), _node.Audit), _node.Importer, _node.Audit, _node.Time));
        services.AddSingleton<Watchpoint.Audit.Contracts.IAuditSink>(_node.Audit);
        services.AddSingleton<WarningSettingsStore>();
        services.AddSingleton<ILicenceWarningPort>(_warnings);
        services.AddSingleton<LicenceWarnings>();
        services.AddSingleton<ILicenceStepUp>(new OnceStepUp((token, _) => token.StartsWith("proof", StringComparison.Ordinal)
            ? Result.Success() : IdentityErrors.StepUpRequired(), _node.Time));
        services.AddWatchpointApi(builder.Configuration, new SystemInfo(_nodeId, "node-1", "development", "1.0.0", [], []), isProduction: false);
        _app = builder.Build();
        _app.UseWatchpointApi();
        _app.MapWatchpointApi();
        _app.MapLicensingEndpoints();
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _node.Dispose();
    }

    private HttpClient Client()
    {
        var client = _app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Issue());
        return client;
    }

    private static object Body(string? stepUp) => new
    {
        licence = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson()),
        stepUpToken = stepUp,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LIC_U_288_A_licence_that_needs_the_portal_says_at_the_import_and_on_its_page_when_none_is_set(bool configured)
    {
        _address = configured ? Portal.FakePortal.Address : null;
        using var client = Client();
        async Task<JsonElement> CheckInAsync() => (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct)).GetProperty("checkIn");
        async Task<bool> ImportAsync(string type, string proof)
        {
            using var answer = await client.PostAsJsonAsync("/api/v1/licensing/licence", new
            {
                licence = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(licenceId: type, type: type, installationId: ImportHarness.Site.ToString("D"))),
                stepUpToken = proof,
            }, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK, await answer.Content.ReadAsStringAsync(Ct));
            return (await answer.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("portalMissing").GetBoolean();
        }

        (await ImportAsync("hardwareBound", "proof-1")).ShouldBeFalse();
        (await CheckInAsync()).ValueKind.ShouldBe(JsonValueKind.Null, "it never checks in");

        // What the licence before it left.
        await using (var db = _node.Database.CreateDbContext())
        {
            db.CheckIns.Add(new CheckInRecord { Id = 1, LicenceId = "before", LastSuccessAt = _node.Time.GetUtcNow(), Failure = CheckInFailure.Clock });
            await db.SaveChangesAsync(Ct);
        }

        (await ImportAsync("onlineValidated", "proof-2")).ShouldBe(!configured);
        var checkIn = await CheckInAsync();
        checkIn.GetProperty("portalMissing").GetBoolean().ShouldBe(!configured);
        checkIn.GetProperty("lastSuccessAt").ValueKind.ShouldBe(JsonValueKind.Null);
        checkIn.GetProperty("failure").ValueKind.ShouldBe(JsonValueKind.Null);

        await using (var db = _node.Database.CreateDbContext())
        {
            await db.CheckIns.ExecuteUpdateAsync(c => c.SetProperty(r => r.LicenceId, "onlineValidated"), Ct);
        }

        checkIn = await CheckInAsync();
        checkIn.GetProperty("lastSuccessAt").GetDateTimeOffset().ShouldBe(_node.Time.GetUtcNow());
        checkIn.GetProperty("failure").GetString().ShouldBe("clock");

        _permissions.Allow = false;
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct)).GetProperty("checkIn").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task LIC_U_282_A_node_with_fewer_than_five_parts_is_named_on_the_page_and_in_the_request()
    {
        using var client = Client();
        await _node.Validator.ValidateAsync(Ct);
        async Task<JsonElement> StatusAsync() => (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct)).GetProperty("weakNodes");
        async Task<JsonElement> RequestAsync()
        {
            var answer = await client.PostAsJsonAsync("/api/v1/licensing/requests", new { kind = "activation" }, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK);
            return await answer.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        (await RequestAsync()).GetProperty("weakNodes").GetArrayLength().ShouldBe(0);
        (await StatusAsync()).GetArrayLength().ShouldBe(0);

        var parts = new Dictionary<string, string?>(FakeFootprintCollector.MatchingFootprint.Components) { ["board"] = null, ["disk"] = null };
        _hardware.Reading = new FootprintReading(new Footprint(1, parts), [], new Dictionary<FootprintComponentKind, PartAbsence>
        {
            [FootprintComponentKind.Board] = PartAbsence.NotAllowed,
            [FootprintComponentKind.Disk] = PartAbsence.Missing,
        });
        var request = await RequestAsync();
        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/v1/licensing/requests/{request.GetProperty("id").GetString()}", Ct);
        foreach (var weak in new[] { request.GetProperty("weakNodes"), stored.GetProperty("weakNodes"), await StatusAsync() })
        {
            var node = weak.EnumerateArray().ShouldHaveSingleItem();
            node.GetProperty("name").GetString().ShouldBe("node-1");
            node.GetProperty("missing").EnumerateArray().Select(m => m.GetString()).ShouldBe(["board", "disk"]);
        }

        var absent = (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/footprints", Ct)).GetProperty("absent");
        absent.GetProperty("board").GetString().ShouldBe("notAllowed");
        absent.GetProperty("disk").GetString().ShouldBe("missing");
    }

    [Fact]
    public async Task LIC_U_077_Import_and_details_need_config_licence_and_the_import_a_step_up()
    {
        using var client = Client();
        await _node.Validator.ValidateAsync(Ct);

        _permissions.Allow = false;
        (await client.PostAsJsonAsync("/api/v1/licensing/licence", Body("proof"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/v1/licensing/licences", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/v1/licensing/footprints", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var summary = await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct);
        summary.GetProperty("state").GetString().ShouldBe("unlicensed");
        summary.GetProperty("usage").ValueKind.ShouldBe(JsonValueKind.Null);
        summary.GetProperty("licence").ValueKind.ShouldBe(JsonValueKind.Null);
        _node.Audit.Records.ShouldBeEmpty();

        _permissions.Allow = true;
        (await client.PostAsJsonAsync("/api/v1/licensing/licence", Body(null), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/v1/licensing/licence", Body("proof"), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/licences", Ct)).GetProperty("items").GetArrayLength().ShouldBe(1);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/footprints", Ct)).GetProperty("matches")[0].GetProperty("matchedCount").GetInt32().ShouldBe(5);
        var details = await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct);
        details.GetProperty("licence").GetProperty("licenceId").GetString().ShouldBe("LIC-2026-000123");
        details.GetProperty("quotas").ValueKind.ShouldBe(JsonValueKind.Object);
        details.GetProperty("licensedFeatures").ValueKind.ShouldBe(JsonValueKind.Array);
        details.GetProperty("nodeNames").ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(7, true)]
    public async Task LIC_U_242_The_end_of_a_licence_is_told_to_everybody_in_its_last_week_and_before_to_who_manages_it(int days, bool everybody)
    {
        var end = _node.Time.GetUtcNow().AddDays(days);
        var document = LicenceDbFixtures.SignedDocument(LicenceDbFixtures.PayloadJson(modelJson: $$"""{"kind":"subscription","termEnd":"{{end:O}}"}"""));
        (await _node.Importer.ImportAsync(document, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        await _node.Validator.ValidateAsync(Ct);
        using var client = Client();
        async Task<string?[]> IssuesAsync() => [.. (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct)).GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("kind").GetString())];

        (await IssuesAsync()).ShouldBe(["termEnding"]);
        _permissions.Allow = false;
        (await IssuesAsync()).ShouldBe(everybody ? ["termEnding"] : []);
    }

    [Fact]
    public async Task LIC_U_100_A_step_up_proof_imports_once()
    {
        using var client = Client();
        (await client.PostAsJsonAsync("/api/v1/licensing/licence", new { stepUpToken = "proof-1" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // The request without a file did not cost the proof.
        (await client.PostAsJsonAsync("/api/v1/licensing/licence", Body("proof-1"), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var again = await client.PostAsJsonAsync("/api/v1/licensing/licence", Body("proof-1"), Ct);

        again.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("identity.stepup.invalid");
        _node.Audit.Records.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LIC_U_131_Requests_need_config_licence_and_the_file_is_what_the_preview_showed()
    {
        using var client = Client();
        var body = new { kind = "activation", activationCode = "ORDER-1", country = "fr" };
        _permissions.Allow = false;
        (await client.PostAsJsonAsync("/api/v1/licensing/requests", body, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/v1/licensing/requests", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/v1/licensing/requests/{Guid.CreateVersion7()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"/api/v1/licensing/requests/{Guid.CreateVersion7()}/file", null, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.Forbidden);

        _permissions.Allow = true;
        var preview = await client.PostAsJsonAsync("/api/v1/licensing/requests", body, Ct);
        preview.StatusCode.ShouldBe(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync(Ct));
        var request = await preview.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = request.GetProperty("id").GetString();
        var file = await client.PostAsync($"/api/v1/licensing/requests/{id}/file", null, Ct);

        file.Content.Headers.ContentDisposition!.FileName.ShouldEndWith(".wprq");
        Format.LicenceRequestFile.Verify(await file.Content.ReadAsStringAsync(Ct)).Value.Document
            .ShouldBe(request.GetProperty("document").GetString());
        var items = (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/requests", Ct)).GetProperty("items");
        items.GetArrayLength().ShouldBe(1);
        items[0].GetProperty("status").GetString().ShouldBe("saved");
    }

    [Fact]
    public async Task LIC_U_137_Sending_a_request_online_needs_a_step_up()
    {
        using var client = Client();
        var request = await (await client.PostAsJsonAsync("/api/v1/licensing/requests", new { kind = "activation" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        var (id, sha256) = (request.GetProperty("id").GetString(), request.GetProperty("sha256").GetString());
        _portal.Answer = (_, _, _) => (HttpStatusCode.OK, $$"""{"requestId":"{{id}}"}""");

        (await client.PostAsJsonAsync($"/api/v1/licensing/requests/{id}/submit", new { sha256 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _portal.Calls.ShouldBeEmpty();
        var sent = await client.PostAsJsonAsync($"/api/v1/licensing/requests/{id}/submit", new { sha256, stepUpToken = "proof" }, Ct);

        sent.StatusCode.ShouldBe(HttpStatusCode.NoContent, await sent.Content.ReadAsStringAsync(Ct));
        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/requests", Ct);
        list.GetProperty("online").GetBoolean().ShouldBeTrue();
        list.GetProperty("chip").GetString().ShouldBe("present");
        list.GetProperty("items")[0].GetProperty("status").GetString().ShouldBe("submitted");
    }

    [Fact]
    public async Task LIC_U_251_The_warnings_need_config_licence_and_work_on_a_restricted_site()
    {
        const string Path = "/api/v1/licensing/warnings";
        using var client = Client();
        await _node.Validator.ValidateAsync(Ct);
        _permissions.Allow = false;
        (await client.GetAsync(Path, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PutAsJsonAsync(Path, new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync(Path + "/test", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        _permissions.Allow = true;
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/licensing/status", Ct)).GetProperty("state").GetString().ShouldBe("unlicensed");
        var first = await client.GetAsync(Path, Ct);
        var body = await first.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("settings").GetProperty("daysBefore").EnumerateArray().Select(d => d.GetInt32()).ShouldBe([30, 14, 7, 1]);

        var office = _warnings.Person("Office");
        async Task<HttpResponseMessage> PutAsync(object settings, string? version)
        {
            using var put = new HttpRequestMessage(HttpMethod.Put, Path) { Content = JsonContent.Create(settings) };
            if (version is not null)
            {
                put.Headers.TryAddWithoutValidation("If-Match", version);
            }

            return await client.SendAsync(put, Ct);
        }

        var settings = new
        {
            recipients = new[] { new { kind = "contact", id = office.Id } },
            email = true,
            sms = false,
            webhooks = Array.Empty<string>(),
            daysBefore = new[] { 10 },
            dailyInGrace = true,
            tell = new { term = true, checkIn = true, grace = true, restriction = true },
        };
        (await PutAsync(settings, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await PutAsync(new { }, first.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var saved = await PutAsync(settings, first.Headers.ETag!.Tag);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        (await PutAsync(settings, first.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        (await client.PostAsync(Path + "/test", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync(Path + "/test", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var person = (await client.GetFromJsonAsync<JsonElement>(Path, Ct)).GetProperty("people")[0];
        person.GetProperty("name").GetString().ShouldBe("Office");
        person.GetProperty("channels")[0].GetProperty("test").GetProperty("status").GetString().ShouldBe("sent");
    }

    private sealed class Permissions : IPermissionEvaluator
    {
        public bool Allow { get; set; } = true;

        public ValueTask<bool> HasPermissionAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(Allow);

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(ICurrentUser user, PermissionCode permission, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Tokens : ITokenService
    {
        private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

        public string Issue()
        {
            var token = "tok-" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            _issued[token] = new AccessTokenClaims(UserId.New(), SessionId.New(), ClientKind.Desktop, null, false, "en", "urn:test", "watchpoint",
                now.AddMinutes(-1), now.AddHours(1), token);
            return token;
        }

        public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

        public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt) =>
            Task.FromResult(_issued.TryGetValue(jwt, out var claims) ? Result.Success(claims) : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
    }
}
