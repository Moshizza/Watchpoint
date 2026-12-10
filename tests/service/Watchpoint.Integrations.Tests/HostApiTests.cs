using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Internal.Hosting;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Integrations.Tests;

public sealed class HostApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_U_029_Hosts_API_checks_permissions_client_kind_versions_and_host_errors()
    {
        var directory = new FakeHostDirectory();
        var hostId = HostIds.Isolated(Environment.MachineName, "package:acme.a");
        directory.Put(new IsolatedHostSnapshot(hostId, "package:acme.a", HostState.Ready, true, [], HostResourceLimits.Default, "none") { Version = "1.4.0" });
        var registry = new HostRegistry(new HostRegistryFeed(), new InMemoryHostRepository(), TestTime.CreateProvider(), NullLogger<HostRegistry>.Instance, directory);
        await registry.StartAsync(Ct);
        var tokens = new Tokens();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(TestTime.CreateProvider());
        builder.Services.AddSingleton<ITokenService>(tokens);
        builder.Services.AddSingleton<ISessionRegistry>(new Sessions());
        builder.Services.AddSingleton<IHostRegistry>(registry);
        var data = Path.Combine(Path.GetTempPath(), "wp-hostapi-" + Guid.NewGuid().ToString("N")[..12]);
        await using var secrets = new ServiceCollection().AddLogging()
            .AddWatchpointSecrets(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), o => (o.DataDirectory, o.NodeId, o.MasterKeyProvider) = (data, "node-1", "file"))
            .BuildServiceProvider();
        builder.Services.AddSingleton(new RemoteHostPairing(new InMemoryPairingRepository(), registry, secrets.GetRequiredService<ISiteCertificateService>(),
            new HostingOptions { RemotePublicAddresses = ["https://node-1:7444"] }, new LoggingAuditSink(NullLogger<LoggingAuditSink>.Instance), TestTime.CreateProvider(),
            NullLogger<RemoteHostPairing>.Instance));
        builder.Services.AddWatchpointApi(builder.Configuration, new SystemInfo(Guid.CreateVersion7(), "node-1", "development", "1.2.3", [], ["https://node-1:8443"]), false);
        await using var app = builder.Build();
        app.UseWatchpointApi();
        app.MapWatchpointApi();
        app.MapHostEndpoints();
        await app.StartAsync(Ct);
        var server = app.GetTestServer();
        HttpClient Client(bool admin, ClientKind kind = ClientKind.Desktop)
        {
            var client = server.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Issue(admin, kind));
            return client;
        }

        using var anonymous = server.CreateClient();
        using var user = Client(admin: false);
        using var admin = Client(admin: true);
        using var web = Client(admin: true, ClientKind.Web);
        var path = $"/api/v1/hosts/{hostId}";

        // Reading needs config.integrations.view (administrators until RGT); changes need a desktop client.
        (await anonymous.GetAsync("/api/v1/hosts", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await CodeAsync(await user.GetAsync("/api/v1/hosts", Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await user.PostAsync(path + "/restart", null, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await web.PostAsync(path + "/restart", null, Ct))).ShouldBe((HttpStatusCode.Forbidden, "api.client_kind.not_allowed"));

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/hosts", Ct);
        var item = list.GetProperty("items").EnumerateArray().Single();
        (item.GetProperty("id").GetGuid(), item.GetProperty("kind").GetString(), item.GetProperty("state").GetString(), item.GetProperty("hostVersion").GetString())
            .ShouldBe((hostId, "isolated", "ready", "1.4.0"));
        (await admin.GetFromJsonAsync<JsonElement>(path, Ct)).GetProperty("name").GetProperty("default").GetString().ShouldBe("package:acme.a");

        // Unknown hosts are 404 everywhere.
        var unknown = $"/api/v1/hosts/{Guid.CreateVersion7()}";
        (await CodeAsync(await admin.GetAsync(unknown, Ct))).ShouldBe((HttpStatusCode.NotFound, HostingErrors.HostNotFound));
        (await CodeAsync(await admin.GetAsync(unknown + "/timeline", Ct))).ShouldBe((HttpStatusCode.NotFound, HostingErrors.HostNotFound));
        (await CodeAsync(await admin.PostAsync(unknown + "/restart", null, Ct))).ShouldBe((HttpStatusCode.NotFound, HostingErrors.HostNotFound));
        (await CodeAsync(await SendPatchAsync(admin, unknown, """{"enabled":false}""", "\"0\""))).ShouldBe((HttpStatusCode.NotFound, HostingErrors.HostNotFound));

        // Restart is accepted.
        (await admin.PostAsync(path + "/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        directory.Restarts.ShouldBe([hostId]);

        // PATCH needs If-Match and a valid body; a backup host is for remote hosts only; a stale version is refused.
        (await CodeAsync(await SendPatchAsync(admin, path, """{"enabled":false}""", null))).ShouldBe(((HttpStatusCode)428, "common.version.required"));
        (await CodeAsync(await SendPatchAsync(admin, path, """{"enabled":"no"}""", "\"0\""))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeAsync(await SendPatchAsync(admin, path, $$"""{"backupHost":"{{Guid.CreateVersion7()}}"}""", "\"0\""))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeAsync(await SendPatchAsync(admin, path, """{"enabled":false}""", "\"7\""))).ShouldBe((HttpStatusCode.PreconditionFailed, "common.version.conflict"));
        var disabled = await SendPatchAsync(admin, path, """{"enabled":false,"name":"Acme A"}""", "\"0\"");
        disabled.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await disabled.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (body.GetProperty("enabled").GetBoolean(), body.GetProperty("name").GetProperty("default").GetString()).ShouldBe((false, "Acme A"));
        directory.Enabled[hostId].ShouldBeFalse();

        // A disabled host cannot be restarted.
        (await CodeAsync(await admin.PostAsync(path + "/restart", null, Ct))).ShouldBe((HttpStatusCode.Conflict, HostingErrors.HostDisabled));
        (await admin.GetFromJsonAsync<JsonElement>(path + "/timeline", Ct)).GetProperty("items").GetArrayLength().ShouldBe(0);

        // Pairing codes: edit permission, desktop client; the pair request is anonymous.
        (await CodeAsync(await user.PostAsync("/api/v1/hosts/pairing-codes", null, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await CodeAsync(await web.PostAsync("/api/v1/hosts/pairing-codes", null, Ct))).ShouldBe((HttpStatusCode.Forbidden, "api.client_kind.not_allowed"));
        (await CodeAsync(await admin.PostAsJsonAsync("/api/v1/hosts/pairing-codes", new { expectedMachine = 3 }, Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);
        var created = await admin.PostAsJsonAsync("/api/v1/hosts/pairing-codes", new { name = "Plant A", expectedMachine = "plant-a" }, Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var code = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        (await CodeAsync(await anonymous.PostAsJsonAsync("/api/v1/hosts/pair", new { code = "nope" }, Ct))).ShouldBe((HttpStatusCode.BadRequest, HostingErrors.PairingCodeInvalid));
        (await CodeAsync(await anonymous.PostAsync("/api/v1/hosts/pair", new StringContent(new string('x', 20_000)), Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var csr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=x", key, System.Security.Cryptography.HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var paired = await anonymous.PostAsJsonAsync("/api/v1/hosts/pair",
            new { code = code.GetProperty("code").GetString(), csr, machine = "plant-a", os = "linux", arch = "x64", hostVersion = "4.2.0" }, Ct);
        paired.StatusCode.ShouldBe(HttpStatusCode.OK);
        var pairedBody = await paired.Content.ReadFromJsonAsync<JsonElement>(Ct);
        pairedBody.GetProperty("hostId").GetString().ShouldBe(code.GetProperty("hostId").GetString());
        pairedBody.GetProperty("certificate").GetString()!.ShouldStartWith("-----BEGIN CERTIFICATE-----");
        pairedBody.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()).ShouldBe(["https://node-1:7444"]);
        var remote = await admin.GetFromJsonAsync<JsonElement>("/api/v1/hosts/" + code.GetProperty("hostId").GetString(), Ct);
        (remote.GetProperty("kind").GetString(), remote.GetProperty("state").GetString(), remote.GetProperty("name").GetProperty("default").GetString())
            .ShouldBe(("remote", "unavailable", "Plant A"));

        await app.StopAsync(Ct);
        await registry.DisposeAsync();
        Directory.Delete(data, recursive: true);
    }

    private static async Task<HttpResponseMessage> SendPatchAsync(HttpClient client, string path, string json, string? ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, path) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> CodeAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            var code = text.Length > 0 && JsonDocument.Parse(text).RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("code", out var c) ? c.GetString() : null;
            return (response.StatusCode, code);
        }
    }

    private sealed class Tokens : ITokenService
    {
        private readonly Dictionary<string, AccessTokenClaims> _issued = new(StringComparer.Ordinal);

        public string Issue(bool admin, ClientKind kind)
        {
            var token = "tok-" + Guid.NewGuid().ToString("N");
            var now = TestTime.Start;
            lock (_issued)
            {
                _issued[token] = new AccessTokenClaims(UserId.New(), SessionId.New(), kind, null, admin, "en", "urn:test", "watchpoint", now, now.AddMinutes(10), token);
            }

            return token;
        }

        public (string Token, DateTimeOffset ExpiresAt) IssueAccessToken(Session session, User user) => throw new NotSupportedException();

        public Task<Result<AccessTokenClaims>> ValidateAccessTokenAsync(string jwt)
        {
            lock (_issued)
            {
                return Task.FromResult(_issued.TryGetValue(jwt, out var claims) ? Result.Success(claims) : (Result<AccessTokenClaims>)IdentityErrors.TokenInvalid());
            }
        }
    }

    private sealed class Sessions : ISessionRegistry
    {
        public IReadOnlyList<Session> ListActive(SessionQuery query) => [];

        public Result<Session> Get(SessionId id) => throw new NotSupportedException();

        public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct) => throw new NotSupportedException();

        public bool IsRevoked(SessionId id) => false;

        public void Touch(SessionId id)
        {
        }
    }
}
