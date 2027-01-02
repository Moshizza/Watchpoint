using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Links;

/// <summary>
/// Who is at the other end (spec FED §4). Each site issues its own certificates from its own site CA and trusts, for one link, exactly the CA it got while
/// pairing: nothing has to be renewed between the sites, and no key leaves a node.
/// </summary>
internal static class LinkTrust
{
    /// <summary>The common name of the certificate of a federation listener.</summary>
    public const string ListenerName = "watchpoint-federation";

    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    /// <summary>The common name of the certificate by which a site that dials shows which link it means.</summary>
    public static string DialerName(FederationLinkId link) => "fed-" + link.Value.ToString("D");

    /// <summary>Whether <paramref name="certificate"/> is the one of a federation listener of the site with this CA.</summary>
    public static bool IsListener(X509Certificate2 certificate, byte[] ca, DateTimeOffset now) =>
        NameOf(certificate) == ListenerName && Chains(certificate, ca, ServerAuthentication, now);

    /// <summary>The link whose other site shows <paramref name="certificate"/>, or <see langword="null"/>: unknown, revoked, or signed by another CA.</summary>
    public static LinkEntry? Authenticate(X509Certificate2? certificate, LinkStore links, DateTimeOffset now)
    {
        if (certificate is null || NameOf(certificate) is not { } name || !name.StartsWith("fed-", StringComparison.Ordinal)
            || !Guid.TryParseExact(name.AsSpan(4), "D", out var id) || links.Find(FederationLinkId.From(id)) is not { } entry)
        {
            return null;
        }

        return entry is { PeerCa: { } ca, Link: { Dials: false, Status: not Contracts.FederationLinkStatus.Revoked } } && Chains(certificate, ca, ClientAuthentication, now) ? entry : null;
    }

    /// <summary>Reads the CA certificate of another site: one that is a CA, signed itself and is valid now.</summary>
    public static bool IsAuthority(byte[]? der, DateTimeOffset now)
    {
        if (der is not { Length: > 0 and <= 8192 })
        {
            return false;
        }

        try
        {
            using var ca = X509CertificateLoader.LoadCertificate(der);
            return ca.RawDataMemory.Span.SequenceEqual(der)
                && ca.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)
                && Chain(ca, ca, null, now, out _);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The fingerprint people compare: SHA-256, upper-case hex.</summary>
    public static string Fingerprint(byte[] ca) => Convert.ToHexString(SHA256.HashData(ca));

    private static string NameOf(X509Certificate2 certificate) => certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);

    private static bool Chains(X509Certificate2 certificate, byte[] ca, string usage, DateTimeOffset now)
    {
        using var root = X509CertificateLoader.LoadCertificate(ca);
        return Chain(certificate, root, usage, now, out var length) && length >= 2;
    }

    private static bool Chain(X509Certificate2 certificate, X509Certificate2 root, string? usage, DateTimeOffset now, out int length)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        // A link is ended by revoking it here, not by a list of the other site.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        if (usage is not null)
        {
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        }

        var valid = chain.Build(certificate);
        length = chain.ChainElements.Count;
        return valid && chain.ChainElements[^1].Certificate.RawDataMemory.Span.SequenceEqual(root.RawDataMemory.Span);
    }
}
