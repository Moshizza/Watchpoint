using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Licensing.Format;

/// <summary>
/// How an installation signs a request to the push relay (spec PSH §3.2). The signature is for this one request: method, path, sender, time and
/// body are in it.
/// </summary>
public static class PushRelaySignature
{
    /// <summary>The header with the sender: the site, or the installation while it registers.</summary>
    public const string SiteHeader = "X-Wp-Site";

    /// <summary>The header with the time, in milliseconds since 1970 (UTC).</summary>
    public const string TimeHeader = "X-Wp-Ts";

    /// <summary>The header with the signature in base64.</summary>
    public const string SignatureHeader = "X-Wp-Sig";

    /// <summary>The bytes that are signed.</summary>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path as it is sent, without a query.</param>
    /// <param name="sender">The value of <see cref="SiteHeader"/>.</param>
    /// <param name="milliseconds">The value of <see cref="TimeHeader"/>.</param>
    /// <param name="body">The body; empty without one.</param>
    /// <returns>The bytes.</returns>
    public static byte[] Content(string method, string path, string sender, long milliseconds, ReadOnlySpan<byte> body) => Encoding.UTF8.GetBytes(string.Create(
        CultureInfo.InvariantCulture, $"watchpoint-push-relay/1\n{method}\n{path}\n{sender}\n{milliseconds}\n{Convert.ToHexStringLower(SHA256.HashData(body))}"));
}
