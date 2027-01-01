using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Kernel.Security;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>A system of the site with its own certificate: a real TLS server, on an address of this machine that is not the loopback one.</summary>
internal sealed class SiteServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public SiteServer()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var made = new CertificateRequest("CN=site", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        Pin = Convert.ToHexString(ServerCertificate.PublicKeySha256(_certificate));
        Address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork && OutboundAddresses.IsAllowed(a));
        _listener = new TcpListener(Address, 0);
        _listener.Start();
        _serving = ServeAsync();
    }

    public IPAddress Address { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Uri Url => new($"https://{Address}:{Port}");

    public string Pin { get; }

    /// <summary>Gets every request as it came, headers and body.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Gets how many connections were made.</summary>
    public int Connections { get; private set; }

    /// <summary>Gets or sets the answer; <see langword="null"/> is none at all.</summary>
    public Func<string, byte[]?> Answer { get; set; } = _ => Text("ok");

    public static byte[] Text(string body, string status = "200 OK", string headers = "") =>
        [.. Encoding.Latin1.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{headers}\r\n"), .. Encoding.UTF8.GetBytes(body)];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _serving; // before the listener goes: the loop may be about to accept again
        _listener.Dispose();
        _stop.Dispose();
        _certificate.Dispose();
    }

    private async Task ServeAsync()
    {
        List<Task> connections = [];
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Connections++;
                connections.Add(OneAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(connections);
        }
    }

    private async Task OneAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                var request = await ReadAsync(tls);
                if (request.Length == 0)
                {
                    return;
                }

                Requests.Enqueue(request);
                if (Answer(request) is not { } answer)
                {
                    _ = await tls.ReadAsync(new byte[1], _stop.Token);
                    return;
                }

                await tls.WriteAsync(answer, _stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
        {
            // The client went away, or did not like the certificate.
        }
    }

    private async Task<string> ReadAsync(SslStream stream)
    {
        var all = new List<byte>();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, _stop.Token);
            all.AddRange(buffer.AsSpan(0, read));
            var text = Encoding.UTF8.GetString([.. all]);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0 && read > 0)
            {
                continue;
            }

            var length = text[..Math.Max(end, 0)].Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))?.Split(':')[1];
            if (read == 0 || Encoding.UTF8.GetByteCount(text[(end + 4)..]) >= int.Parse(length ?? "0", System.Globalization.CultureInfo.InvariantCulture))
            {
                return text;
            }
        }
    }
}
