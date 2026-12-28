using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Tests.Support;
using Xunit;

namespace Watchpoint.Api.Tests;

public sealed class UiHostingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wp-ui-" + Guid.NewGuid().ToString("N"));

    public UiHostingTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "desktop", "assets"));
        File.WriteAllText(Path.Combine(_root, "desktop", "index.html"), "<!doctype html><div id=\"root\"></div>");
        File.WriteAllText(Path.Combine(_root, "desktop", "assets", "index-3f2a9c.js"), "console.log(1);");
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "outside the bundle");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DSK_U_018_Desktop_bundle_is_served_with_CSP_and_cache_headers()
    {
        await using var host = await Start(production: true);

        using var index = await host.Client.GetAsync("https://node-1:8443/app/desktop/?profile=0f0e", Ct);
        index.StatusCode.ShouldBe(HttpStatusCode.OK);
        index.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        index.Headers.CacheControl!.NoCache.ShouldBeTrue();
        var csp = string.Join(';', index.Headers.GetValues("Content-Security-Policy"));
        csp.ShouldContain("default-src 'self'");
        csp.ShouldContain("script-src 'self';");
        csp.ShouldContain("connect-src 'self' wss://node-1:8443;");
        csp.ShouldContain("frame-ancestors 'none'");
        index.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        index.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        index.Headers.GetValues("Permissions-Policy").Single().ShouldContain("camera=()");

        using var asset = await host.Client.GetAsync("https://node-1:8443/app/desktop/assets/index-3f2a9c.js", Ct);
        asset.StatusCode.ShouldBe(HttpStatusCode.OK);
        asset.Headers.CacheControl!.ToString().ShouldBe("public, max-age=31536000, immutable");
        asset.Headers.Contains("Content-Security-Policy").ShouldBeTrue();
    }

    [Fact]
    public async Task SYN_U_376_The_fonts_and_encodings_of_the_PDF_reader_are_served_and_no_other_unknown_file()
    {
        var folder = Path.Combine(_root, "desktop", "assets", "pdfjs-1.0.0");
        Directory.CreateDirectory(folder);
        foreach (var name in (string[])["a.pfb", "b.bcmap", "c.wasm2"])
        {
            await File.WriteAllBytesAsync(Path.Combine(folder, name), [1, 2, 3], Ct);
        }

        await using var host = await Start(production: true);
        foreach (var (name, type) in new[] { ("a.pfb", "application/x-font-type1"), ("b.bcmap", "application/octet-stream") })
        {
            using var file = await host.Client.GetAsync($"https://node-1:8443/app/desktop/assets/pdfjs-1.0.0/{name}", Ct);
            file.StatusCode.ShouldBe(HttpStatusCode.OK, name);
            file.Content.Headers.ContentType!.MediaType.ShouldBe(type);
            file.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        }

        (await host.Client.GetAsync("https://node-1:8443/app/desktop/assets/pdfjs-1.0.0/c.wasm2", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await host.Client.GetAsync("https://node-1:8443/app/desktop/assets/pdfjs-1.0.0/", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DSK_U_018_Nothing_outside_the_bundle_and_no_forged_host_in_the_CSP()
    {
        await using var host = await Start(production: true);

        (await host.Client.GetAsync("https://node-1:8443/app/desktop/../secret.txt", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await host.Client.GetAsync("https://node-1:8443/app/desktop/%2e%2e/secret.txt", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await host.Client.GetAsync("https://node-1:8443/app/web/", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await host.Client.GetAsync("https://node-1:8443/", Ct)).StatusCode.ShouldNotBe(HttpStatusCode.Redirect);

        var forged = await host.Server.SendAsync(
            c =>
            {
                c.Request.Scheme = "https";
                c.Request.Host = new HostString("evil.example; script-src *");
                c.Request.Path = "/app/desktop/";
            },
            Ct);
        var csp = forged.Response.Headers.ContentSecurityPolicy.ToString();
        csp.ShouldNotContain("evil");
        csp.ShouldContain("connect-src 'self';");
    }

    [Fact]
    public async Task DSK_U_018_Development_redirects_the_root_to_the_desktop_bundle()
    {
        await using var host = await Start(production: false);
        using var client = host.Server.CreateClient();

        using var response = await client.GetAsync("http://localhost:5080/", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe("/app/desktop/");
        using var index = await client.GetAsync("http://localhost:5080/app/desktop/", Ct);
        string.Join(';', index.Headers.GetValues("Content-Security-Policy")).ShouldContain("connect-src 'self' ws://localhost:5080;");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Frames : Watchpoint.Api.Contracts.IFrameSources
    {
        public IReadOnlyList<string> Origins { get; } = ["https://intranet.example", "https://node-1:8443"];
    }

    [Fact]
    public async Task SYN_U_185_The_CSP_names_the_listed_origins_for_frames_and_never_our_own()
    {
        await using var bare = await Start(production: true);
        using var without = await bare.Client.GetAsync("https://node-1:8443/app/desktop/", Ct);
        string.Join(';', without.Headers.GetValues("Content-Security-Policy")).ShouldNotContain("frame-src");

        await using var host = await ApiHost.StartAsync(_ => { }, new Dictionary<string, string?> { ["Api:UiRoot"] = _root }, production: true,
            services: services => services.AddSingleton<Watchpoint.Api.Contracts.IFrameSources>(new Frames()));
        using var with = await host.Client.GetAsync("https://node-1:8443/app/desktop/", Ct);

        string.Join(';', with.Headers.GetValues("Content-Security-Policy")).ShouldStartWith("frame-src https://intranet.example; default-src 'self';");
    }

    private Task<ApiHost> Start(bool production) =>
        ApiHost.StartAsync(_ => { }, new Dictionary<string, string?> { ["Api:UiRoot"] = _root }, production);
}
