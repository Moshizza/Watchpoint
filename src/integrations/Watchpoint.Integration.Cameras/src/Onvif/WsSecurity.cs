using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Watchpoint.Integration.Cameras.Auth;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>The WS-Security header with a UsernameToken: the password as a digest (OASIS UsernameToken Profile 1.0, ONVIF Core).</summary>
internal static class WsSecurity
{
    private const string Base = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-";
    private static readonly XNamespace _wsse = Base + "wssecurity-secext-1.0.xsd";
    private static readonly XNamespace _wsu = Base + "wssecurity-utility-1.0.xsd";

    /// <summary>The header.</summary>
    /// <param name="credentials">The user and the password.</param>
    /// <param name="cameraTime">The time by the clock of the camera: it refuses a token that is old by its own clock.</param>
    public static XElement Header(CameraCredentials credentials, DateTimeOffset cameraTime)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var created = cameraTime.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        return new XElement(_wsse + "Security",
            new XElement(_wsse + "UsernameToken",
                new XElement(_wsse + "Username", credentials.User),
                new XElement(_wsse + "Password", new XAttribute("Type", Base + "username-token-profile-1.0#PasswordDigest"), Digest(nonce, created, credentials.Password)),
                new XElement(_wsse + "Nonce", new XAttribute("EncodingType", Base + "soap-message-security-1.0#Base64Binary"), Convert.ToBase64String(nonce)),
                new XElement(_wsu + "Created", created)));
    }

    /// <summary>Base64(SHA-1(nonce + created + password)).</summary>
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "The UsernameToken profile that ONVIF asks for knows SHA-1 only.")]
    internal static string Digest(ReadOnlySpan<byte> nonce, string created, string password) =>
        Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created), .. Encoding.UTF8.GetBytes(password)]));
}
