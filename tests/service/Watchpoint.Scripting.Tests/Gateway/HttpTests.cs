using System.Text.Json;
using Shouldly;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Storage;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The requests of scripts, sent to a real server (spec SCR §7, §9, tests SCR-U-067…070).</summary>
public sealed class HttpTests
{
    private const string Secret = "Bearer s3cret/va\"lue-1";

    [Fact(DisplayName = "SCR_U_067: a script sends a request and reads the answer, whatever its status; cookies are left out")]
    public async Task SCR_U_067_fetch()
    {
        await using var server = new SiteServer { Answer = r => SiteServer.Text("""{"n":1,"é":true}""", r.StartsWith("GET", StringComparison.Ordinal) ? "200 OK" : "404 Not Found", "X-Count: 1\r\nSet-Cookie: a=b\r\n") };
        using var site = new SiteHarness();
        await using var node = new NodeHarness { Api = site.DispatchAsync };
        var entry = Entry(site, server, methods: ["GET", "POST"]);
        await node.DeployAsync(NodeHarness.Script(site.Script, 1, """
            import { http } from "watchpoint";
            export async function ask(base) {
              const a = await http.fetch(base + "/v1/now?x=1#part", { headers: { "X-Mine": "yes" } });
              const b = await http.fetch(base + "/v1", { method: "POST", body: { door: 7 } });
              return [a.ok, a.status, (await a.json())["é"], a.headers["x-count"], "set-cookie" in a.headers, b.ok, b.status, (await b.text()).length];
            }
            """) with { Identity = site.Robot, HttpEndpoints = [entry.Id] });

        (await node.InvokeAsync(site.Script, "export:ask", JsonSerializer.Serialize(server.Url.ToString().TrimEnd('/')))).Result.ShouldBe("""[true,200,true,"1",false,false,404,16]""");
        var requests = server.Requests.ToArray();
        requests[0].ShouldStartWith("GET /v1/now?x=1 HTTP/1.1\r\n");
        requests[0].ShouldContain("X-Mine: yes\r\n");
        requests[1].ShouldStartWith("POST /v1 HTTP/1.1\r\n");
        requests[1].ShouldContain("Content-Type: application/json; charset=utf-8\r\n");
        requests[1].ShouldEndWith("\r\n\r\n{\"door\":7}");
    }

    [Fact(DisplayName = "SCR_U_067: only an address below an entry of the script is reached, with a method of the entry")]
    public async Task SCR_U_067_allowed()
    {
        await using var server = new SiteServer();
        using var site = new SiteHarness();
        var at = server.Url.ToString().TrimEnd('/');
        Entry(site, server, "/api");

        await site.AnswerAsync("http.fetch", at + "/api");
        await site.AnswerAsync("http.fetch", at + "/api/doors/a%2Fb?path=../x");
        foreach (var outside in new[]
        {
            at, at + "/apix", at + "/API/x", at + "/api/../x", at + "/api/%2e%2e/x", at + "/api/..%2fx", at + "/api/%252e%252e/x", at + "/api/..;a/x", at + "/api\\..\\x", at + "/api/\u0001/../x",
            at.Replace("https:", "http:", StringComparison.Ordinal) + "/api", $"https://{server.Address}:{server.Port + 1}/api", $"https://user@{server.Address}:{server.Port}/api", $"https://{server.Address}:{server.Port}@example.com/api",
            "https://example.com/api", "/api", "file:///api", "nonsense",
        })
        {
            (await site.RefusalAsync("http.fetch", outside)).Code.Value.ShouldBe(ScriptErrors.HttpEndpointNotAllowed, outside);
        }

        var method = await site.RefusalAsync("http.fetch", at + "/api", new { method = "DELETE" });
        (method.Code.Value, method.Args["method"]).ShouldBe((ScriptErrors.HttpMethodNotAllowed, "DELETE"));

        // An entry that another script uses is none of this one.
        site.HttpEndpoints.Clear();
        (await site.RefusalAsync("http.fetch", at + "/api")).Code.Value.ShouldBe(ScriptErrors.HttpEndpointNotAllowed);
        server.Connections.ShouldBe(2);
    }

    [Fact(DisplayName = "SCR_U_068: the node sets the headers and secrets of the entry; the script cannot set them, and never reads a secret, also when the server sends it back")]
    public async Task SCR_U_068_secrets()
    {
        await using var server = new SiteServer { Answer = _ => SiteServer.Text(Secret + " | s3cret/va\"lue-1 | " + JsonSerializer.Serialize(Secret) + " | " + Uri.EscapeDataString("s3cret/va\"lue-1") + " | S3CRET/VA\"LUE-1", "302 Found", "Location: https://example.com/?k=" + Uri.EscapeDataString("s3cret/va\"lue-1") + "\r\n") };
        using var site = new SiteHarness();
        var entry = Entry(site, server, headers: new() { ["X-Site"] = "1", ["Accept"] = "text/plain" }, secret: Secret);

        var answer = await site.AnswerAsync("http.fetch", server.Url);
        server.Requests.ShouldHaveSingleItem().ShouldSatisfyAllConditions(r => r.ShouldContain($"Authorization: {Secret}\r\n"), r => r.ShouldContain("X-Site: 1\r\n"), r => r.ShouldContain("Accept: text/plain\r\n"));
        answer.GetProperty("status").GetInt32().ShouldBe(302, "a redirect is an answer, not followed");
        answer.GetRawText().ShouldNotContain("lue-1", Case.Insensitive);
        answer.GetRawText().ShouldContain("***");

        foreach (var header in new[] { "authorization", "x-site", "ACCEPT", "Host", "Content-Length", "Transfer-Encoding", "Proxy-Authorization", "accept-encoding", "X-HTTP-Method-Override", "x-http-method", "X-Method-Override", "a b", "a:b", "" })
        {
            (await site.RefusalAsync("http.fetch", server.Url, new { headers = new Dictionary<string, string> { [header] = "x" } })).Code.Value.ShouldBe(ScriptErrors.HttpHeaderNotAllowed, header);
        }

        (await site.RefusalAsync("http.fetch", server.Url, new { headers = new Dictionary<string, string> { ["X-Mine"] = "a\r\nX-Other: b" } })).Code.Value.ShouldBe(ScriptErrors.HttpHeaderNotAllowed);

        // A secret that cannot be read: nothing is sent, and the script hears no more than that.
        site.Vault.Secrets.Clear();
        var missing = await site.RefusalAsync("http.fetch", server.Url);
        missing.Code.Value.ShouldBe(ScriptErrors.HttpFailed);
        missing.Args.ShouldBeEmpty();
        server.Connections.ShouldBe(1);
        entry.ShouldNotBeNull();
    }

    [Fact(DisplayName = "SCR_U_069: an address of the node is refused, whatever the entry says, and so is a server with another certificate; neither gets a request")]
    public async Task SCR_U_069_targets()
    {
        await using var server = new SiteServer();
        using var site = new SiteHarness();
        Entry(site, server);

        site.Targets.Refused = e => e.Port == server.Port;
        var refused = await site.RefusalAsync("http.fetch", server.Url);
        (refused.Code.Value, refused.Args.Count).ShouldBe((ScriptErrors.HttpAddressNotAllowed, 0));
        site.Targets.Refused = _ => false;
        foreach (var own in new[] { "127.0.0.1", "localhost", "[::1]", "[::ffff:127.0.0.1]" })
        {
            site.Scripts.Endpoints.Clear();
            site.HttpEndpoints.Clear();
            Entry(site, server, address: $"https://{own}:{server.Port}");
            (await site.RefusalAsync("http.fetch", $"https://{own}:{server.Port}/")).Code.Value.ShouldBe(ScriptErrors.HttpAddressNotAllowed, own);
        }

        server.Connections.ShouldBe(0);
        site.Scripts.Endpoints.Clear();
        Entry(site, server, pin: new string('a', 64));
        (await site.RefusalAsync("http.fetch", server.Url)).Code.Value.ShouldBe(ScriptErrors.HttpFailed);
        server.Requests.ShouldBeEmpty();
    }

    [Fact(DisplayName = "SCR_U_070: a request and an answer have a size, with or without a length before it")]
    public async Task SCR_U_070_size()
    {
        var largest = new string('x', HttpArea.MaxBytes);
        await using var server = new SiteServer { Answer = _ => SiteServer.Text(largest) };
        using var site = new SiteHarness();
        Entry(site, server, methods: ["GET", "POST"]);

        (await site.AnswerAsync("http.fetch", server.Url)).GetProperty("body").GetString()!.Length.ShouldBe(HttpArea.MaxBytes);
        server.Answer = _ => SiteServer.Text(largest + "x");
        (await site.RefusalAsync("http.fetch", server.Url)).Code.Value.ShouldBe(ScriptErrors.PayloadTooLarge);
        server.Answer = _ => System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n" + largest + "x");
        (await site.RefusalAsync("http.fetch", server.Url)).Code.Value.ShouldBe(ScriptErrors.PayloadTooLarge);
        (await site.RefusalAsync("http.fetch", server.Url, new { method = "POST", body = largest + "x" })).Code.Value.ShouldBe(ScriptErrors.PayloadTooLarge);
        server.Connections.ShouldBe(3);
    }

    [Fact(DisplayName = "SCR_U_070: an answer that does not come ends after the time of the call")]
    public async Task SCR_U_070_time()
    {
        var asked = new TaskCompletionSource();
        await using var server = new SiteServer
        {
            Answer = _ =>
            {
                asked.TrySetResult();
                return null;
            },
        };
        using var site = new SiteHarness();
        Entry(site, server);

        var waiting = site.RefusalAsync("http.fetch", server.Url, new { timeoutSeconds = 5 });
        await asked.Task.WaitAsync(SiteHarness.Ct);
        site.Time.Advance(TimeSpan.FromSeconds(4));
        waiting.IsCompleted.ShouldBeFalse();
        site.Time.Advance(TimeSpan.FromSeconds(1));
        var late = await waiting;
        (late.Code.Value, late.Args["seconds"]).ShouldBe((ScriptErrors.HttpTimeout, 5));
    }

    [Fact(DisplayName = "SCR_U_070: 60 requests a minute and 10 at once, counted for each script")]
    public async Task SCR_U_070_rate()
    {
        var all = new TaskCompletionSource();
        var count = 0;
        await using var server = new SiteServer
        {
            Answer = _ =>
            {
                if (Interlocked.Increment(ref count) == HttpArea.AtOnce)
                {
                    all.TrySetResult();
                }

                return null;
            },
        };
        using var site = new SiteHarness();
        Entry(site, server);

        var waiting = Enumerable.Range(0, HttpArea.AtOnce).Select(_ => site.RefusalAsync("http.fetch", server.Url)).ToList();
        await all.Task.WaitAsync(SiteHarness.Ct);
        var limit = await site.RefusalAsync("http.fetch", server.Url);
        (limit.Code.Value, limit.Args["max"], limit.Args["pending"]).ShouldBe((ScriptErrors.LimitHttp, 60, 10));
        site.Time.Advance(TimeSpan.FromSeconds(30));
        (await Task.WhenAll(waiting)).ShouldAllBe(e => e.Code.Value == ScriptErrors.HttpTimeout);

        // What is refused for its address counts too: nobody tries out addresses for nothing.
        site.Time.Advance(TimeSpan.FromMinutes(2));
        for (var i = 0; i < HttpArea.PerMinute; i++)
        {
            (await site.RefusalAsync("http.fetch", "https://example.com")).Code.Value.ShouldBe(ScriptErrors.HttpEndpointNotAllowed);
        }

        (await site.RefusalAsync("http.fetch", server.Url)).Code.Value.ShouldBe(ScriptErrors.LimitHttp);
        (await site.DispatchAsync(new ScriptApiCall(Guid.NewGuid(), "other", 1, site.Robot, "1", "http.fetch", "[\"https://example.com\"]"))).Error.Code.Value.ShouldBe(ScriptErrors.HttpEndpointNotAllowed);
        site.Time.Advance(TimeSpan.FromSeconds(1));
        (await site.RefusalAsync("http.fetch", "https://example.com")).Code.Value.ShouldBe(ScriptErrors.HttpEndpointNotAllowed);
    }

    private static EndpointRecord Entry(SiteHarness site, SiteServer server, string path = "", string[]? methods = null, Dictionary<string, string>? headers = null, string? secret = null,
        string? address = null, string? pin = null)
    {
        var id = Guid.NewGuid();
        var record = new EndpointRecord
        {
            Id = id,
            Key = "site",
            Version = 1,
            Document = JsonSerializer.Serialize(new
            {
                key = "site",
                baseUrl = (address ?? server.Url.ToString().TrimEnd('/')) + path,
                methods = methods ?? ["GET"],
                headers = headers ?? [],
                secretHeaders = secret is null ? [] : new Dictionary<string, object> { ["Authorization"] = new Dictionary<string, string> { ["$secretRef"] = site.Vault.Put(HttpEndpoint.OwnerOf(id), secret).ToString() } },
                tls = new { mode = "pin", pinSha256 = pin ?? server.Pin },
            }),
        };
        site.Scripts.Endpoints.Add(record);
        site.HttpEndpoints.Add(id);
        return record;
    }
}
