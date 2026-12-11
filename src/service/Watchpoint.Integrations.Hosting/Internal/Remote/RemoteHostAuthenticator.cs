using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Integrations.Hosting.Contracts;

namespace Watchpoint.Integrations.Hosting.Internal.Remote;

/// <summary>The outcome of a remote host's authentication.</summary>
/// <param name="HostId">The authenticated host, or <see langword="null"/>.</param>
/// <param name="Thumbprint">The certificate's SHA-256 thumbprint (uppercase hexadecimal), when there was one.</param>
/// <param name="Refusal">Why it was refused: <c>noCertificate</c>, <c>untrusted</c>, <c>subject</c>, <c>revoked</c>, <c>unknown</c>, <c>disabled</c>, <c>superseded</c>.</param>
internal sealed record RemoteAuthentication(Guid? HostId, string? Thumbprint, string? Refusal)
{
    /// <summary>Gets whether the host is authenticated.</summary>
    public bool Accepted => HostId is not null;
}

/// <summary>
/// Authenticates remote hosts by their TLS client certificate (IHO §8, design D5), in each handshake: it must chain to the site
/// CA (the only trusted root), be valid now and allow client authentication; its common name must be the id of a paired remote
/// host that is enabled and not deleted; it must be the host's current certificate (or the previous one during a renewal) and
/// not revoked. Everything is answered from memory (<see cref="IRemoteHostTrust"/>).
/// </summary>
internal sealed class RemoteHostAuthenticator(IRemoteHostTrust trust, TimeProvider time)
{
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    public RemoteAuthentication Authenticate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return new(null, null, "noCertificate");
        }

        var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (!Chains(certificate))
        {
            return new(null, thumbprint, "untrusted");
        }

        // The common name is the host id in its "D" form, exactly (IssueFromCsrAsync sets it; nothing else is accepted).
        var name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!Guid.TryParseExact(name, "D", out var hostId) || !string.Equals(name, hostId.ToString("D"), StringComparison.Ordinal))
        {
            return new(null, thumbprint, "subject");
        }

        if (trust.IsRevoked(thumbprint))
        {
            return new(null, thumbprint, "revoked");
        }

        if (trust.Find(hostId) is not { } credential)
        {
            return new(null, thumbprint, "unknown");
        }

        if (!credential.Enabled)
        {
            return new(null, thumbprint, "disabled");
        }

        return Same(thumbprint, credential.Thumbprint) || Same(thumbprint, credential.PreviousThumbprint)
            ? new(hostId, thumbprint, null)
            : new(null, thumbprint, "superseded");
    }

    private static bool Same(string thumbprint, string? expected) =>
        expected is not null && expected.Length == thumbprint.Length
        && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(thumbprint), System.Text.Encoding.ASCII.GetBytes(expected.ToUpperInvariant()));

    private bool Chains(X509Certificate2 certificate)
    {
        var ca = trust.CertificateAuthority;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        // Revocation is the registry's (deleted hosts), checked above: no CRL or OCSP for a CA private to the site.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));
        chain.ChainPolicy.VerificationTime = time.GetUtcNow().UtcDateTime;
        chain.ChainPolicy.VerificationTimeIgnored = false;
        if (!chain.Build(certificate) || chain.ChainElements.Count < 2)
        {
            return false;
        }

        // The root must be the site CA itself (CustomRootTrust guarantees it; checked again, the certificate is not the CA).
        var root = chain.ChainElements[^1].Certificate;
        return root.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span) && !certificate.RawDataMemory.Span.SequenceEqual(ca.RawDataMemory.Span);
    }
}
