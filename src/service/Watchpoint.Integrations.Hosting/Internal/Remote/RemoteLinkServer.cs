using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>
/// The listener remote hosts connect to (IHO §8, §14, design D4): <see cref="HostingOptions.RemoteUrls"/>, HTTP/2 over TLS 1.3
/// only, a client certificate required and authenticated in the handshake (<see cref="RemoteHostAuthenticator"/>), only the
/// host link mapped. Its server certificate is issued by the site CA (the CA remote hosts pinned at pairing, even when the main
/// port uses a customer certificate), in memory, and renewed at 2/3 of its validity.
/// </summary>
internal sealed class RemoteLinkServer(RemoteHostManager hosts, HostingOptions options, TimeProvider time, ILoggerFactory loggers) : IRemoteHostListener, IAsyncDisposable
{
    /// <summary>The validity of the listener's server certificate.</summary>
    public static readonly TimeSpan ServerCertificateValidity = TimeSpan.FromDays(90);

    private readonly ILogger _logger = loggers.CreateLogger("Watchpoint.Integrations.Hosting");
    private readonly SemaphoreSlim _starting = new(1, 1);
    private WebApplication? _app;
    private bool _started;
    private X509Certificate2? _certificate;
    private ITimer? _renewal;

    /// <summary>Gets the addresses the listener is bound to (tests: port 0 gets a free port).</summary>
    public IReadOnlyList<string> Addresses { get; private set; } = [];

    /// <summary>Gets the current server certificate.</summary>
    public X509Certificate2? Certificate => Volatile.Read(ref _certificate);

    /// <summary>Gets whether it listens.</summary>
    public bool IsListening => _app is not null;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _starting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started || options.RemoteUrls.Count == 0)
            {
                return;
            }

            _started = true;
            await ListenAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        await RenewCertificateAsync(cancellationToken).ConfigureAwait(false);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.Services.AddSingleton(hosts);
        builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = 64 * 1024 * 1024);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // A link that dies silently (network cut, NAT timeout) is noticed within ~40 s, as the host notices it (IHO §9).
            kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(20);
            kestrel.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(20);
            foreach (var url in options.RemoteUrls)
            {
                var uri = new Uri(url);
                if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Hosts:Remote:Urls must be https URLs: {url}");
                }

                kestrel.Listen(Bind(uri.Host), uri.Port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.SslProtocols = SslProtocols.Tls13;
                        https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        https.ServerCertificateSelector = (_, _) => Volatile.Read(ref _certificate);
                        https.ClientCertificateValidation = (certificate, _, _) => Validate(certificate);
                        https.CheckCertificateRevocation = false;
                    });
                });
            }
        });
        var app = _app = builder.Build();
        app.MapGrpcService<RemoteLinkService>();
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            // Address in use (another node on this machine, tests): this node runs without the remote host link.
            HostingLog.RemoteListenerFailed(_logger, string.Join(", ", options.RemoteUrls), ex);
            _app = null;
            await app.DisposeAsync().ConfigureAwait(false);
            return;
        }

        Addresses = [.. app.Urls];
        // Checked daily (a timer cannot wait 60 days): renewed once 2/3 of its validity has passed.
        _renewal = time.CreateTimer(_ => _ = RenewQuietlyAsync(), null, TimeSpan.FromDays(1), TimeSpan.FromDays(1));
        foreach (var address in Addresses)
        {
            HostingLog.Listening(_logger, address);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await hosts.DisposeAsync().ConfigureAwait(false);
        if (_app is { } app)
        {
            await app.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _renewal?.Dispose();
        _starting.Dispose();
        if (_app is { } app)
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }

        _certificate?.Dispose();
    }

    /// <summary>The handshake's check (design D5): what Kestrel's own chain validation found is ignored, the site CA alone is trusted.</summary>
    private bool Validate(X509Certificate2 certificate)
    {
        var authenticated = hosts.Authenticator.Authenticate(certificate);
        if (!authenticated.Accepted)
        {
            HostingLog.RemoteAuthenticationRefused(_logger, "handshake", authenticated.Refusal!, certificate.Subject, authenticated.Thumbprint ?? "-");
        }

        return authenticated.Accepted;
    }

    private static IPAddress Bind(string host) => host switch
    {
        "0.0.0.0" or "*" or "+" => IPAddress.Any,
        "[::]" or "::" => IPAddress.IPv6Any,
        "localhost" => IPAddress.Loopback,
        _ => IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? ip : IPAddress.Any,
    };

    /// <summary>The names the node is reached by: the public addresses' hosts, the machine name, and the listener hosts that are names.</summary>
    private IReadOnlyList<string> DnsNames()
    {
        var names = new List<string> { Environment.MachineName };
        foreach (var url in options.RemotePublicAddresses.Concat(options.RemoteUrls))
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns)
            {
                names.Add(uri.Host);
            }
        }

        return [.. names.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private async Task RenewCertificateAsync(CancellationToken ct)
    {
        var issued = await hosts.Trust.IssueServerCertificateAsync(DnsNames(), ServerCertificateValidity, ct).ConfigureAwait(false);
        // Handshakes in progress may still use the old one: it is not disposed, it is collected with them.
        _ = Interlocked.Exchange(ref _certificate, issued);
    }

    private async Task RenewQuietlyAsync()
    {
        if (Certificate is { } current && time.GetUtcNow() < current.NotBefore.ToUniversalTime() + ((current.NotAfter - current.NotBefore) * 2 / 3))
        {
            return;
        }

        try
        {
            await RenewCertificateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostingLog.RemoteServerCertificateFailed(_logger, ex);
        }
    }
}
