using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Storage;
using Xunit;

namespace Watchpoint.PushRelay.Tests;

/// <summary>The whole relay in memory on a database of its own, with a clock that the test moves.</summary>
internal sealed class RelayHarness : IAsyncDisposable
{
    public const string Address = "https://push.example.com";
    public const string App = "com.example.watchpoint";
    public const string PortalKeyId = "push-test";
    public const string Licence = "WP-2027-0001";
    private readonly WebApplication _app;
    private Func<HttpMessageHandler>? _outside;
    private readonly (byte[] PublicKey, byte[] PrivateKey) _portal = Signatures.NewKeyPair();

    private RelayHarness(string relay, FakeTimeProvider time, RelayHarness? beside, Dictionary<string, string?> settings)
    {
        (Connection, Time) = (relay, time);
        _portal = beside?._portal ?? _portal;
        _app = RelayApp.Build([], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PushRelay"] = relay,
                ["PushRelay:PublicUrls:0"] = Address,
                [$"PushRelay:RegistrationKeys:{PortalKeyId}"] = Convert.ToBase64String(_portal.PublicKey),
                ["PushRelay:TokenKey"] = Convert.ToBase64String(new byte[32]),
                ["PushRelay:Apps:0"] = App,
                ["PushRelay:RequestsPerMinute"] = "100000",
                ["PushRelay:RegistrationsPerMinute"] = "100000",
            });
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddSingleton<TimeProvider>(Time);
            builder.Services.AddSingleton<ILogEventSink>(Log);
            builder.Services.AddSingleton<IStartupFilter, PeerFilter>();
        });
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public string Connection { get; }

    public FakeTimeProvider Time { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<RelayHarness> StartAsync(RelayDatabase database, Dictionary<string, string?>? settings = null)
    {
        var (_, relay) = await database.CreateAsync(Ct);
        return await StartAsync(new RelayHarness(relay, new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero)), null, settings ?? []));
    }

    /// <summary>Another instance, as in another region: the same database and keys.</summary>
    public Task<RelayHarness> SecondAsync(Dictionary<string, string?>? settings = null) => StartAsync(new RelayHarness(Connection, Time, this, settings ?? []));

    /// <summary>For a relay that runs somewhere else: requests go there. The one in memory does not start.</summary>
    public static RelayHarness Outside(Func<HttpMessageHandler> server) => new("Host=127.0.0.1", new FakeTimeProvider(TimeProvider.System.GetUtcNow()), null, []) { _outside = server };

    /// <summary>The public half of the portal's key, as the relay's settings have it.</summary>
    public string PortalKey => Convert.ToBase64String(_portal.PublicKey);

    public HttpMessageHandler Handler() => _outside?.Invoke() ?? _app.GetTestServer().CreateHandler();

    public HttpClient Client() => new(Handler()) { BaseAddress = new Uri(Address) };

    public async Task<T> WithDbAsync<T>(Func<RelayDbContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<RelayDbContext>());
    }

    /// <summary>A code as the licensing portal makes it.</summary>
    public string Code(TestSite site, TimeSpan? age = null, TimeSpan? valid = null, byte[]? portalKey = null, string keyId = PortalKeyId)
    {
        var issued = Time.GetUtcNow() - (age ?? TimeSpan.Zero);
        return PushRegistrationCode.Sign(new PushRegistration(site.LicenceId, site.InstallationId, site.PublicKey, issued, issued + (valid ?? TimeSpan.FromDays(7))), keyId, portalKey ?? _portal.PrivateKey);
    }

    /// <summary>The licensing portal, which signs with its key for registrations.</summary>
    public TestSite Portal() => new(this, _portal) { Id = PortalKeyId };

    /// <summary>A site that registered.</summary>
    public async Task<TestSite> RegisteredAsync()
    {
        var site = new TestSite(this);
        await site.RegisteredAsync(Code(site));
        return site;
    }

    /// <summary>What the relay wrote into its log.</summary>
    public LogLines Log { get; } = new();

    public async ValueTask DisposeAsync()
    {
        if (_outside is null)
        {
            await _app.StopAsync(CancellationToken.None);
        }

        await _app.DisposeAsync();
        await using var connection = new NpgsqlConnection(Connection);
        NpgsqlConnection.ClearPool(connection); // the server has a hundred for all tests
    }

    private static async Task<RelayHarness> StartAsync(RelayHarness harness)
    {
        await DatabaseSetup.VerifyAsync(harness.Services, Ct);
        await harness._app.StartAsync(Ct);
        return harness;
    }
}

/// <summary>An installation with its key, which signs what it sends.</summary>
internal sealed class TestSite(RelayHarness relay, (byte[] PublicKey, byte[] PrivateKey)? key = null)
{
    private readonly (byte[] PublicKey, byte[] PrivateKey) _key = key ?? Signatures.NewKeyPair();

    /// <summary>A token as Apple makes them, and one as Google does.</summary>
    public static readonly string Apple = string.Concat(Enumerable.Repeat("1a", 32));

    public static readonly string Google = string.Concat(Enumerable.Repeat("aB3_-:", 20));

    public string InstallationId { get; init; } = Guid.NewGuid().ToString();

    public string LicenceId { get; init; } = RelayHarness.Licence;

    public byte[] PublicKey => _key.PublicKey;

    public byte[] PrivateKey => _key.PrivateKey;

    public string Id { get; set; } = "";

    /// <summary>Headers of a proxy, and the address (<see cref="PeerFilter.Header"/>) from which the relay is asked.</summary>
    public Dictionary<string, string> Headers { get; } = [];

    /// <summary>The instance that it asks.</summary>
    public RelayHarness Relay { get; set; } = relay;

    public async Task RegisteredAsync(string code) => (await RegisterAsync(code)).EnsureSuccessStatusCode();

    /// <summary>Says that a licence was taken back, as only the portal may.</summary>
    public Task<HttpResponseMessage> RevokeAsync(string licence, DateTimeOffset? at = null) =>
        SendAsync(HttpMethod.Post, PushLicenceRevocation.Path, new PushLicenceRevocation(licence, at ?? Relay.Time.GetUtcNow()));

    public async Task<HttpResponseMessage> RegisterAsync(string code)
    {
        var answer = await SendAsync(HttpMethod.Post, "/v1/sites/register", new { code }, sender: InstallationId);
        if (answer.IsSuccessStatusCode)
        {
            Id = (await JsonAsync(answer)).GetProperty("siteId").GetString()!;
        }

        return answer;
    }

    public async Task<string> AddPhoneAsync(string? deviceToken = null, string platform = "apns", string language = "en")
    {
        var answer = await AddPhoneAnswerAsync(deviceToken ?? Apple, platform, language);
        answer.EnsureSuccessStatusCode();
        return (await JsonAsync(answer)).GetProperty("relayToken").GetString()!;
    }

    public Task<HttpResponseMessage> AddPhoneAnswerAsync(string deviceToken, string platform = "apns", string language = "en") =>
        SendAsync(HttpMethod.Post, "/v1/tokens", new { platform, deviceToken, appBundle = RelayHarness.App, language });

    /// <summary>A message as a node sends it.</summary>
    public static Dictionary<string, object> Message(string relayToken, string priority = "high", string kind = "alarm") => new()
    {
        ["id"] = Guid.NewGuid(),
        ["relayToken"] = relayToken,
        ["kind"] = kind,
        ["priority"] = priority,
        ["ttlSeconds"] = 3600,
    };

    /// <summary>Sends messages and returns what the relay says to each: the result, and the reason after a space.</summary>
    public async Task<string[]> PushAsync(params Dictionary<string, object>[] messages)
    {
        // Sent again at the same moment it would be the same request.
        Relay.Time.Advance(TimeSpan.FromMilliseconds(1));
        var answer = await SendAsync(HttpMethod.Post, "/v1/push", new { messages });
        answer.EnsureSuccessStatusCode();
        return [.. (await JsonAsync(answer)).GetProperty("results").EnumerateArray().Select(r => $"{r.GetProperty("result").GetString()} {r.GetProperty("reason").GetString()}".TrimEnd())];
    }

    public async Task<string[]> UnknownAsync(params string[] relayTokens)
    {
        var answer = await SendAsync(HttpMethod.Post, "/v1/tokens/renew", new { relayTokens });
        answer.EnsureSuccessStatusCode();
        return [.. (await JsonAsync(answer)).GetProperty("unknown").EnumerateArray().Select(t => t.GetString()!)];
    }

    public Task<HttpResponseMessage> RemoveAsync(params string[] relayTokens) => SendAsync(HttpMethod.Post, "/v1/tokens/remove", new { relayTokens });

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? sender = null) => SendAsync(Request(method, path, body, sender));

    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using var client = Relay.Client();
        return await client.SendAsync(request, RelayHarness.Ct);
    }

    /// <summary>A signed request.</summary>
    public HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? sender = null, TimeSpan offset = default)
    {
        var bytes = body is null ? [] : body as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web);
        var at = (Relay.Time.GetUtcNow() + offset).ToUnixTimeMilliseconds();
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } } };
        request.Headers.Add(PushRelaySignature.SiteHeader, sender ?? Id);
        request.Headers.Add(PushRelaySignature.TimeHeader, at.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(PushRelaySignature.SignatureHeader, Convert.ToBase64String(Signatures.Sign(PushRelaySignature.Content(method.Method, path, sender ?? Id, at, bytes), _key.PrivateKey)));
        foreach (var (name, value) in Headers)
        {
            request.Headers.Add(name, value);
        }

        return request;
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage answer) => JsonDocument.Parse(await answer.Content.ReadAsStringAsync(RelayHarness.Ct)).RootElement;

    public static async Task<(int Status, string? Code)> RefusalAsync(Task<HttpResponseMessage> answer)
    {
        using var response = await answer;
        var body = await JsonAsync(response);
        return ((int)response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
    }
}

/// <summary>Keeps the lines of the log, with everything that they say.</summary>
internal sealed class LogLines : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _lines = new();

    public void Emit(LogEvent logEvent) => _lines.Enqueue(logEvent);

    /// <summary>Everything that was written, with the values and the exceptions.</summary>
    public string All => string.Join('\n', _lines.Select(line => $"{line.RenderMessage(System.Globalization.CultureInfo.InvariantCulture)} {string.Join(' ', line.Properties)} {line.Exception}"));

    /// <summary>How often the event with this id was written.</summary>
    public int Count(int id) => _lines.Count(line => line.Properties.TryGetValue("EventId", out var value) && value.ToString().Contains($"Id: {id}", StringComparison.Ordinal));
}

/// <summary>The test server knows no addresses: a request comes from the one in this header.</summary>
internal sealed class PeerFilter : IStartupFilter
{
    public const string Header = "X-Test-Peer";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, rest) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Header].FirstOrDefault() ?? "203.0.113.1");
            return rest(context);
        });
        next(app);
    };
}
