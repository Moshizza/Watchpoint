using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Watchpoint.IntegrationHost.Remote;

/// <summary>
/// Which node server certificates a remote host accepts (IHO §8, §14): one the OS trusts for the address (a customer certificate),
/// or one that chains to the pinned site CA with the server-authentication usage. Client certificates of other hosts come from the
/// same CA but carry only client authentication, so a host cannot pose as the node. A site-CA certificate is not checked against the
/// address's name: the pinned private CA issues only the site's own certificates, and hosts often reach a node by IP address.
/// </summary>
internal static class ServerTrust
{
    private static readonly Oid _serverAuthentication = new("1.3.6.1.5.5.7.3.1");

    /// <summary>The SHA-256 fingerprint of a certificate, as the node shows it (upper-case hex, no separators).</summary>
    public static string Fingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    /// <summary>A fingerprint typed by a person: separators (<c>:</c>, spaces, <c>-</c>) and case ignored.</summary>
    public static string NormalizeFingerprint(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        return new string([.. fingerprint.Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant)]);
    }

    /// <summary>A fingerprint for people to compare: pairs of hex digits separated by <c>:</c>.</summary>
    public static string Display(string fingerprint) =>
        string.Join(':', Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2)));

    /// <summary>Whether a node's server certificate is accepted.</summary>
    /// <param name="certificate">The server's certificate.</param>
    /// <param name="chain">The chain TLS built (its extra certificates are used as intermediates).</param>
    /// <param name="errors">What the OS found wrong.</param>
    /// <param name="ca">The pinned site CA.</param>
    /// <param name="now">The time to check validity at.</param>
    public static bool Accept(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, X509Certificate2 ca, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(ca);
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }

        using var server = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (server.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span))
        {
            return false;
        }

        using var siteChain = new X509Chain();
        siteChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        siteChain.ChainPolicy.CustomTrustStore.Add(ca);
        siteChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        siteChain.ChainPolicy.ApplicationPolicy.Add(_serverAuthentication);
        siteChain.ChainPolicy.VerificationTime = now.UtcDateTime;
        siteChain.ChainPolicy.VerificationTimeIgnored = false;
        if (chain is not null)
        {
            foreach (var element in chain.ChainElements.Skip(1))
            {
                siteChain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        try
        {
            return siteChain.Build(server)
                && siteChain.ChainElements[^1].Certificate.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span);
        }
        finally
        {
            foreach (var element in siteChain.ChainElements)
            {
                if (!ReferenceEquals(element.Certificate, server))
                {
                    element.Certificate.Dispose();
                }
            }
        }
    }

    /// <summary>A handler for HTTPS requests to the node: TLS 1.2+, the server checked by <see cref="Accept"/>, an optional client certificate.</summary>
    /// <param name="ca">The pinned site CA, or <see langword="null"/> to accept any server (only to fetch the CA before pairing: its fingerprint is then confirmed by a person or <c>--ca-fingerprint</c>).</param>
    /// <param name="time">The clock.</param>
    /// <param name="client">The host's certificate with its key.</param>
    /// <param name="connectTimeout">The connect timeout.</param>
    public static SocketsHttpHandler Handler(X509Certificate2? ca, TimeProvider time, X509Certificate2? client = null, TimeSpan? connectTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5),
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
#pragma warning disable CA5359 // Before pairing only: the CA is fetched unverified, then a person (or --ca-fingerprint) confirms its fingerprint before anything is sent.
                RemoteCertificateValidationCallback = ca is null
                    ? (_, _, _, _) => true
                    : (_, certificate, chain, errors) => Accept(certificate, chain, errors, ca, time.GetUtcNow()),
#pragma warning restore CA5359
            },
        };
        if (client is not null)
        {
            handler.SslOptions.ClientCertificates = [client];
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => client;
        }

        return handler;
    }
}
