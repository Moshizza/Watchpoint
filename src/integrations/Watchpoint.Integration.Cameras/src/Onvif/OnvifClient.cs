using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>
/// Sends the requests for one camera: SOAP 1.2 and pictures. An answer has a limit of size and time, redirects are answers like any other,
/// and a password that was refused is not sent again (<see cref="AccessGuard"/>).
/// </summary>
internal sealed class OnvifClient(HttpClient http, CameraCredentials? credentials, Authenticator authenticator, AccessGuard guard, TimeSpan timeout, TimeProvider time)
{
    /// <summary>The largest answer to a SOAP request.</summary>
    public const int MaxAnswer = 1024 * 1024;

    private static readonly XNamespace _soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly string[] _refusals = ["NotAuthorized", "FailedAuthentication", "SenderNotAuthorized"];

    /// <summary>Gets or sets how far the clock of the camera is ahead of ours.</summary>
    public TimeSpan ClockOffset { get; set; }

    /// <summary>Sends a request and gives back the body of the answer.</summary>
    /// <param name="service">The service, an address of <see cref="CameraAddress"/>.</param>
    /// <param name="action">The SOAP action.</param>
    /// <param name="body">The element in the body.</param>
    /// <param name="signIn">Whether the request shows the user and the password, and for whom.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="wait">How long the answer may take, when it is not the time of the camera (a long poll).</param>
    /// <param name="open">Whether cameras answer this without looking at the password, so that an answer says nothing about it.</param>
    /// <param name="headers">More elements for the header of the envelope.</param>
    /// <exception cref="CameraException">There is no answer that can be used.</exception>
    public async ValueTask<XElement> CallAsync(Uri service, string action, XElement body, SignIn signIn, CancellationToken ct, TimeSpan? wait = null, bool open = false, params XElement[] headers)
    {
        using var pass = await PassAsync(signIn, ct).ConfigureAwait(false);
        var (status, answer, _) = await SendAsync(service, pass, () =>
        {
            // One or the other: the user goes into the envelope until the camera asks for it in a header (ONVIF Core, authentication).
            object?[] header = pass is not null && credentials is not null && !authenticator.Learned
                ? [WsSecurity.Header(credentials, time.GetUtcNow() + ClockOffset), .. headers] : [.. headers];
            var envelope = new XElement(_soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", _soap),
                header.Length > 0 ? new XElement(_soap + "Header", header) : null, new XElement(_soap + "Body", body));
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(envelope.ToString(SaveOptions.DisableFormatting)));
            content.Headers.ContentType = MediaTypeHeaderValue.Parse($"application/soap+xml; charset=utf-8; action=\"{action}\"");
            return new HttpRequestMessage(HttpMethod.Post, service) { Content = content };
        }, MaxAnswer, wait ?? timeout, ct).ConfigureAwait(false);

        XElement content;
        try
        {
            content = SafeXml.Parse(answer).Child("Body") ?? throw new CameraException(CameraFailure.BadAnswer, "envelope");
        }
        catch (CameraException) when (status != HttpStatusCode.OK)
        {
            throw Status(status);
        }

        if (content.Child("Fault") is { } fault)
        {
            throw Fault(fault, pass);
        }

        if (status != HttpStatusCode.OK)
        {
            throw Status(status);
        }

        if (!open)
        {
            pass?.Accepted();
        }

        return content;
    }

    /// <summary>Gets a file, e.g. a picture.</summary>
    /// <exception cref="CameraException">There is no answer that can be used.</exception>
    public async ValueTask<(byte[] Content, string? Type)> GetAsync(Uri address, int maxBytes, CancellationToken ct)
    {
        using var pass = await PassAsync(SignIn.Person, ct).ConfigureAwait(false);
        var (status, content, type) = await SendAsync(address, pass, () => new HttpRequestMessage(HttpMethod.Get, address), maxBytes, timeout, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
        {
            throw Status(status);
        }

        return (content, type);
    }

    /// <summary>The only way to show the password (<see cref="AccessGuard"/>).</summary>
    private async ValueTask<AccessGuard.Pass?> PassAsync(SignIn signIn, CancellationToken ct)
    {
        if (signIn == SignIn.None)
        {
            return null;
        }

        using var limit = new CancellationTokenSource(timeout, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await guard.EnterAsync(signIn, both.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CameraException(CameraFailure.Timeout);
        }
    }

    private async ValueTask<(HttpStatusCode Status, byte[] Content, string? Type)> SendAsync(Uri address, AccessGuard.Pass? pass, Func<HttpRequestMessage> make, int maxBytes, TimeSpan wait,
        CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(wait, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            for (var again = false; ; again = true)
            {
                using var request = make();

                // Thousands of cameras, each asked rarely, and many of them take a few connections only: none is kept.
                request.Headers.ConnectionClose = true;
                if (pass is not null)
                {
                    request.Headers.Authorization = authenticator.Header(request.Method.Method, address.PathAndQuery);
                }

                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, both.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (pass is null)
                    {
                        throw new CameraException(CameraFailure.Refused);
                    }

                    Refuse(pass, response, again, address.Scheme == Uri.UriSchemeHttps);
                    continue;
                }

                return (response.StatusCode, await ReadAsync(response.Content, maxBytes, both.Token).ConfigureAwait(false), response.Content.Headers.ContentType?.MediaType);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CameraException(CameraFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw Connection(ex);
        }
    }

    private void Refuse(AccessGuard.Pass pass, HttpResponseMessage response, bool again, bool encrypted)
    {
        try
        {
            authenticator.Refused(response.Headers.WwwAuthenticate, again, encrypted);
        }
        catch (CameraException ex)
        {
            pass.Refused(ex.Failure);
            throw;
        }
    }

    private static async ValueTask<byte[]> ReadAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            throw new CameraException(CameraFailure.BadAnswer, "size");
        }

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var part = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(part, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new CameraException(CameraFailure.BadAnswer, "size");
            }

            buffer.Write(part, 0, read);
        }

        return buffer.ToArray();
    }

    private static CameraException Fault(XElement fault, AccessGuard.Pass? pass)
    {
        // The codes are names with a prefix (ter:NotAuthorized), one in the other: the innermost says most.
        var codes = fault.Child("Code") is { } code
            ? code.Descendants().Where(e => e.Name.LocalName == "Value").Select(e => e.Text()).OfType<string>().Select(v => v[(v.LastIndexOf(':') + 1)..]).ToList()
            : [];
        if (codes.Intersect(_refusals, StringComparer.OrdinalIgnoreCase).Any())
        {
            pass?.Refused(CameraFailure.Refused);
            return new CameraException(CameraFailure.Refused, codes[^1]);
        }

        return new CameraException(codes.Any(c => c.EndsWith("NotSupported", StringComparison.OrdinalIgnoreCase)) || codes.Contains("NoSuchService", StringComparer.OrdinalIgnoreCase)
            ? CameraFailure.NotSupported : CameraFailure.Fault, codes.LastOrDefault());
    }

    private static CameraException Status(HttpStatusCode status) => new(
        status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ? CameraFailure.NotSupported : CameraFailure.Fault,
        ((int)status).ToString(CultureInfo.InvariantCulture));

    /// <summary>What an error of the connection means. Not kept as the inner exception: its text can hold the address.</summary>
    internal static CameraException Connection(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            {
                return new CameraException(CameraFailure.Tls);
            }

            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.ConfigurationLimitExceeded })
            {
                return new CameraException(CameraFailure.BadAnswer, "http");
            }
        }

        return new CameraException(CameraFailure.Unreachable);
    }
}
