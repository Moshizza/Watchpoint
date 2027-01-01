using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Api.Internal.Live;
using Watchpoint.Api.Tests.Live;
using Watchpoint.Api.Tests.Support;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Api.Tests;

/// <summary>What a node serves and lets in of the web client (spec WEB §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "WEB")]
public sealed class WebClientHostingTests : IDisposable
{
    private const string Site = "https://wp.example.com";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wp-web-" + Guid.NewGuid().ToString("N"));

    public WebClientHostingTests()
    {
        foreach (var bundle in new[] { "desktop", "web" })
        {
            Directory.CreateDirectory(Path.Combine(_root, bundle, "assets"));
            File.WriteAllText(Path.Combine(_root, bundle, "index.html"), "<!doctype html><title>" + bundle + "</title>");
            File.WriteAllText(Path.Combine(_root, bundle, "assets", "index-1.js"), "1");
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Task<ApiHost> StartAsync(WebClientOptions web, bool production = true, string? proxy = null, ILiveHubControl? live = null) => ApiHost.StartAsync(
        app => app.MapGet("/api/v1/tests/me", () => Results.Ok()).RequireAuthentication().WithName("Tests_GetMe"),
        new Dictionary<string, string?> { ["Api:UiRoot"] = _root, ["Http:TrustedProxies:0"] = proxy }.Where(s => s.Value is not null).ToDictionary(),
        production,
        s => s.AddSingleton(new WebAccess(web)),
        after: s =>
        {
            if (live is not null)
            {
                s.AddSingleton(live);
            }
        });

    [Fact]
    public async Task WEB_U_013_A_disabled_web_client_is_not_there()
    {
        await using var on = await StartAsync(new WebClientOptions());
        (await on.Client.GetStringAsync(Site + "/app/web/", Ct)).ShouldContain("<title>web");
        using (var start = await on.Client.GetAsync(Site + "/", Ct))
        {
            start.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            start.Headers.Location!.OriginalString.ShouldBe("/app/web/");
        }

        await using var off = await StartAsync(new WebClientOptions { Enabled = false });
        foreach (var path in new[] { "/", "/app/web", "/app/web/", "/app/web/index.html", "/app/web/alarms/1", "/app/web/assets/index-1.js" })
        {
            (await off.Client.GetAsync(Site + path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }

        (await off.Client.GetAsync(Site + "/app/desktop/", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // A session of before is not let in either.
        await RefusedAsync(off, ClientKind.Web, "10.1.2.3", null, "identity.client_kind.disabled");
        (await StatusAsync(off, ClientKind.Desktop, "10.1.2.3", null)).ShouldBe(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task WEB_U_014_The_network_is_checked_on_every_request_and_a_proxy_is_believed_only_when_it_is_named()
    {
        var web = new WebClientOptions { AllowedNetworks = [IPNetwork.Parse("10.0.0.0/8")] };
        var live = new Closed();
        await using (var direct = await StartAsync(web, live: live))
        {
            (await StatusAsync(direct, ClientKind.Web, "10.1.2.3", null)).ShouldBe(StatusCodes.Status200OK);
            live.All.ShouldBeEmpty();
            var session = await RefusedAsync(direct, ClientKind.Web, "192.0.2.7", null, "identity.web.network_not_allowed");
            live.All.ShouldBe([(session, "networkNotAllowed")]);
            direct.Sessions.Revoked.ShouldBeEmpty("the session goes on when the person is back");
            direct.Sessions.Touches.ShouldBe(1);

            // Nobody named a proxy: what a request says about its address counts for nothing.
            await RefusedAsync(direct, ClientKind.Web, "192.0.2.7", "10.1.2.3", "identity.web.network_not_allowed");
            (await StatusAsync(direct, ClientKind.Desktop, "192.0.2.7", null)).ShouldBe(StatusCodes.Status200OK);
        }

        await using var behind = await StartAsync(web, proxy: "172.16.0.1/32");
        (await StatusAsync(behind, ClientKind.Web, "172.16.0.1", "10.1.2.3")).ShouldBe(StatusCodes.Status200OK);
        await RefusedAsync(behind, ClientKind.Web, "172.16.0.1", "192.0.2.7", "identity.web.network_not_allowed");
        await RefusedAsync(behind, ClientKind.Web, "172.16.0.2", "10.1.2.3", "identity.web.network_not_allowed");
    }

    [Fact]
    public async Task WEB_U_015_The_sign_in_page_knows_that_there_is_no_password()
    {
        await using var with = await StartAsync(new WebClientOptions { SsoOnly = true });
        await using var without = await StartAsync(new WebClientOptions());

        JsonDocument.Parse(await with.Client.GetStringAsync(Site + "/api/v1/system/info", Ct)).RootElement.GetProperty("webSsoOnly").GetBoolean().ShouldBeTrue();
        JsonDocument.Parse(await without.Client.GetStringAsync(Site + "/api/v1/system/info", Ct)).RootElement.TryGetProperty("webSsoOnly", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task API_U_120_Everybody_may_read_how_the_product_looks_here()
    {
        await using var chosen = await ApiHost.StartAsync(_ => { }, services: s => s.AddSingleton<ISiteAppearanceProvider>(new Skin("ocean")));
        await using var standard = await ApiHost.StartAsync(_ => { }, services: s => s.AddSingleton<ISiteAppearanceProvider>(new Skin(null)));

        JsonDocument.Parse(await chosen.Client.GetStringAsync("/api/v1/system/info", Ct)).RootElement.GetProperty("appearance").GetRawText().ShouldBe("""{"skin":"ocean"}""");
        JsonDocument.Parse(await standard.Client.GetStringAsync("/api/v1/system/info", Ct)).RootElement.TryGetProperty("appearance", out _).ShouldBeFalse();

        var colours = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["dark"] = new Dictionary<string, string> { ["state-normal"] = "#00ff88" } };
        await using var own = await ApiHost.StartAsync(_ => { }, services: s => s.AddSingleton<ISiteAppearanceProvider>(new Skin("dawn", colours)));
        JsonDocument.Parse(await own.Client.GetStringAsync("/api/v1/system/info", Ct)).RootElement.GetProperty("appearance").GetRawText()
            .ShouldBe("""{"skin":"dawn","colours":{"dark":{"state-normal":"#00ff88"}}}""");
    }

    private sealed class Skin(string? name, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? colours = null) : ISiteAppearanceProvider
    {
        public AppearanceInfo? GetAppearance() => name is null ? null : new(name, colours);
    }

    [Fact]
    public async Task WEB_U_016_A_person_who_signed_in_elsewhere_is_told_so()
    {
        await using var h = new LiveHarness([]);
        var connections = new LiveConnections(h.Options, h.Metrics);
        connections.TryAdd(h.Connection).ShouldBeTrue();

        await new LiveSessionEventSink(connections).PublishSessionRevokedAsync(h.User.SessionId, h.User.UserId, SessionEndReasons.SignedInElsewhere, Ct);

        await h.Client.WaitForAsync(m => m.OfType<ClosingMessage>().Any(), "closing");
        h.Client.Of<ClosingMessage>().Single().Reason.ShouldBe("signedInElsewhere");
        LiveClosings.Of("User disabled").ShouldBe("sessionRevoked");
        LiveClosings.Of(null).ShouldBe("sessionRevoked");
    }

    [Fact]
    public async Task WEB_U_017_The_page_has_the_strict_CSP_and_HSTS_only_where_it_was_switched_on()
    {
        await using (var plain = await StartAsync(new WebClientOptions { PublicUrl = new Uri(Site) }))
        {
            using var page = await plain.Client.GetAsync(Site + "/app/web/", Ct);
            var csp = string.Join(';', page.Headers.GetValues("Content-Security-Policy"));
            csp.ShouldContain("script-src 'self';");
            csp.ShouldContain("connect-src 'self' wss://wp.example.com;");
            csp.ShouldContain("media-src 'self' blob:;");
            page.Headers.Contains("Strict-Transport-Security").ShouldBeFalse();
        }

        await using var on = await StartAsync(new WebClientOptions { PublicUrl = new Uri(Site), Hsts = true });
        (await HstsAsync(on, Site + "/app/web/")).ShouldBe("max-age=31536000");
        (await HstsAsync(on, Site + "/api/v1/system/info")).ShouldBe("max-age=31536000");

        // By another name the node may have a certificate the browser does not know: it stays reachable.
        (await HstsAsync(on, "https://node-1:8443/app/web/")).ShouldBeNull();
        (await HstsAsync(on, "http://wp.example.com/api/v1/system/info")).ShouldBeNull();
    }

    [Fact]
    public async Task WEB_U_019_A_link_to_a_page_of_the_web_client_opens_it()
    {
        await using var host = await StartAsync(new WebClientOptions());

        foreach (var path in new[] { "/app/web/alarms/0197a0c2-0000-7000-8000-000000000001", "/app/web/explore?x=1.5" })
        {
            using var page = await host.Client.GetAsync(Site + path, Ct);
            (await page.Content.ReadAsStringAsync(Ct)).ShouldContain("<title>web");
            page.Headers.CacheControl!.NoCache.ShouldBeTrue();
            page.Headers.Contains("Content-Security-Policy").ShouldBeTrue();
        }

        // What is not there stays not there: a script answered with a page would only confuse.
        foreach (var path in new[] { "/app/web/assets/gone", "/app/web/gone.js", "/app/web/../secret", "/app/webx/alarms", "/app/desktop/alarms/1" })
        {
            (await host.Client.GetAsync(Site + path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }
    }

    [Fact]
    public async Task WEB_U_023_No_other_origin_may_read_an_answer()
    {
        await using var host = await StartAsync(new WebClientOptions { PublicUrl = new Uri(Site) });
        foreach (var (method, path) in new[] { ("GET", "/api/v1/system/info"), ("OPTIONS", "/api/v1/auth/refresh"), ("POST", "/api/v1/auth/refresh"), ("GET", "/app/web/"), ("OPTIONS", "/hub/v1/negotiate") })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), Site + path);
            request.Headers.Add("Origin", "https://other.example");
            request.Headers.Add("Access-Control-Request-Method", "POST");
            using var response = await host.Client.SendAsync(request, Ct);
            response.Headers.Where(h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty(method + " " + path);
        }
    }

    private static async Task<string?> HstsAsync(ApiHost host, string url)
    {
        using var response = await host.Client.GetAsync(url, Ct);
        return response.Headers.TryGetValues("Strict-Transport-Security", out var values) ? values.Single() : null;
    }

    private static async Task<int> StatusAsync(ApiHost host, ClientKind kind, string from, string? forwarded) => (await AskAsync(host, kind, from, forwarded)).Context.Response.StatusCode;

    private static async Task<SessionId> RefusedAsync(ApiHost host, ClientKind kind, string from, string? forwarded, string code)
    {
        var (context, session) = await AskAsync(host, kind, from, forwarded);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        JsonDocument.Parse(context.Response.Body).RootElement.GetProperty("code").GetString().ShouldBe(code);
        return session;
    }

    private static async Task<(HttpContext Context, SessionId Session)> AskAsync(ApiHost host, ClientKind kind, string from, string? forwarded)
    {
        var token = host.Tokens.Issue(false, kind);
        var context = await host.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Scheme = "https";
            c.Request.Host = new HostString("wp.example.com");
            c.Request.Path = "/api/v1/tests/me";
            c.Request.Headers.Authorization = "Bearer " + token;
            c.Connection.RemoteIpAddress = IPAddress.Parse(from);
            if (forwarded is not null)
            {
                c.Request.Headers["X-Forwarded-For"] = forwarded;
            }
        }, Ct);
        return (context, host.Tokens.ClaimsOf(token).SessionId);
    }

    private sealed class Closed : ILiveHubControl
    {
        public List<(SessionId Session, string Reason)> All { get; } = [];

        public int ConnectedSessions => throw new NotSupportedException();

        public void RightsChanged(UserId user) => throw new NotSupportedException();

        public void SessionRevoked(SessionId session) => throw new NotSupportedException();

        public void SessionClosed(SessionId session, string reason) => All.Add((session, reason));

        public void MaintenanceStarted(Func<SessionId, bool> losesAccess) => throw new NotSupportedException();
    }
}
