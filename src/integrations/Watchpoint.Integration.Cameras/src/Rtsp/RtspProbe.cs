using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;

namespace Watchpoint.Integration.Cameras.Rtsp;

/// <summary>What a stream holds, from its description (SDP).</summary>
/// <param name="Codec"><c>h264</c>, <c>h265</c>, <c>mjpeg</c>, or <see langword="null"/> for another.</param>
/// <param name="Audio">Whether it has sound.</param>
internal sealed record StreamDescription(string? Codec, bool Audio);

/// <summary>
/// Asks an RTSP server whether a stream is there (RFC 2326: OPTIONS, DESCRIBE) without starting it. One connection for each question;
/// an answer has a limit of size and time, and a redirect is not followed. <c>rtsps</c> needs a certificate that <see cref="StreamTrust"/> accepts.
/// </summary>
internal sealed class RtspProbe(CameraCredentials? credentials, bool allowBasic, RemoteCertificateValidationCallback trust, AccessGuard guard, TimeSpan timeout, TimeProvider time)
{
    /// <summary>The largest answer.</summary>
    public const int MaxAnswer = 64 * 1024;

    /// <summary>Whether the server answers.</summary>
    /// <exception cref="CameraException">It does not.</exception>
    public async ValueTask OptionsAsync(Uri stream, CancellationToken ct)
    {
        try
        {
            await AskAsync(stream, "OPTIONS", SignIn.None, ct).ConfigureAwait(false);
        }
        catch (CameraException ex) when (ex.Failure is CameraFailure.Refused or CameraFailure.Fault or CameraFailure.NotSupported)
        {
            // It speaks RTSP: it is there. Whether the stream is, the description says.
        }
    }

    /// <summary>What the stream holds.</summary>
    /// <exception cref="CameraException">There is no such stream, or it is not given to this user.</exception>
    public async ValueTask<StreamDescription> DescribeAsync(Uri stream, SignIn signIn, CancellationToken ct) =>
        ReadSdp(await AskAsync(stream, "DESCRIBE", signIn, ct).ConfigureAwait(false));

    private async ValueTask<string> AskAsync(Uri stream, string method, SignIn signIn, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(timeout, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            using var pass = signIn == SignIn.None ? null : await guard.EnterAsync(signIn, both.Token).ConfigureAwait(false);

            // A challenge is good for its connection only: an answer to an old one counts as a wrong password.
            var authenticator = new Authenticator(credentials, allowBasic);
            using var client = new TcpClient();
            await client.ConnectAsync(stream.DnsSafeHost, stream.Port > 0 ? stream.Port : CameraAddress.DefaultPort(stream.Scheme), both.Token).ConfigureAwait(false);
            await using var connection = await OpenAsync(client, stream, both.Token).ConfigureAwait(false);
            for (var attempt = 1; ; attempt++)
            {
                var url = stream.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped);
                var request = new StringBuilder().Append(CultureInfo.InvariantCulture, $"{method} {url} RTSP/1.0\r\nCSeq: {attempt}\r\nUser-Agent: Watchpoint\r\n");
                if (method == "DESCRIBE")
                {
                    request.Append("Accept: application/sdp\r\n");
                }

                if (pass is not null && authenticator.Header(method, url) is { } header)
                {
                    request.Append(CultureInfo.InvariantCulture, $"Authorization: {header.Scheme} {header.Parameter}\r\n");
                }

                await connection.WriteAsync(Encoding.UTF8.GetBytes(request.Append("\r\n").ToString()), both.Token).ConfigureAwait(false);
                var (status, headers, body) = await ReadAsync(connection, both.Token).ConfigureAwait(false);
                switch (status)
                {
                    case 200:
                        pass?.Accepted();
                        return body;
                    case 401 when pass is not null:
                        Refuse(pass, authenticator, headers, attempt > 1, stream.Scheme == "rtsps");
                        break;
                    case 401:
                        throw new CameraException(CameraFailure.Refused);
                    default:
                        throw new CameraException(status is 404 or 405 or 501 ? CameraFailure.NotSupported : CameraFailure.Fault, status.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CameraException(CameraFailure.Timeout);
        }
        catch (AuthenticationException)
        {
            throw new CameraException(CameraFailure.Tls);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw new CameraException(CameraFailure.Unreachable);
        }
    }

    private void Refuse(AccessGuard.Pass pass, Authenticator authenticator, List<(string Name, string Value)> headers, bool again, bool encrypted)
    {
        var offers = headers.Where(h => h.Name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            // The media gateway answers the first offer, whatever follows, and nothing keeps it from sending the password in clear (spec C-RTSP §5.6).
            if (!encrypted && !allowBasic && offers.FirstOrDefault().Value?.StartsWith("Basic", StringComparison.OrdinalIgnoreCase) == true)
            {
                throw new CameraException(CameraFailure.ClearPasswordOnly);
            }

            authenticator.Refused(offers
                .Select(h => AuthenticationHeaderValue.TryParse(h.Value, out var value) ? value : null).OfType<AuthenticationHeaderValue>(), again, encrypted);
        }
        catch (CameraException ex)
        {
            pass.Refused(ex.Failure);
            throw;
        }
    }

    private async ValueTask<Stream> OpenAsync(TcpClient client, Uri stream, CancellationToken ct)
    {
        if (stream.Scheme != "rtsps")
        {
            return client.GetStream();
        }

        var encrypted = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, trust);
        try
        {
            await encrypted.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = stream.DnsSafeHost }, ct).ConfigureAwait(false);
            return encrypted;
        }
        catch
        {
            await encrypted.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<(int Status, List<(string Name, string Value)> Headers, string Body)> ReadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxAnswer];
        var length = 0;
        var end = -1;
        while (end < 0)
        {
            length += await MoreAsync().ConfigureAwait(false);
            end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
        }

        var lines = Encoding.UTF8.GetString(buffer, 0, end).Split("\r\n");
        var first = lines[0].Split(' ', 3);
        if (first.Length < 2 || !first[0].StartsWith("RTSP/", StringComparison.Ordinal) || !int.TryParse(first[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            throw new CameraException(CameraFailure.BadAnswer, "rtsp");
        }

        var headers = lines.Skip(1).Select(l => (Line: l, Colon: l.IndexOf(':', StringComparison.Ordinal))).Where(l => l.Colon > 0)
            .Select(l => (Name: l.Line[..l.Colon].Trim(), Value: l.Line[(l.Colon + 1)..].Trim())).ToList();
        var size = headers.Where(h => h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(h => int.TryParse(h.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue).FirstOrDefault();
        var start = end + 4;
        if (size > MaxAnswer - start)
        {
            throw new CameraException(CameraFailure.BadAnswer, "size");
        }

        while (length < start + size)
        {
            length += await MoreAsync().ConfigureAwait(false);
        }

        return (status, headers, Encoding.UTF8.GetString(buffer, start, size));

        async ValueTask<int> MoreAsync()
        {
            if (length == buffer.Length)
            {
                throw new CameraException(CameraFailure.BadAnswer, "size");
            }

            var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            return read > 0 ? read : throw new CameraException(CameraFailure.BadAnswer, "rtsp");
        }
    }

    /// <summary>Reads the kinds of media and their codecs.</summary>
    internal static StreamDescription ReadSdp(string sdp)
    {
        string? kind = null, codec = null;
        var (video, audio) = (false, false);
        foreach (var line in sdp.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                kind = line[2..].Split(' ')[0];
                video |= kind == "video";
                audio |= kind == "audio";

                // Payload 26 is JPEG without being named (RFC 3551).
                if (kind == "video" && codec is null && line.Split(' ') is [_, _, _, "26", ..])
                {
                    codec = "mjpeg";
                }
            }
            else if (kind == "video" && codec is null && line.StartsWith("a=rtpmap:", StringComparison.Ordinal) && line.Split(' ') is [_, var map, ..])
            {
                codec = map.Split('/')[0].ToUpperInvariant() switch
                {
                    "H264" => "h264",
                    "H265" => "h265",
                    "JPEG" => "mjpeg",
                    _ => null,
                };
            }
        }

        return video ? new StreamDescription(codec, audio) : throw new CameraException(CameraFailure.BadAnswer, "sdp");
    }
}
