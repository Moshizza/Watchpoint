using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Federation.Internal.Pairing;

/// <summary>The port for other sites.</summary>
internal interface IFederationListener
{
    /// <summary>Opens the port when a link needs it, closes it when none does.</summary>
    Task SyncAsync(CancellationToken ct);
}

/// <summary>
/// The listener other sites connect to (spec FED §4): a port of its own, with a certificate of the site CA also when the main port uses one of the
/// customer, in memory and renewed after 2/3 of its validity. A site that shows a certificate must be the other end of a link; only the request to pair
/// needs none. It is open only while this site has an open invitation or a link that the other site dials.
/// </summary>
internal sealed class FederationListener(
    LinkStore links, LinkSessions sessions, LinkStates states, FederationOptions options, ISiteCertificateService certificates, Func<LinkService> service, TimeProvider time, ILoggerFactory loggers)
    : IFederationListener, IAsyncDisposable
{
    /// <summary>The most connections at the same time. It stands open to the internet at many sites: whoever opens more takes no memory of the node with them.</summary>
    public const int MaxConnections = 1_000;

    /// <summary>The most of them from one address (IPv6: one /64), so that one cannot take the places of all others.</summary>
    public const int MaxConnectionsOfAddress = 50;

    private const int MaxRequestBytes = 32_768;
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan _validity = TimeSpan.FromDays(90);

    private readonly ILogger _logger = loggers.CreateLogger<FederationListener>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, int> _connections = new(StringComparer.Ordinal);
    private WebApplication? _app;
    private X509Certificate2? _certificate;
    private ITimer? _timer;
    private bool _stopped;

    /// <summary>Gets the addresses it is bound to (port 0 gets a free port).</summary>
    public IReadOnlyList<string> Addresses { get; private set; } = [];

    /// <summary>Gets how many connections are open.</summary>
    public int OpenConnections => _connections.Values.Sum();

    /// <summary>The addresses other sites are given: <c>Federation:PublicAddresses</c>, else this machine with the port of each listener.</summary>
    public static IReadOnlyList<string> PublicAddresses(FederationOptions options) => options.PublicAddresses.Count > 0
        ? options.PublicAddresses
        : [.. options.Urls.Select(u => $"https://{Dns.GetHostName()}:{new Uri(u).Port}").Distinct(StringComparer.Ordinal)];

    /// <summary>Follows the links from now on.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        links.Changed += OnChanged;
        // For an invitation that ran out, a certificate that grows old, and a port that was in use.
        _timer = time.CreateTimer(_ => OnChanged(), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        await SyncAsync(ct).ConfigureAwait(false);
    }

    public async Task SyncAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stopped || !IsNeeded())
            {
                await CloseAsync().ConfigureAwait(false);
                return;
            }

            await RenewAsync(ct).ConfigureAwait(false);
            if (_app is null)
            {
                await OpenAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            // In use by another program, or the certificate could not be made: the node works without it.
            FederationLog.ListenerFailed(_logger, ex, string.Join(", ", options.Urls));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        links.Changed -= OnChanged;
        _timer?.Dispose();
        _stopped = true;
        await SyncAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _certificate?.Dispose();
    }

    private bool IsNeeded()
    {
        var now = time.GetUtcNow();
        return options.Urls.Count > 0 && links.All.Any(l => !l.Dials && l.Status switch
        {
            FederationLinkStatus.Invited => l.InvitationExpiresAt > now,
            FederationLinkStatus.Revoked => false,
            _ => true,
        });
    }

    private void OnChanged() => _ = SyncAsync(CancellationToken.None);

    private async Task OpenAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.Services.AddSingleton(links);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(states);
        builder.Services.AddSingleton(time);
        builder.Services.AddGrpc(grpc => (grpc.MaxReceiveMessageSize, grpc.MaxSendMessageSize) = (MaxMessageBytes, MaxMessageBytes));
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // Of the request to pair; a session has the limit of its messages.
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
            // A site that stores slowly reads slowly: that is no reason to cut it off. Who is gone does not answer the pings.
            kestrel.Limits.MinResponseDataRate = null;
            kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(20);
            kestrel.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(20);
            kestrel.Limits.MaxConcurrentConnections = MaxConnections;
            kestrel.Limits.MaxConcurrentUpgradedConnections = 0;
            kestrel.Limits.MaxRequestHeaderCount = 32;
            kestrel.Limits.MaxRequestHeadersTotalSize = 8_192;
            kestrel.Limits.MaxRequestLineSize = 2_048;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            kestrel.Limits.Http2.MaxStreamsPerConnection = 4;
            kestrel.Limits.Http2.MaxRequestHeaderFieldSize = 4_096;
            foreach (var url in options.Urls)
            {
                var uri = new Uri(url);
                if (uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidOperationException($"Federation:Urls must be https URLs: {url}");
                }

                kestrel.Listen(Bind(uri.Host), uri.Port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1AndHttp2;
                    listen.Use(next => connection => LimitAsync(next, connection));
                    listen.UseHttps(https =>
                    {
                        https.SslProtocols = FederationTls.Protocols;
                        https.HandshakeTimeout = TimeSpan.FromSeconds(10);
                        https.OnAuthenticate = (_, tls) => tls.CipherSuitesPolicy = FederationTls.Suites();
                        https.ServerCertificateSelector = (_, _) => Volatile.Read(ref _certificate);
                        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                        https.ClientCertificateValidation = (certificate, _, _) => LinkTrust.Authenticate(certificate, links, time.GetUtcNow()) is not null;
                        https.CheckCertificateRevocation = false;
                    });
                    listen.Use(next => connection =>
                    {
                        if (connection.Features.Get<ITlsHandshakeFeature>() is { } tls && FederationTls.IsStrong(tls.Protocol, tls.NegotiatedCipherSuite))
                        {
                            return next(connection);
                        }

                        connection.Abort();
                        return Task.CompletedTask;
                    });
                });
            }
        });
        var app = builder.Build();
        app.MapGrpcService<SiteLinkService>();
        app.MapPost(PairingClient.Path, async (HttpContext http, PairRequest? request) =>
        {
            var answer = await service().PairAsync(request, http.Connection.RemoteIpAddress, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(answer, statusCode: answer.Error switch
            {
                null => StatusCodes.Status200OK,
                FedErrors.RateLimitedCode => StatusCodes.Status429TooManyRequests,
                _ => StatusCodes.Status400BadRequest,
            });
        });
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _app = app;
        Addresses = [.. app.Urls];
        foreach (var address in Addresses)
        {
            FederationLog.Listening(_logger, address);
        }
    }

    private async Task LimitAsync(ConnectionDelegate next, ConnectionContext connection)
    {
        var address = AddressWindows.NameOf((connection.RemoteEndPoint as IPEndPoint)?.Address);
        try
        {
            if (_connections.AddOrUpdate(address, 1, (_, n) => n + 1) > MaxConnectionsOfAddress)
            {
                connection.Abort();
                return;
            }

            await next(connection).ConfigureAwait(false);
        }
        finally
        {
            // Gone with its last connection: only what is open is remembered, and that has its limit.
            while (_connections.TryGetValue(address, out var open)
                && !(open == 1 ? _connections.TryRemove(new KeyValuePair<string, int>(address, 1)) : _connections.TryUpdate(address, open - 1, open)))
            {
            }
        }
    }

    private async Task CloseAsync()
    {
        if (_app is not { } app)
        {
            return;
        }

        _app = null;
        Addresses = [];
        sessions.EndListened();
        await app.DisposeAsync().ConfigureAwait(false);
        FederationLog.Closed(_logger);
    }

    private async Task RenewAsync(CancellationToken ct)
    {
        if (_certificate is { } current && time.GetUtcNow() < current.NotBefore.ToUniversalTime() + ((current.NotAfter - current.NotBefore) * 2 / 3))
        {
            return;
        }

        // The name says what it is for; which site it is, the CA says. The old one may still be in a handshake and is left to the collector.
        var issued = await certificates.IssueAsync(new CertificateRequestSpec(LinkTrust.ListenerName, [Environment.MachineName], [], CertificateUsage.Server, _validity), ct)
            .ConfigureAwait(false);
        Volatile.Write(ref _certificate, issued);
    }

    private static IPAddress Bind(string host) => host switch
    {
        "[::]" or "::" => IPAddress.IPv6Any,
        "localhost" => IPAddress.Loopback,
        _ => IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? ip : IPAddress.Any,
    };
}
