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
    public HttpClient CreateClient(HttpClientOptions options)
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

        var handler = new SocketsHttpHandler();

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
        var host = options.BaseAddress.IdnHost;
        if (!string.IsNullOrWhiteSpace(options.PinnedPublicKeySha256))
        {
            // The pin names the one key that is trusted: the name of the certificate and its dates say nothing more.
            var pin = ParsePin(options.PinnedPublicKeySha256);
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

            tls.RemoteCertificateValidationCallback = (_, certificate, sent, errors) =>
                NameFits(errors, host) && ServerCertificate.IsIssuedUnder(certificate, sent, errors, roots);
        }
        else
        {
            tls.RemoteCertificateValidationCallback = (_, _, _, errors) => NameFits(errors, host) && errors == SslPolicyErrors.None;
        }
    }

    private static bool NameFits(SslPolicyErrors errors, string host) =>
        (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 ? true : throw new ServerNameException(host);

    private static byte[] ParsePin(string pin)
    {
        var cleaned = pin.Trim();
        if (cleaned.StartsWith("sha256/", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["sha256/".Length..];
        }

        // 32 bytes: 64 characters in hex, 44 in base64.
        try
        {
            var bytes = cleaned.Length == 64 ? Convert.FromHexString(cleaned) : Convert.FromBase64String(cleaned);
            if (bytes.Length == SHA256.HashSizeInBytes)
            {
                return bytes;
            }
        }
        catch (FormatException)
        {
            // Said below.
        }

        throw new ArgumentException($"Invalid SHA-256 public key pin: '{pin}'. It must be 32 bytes in hex or base64.", nameof(pin));
    }
}
