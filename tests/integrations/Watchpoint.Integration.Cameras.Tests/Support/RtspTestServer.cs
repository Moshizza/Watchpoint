using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>An RTSP server that describes one stream and starts none.</summary>
internal sealed class RtspTestServer : IAsyncDisposable
{
    public const string Sdp = "v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=x\r\nt=0 0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\nm=audio 0 RTP/AVP 97\r\na=rtpmap:97 MPEG4-GENERIC/48000\r\n";
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private readonly Task _accepting;

    private readonly X509Certificate2? _certificate;

    /// <param name="certificate">The certificate of a server that speaks <c>rtsps</c>.</param>
    public RtspTestServer(X509Certificate2? certificate = null)
    {
        _certificate = certificate;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Uri Stream => new($"{(_certificate is null ? "rtsp" : "rtsps")}://127.0.0.1:{Port}/live?channel=1");

    /// <summary>Gets or sets the challenge; <see langword="null"/> for a stream that is open to everybody.</summary>
    public string? Challenge { get; set; } = DigestCheck.Challenge;

    /// <summary>Gets or sets the password it knows.</summary>
    public string Secret { get; set; } = OnvifTestDevice.Password;

    /// <summary>Gets or sets the whole answer to a DESCRIBE, instead of the description.</summary>
    public byte[]? Instead { get; set; }

    /// <summary>Gets or sets whether requests are read and never answered.</summary>
    public bool Silent { get; set; }

    public IReadOnlyList<string> Requests => [.. _requests];

    public async ValueTask DisposeAsync()
    {
        if (_accepting.IsCompleted)
        {
            return;
        }

        await _stop.CancelAsync();
        await _accepting;
        _listener.Stop();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var stream = await OpenAsync(client);
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                while (true)
                {
                    var request = new StringBuilder();
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    {
                        request.Append(line).Append('\n');
                    }

                    if (request.Length == 0)
                    {
                        return;
                    }

                    _requests.Enqueue(request.ToString());
                    if (!Silent)
                    {
                        await stream.WriteAsync(Answer(request.ToString()), _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException)
            {
                // The client or the test has ended.
            }
        }
    }

    private async Task<Stream> OpenAsync(TcpClient client)
    {
        if (_certificate is null)
        {
            return client.GetStream();
        }

        var encrypted = new SslStream(client.GetStream());
        await encrypted.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
        return encrypted;
    }

    private byte[] Answer(string request)
    {
        if (request.StartsWith("OPTIONS", StringComparison.Ordinal))
        {
            return Encoding.UTF8.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\nPublic: OPTIONS, DESCRIBE\r\n\r\n");
        }

        var given = request.Split('\n').FirstOrDefault(l => l.StartsWith("Authorization: ", StringComparison.Ordinal))?["Authorization: ".Length..];
        if (Challenge is not null && !(given is not null && given.StartsWith("Digest ", StringComparison.Ordinal)
            && DigestCheck.Valid(given[7..], "DESCRIBE", OnvifTestDevice.User, Secret)))
        {
            return Encoding.UTF8.GetBytes($"RTSP/1.0 401 Unauthorized\r\nCSeq: 1\r\nWWW-Authenticate: {Challenge}\r\n\r\n");
        }

        return Instead ?? Encoding.UTF8.GetBytes($"RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Type: application/sdp\r\nContent-Length: {Sdp.Length}\r\n\r\n{Sdp}");
    }
}
