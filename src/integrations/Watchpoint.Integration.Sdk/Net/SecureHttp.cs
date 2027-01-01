using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Kernel.Security;

namespace Watchpoint.Integration.Sdk.Net;

/// <summary>
/// Implements <see cref="ISecureHttp"/> creating <see cref="HttpClient"/> instances with strict TLS policies (INT §7.3, §10).
/// System trust, an own CA (<see cref="ServerCertificate.IsIssuedUnder"/>) or a pinned public key; plain HTTP only when it is allowed.
/// Never ignores certificate errors.
/// </summary>
public sealed class SecureHttp : ISecureHttp
{
    /// <summary>Default instance of <see cref="SecureHttp"/>.</summary>
    public static SecureHttp Instance { get; } = new();

    /// <inheritdoc />
    public HttpClient CreateClient(HttpClientOptions options) => Create(options, null);

    /// <summary>
    /// Creates a client for requests that somebody else chose, a script for example: it connects only where <see cref="OutboundAddresses"/>
    /// allows it, checked with the addresses the name has at that moment, and never through a proxy, which would look up the name itself.
    /// </summary>
    /// <param name="options">The client options.</param>
    /// <param name="refused">Addresses and ports that are refused besides, such as those of the nodes.</param>
    /// <returns>The client.</returns>
    public static HttpClient CreateGuardedClient(HttpClientOptions options, Func<IPEndPoint, bool> refused)
    {
        ArgumentNullException.ThrowIfNull(refused);
        return Create(options, handler =>
        {
            handler.UseProxy = false;
            handler.UseCookies = false;
            handler.ConnectCallback = (context, ct) => OutboundAddresses.ConnectAsync(context.DnsEndPoint, refused, ct);
        });
    }

    private static HttpClient Create(HttpClientOptions options, Action<SocketsHttpHandler>? configure)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.BaseAddress);

        var isHttps = string.Equals(options.BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(options.BaseAddress.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (isHttp && !options.AllowHttp)
        {
            throw new InvalidOperationException($"Insecure HTTP is refused for {options.BaseAddress}. Plain HTTP must be explicitly allowed.");
        }

        if (!isHttps && !isHttp)
        {
            throw new InvalidOperationException($"Unsupported URI scheme '{options.BaseAddress.Scheme}'. Only HTTP and HTTPS are supported.");
        }

        var handler = new SocketsHttpHandler { AllowAutoRedirect = options.FollowRedirects };

        configure?.Invoke(handler);
        if (isHttps)
        {
            ConfigureTls(handler.SslOptions, options);
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = options.BaseAddress,
            Timeout = options.Timeout,
        };

        return client;
    }

    private static void ConfigureTls(SslClientAuthenticationOptions tls, HttpClientOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PinnedPublicKeySha256))
        {
            // The pin names the one key that is trusted: the name of the certificate and its dates say nothing more.
            var pin = ServerCertificate.ParsePin(options.PinnedPublicKeySha256)
                ?? throw new ArgumentException($"Invalid SHA-256 public key pin: '{options.PinnedPublicKeySha256}'. It must be 32 bytes in hex or base64.", nameof(options));
            tls.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && CryptographicOperations.FixedTimeEquals(ServerCertificate.PublicKeySha256(certificate), pin);
        }
        else if (!string.IsNullOrWhiteSpace(options.CustomCaPem))
        {
            var roots = new X509Certificate2Collection();
            roots.ImportFromPem(options.CustomCaPem);
            if (roots.Count == 0)
            {
                throw new ArgumentException("The PEM of the certificate authority holds no certificate.", nameof(options));
            }

            tls.RemoteCertificateValidationCallback = (stream, certificate, sent, errors) =>
                NameFits(errors, stream) && ServerCertificate.IsIssuedUnder(certificate, sent, errors, roots);
        }
        else
        {
            tls.RemoteCertificateValidationCallback = (stream, _, _, errors) => NameFits(errors, stream) && errors == SslPolicyErrors.None;
        }
    }

    // The name of the handshake, not of the base address: a request can go to another host.
    private static bool NameFits(SslPolicyErrors errors, object stream) =>
        (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 ? true : throw new ServerNameException(((SslStream)stream).TargetHostName);
}
