using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Watchpoint.Kernel.Security;

namespace Watchpoint.Integration.Cameras.Rtsp;

/// <summary>Which certificate an <c>rtsps</c> server must have: the same rules as for the HTTPS of the camera (<see cref="ServerCertificate"/>).</summary>
internal static class StreamTrust
{
    /// <summary>The check for a pin, else for an authority, else that of the system.</summary>
    /// <param name="pin">The public key of the camera, if it has one in the settings.</param>
    /// <param name="roots">The authorities of the settings; empty for those of the system.</param>
    public static RemoteCertificateValidationCallback Of(string? pin, X509Certificate2Collection roots)
    {
        if (ServerCertificate.ParsePin(pin) is { } expected)
        {
            return (_, certificate, _, _) => certificate is not null && CryptographicOperations.FixedTimeEquals(ServerCertificate.PublicKeySha256(certificate), expected);
        }

        return roots.Count > 0
            ? (_, certificate, sent, errors) => ServerCertificate.IsIssuedUnder(certificate, sent, errors, roots)
            : (_, _, _, errors) => errors == SslPolicyErrors.None;
    }
}
