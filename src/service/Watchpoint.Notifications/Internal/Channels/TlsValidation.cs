using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Kernel.Security;

namespace Watchpoint.Notifications.Internal.Channels;

/// <summary>
/// Server certificate validation of a channel (spec NOT §8): <c>system</c> trusts the OS store; <c>customCa</c> trusts only the given CA
/// (PEM), with the host name still checked (<see cref="ServerCertificate"/>); <c>pin</c> accepts exactly the certificate whose public key hashes (SHA-256, hex) to the pin.
/// </summary>
internal static class TlsValidation
{
    public static RemoteCertificateValidationCallback? Callback(TlsSettings? settings)
    {
        if (settings is null || settings.Mode == "system")
        {
            return null;
        }

        return (_, certificate, sent, errors) => Validate(settings, certificate, errors, sent);
    }

    public static bool Validate(TlsSettings settings, X509Certificate? certificate, SslPolicyErrors errors, X509Chain? sent = null)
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
                if (settings.CaPem is not { } pem)
                {
                    return false;
                }

                var roots = new X509Certificate2Collection();
                roots.ImportFromPem(pem);
                return ServerCertificate.IsIssuedUnder(certificate, sent, errors, roots);
            default:
                return errors == SslPolicyErrors.None;
        }
    }

    /// <summary>The pin of a certificate: SHA-256 of its SubjectPublicKeyInfo, hex.</summary>
    public static string Pin(X509Certificate certificate) => Convert.ToHexString(ServerCertificate.PublicKeySha256(certificate));
}
