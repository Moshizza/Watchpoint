using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Watchpoint.Kernel.Security;

/// <summary>The one check of a server's certificate where the system's trust is not used: an own CA, or a pinned key (K §9.4).</summary>
public static class ServerCertificate
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// Whether the certificate carries the name of the address, is valid now, is meant for a server and was issued under one of
    /// <paramref name="roots"/>, also through intermediate certificates that the server sent.
    /// </summary>
    /// <param name="certificate">The certificate of the server.</param>
    /// <param name="sent">The chain given to the validation callback: it holds what the server sent.</param>
    /// <param name="errors">What the system found; only its answer about the name is used.</param>
    /// <param name="roots">The certificate authorities that are trusted, and no other.</param>
    /// <returns><c>true</c> when the server is accepted.</returns>
    public static bool IsIssuedUnder(X509Certificate? certificate, X509Chain? sent, SslPolicyErrors errors, X509Certificate2Collection roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        foreach (var element in sent?.ChainElements ?? Enumerable.Empty<X509ChainElement>())
        {
            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        using var server = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(server);
    }

    /// <summary>The usual pin of a certificate: SHA-256 of its SubjectPublicKeyInfo, as <c>openssl</c> and <c>curl</c> have it.</summary>
    /// <param name="certificate">The certificate.</param>
    /// <returns>The 32 bytes.</returns>
    public static byte[] PublicKeySha256(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return SHA256.HashData(copy.PublicKey.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Reads a pin as a person writes it: hex (also with colons) or base64, with or without <c>sha256/</c> before it.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The 32 bytes, or <c>null</c> when it is no pin.</returns>
    public static byte[]? ParsePin(string? text)
    {
        var pin = text?.Trim() ?? string.Empty;
        pin = pin.StartsWith("sha256/", StringComparison.OrdinalIgnoreCase) ? pin["sha256/".Length..] : pin;
        var hex = pin.Replace(":", string.Empty, StringComparison.Ordinal);
        try
        {
            var bytes = hex.Length == 2 * SHA256.HashSizeInBytes ? Convert.FromHexString(hex) : Convert.FromBase64String(pin);
            return bytes.Length == SHA256.HashSizeInBytes ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
