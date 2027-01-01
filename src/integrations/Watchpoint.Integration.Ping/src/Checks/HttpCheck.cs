using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Sdk.Logging;
using Watchpoint.Integration.Sdk.Net;

namespace Watchpoint.Integration.Ping.Checks;

/// <summary>Reads the expiry of a server's TLS certificate.</summary>
internal interface ICertificateProbe
{
    /// <summary>Returns the certificate's NotAfter, or null when no certificate could be read.</summary>
    ValueTask<DateTimeOffset?> GetNotAfterAsync(string host, int port, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// Reads the certificate in a separate TLS handshake that is always refused after the certificate is seen: no application data is
/// sent. Trust is decided by the real request through <see cref="ISecureHttp"/>; this probe only reads <c>NotAfter</c>, because
/// <see cref="ISecureHttp"/> does not expose the server certificate.
/// </summary>
internal sealed class TlsCertificateProbe : ICertificateProbe
{
    public static TlsCertificateProbe Instance { get; } = new();

    public async ValueTask<DateTimeOffset?> GetNotAfterAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        DateTimeOffset? notAfter = null;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            await using var ssl = new SslStream(client.GetStream(), false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is not null)
                    {
                        notAfter = new DateTimeOffset(ToUtc(certificate), TimeSpan.Zero);
                    }

                    return false;
                },
            };
            await ssl.AuthenticateAsClientAsync(options, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException or OperationCanceledException)
        {
            // Expected: the handshake is refused on purpose once the certificate is seen.
        }

        return notAfter;
    }

    private static DateTime ToUtc(X509Certificate certificate)
    {
        if (certificate is X509Certificate2 certificate2)
        {
            return certificate2.NotAfter.ToUniversalTime();
        }

        using var copy = new X509Certificate2(certificate);
        return copy.NotAfter.ToUniversalTime();
    }
}

/// <summary>HTTP(S) check through <see cref="ISecureHttp"/>: one client per target, expected status, body match on the first 64 KB,
/// certificate expiry (spec C-PING §6.3, PING-U-009…012).</summary>
internal sealed class HttpCheck(ISecureHttp http, ISecretAccessor secrets, ICertificateProbe probe, TimeProvider time) : ITargetCheck, IDisposable
{
    public const string SecretField = "httpHeaderSecret";
    public const string SecretPlaceholder = "{{secret}}";
    public const int MaxBody = 64 * 1024;
    public const string StatusError = "status";
    public const string TimeoutError = "timeout";
    public const string TlsError = "tls";
    public const string TlsNameError = "tls_name";
    public const string DnsError = "dns";
    public const string RefusedError = "refused";
    public const string RequestError = "request";
    public const string SecretMissingError = "secret_missing";

    private static readonly TimeSpan _probeEvery = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, DateTimeOffset? NotAfter)> _certificates = new(StringComparer.Ordinal);

    /// <summary>Gets whether the protocol trace is on: only then an excerpt of the body is kept.</summary>
    public Func<bool>? Tracing { get; init; }

    public async ValueTask<CheckResult> RunAsync(PingTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var options = target.Http ?? HttpOptions.Default;
        var uri = new Uri(target.Address, UriKind.Absolute);
        var start = Stopwatch.GetTimestamp();
        using var request = new HttpRequestMessage(options.Method == "HEAD" ? HttpMethod.Head : HttpMethod.Get, uri);
        if (!await AddHeadersAsync(request, options, ct).ConfigureAwait(false))
        {
            return CheckResult.Failed(SecretMissingError, Elapsed(start));
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(target.Timeout);
        int status;
        bool? matched = null;
        string? excerpt = null;
        double responseMs;
        try
        {
            var client = _clients.GetOrAdd(target.Id, _ => http.CreateClient(ClientOptions(target, uri, options)));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            responseMs = Elapsed(start);
            status = (int)response.StatusCode;
            if (options.ContentRegex is { } regex && request.Method == HttpMethod.Get)
            {
                var body = await ReadBodyAsync(response.Content, cts.Token).ConfigureAwait(false);
                matched = Matches(regex, body);
                if (Tracing?.Invoke() == true)
                {
                    excerpt = await ExcerptAsync(request, options, body, cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CheckResult.Failed(TimeoutError, Elapsed(start));
        }
        catch (HttpRequestException ex)
        {
            return CheckResult.Failed(Classify(ex), Elapsed(start));
        }

        int? days = null;
        if (uri.Scheme == Uri.UriSchemeHttps && await NotAfterAsync(target, uri, ct).ConfigureAwait(false) is { } notAfter)
        {
            days = (int)Math.Floor((notAfter - time.GetUtcNow()).TotalDays);
        }

        var expected = options.Expected(status);
        return new CheckResult(expected, responseMs, null, status, matched, days, expected ? null : StatusError, Elapsed(start))
        {
            Excerpt = excerpt,
        };
    }

    /// <summary>The <see cref="ISecureHttp"/> options of a target: TLS mode, pin or custom CA, timeout, http allowed.</summary>
    public static HttpClientOptions ClientOptions(PingTarget target, Uri uri, HttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(options);
        return new HttpClientOptions(
            new Uri(uri.GetLeftPart(UriPartial.Authority)),
            target.Timeout,
            options.Tls == TlsMode.Pin ? options.PinSha256 : null,
            options.Tls == TlsMode.CustomCa ? options.CustomCaPem : null,
            options.AllowHttp);
    }

    /// <summary>Whether the regex matches; a regex timeout counts as not matched.</summary>
    public static bool Matches(Regex regex, string body)
    {
        ArgumentNullException.ThrowIfNull(regex);
        try
        {
            return regex.IsMatch(body);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Reads at most the first 64 KB of a body as UTF-8.</summary>
    public static async ValueTask<string> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[MaxBody];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    /// <summary>The body as a trace shows it: the server may echo what it was sent, so every header value and the secret are masked.</summary>
    private async ValueTask<string> ExcerptAsync(HttpRequestMessage request, HttpOptions options, string body, CancellationToken ct)
    {
        var hidden = request.Headers.SelectMany(h => h.Value).ToList();
        if (options.Headers.Any(h => h.Value.Contains(SecretPlaceholder, StringComparison.Ordinal)))
        {
            using var secret = await secrets.GetAsync(SecretField, ct).ConfigureAwait(false);
            secret?.UseAsString(s =>
            {
                hidden.Add(s);
                return 0;
            });
        }

        var values = hidden.Where(v => v.Length > 0).OrderByDescending(v => v.Length).ToList();
        return RedactionExtensions.Excerpt(Encoding.UTF8.GetBytes(body),
            text => values.Aggregate(text, (t, v) => t.Replace(v, "***", StringComparison.Ordinal)),
            values.Count == 0 ? 0 : Encoding.UTF8.GetByteCount(values[0]));
    }

    private static string Classify(HttpRequestException ex)
    {
        if (ex.InnerException is ServerNameException)
        {
            return TlsNameError;
        }

        if (ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return TlsError;
        }

        if (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            return DnsError;
        }

        return ex.InnerException is SocketException socket ? TcpCheck.Classify(socket.SocketErrorCode) : RequestError;
    }

    private async ValueTask<bool> AddHeadersAsync(HttpRequestMessage request, HttpOptions options, CancellationToken ct)
    {
        ConnectorSecret? secret = null;
        try
        {
            foreach (var (name, value) in options.Headers)
            {
                var resolved = value;
                if (value.Contains(SecretPlaceholder, StringComparison.Ordinal))
                {
                    secret ??= await secrets.GetAsync(SecretField, ct).ConfigureAwait(false);
                    if (secret is null)
                    {
                        return false;
                    }

                    resolved = secret.UseAsString(s => value.Replace(SecretPlaceholder, s, StringComparison.Ordinal));
                }

                request.Headers.TryAddWithoutValidation(name, resolved);
            }

            return true;
        }
        finally
        {
            secret?.Dispose();
        }
    }

    private async ValueTask<DateTimeOffset?> NotAfterAsync(PingTarget target, Uri uri, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_certificates.TryGetValue(target.Id, out var cached) && now - cached.At < _probeEvery)
        {
            return cached.NotAfter;
        }

        var notAfter = await probe.GetNotAfterAsync(uri.IdnHost, uri.Port, target.Timeout, ct).ConfigureAwait(false);
        _certificates[target.Id] = (now, notAfter);
        return notAfter;
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
