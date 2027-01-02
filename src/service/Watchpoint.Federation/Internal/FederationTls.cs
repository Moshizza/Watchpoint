using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Watchpoint.Federation.Internal;

/// <summary>
/// The TLS between sites (spec FED §4): 1.3, and 1.2 for the systems that have no 1.3 (Windows Server 2019, Windows 10), then only with forward secrecy and
/// authenticated encryption.
/// </summary>
internal static class FederationTls
{
#pragma warning disable CA5398 // Named on purpose: the default of the system may still allow an older one.
    public const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
#pragma warning restore CA5398

    private static readonly TlsCipherSuite[] _tls12 =
    [
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
    ];

    /// <summary>Whether a connection is good enough. Windows decides itself what it offers, so each side looks at what came out, before anything is sent.</summary>
    public static bool IsStrong(SslProtocols protocol, TlsCipherSuite? suite) =>
        protocol == SslProtocols.Tls13 || (protocol == SslProtocols.Tls12 && suite is { } known && _tls12.Contains(known));

    /// <summary>What is offered where the program may say it; <see langword="null"/> on Windows.</summary>
    public static CipherSuitesPolicy? Suites() => OperatingSystem.IsWindows() ? null : Policy();

    /// <summary>A connection to a listener of the site with this CA, and to nobody else.</summary>
    public static SocketsHttpHandler Handler(Func<X509Certificate2, bool> isPeer, TimeSpan timeout, X509Certificate2? own = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = timeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = Protocols,
                CipherSuitesPolicy = Suites(),
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 server && isPeer(server),
            },
            PlaintextStreamFilter = (context, _) => context.PlaintextStream is SslStream tls && IsStrong(tls.SslProtocol, tls.NegotiatedCipherSuite)
                ? ValueTask.FromResult(context.PlaintextStream)
                : throw new AuthenticationException("The TLS of the other site is too weak."),
        };
        if (own is not null)
        {
            handler.SslOptions.ClientCertificates = [own];
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => own;
        }

        return handler;
    }

    [UnsupportedOSPlatform("windows")]
    private static CipherSuitesPolicy Policy() => new(
        [TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_AES_128_GCM_SHA256, .. _tls12]);
}
