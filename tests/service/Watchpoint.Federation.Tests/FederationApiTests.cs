using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;

namespace Watchpoint.Federation.Tests;

public sealed class FederationApiTests
{
    private const string Links = "/api/v1/federation/links";
    private const string Invitations = "/api/v1/federation/invitations";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FED_U_074_The_API_needs_the_right_a_desktop_client_a_fresh_proof_to_pair_and_the_version_to_change()
    {
        var time = TestTime.CreateProvider();
        await using var central = new TestSite("head-office", time);
        await using var child = new TestSite("plant", time);
        var tokens = new FakeTokens();
        await using var app = Build(child, time, tokens);
        await app.StartAsync(Ct);
        HttpClient Client(bool admin, ClientKind kind = ClientKind.Desktop)
        {
            var client = app.GetTestServer().CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Issue(admin, kind));
            return client;
        }

        using var user = Client(admin: false);
        using var web = Client(admin: true, ClientKind.Web);
        using var admin = Client(admin: true);
        (await ReadAsync(await user.GetAsync(Links, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await ReadAsync(await user.PostAsJsonAsync(Invitations, new { name = "x", role = "child", stepUpToken = "p0" }, Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        (await ReadAsync(await web.PostAsJsonAsync(Invitations, new { name = "x", role = "child", stepUpToken = "p0" }, Ct))).ShouldBe((HttpStatusCode.Forbidden, "api.client_kind.not_allowed"));

        // To invite: a proof that counts once.
        (await ReadAsync(await admin.PostAsJsonAsync(Invitations, new { name = "x", role = "child" }, Ct))).Code.ShouldBe("identity.stepup.required");
        (await ReadAsync(await admin.PostAsJsonAsync(Invitations, new { name = "x", role = "both", stepUpToken = "p1" }, Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(await admin.PostAsJsonAsync(Invitations, new { name = " ", role = "child", stepUpToken = "p1" }, Ct))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(await admin.PostAsJsonAsync(Invitations, new { name = "x", role = "child", stepUpToken = "p1" }, Ct))).Code.ShouldBe("identity.stepup.invalid");
        using var created = await admin.PostAsJsonAsync(Invitations, new { name = "To nobody", role = "child", stepUpToken = "p2" }, Ct);
        (created.StatusCode, created.Headers.CacheControl!.NoStore).ShouldBe((HttpStatusCode.Created, true));
        var open = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("link");
        (open.GetProperty("status").GetString(), open.GetProperty("role").GetString()).ShouldBe(("invited", "child"));
        (await admin.GetStringAsync(Links, Ct)).ShouldNotContain("wpfed1", Case.Sensitive, "it is shown once");

        // To accept: read it, compare, prove.
        var (_, text) = await central.InviteAsync(FederationRole.Central, Ct, child);
        using var read = await admin.PostAsJsonAsync(Invitations + "/read", new { invitation = text }, Ct);
        var content = await read.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var fingerprint = content.GetProperty("caFingerprint").GetString();
        (content.GetProperty("siteName").GetString(), content.GetProperty("role").GetString(), fingerprint).ShouldBe(("head-office", "child", central.Fingerprint));
        (await ReadAsync(await admin.PostAsJsonAsync(Links + "/accept", new { invitation = text, name = "HQ", fingerprint }, Ct))).Code.ShouldBe("identity.stepup.required");
        using var accepted = await admin.PostAsJsonAsync(Links + "/accept", new { invitation = text, name = "HQ", fingerprint, stepUpToken = "p3" }, Ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var path = accepted.Headers.Location!.ToString();
        var version = accepted.Headers.ETag!.Tag;
        (await ReadAsync(await admin.PostAsJsonAsync(path + "/confirm", new { fingerprint }, Ct))).Code.ShouldBe("identity.stepup.required");

        // How it stands: for who may see the links.
        await child.States.FailedAsync(child.Links.All.Single(l => l.Peer is not null).Id, 0, new Ending(FedErrors.LinkUnreachableCode, false, false), Ct);
        (await ReadAsync(await user.GetAsync("/api/v1/federation/connections", Ct))).ShouldBe((HttpStatusCode.Forbidden, "common.forbidden"));
        var connection = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/federation/connections", Ct)).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        (connection.GetProperty("connected").GetBoolean(), connection.GetProperty("reason").GetString(), connection.GetProperty("node").GetString()).ShouldBe((false, "fed.link.unreachable", "plant-1"));

        // To change: the version that was seen.
        (await ReadAsync(await PatchAsync(admin, path, """{"name":"Head office"}""", null))).ShouldBe(((HttpStatusCode)428, "common.version.required"));
        (await ReadAsync(await PatchAsync(admin, path, """{"name":"Head office"}""", "\"99\""))).ShouldBe((HttpStatusCode.PreconditionFailed, "common.version.conflict"));
        (await ReadAsync(await PatchAsync(admin, path, """{"addresses":["http://hq"]}""", version))).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(await PatchAsync(admin, $"{Links}/{open.GetProperty("id").GetGuid()}", """{"addresses":["https://hq:7445"]}""", "\"0\""))).Status.ShouldBe(HttpStatusCode.BadRequest);
        using var changed = await PatchAsync(admin, path, """{"name":"Head office","addresses":["https://hq:7445"]}""", version);
        changed.StatusCode.ShouldBe(HttpStatusCode.OK);
        changed.Headers.ETag!.Tag.ShouldNotBe(version);

        // What is sent: nothing until it is chosen, and a proof for everything that widens it.
        async Task<(HttpStatusCode, string?)> FilterAsync(string json, string to) => await ReadAsync(await PatchAsync(admin, to + "/filter", json, (await admin.GetAsync(to, Ct)).Headers.ETag!.Tag, HttpMethod.Put));
        (await admin.GetFromJsonAsync<JsonElement>(path, Ct)).GetProperty("filter").ValueKind.ShouldBe(JsonValueKind.Null);
        (await ReadAsync(await PatchAsync(admin, path + "/filter", """{"filter":{},"stepUpToken":"p4"}""", null, HttpMethod.Put))).ShouldBe(((HttpStatusCode)428, "common.version.required"));
        (await FilterAsync("""{"stepUpToken":"p4"}""", path)).Item1.ShouldBe(HttpStatusCode.BadRequest);
        (await FilterAsync("""{"filter":{"alarms":{"minPriority":0}},"stepUpToken":"p4"}""", path)).Item1.ShouldBe(HttpStatusCode.BadRequest);
        (await FilterAsync("""{"filter":{"alarms":{"minPriority":300}}}""", path)).Item2.ShouldBe("identity.stepup.required");
        (await FilterAsync("""{"filter":{"alarms":{"minPriority":300}},"stepUpToken":"p4"}""", path)).Item1.ShouldBe(HttpStatusCode.OK);
        (await FilterAsync("""{"filter":{"alarms":{"minPriority":200}}}""", path)).Item2.ShouldBe("identity.stepup.required");
        (await FilterAsync("""{"filter":{"alarms":{"minPriority":400}}}""", path)).Item1.ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<JsonElement>(path, Ct)).GetProperty("filter").GetProperty("alarms").GetProperty("minPriority").GetInt32().ShouldBe(400);
        child.Audit.Records.Count(r => r.Action.ToString() == "federation.filterChanged").ShouldBe(2);
        (await central.Service.SetFilterAsync(central.Links.All[0].Id, new FederationFilter(), central.Links.All[0].Version, Result.Success, central.Admin, Ct)).ShouldFailWith("fed.filter.child_only");

        (await ReadAsync(await admin.DeleteAsync(path, Ct))).ShouldBe((HttpStatusCode.Conflict, "fed.link.status"));
        (await admin.PostAsync(path + "/suspend", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsync(path + "/resume", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsync(path + "/revoke", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var link = await admin.GetFromJsonAsync<JsonElement>(path, Ct);
        (link.GetProperty("status").GetString(), link.GetProperty("name").GetString()).ShouldBe(("revoked", "Head office"));
        (await admin.DeleteAsync(path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ReadAsync(await admin.GetAsync(path, Ct))).ShouldBe((HttpStatusCode.NotFound, "fed.link.not_found"));
        await app.StopAsync(Ct);
    }

    private static WebApplication Build(TestSite site, TimeProvider time, FakeTokens tokens)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<ITokenService>(tokens);
        builder.Services.AddSingleton<ISessionRegistry>(new FakeSessions());
        builder.Services.AddSingleton(site.Links);
        builder.Services.AddSingleton<IFederationLinks>(site.Links);
        builder.Services.AddSingleton<IFederationConnections>(site.States);
        builder.Services.AddSingleton(site.Service);
        builder.Services.AddSingleton(new FederationStepUp(new SingleUseStepUp(AnyProof.Create<IAuthenticationService, AnyProof>(), time)));
        builder.Services.AddWatchpointApi(builder.Configuration, new SystemInfo(site.Id.Value, "node-1", "development", "1.2.3", [], ["https://node-1:8443"]), false);
        var app = builder.Build();
        app.UseWatchpointApi();
        app.MapWatchpointApi();
        app.MapFederationEndpoints();
        return app;
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string path, string json, string? ifMatch, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Patch, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> ReadAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return (response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
        }
    }

#pragma warning disable CA1852 // A proxy is derived from it.
    /// <summary>Every proof is of this session and fresh.</summary>
    private class AnyProof : DispatchProxy
#pragma warning restore CA1852
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Result.Success();
    }
}
