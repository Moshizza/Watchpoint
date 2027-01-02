using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay.Push;

/// <summary>The file that Google gives for a service account; only what is needed of it.</summary>
internal sealed record ServiceAccount(
    [property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("client_email")] string ClientEmail,
    [property: JsonPropertyName("private_key_id")] string PrivateKeyId,
    [property: JsonPropertyName("private_key")] string PrivateKey,
    [property: JsonPropertyName("token_uri")] string TokenUri);

/// <summary>Google's FCM HTTP v1 API with a token for our service account (spec PSH §3.6).</summary>
internal sealed class GoogleProvider : IPushProvider, IDisposable
{
    private static readonly JsonSerializerOptions _file = new() { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };
    private static readonly TimeSpan _reserve = TimeSpan.FromMinutes(5);
    private readonly ServiceAccount? _account;
    private readonly TimeProvider _time;
    private readonly RSA? _key;
    private readonly ProviderToken _token;
    private readonly HttpClient _http;

    public GoogleProvider(IOptions<RelayOptions> options, TimeProvider time)
    {
        _time = time;
        if (options.Value.Fcm.ServiceAccount.Length > 0)
        {
            _key = RSA.Create();
            try
            {
                _account = JsonSerializer.Deserialize<ServiceAccount>(options.Value.Fcm.ServiceAccount, _file) ?? throw new JsonException();
                _key.ImportFromPem(_account.PrivateKey);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or CryptographicException)
            {
                throw new InvalidOperationException("PushRelay:Fcm:ServiceAccount must be the text of the file of a service account of Google.");
            }
        }

        _token = new ProviderToken(time, FetchTokenAsync);
        _http = ProviderHttp.Create(options.Value.Fcm.Address);
    }

    public PushPlatform Platform => PushPlatform.Fcm;

    public async Task<PushAnswer> SendAsync(Delivery delivery, CancellationToken ct)
    {
        if (_account is null)
        {
            return new PushAnswer(PushResult.Error, "fcm.notSetUp");
        }

        var token = await _token.GetAsync(null, ct);
        var (status, body) = await SendAsync(delivery, token, ct);
        if (status == HttpStatusCode.Unauthorized && Code(body) != "THIRD_PARTY_AUTH_ERROR")
        {
            (status, body) = await SendAsync(delivery, await _token.GetAsync(token, ct), ct);
        }

        var code = Code(body);
        var reason = $"fcm.{code ?? ((int)status).ToString(CultureInfo.InvariantCulture)}";
        return (status, code) switch
        {
            (HttpStatusCode.OK, _) => new PushAnswer(PushResult.Sent),
            (HttpStatusCode.NotFound, "UNREGISTERED") => new PushAnswer(PushResult.InvalidToken, reason),
            (HttpStatusCode.TooManyRequests, _) => new PushAnswer(PushResult.Throttled, reason),
            _ => new PushAnswer(PushResult.Error, reason),
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _token.Dispose();
        _key?.Dispose();
    }

    /// <summary>
    /// The body of a message: data only, so that the app writes the notification itself, decrypted. The collapse key is for the app. Google
    /// keeps only four different ones for a phone that is away, and would throw alarms away.
    /// </summary>
    internal static object Payload(Delivery delivery)
    {
        var message = delivery.Message;
        return new
        {
            message = new
            {
                token = delivery.DeviceToken,
                data = new Dictionary<string, string?>
                {
                    ["site"] = delivery.SiteId.ToString(),
                    ["id"] = message.Id.ToString(),
                    ["kind"] = Names.Of(message.Kind),
                    ["priority"] = Names.Of(message.Priority),
                    ["channel"] = message.Kind == PushKind.Notice ? "info" : message.Priority switch { PushPriority.Critical => "critical", PushPriority.High => "alarms", _ => "info" },
                    ["text"] = delivery.Text,
                    ["key"] = message.CollapseKey,
                    ["encrypted"] = message.Encrypted,
                }.Where(pair => pair.Value is not null).ToDictionary(),
                android = new { priority = message.Priority == PushPriority.Normal ? "NORMAL" : "HIGH", ttl = string.Create(CultureInfo.InvariantCulture, $"{message.TtlSeconds}s"), restricted_package_name = delivery.App },
            },
        };
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(Delivery delivery, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/projects/{_account!.ProjectId}/messages:send")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = JsonContent.Create(Payload(delivery), options: ProviderJson.Options),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var answer = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return (answer.StatusCode, answer.IsSuccessStatusCode ? default : await ProviderJson.ReadAsync(answer, ct));
    }

    private async Task<(string Value, TimeSpan Use)> FetchTokenAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var assertion = Jwt.Create(
            new { alg = "RS256", typ = "JWT", kid = _account!.PrivateKeyId },
            new { iss = _account.ClientEmail, scope = "https://www.googleapis.com/auth/firebase.messaging", aud = _account.TokenUri, iat = now, exp = now + 3600 },
            content => _key!.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var request = new HttpRequestMessage(HttpMethod.Post, _account.TokenUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new FormUrlEncodedContent([new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"), new("assertion", assertion)]),
        };
        using var answer = await _http.SendAsync(request, ct);
        var body = await ProviderJson.ReadAsync(answer, ct);
        return answer.IsSuccessStatusCode && body.TryGetProperty("access_token", out var token) && token.GetString() is { Length: > 0 } value && body.TryGetProperty("expires_in", out var seconds) && seconds.TryGetInt32(out var use)
            ? (value, TimeSpan.FromSeconds(use) - _reserve)
            : throw new NoProviderTokenException();
    }

    private static string? Code(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    return ProviderJson.Code(code.GetString());
                }
            }
        }

        return error.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? ProviderJson.Code(status.GetString()) : null;
    }
}
