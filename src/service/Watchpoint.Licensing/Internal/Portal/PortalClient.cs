using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Portal;

/// <summary>What the portal says of a request: only these fields are taken from its answer.</summary>
internal sealed record PortalRequestState(string Status, string? Licence, string? Message);

/// <summary>
/// The calls to the licensing portal (spec LIC §8, §9), only to the configured <c>https</c> address: no redirect, a time
/// limit, a size limit, and nothing of an answer but the fields named here.
/// </summary>
internal sealed class PortalClient : IDisposable
{
    public const int MaxAnswer = 512 * 1024;
    public const int MaxMessage = 2000;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // Of a refusal, its code: the rest is not used.
    private const int MaxRefusal = 16 * 1024;

    private readonly HttpClient? _http;
    private readonly TrustedKeys _answers;

    public PortalClient(Uri? portal, HttpMessageHandler handler, TrustedKeys? answers = null)
    {
        _answers = answers ?? TrustedKeys.EmbeddedAnswers;
        if (portal is null)
        {
            handler.Dispose();
            return;
        }

        _http = new HttpClient(handler) { BaseAddress = portal, Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public bool Configured => _http is not null;

    /// <summary>Whether this build can check an answer to a check-in at all.</summary>
    public bool HasAnswerKey => !_answers.IsEmpty;

    /// <summary>The configured address, or <see langword="null"/> when there is none or it is not <c>https</c>.</summary>
    public static Uri? Address(string? configured) =>
        Uri.TryCreate(configured?.TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0 ? uri : null;

    /// <summary>The handler of production: the system's trust, and the pinned public key on top when one is configured.</summary>
    public static SocketsHttpHandler CreateHandler(string? pin)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = Timeout };
        if (!string.IsNullOrWhiteSpace(pin))
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                errors == SslPolicyErrors.None && certificate is System.Security.Cryptography.X509Certificates.X509Certificate2 x509
                && string.Equals(Convert.ToBase64String(SHA256.HashData(x509.PublicKey.ExportSubjectPublicKeyInfo())), pin, StringComparison.Ordinal);
        }

        return handler;
    }

    /// <summary>Sends a signed request file.</summary>
    public async Task<Result> SubmitAsync(Guid id, string file, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Post, "api/v1/requests", file, ct).ConfigureAwait(false);
        if (!answer.TryGetValue(out var json, out var error))
        {
            return error;
        }

        return Text(json, "requestId") is { } given && Guid.TryParse(given, out var accepted) && accepted == id
            ? Result.Success() : Unreachable();
    }

    public async Task<Result<PortalRequestState>> ReadAsync(Guid id, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Get, $"api/v1/requests/{id:D}", null, ct).ConfigureAwait(false);
        if (!answer.TryGetValue(out var json, out var error))
        {
            return error;
        }

        return Text(json, "status") is { } status
            ? new PortalRequestState(status, Text(json, "licence"), Plain(Text(json, "message")))
            : Unreachable();
    }

    /// <summary>Why a check-in that got no answer, or a refusal, failed.</summary>
    public static CheckInFailure FailureOf(Error error) => error.Code.Value != LicensingErrors.RequestRejected ? CheckInFailure.Unreachable
        : error.Args.GetValueOrDefault("status") is (int)HttpStatusCode.TooManyRequests ? CheckInFailure.Unreachable
        : error.Args.GetValueOrDefault("problem") switch
        {
            "clock" => CheckInFailure.Clock,
            "refused" => CheckInFailure.Refused,
            _ => CheckInFailure.Unexpected,
        };

    /// <summary>Asks. An answer counts only with the signature of the portal, and only for this question (spec LIC §9).</summary>
    /// <param name="body">The signed check-in.</param>
    /// <param name="asked">Its fields, as the answer has to repeat them.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The answer, or why there is none.</returns>
    public async Task<Result<CheckInAnswer>> CheckInAsync(string body, CheckInAnswer asked, CancellationToken ct)
    {
        var answer = await SendAsync(HttpMethod.Post, "api/v1/checkin", body, ct).ConfigureAwait(false);
        if (!answer.TryGetValue(out var json, out var error))
        {
            return error;
        }

        return CheckInAnswerDocument.Verify(json, _answers).TryGetValue(out var signed, out _)
            && signed with { Licence = asked.Licence, Revoked = asked.Revoked, Duplicate = asked.Duplicate } == asked
                ? signed
                : Error.Create(ErrorKind.Unprocessable, LicensingErrors.RequestRejected); // As any answer that is not the portal's.
    }

    public void Dispose() => _http?.Dispose();

    private static Error Unreachable() => Error.Create(ErrorKind.Unavailable, LicensingErrors.PortalUnreachable);

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Shown as text only; no control characters, and not endless.
    private static string? Plain(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var text = new string([.. message.Where(c => !char.IsControl(c) || c == '\n')]);
        return text.Length > MaxMessage ? text[..MaxMessage] : text;
    }

    // Only what the portal is known to say: its words go no further.
    private static async Task<string?> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[MaxRefusal + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (length > MaxRefusal)
            {
                return null;
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
            return document.RootElement.ValueKind != JsonValueKind.Object ? null : Text(document.RootElement, "code") switch
            {
                "portal.checkIn.clock" => "clock",
                "portal.checkIn.refused" or "portal.checkIn.invalid" => "refused",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return null;
        }
    }

    private async Task<Result<JsonElement>> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct)
    {
        if (_http is null)
        {
            return Error.Create(ErrorKind.Unprocessable, LicensingErrors.PortalNotConfigured);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 400 and < 500)
            {
                var refused = Error.Create(ErrorKind.Unprocessable, LicensingErrors.RequestRejected, ("status", (int)response.StatusCode));
                return await ProblemAsync(response, limit.Token).ConfigureAwait(false) is { } problem ? refused.WithArg("problem", problem) : refused;
            }

            if (!response.IsSuccessStatusCode)
            {
                return Unreachable();
            }

            using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var buffer = new byte[MaxAnswer + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token).ConfigureAwait(false);
            if (length > MaxAnswer)
            {
                return Unreachable();
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : Unreachable();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unreachable();
        }
    }
}
