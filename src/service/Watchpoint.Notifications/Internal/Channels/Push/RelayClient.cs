using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;

namespace Watchpoint.Notifications.Internal.Channels.Push;

internal sealed record RegisterCall(string Code);

internal sealed record RegisterAnswer(string? SiteId, IReadOnlyList<string>? Endpoints);

internal sealed record TokenCall(PushPlatform Platform, string DeviceToken, string AppBundle, string Language);

internal sealed record TokenAnswer(string? RelayToken);

internal sealed record TokensCall(IReadOnlyList<string> RelayTokens);

internal sealed record RenewAnswer(IReadOnlyList<string>? Unknown);

internal sealed record PushCall(IReadOnlyList<PushCallMessage> Messages);

internal sealed record PushCallMessage(Guid Id, string RelayToken, string Kind, string Priority, int TtlSeconds, string? CollapseKey, string Encrypted);

internal sealed record PushAnswer(IReadOnlyList<PushResult?>? Results);

internal sealed record PushResult(string? Result, string? Reason);

/// <summary>Of a refusal, its code: the rest is not used.</summary>
internal sealed record RelayRefusal(string? Code);

internal sealed record NoAnswer;

/// <summary>The JSON of the relay (spec PSH §3).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true,
    Converters = [typeof(CamelCaseEnumConverter<PushPlatform>)])]
[JsonSerializable(typeof(RegisterCall))]
[JsonSerializable(typeof(RegisterAnswer))]
[JsonSerializable(typeof(TokenCall))]
[JsonSerializable(typeof(TokenAnswer))]
[JsonSerializable(typeof(TokensCall))]
[JsonSerializable(typeof(RenewAnswer))]
[JsonSerializable(typeof(PushCall))]
[JsonSerializable(typeof(PushAnswer))]
[JsonSerializable(typeof(RelayRefusal))]
[JsonSerializable(typeof(NoAnswer))]
internal sealed partial class RelayJson : JsonSerializerContext;

/// <summary>
/// The calls to the push relay (spec PSH §3): signed with the key of the installation, only to <c>https</c> addresses, no redirect, a time limit and a
/// size limit. Of a refusal only its code is used.
/// </summary>
internal sealed class RelayClient : IDisposable
{
    public const int MaxAnswer = 256 * 1024;

    /// <summary>The relay itself stops after 20 seconds.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    private readonly HttpClient _http;
    private readonly IPushRelaySigner? _signer;
    private readonly TimeProvider _time;

    public RelayClient(IOptions<NotificationsOptions> options, TimeProvider time, IPushRelaySigner? signer = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        (_signer, _time) = (signer, time);
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        Configured = Address(options.Value.Push.RelayUrl);
    }

    /// <summary>Gets the address of the settings, where the site registers; <see langword="null"/> when there is none.</summary>
    public Uri? Configured { get; }

    /// <summary>An address that is used: <c>https</c>, without a name and password in it.</summary>
    public static Uri? Address(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? new Uri(uri.GetLeftPart(UriPartial.Authority)) : null;

    /// <summary>Asks the relay. The next address is tried when one cannot be reached at all.</summary>
    /// <param name="relays">The addresses, the best one first.</param>
    /// <param name="path">The path.</param>
    /// <param name="site">The site, or <see langword="null"/> while it registers.</param>
    /// <param name="call">The body.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The answer, or a code of <c>notifications.push.*</c>.</returns>
    public async Task<Result<TAnswer>> AskAsync<TCall, TAnswer>(IReadOnlyList<Uri> relays, string path, string? site, TCall call, CancellationToken ct)
        where TAnswer : class
    {
        ArgumentNullException.ThrowIfNull(relays);
        var body = JsonSerializer.SerializeToUtf8Bytes(call, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<TCall>)RelayJson.Default.GetTypeInfo(typeof(TCall))!);
        using var timeout = new CancellationTokenSource(Timeout, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        foreach (var relay in relays)
        {
            // Each address anew: the relay takes a signature once.
            if (_signer is null || !(await _signer.SignAsync(HttpMethod.Post.Method, path, site, body, ct).ConfigureAwait(false)).TryGetValue(out var headers, out _))
            {
                return Error.Unavailable(NotificationErrors.PushNoKey);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(relay, path)) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new("application/json");
            foreach (var (name, value) in headers)
            {
                request.Headers.Add(name, value);
            }

            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                return await ReadAsync<TAnswer>(response, limit.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // The next address.
            }
            catch (Exception ex) when (ex is IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                break; // It may have the request: nobody knows what became of it.
            }
        }

        return Error.Unavailable(NotificationErrors.PushUnreachable);
    }

    /// <summary>Whether the relay answers at all.</summary>
    public async Task<bool> AnswersAsync(IReadOnlyList<Uri> relays, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(relays);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        foreach (var relay in relays)
        {
            try
            {
                using var response = await _http.GetAsync(new Uri(relay, "/v1/health"), HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // The next address.
            }
        }

        return false;
    }

    public void Dispose() => _http.Dispose();

    private static async Task<Result<TAnswer>> ReadAsync<TAnswer>(HttpResponseMessage response, CancellationToken ct)
        where TAnswer : class
    {
        if (response.StatusCode == HttpStatusCode.NoContent && new NoAnswer() is TAnswer none)
        {
            return none;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaxAnswer + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return length <= MaxAnswer && JsonSerializer.Deserialize(buffer.AsSpan(0, length), RelayJson.Default.GetTypeInfo(typeof(TAnswer))!) is TAnswer answer
                ? answer
                : Error.Unavailable(NotificationErrors.PushUnreachable);
        }

        return (int)response.StatusCode is >= 400 and < 500 && response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
            ? Refusal(length <= MaxAnswer ? buffer.AsSpan(0, length) : default)
            : Error.Unavailable(NotificationErrors.PushUnreachable);
    }

    private static Error Refusal(ReadOnlySpan<byte> body)
    {
        string? code = null;
        try
        {
            code = JsonSerializer.Deserialize(body, RelayJson.Default.RelayRefusal)?.Code;
        }
        catch (JsonException)
        {
            // Not from the relay.
        }

        return Error.Unprocessable(code switch
        {
            "relay.code.refused" => NotificationErrors.PushCodeRefused,
            "relay.licence.revoked" => NotificationErrors.PushLicenceRevoked,
            "relay.site.disabled" => NotificationErrors.PushSiteDisabled,
            "relay.signature.clock" => NotificationErrors.PushClock,
            "relay.invalid" => NotificationErrors.PushPhoneInvalid,
            "relay.token.too_many" => NotificationErrors.PushTooManyPhones,
            _ => NotificationErrors.PushRefused,
        });
    }
}
