using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Watchpoint.PushRelay.Tests;

/// <summary>A message that arrived at Apple or Google.</summary>
internal sealed record Arrived(string Path, IReadOnlyDictionary<string, string> Headers, JsonElement Body, int Bytes)
{
    public string Token => Headers["authorization"].Split(' ')[1];
}

/// <summary>Stand-ins for Apple and Google on HTTP/2, as the real ones want it. They take everything unless a test says otherwise.</summary>
internal sealed class FakeProviders : IAsyncDisposable
{
    public const string TeamId = "TEAM123456";
    public const string AppleKeyId = "KEY1234567";
    public const string Project = "watchpoint-test";
    public const string Account = "push@watchpoint-test.example.com";
    private readonly WebApplication _app;

    private FakeProviders()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // Without TLS a port speaks one version only. Google's tokens come from another host anyway.
            kestrel.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
            kestrel.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        _app = builder.Build();
        _app.MapPost("/3/device/{token}", http => TakeAsync(http, Apple, AnswerOfApple));
        _app.MapPost("/v1/projects/{project}/messages:send", http => TakeAsync(http, Google, AnswerOfGoogle));
        _app.MapPost("/token", async http =>
        {
            var form = await http.Request.ReadFormAsync();
            Assertions.Enqueue($"{form["assertion"]}");
            if (RefusesAccount)
            {
                http.Response.StatusCode = 400;
                await http.Response.WriteAsJsonAsync(new { error = "invalid_grant", error_description = $"no account {Account}" });
                return;
            }

            await http.Response.WriteAsJsonAsync(new { access_token = $"google-{Assertions.Count}", expires_in = 3600, token_type = "Bearer" });
        });
    }

    public ECDsa AppleKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public RSA GoogleKey { get; } = RSA.Create(2048);

    public ConcurrentQueue<Arrived> Apple { get; } = new();

    public ConcurrentQueue<Arrived> Google { get; } = new();

    /// <summary>With what the relay asked Google for a token.</summary>
    public ConcurrentQueue<string> Assertions { get; } = new();

    public Func<HttpContext, Arrived, Task> AnswerOfApple { get; set; } = (_, _) => Task.CompletedTask;

    public Func<HttpContext, Arrived, Task> AnswerOfGoogle { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>Whether Google gives no token, for example because the key of the account was withdrawn.</summary>
    public bool RefusesAccount { get; set; }

    public static Func<HttpContext, Arrived, Task> Says(int status, object body) => (http, _) =>
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(body);
    };

    public static object GoogleError(string status, string? errorCode = null) =>
        new { error = new { status, message = "words of Google", details = errorCode is null ? [] : new object[] { new { errorCode } } } };

    public static async Task<FakeProviders> StartAsync()
    {
        var providers = new FakeProviders();
        await providers._app.StartAsync(RelayHarness.Ct);
        return providers;
    }

    public Dictionary<string, string?> Settings(params (string Key, string Value)[] more)
    {
        var (address, tokens) = (_app.Urls.First(), _app.Urls.Last());
        var settings = new Dictionary<string, string?>
        {
            ["PushRelay:Apns:Address"] = address,
            ["PushRelay:Apns:TeamId"] = TeamId,
            ["PushRelay:Apns:KeyId"] = AppleKeyId,
            ["PushRelay:Apns:Key"] = AppleKey.ExportPkcs8PrivateKeyPem(),
            ["PushRelay:Fcm:Address"] = address,
            ["PushRelay:Fcm:ServiceAccount"] = JsonSerializer.Serialize(new { type = "service_account", project_id = Project, client_email = Account, private_key_id = "g1", private_key = GoogleKey.ExportPkcs8PrivateKeyPem(), token_uri = tokens + "/token" }),
        };
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>The header and the claims of a signed token, and what was signed.</summary>
    public static (JsonElement Header, JsonElement Claims, byte[] Content, byte[] Signature) Open(string token)
    {
        var parts = token.Split('.');
        return (Json(parts[0]), Json(parts[1]), Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        AppleKey.Dispose();
        GoogleKey.Dispose();
    }

    private static JsonElement Json(string part) => JsonSerializer.Deserialize<JsonElement>(Base64Url.DecodeFromChars(part));

    private static async Task TakeAsync(HttpContext http, ConcurrentQueue<Arrived> arrived, Func<HttpContext, Arrived, Task> answer)
    {
        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body);
        var one = new Arrived(http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), JsonSerializer.Deserialize<JsonElement>(body.ToArray()), (int)body.Length);
        arrived.Enqueue(one);
        await answer(http, one);
    }
}
