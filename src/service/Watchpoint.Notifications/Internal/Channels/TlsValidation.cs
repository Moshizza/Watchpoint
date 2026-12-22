using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Watchpoint.Notifications.Internal.Channels;

/// <summary>
/// Server certificate validation of a channel (spec NOT §8): <c>system</c> trusts the OS store; <c>customCa</c> trusts only the given CA
/// (PEM), with the host name still checked; <c>pin</c> accepts exactly the certificate whose public key hashes (SHA-256, hex) to the pin.
/// </summary>
internal static class TlsValidation
{
    public static RemoteCertificateValidationCallback? Callback(TlsSettings? settings)
    {
        if (settings is null || settings.Mode == "system")
        {
            return null;
        }

        return (_, certificate, _, errors) => Validate(settings, certificate as X509Certificate2 ?? (certificate is null ? null : new X509Certificate2(certificate)), errors);
    }

    public static bool Validate(TlsSettings settings, X509Certificate2? certificate, SslPolicyErrors errors)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (certificate is null)
        {
            return false;
        }

        switch (settings.Mode)
        {
            case "pin":
                return settings.PinSha256 is { } pin && string.Equals(Pin(certificate), pin.Replace(":", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            case "customCa":
                if (settings.CaPem is not { } pem || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
                {
                    return false;
                }

                using (var chain = new X509Chain())
                {
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    var authorities = new X509Certificate2Collection();
                    authorities.ImportFromPem(pem);
                    chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
                    return chain.Build(certificate);
                }

            default:
                return errors == SslPolicyErrors.None;
        }
    }

    /// <summary>The pin of a certificate: SHA-256 of its SubjectPublicKeyInfo, hex.</summary>
    public static string Pin(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
    }
}
