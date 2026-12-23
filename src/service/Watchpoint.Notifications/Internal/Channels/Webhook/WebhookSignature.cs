using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Notifications.Internal.Channels.Webhook;

/// <summary>
/// The webhook signature (spec NOT §8.2): header <c>X-Watchpoint-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c>, where <c>v1</c> is
/// HMAC-SHA256 with the endpoint's secret over <c>&lt;t&gt;.&lt;body&gt;</c>. Receivers recompute it and reject timestamps older than their
/// tolerance (5 minutes by default) to stop replays.
/// </summary>
internal static class WebhookSignature
{
    public const string Header = "X-Watchpoint-Signature";

    public static string Sign(ReadOnlySpan<byte> secret, string body, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return "t=" + t + ",v1=" + Compute(secret, t, body);
    }

    public static bool Verify(ReadOnlySpan<byte> secret, string body, string? header, DateTimeOffset now, TimeSpan tolerance)
    {
        if (header is null)
        {
            return false;
        }

        string? t = null;
        string? v1 = null;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("t=", StringComparison.Ordinal))
            {
                t = part[2..];
            }
            else if (part.StartsWith("v1=", StringComparison.Ordinal))
            {
                v1 = part[3..];
            }
        }

        if (t is null || v1 is null || !long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || (now - DateTimeOffset.FromUnixTimeSeconds(seconds)).Duration() > tolerance)
        {
            return false;
        }

        byte[] given;
        try
        {
            given = Convert.FromHexString(v1);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(given, Convert.FromHexString(Compute(secret, t, body)));
    }

    private static string Compute(ReadOnlySpan<byte> secret, string t, string body) =>
        Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(t + "." + body))).ToLowerInvariant();
}
