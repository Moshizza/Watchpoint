using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.ContractTests.Api;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Desktop;

/// <summary>
/// DSK ↔ API (integration matrix §2.13): the node's hosting of the desktop bundle and the desktop-only configuration
/// endpoints. X-DSK-API-C-002 (shell pinning) runs the shell's TrustManager, so it lives in <c>tests/ui/contract</c>.
/// </summary>
[Trait("layer", "C")]
[Trait("spec", "DSK")]
public sealed class DesktopContractTests(PostgresContainerFixture postgres)
{
    private const string Script = "assets/index-B7d1x9Qe.js";
    private const string Style = "assets/index-Cq3vZ0aL.css";

    /// <summary>The CSP of spec DSK §5, directive by directive (the host may add stricter ones).</summary>
    private static readonly Dictionary<string, string[]> _policy = new(StringComparer.Ordinal)
    {
        ["default-src"] = ["'self'"],
        ["script-src"] = ["'self'"],
        ["style-src"] = ["'self'", "'unsafe-inline'"],
        ["img-src"] = ["'self'", "data:", "blob:"],
        ["media-src"] = ["'self'", "blob:"],
        ["frame-ancestors"] = ["'none'"],
        ["base-uri"] = ["'self'"],
        ["form-action"] = ["'self'"],
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_DSK_API_C_001_Desktop_bundle_served_with_CSP_and_cache_headers_and_immutable_hashed_assets()
    {
        var ui = Directory.CreateTempSubdirectory("wp-contract-ui-").FullName;
        try
        {
            Stage(Path.Combine(ui, "desktop"));
            await using var node = await ContractNode.StartAsync(postgres, nameof(X_DSK_API_C_001_Desktop_bundle_served_with_CSP_and_cache_headers_and_immutable_hashed_assets), Ct,
                new ContractNodeOptions { Seed = false, Settings = new Dictionary<string, string?> { ["Api:UiRoot"] = ui } });
            using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = node.BaseAddress };
            var host = node.BaseAddress.Authority;

            // M1 Development: / redirects to the desktop bundle.
            var root = await browser.GetAsync("/", Ct);
            root.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            root.Headers.Location!.OriginalString.ShouldBe("/app/desktop/");

            // index.html: revalidated on every load, strict CSP, anonymous (the bundle is public code).
            var index = await browser.GetAsync("/app/desktop/", Ct);
            index.StatusCode.ShouldBe(HttpStatusCode.OK);
            index.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
            index.Headers.CacheControl!.NoCache.ShouldBeTrue();
            index.Headers.CacheControl.MaxAge.ShouldBeNull();
            SecurityHeaders(index, $"ws://{host}");
            var html = await index.Content.ReadAsStringAsync(Ct);

            // Every hashed asset index.html references: immutable for a year, same headers.
            foreach (var asset in new[] { Script, Style })
            {
                html.ShouldContain("/app/desktop/" + asset);
                var response = await browser.GetAsync("/app/desktop/" + asset, Ct);
                response.StatusCode.ShouldBe(HttpStatusCode.OK, asset);
                response.Headers.CacheControl!.ToString().ShouldBe("public, max-age=31536000, immutable", asset);
                SecurityHeaders(response, $"ws://{host}");
            }

            (await browser.GetAsync("/app/desktop/" + Script, Ct)).Content.Headers.ContentType!.MediaType.ShouldBe("text/javascript");
            (await browser.GetAsync("/app/desktop/" + Style, Ct)).Content.Headers.ContentType!.MediaType.ShouldBe("text/css");

            // Files outside assets/ are not hashed: revalidated too.
            var icon = await browser.GetAsync("/app/desktop/favicon.svg", Ct);
            icon.StatusCode.ShouldBe(HttpStatusCode.OK);
            icon.Headers.CacheControl!.NoCache.ShouldBeTrue();

            // Missing files and the absent web bundle: 404, never index.html (no client-route fallback, DSK §5).
            (await browser.GetAsync("/app/desktop/assets/index-missing.js", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await browser.GetAsync("/app/web/", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // A forged Host header never reaches the CSP.
            using var forged = new HttpRequestMessage(HttpMethod.Get, "/app/desktop/");
            forged.Headers.TryAddWithoutValidation("Host", "evil.example;script-src *");
            var refused = await browser.SendAsync(forged, Ct);
            if (refused.StatusCode != HttpStatusCode.BadRequest)
            {
                Policy(refused)["connect-src"].ShouldBe(["'self'"]);
            }
        }
        finally
        {
            Directory.Delete(ui, recursive: true);
        }
    }

    [Fact]
    public async Task X_DSK_API_C_003_A_desktop_token_calls_configuration_endpoints_and_a_web_token_cannot()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_DSK_API_C_003_A_desktop_token_calls_configuration_endpoints_and_a_web_token_cannot), Ct);
        var (desktopToken, _, desktopBody) = await node.SignInAsync("desktop", Ct);
        var (webToken, _, _) = await node.SignInAsync("web", Ct);
        desktopBody["session"]?["clientKind"]?.GetValue<string>().ShouldBe("desktop");
        using var desktop = node.Http(desktopToken);
        using var web = node.Http(webToken);

        // A real configuration change: the desktop renames a device; the web client's identical request is refused
        // and changes nothing.
        var device = JsonNode.Parse(await desktop.GetStringAsync("api/v1/devices?limit=1", Ct))!["items"]![0]!;
        var id = device["id"]!.GetValue<string>();
        var current = await desktop.GetAsync($"api/v1/devices/{id}", Ct);
        var etag = current.Headers.ETag!.Tag;

        var refused = await web.SendAsync(Rename(id, etag, "Renamed from the web"), Ct);
        await ApiContractTests.ProblemAsync(refused, HttpStatusCode.Forbidden, "api.client_kind.not_allowed");
        var renamed = await desktop.SendAsync(Rename(id, etag, "Renamed from the desktop"), Ct);
        renamed.StatusCode.ShouldBe(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync(Ct));
        var name = JsonNode.Parse(await desktop.GetStringAsync($"api/v1/devices/{id}", Ct))!["displayName"]!.GetValue<string>();
        name.ShouldBe("Renamed from the desktop");

        // Every configuration endpoint lets the desktop token past the client-kind gate (the request itself may be
        // refused for its empty body or unknown ids) and refuses the web token at it.
        // Server errors for these deliberately empty bodies are not this row's contract: they are reported as
        // diagnostics (and to the endpoint's module), not failed here.
        var faults = new List<string>();
        foreach (var (method, path) in ApiContractTests.ConfigurationEndpoints(node))
        {
            var response = await desktop.SendAsync(Empty(method, path), Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            if ((int)response.StatusCode >= 500)
            {
                faults.Add($"{method} {path} → {(int)response.StatusCode}");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                text.ShouldNotContain("api.client_kind.not_allowed", Case.Sensitive, $"desktop {method} {path}");
            }

            await ApiContractTests.ProblemAsync(await web.SendAsync(Empty(method, path), Ct), HttpStatusCode.Forbidden, "api.client_kind.not_allowed", $"web {method} {path}");
        }

        if (faults.Count > 0)
        {
            TestContext.Current.SendDiagnosticMessage($"Configuration endpoints answering 5xx to an empty desktop request:{Environment.NewLine}{string.Join(Environment.NewLine, faults)}");
        }
    }

    private static HttpRequestMessage Rename(string id, string etag, string name)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"api/v1/devices/{id}") { Content = JsonContent.Create(new { name }) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return request;
    }

    private static HttpRequestMessage Empty(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        return request;
    }

    /// <summary>A bundle shaped like the Vite build of <c>desktop-ui</c>: index.html, hashed <c>assets/</c>, a public file.</summary>
    private static void Stage(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        File.WriteAllText(Path.Combine(folder, "index.html"), $"""
            <!doctype html>
            <html lang="en" dir="ltr">
              <head>
                <meta charset="utf-8" />
                <title>Watchpoint</title>
                <script type="module" crossorigin src="/app/desktop/{Script}"></script>
                <link rel="stylesheet" crossorigin href="/app/desktop/{Style}">
              </head>
              <body><div id="root"></div></body>
            </html>
            """);
        File.WriteAllText(Path.Combine(folder, Script), "console.log('desktop');");
        File.WriteAllText(Path.Combine(folder, Style), "body{margin:0}");
        File.WriteAllText(Path.Combine(folder, "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
    }

    private static void SecurityHeaders(HttpResponseMessage response, string socket)
    {
        var policy = Policy(response);
        foreach (var (directive, sources) in _policy)
        {
            policy.ShouldContainKey(directive);
            policy[directive].ShouldBe(sources, ignoreOrder: true, directive);
        }

        policy["connect-src"].ShouldBe(["'self'", socket], ignoreOrder: true);
        response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").Single().ShouldBe("no-referrer");
        response.Headers.GetValues("X-Frame-Options").Single().ShouldBe("DENY");
        var permissions = response.Headers.GetValues("Permissions-Policy").Single();
        foreach (var feature in new[] { "camera=()", "microphone=()", "geolocation=()", "usb=()" })
        {
            permissions.ShouldContain(feature);
        }
    }

    private static Dictionary<string, string[]> Policy(HttpResponseMessage response) =>
        response.Headers.GetValues("Content-Security-Policy").Single().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToDictionary(d => d[0], d => d[1..], StringComparer.Ordinal);
}
