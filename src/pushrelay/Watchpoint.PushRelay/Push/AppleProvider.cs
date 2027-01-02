using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay.Push;

/// <summary>Apple's provider API over HTTP/2 with a token of our key (spec PSH §3.6).</summary>
internal sealed class AppleProvider : IPushProvider, IDisposable
{
    // Apple refuses one that is older than an hour, and one that is renewed more often than every 20 minutes.
    private static readonly TimeSpan _use = TimeSpan.FromMinutes(45);
    private readonly AppleOptions _options;
    private readonly TimeProvider _time;
    private readonly ECDsa? _key;
    private readonly ProviderToken _token;
    private readonly HttpClient _http;

    public AppleProvider(IOptions<RelayOptions> options, TimeProvider time)
    {
        (_options, _time) = (options.Value.Apns, time);
        if (_options.Key.Length > 0)
        {
            _key = ECDsa.Create();
            try
            {
                _key.ImportFromPem(_options.Key);
            }
            catch (Exception e) when (e is ArgumentException or CryptographicException)
            {
                throw new InvalidOperationException("PushRelay:Apns:Key must be the text of the .p8 file of Apple.");
            }

            if (_options.KeyId.Length == 0 || _options.TeamId.Length == 0)
            {
                throw new InvalidOperationException("PushRelay:Apns:KeyId and PushRelay:Apns:TeamId belong to PushRelay:Apns:Key.");
            }
        }

        _token = new ProviderToken(time, _ => Task.FromResult((Jwt.Create(
            new { alg = "ES256", kid = _options.KeyId },
            new { iss = _options.TeamId, iat = time.GetUtcNow().ToUnixTimeSeconds() },
            content => _key!.SignData(content, HashAlgorithmName.SHA256)), _use)));
        _http = ProviderHttp.Create(_options.Address);
    }

    public PushPlatform Platform => PushPlatform.Apns;

    public async Task<PushAnswer> SendAsync(Delivery delivery, CancellationToken ct)
    {
        if (_key is null)
        {
            return new PushAnswer(PushResult.Error, "apns.notSetUp");
        }

        var token = await _token.GetAsync(null, ct);
        var (status, body) = await SendAsync(delivery, token, ct);
        if (status == HttpStatusCode.Forbidden && Reason(body) is "ExpiredProviderToken")
        {
            (status, body) = await SendAsync(delivery, await _token.GetAsync(token, ct), ct);
        }

        return Answer(delivery, status, body);
    }

    public void Dispose()
    {
        _http.Dispose();
        _token.Dispose();
        _key?.Dispose();
    }

    /// <summary>The body of a message. The phone replaces the text when it can decrypt (<c>mutable-content</c>).</summary>
    internal static object Payload(Delivery delivery, bool criticalAlerts)
    {
        var (message, critical) = (delivery.Message, delivery.Message.Priority == PushPriority.Critical && criticalAlerts);
        return new Dictionary<string, object>
        {
            ["aps"] = new Dictionary<string, object>
            {
                ["alert"] = new { title = "Watchpoint", body = delivery.Text },
                ["mutable-content"] = 1,
                ["interruption-level"] = critical ? "critical" : message.Priority == PushPriority.Normal ? "active" : "time-sensitive",
                ["sound"] = critical ? new { critical = 1, name = "default", volume = 1.0 } : "default",
            },
            ["wp"] = new { site = delivery.SiteId, id = message.Id, kind = Names.Of(message.Kind), priority = Names.Of(message.Priority), key = message.CollapseKey, encrypted = message.Encrypted },
        };
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(Delivery delivery, string token, CancellationToken ct)
    {
        var message = delivery.Message;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/3/device/{delivery.DeviceToken}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = JsonContent.Create(Payload(delivery, _options.CriticalAlertApps.Contains(delivery.App, StringComparer.Ordinal)), options: ProviderJson.Options),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", token);
        request.Headers.Add("apns-topic", delivery.App);
        request.Headers.Add("apns-push-type", "alert");
        request.Headers.Add("apns-id", message.Id.ToString());
        request.Headers.Add("apns-priority", message.Priority == PushPriority.Normal ? "5" : "10");
        request.Headers.Add("apns-expiration", (message.TtlSeconds == 0 ? 0 : _time.GetUtcNow().ToUnixTimeSeconds() + message.TtlSeconds).ToString(CultureInfo.InvariantCulture));
        if (message.CollapseKey is not null)
        {
            request.Headers.Add("apns-collapse-id", message.CollapseKey);
        }

        using var answer = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return (answer.StatusCode, answer.IsSuccessStatusCode ? default : await ProviderJson.ReadAsync(answer, ct));
    }

    private static PushAnswer Answer(Delivery delivery, HttpStatusCode status, JsonElement body)
    {
        var reason = $"apns.{Reason(body) ?? ((int)status).ToString(CultureInfo.InvariantCulture)}";
        return status switch
        {
            HttpStatusCode.OK => new PushAnswer(PushResult.Sent),

            // Apple says since when. A phone that registered after that is not gone.
            HttpStatusCode.Gone when !(body.TryGetProperty("timestamp", out var since) && since.TryGetInt64(out var at) && at < delivery.RegisteredAt.ToUnixTimeMilliseconds()) => new PushAnswer(PushResult.InvalidToken, reason),
            HttpStatusCode.TooManyRequests => new PushAnswer(PushResult.Throttled, reason),

            // Also BadDeviceToken: with the wrong address of Apple in the settings every phone is one, and none of them is gone.
            _ => new PushAnswer(PushResult.Error, reason),
        };
    }

    private static string? Reason(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? ProviderJson.Code(reason.GetString()) : null;
}

/// <summary>The words for the phone.</summary>
internal static class Names
{
    public static string Of<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
