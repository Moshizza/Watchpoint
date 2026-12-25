using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Portal.SignIn;

/// <summary>Codes of authenticator apps (RFC 6238: SHA-1, 6 digits, 30 seconds, what every app can do).</summary>
internal static class Authenticator
{
    public const int SecretLength = 20;
    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static long StepAt(DateTimeOffset at) => at.ToUnixTimeSeconds() / 30;

    /// <summary>
    /// The step whose code was given: now, or one step earlier or later for a clock that is a little wrong. Steps up to
    /// <paramref name="lastStep"/> were used already and do not count.
    /// </summary>
    public static long? Match(byte[] secret, string? code, DateTimeOffset at, long lastStep)
    {
        if (code is not { Length: 6 })
        {
            return null;
        }

        var given = Encoding.UTF8.GetBytes(code);
        long? match = null;
        for (var step = StepAt(at) - 1; step <= StepAt(at) + 1; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(Code(secret, step))) && step > lastStep)
            {
                match ??= step;
            }
        }

        return match;
    }

    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "RFC 6238 with the algorithm that all authenticator apps support; HMAC-SHA-1 is not broken.")]
    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 0xF)..]) & int.MaxValue;
        return (number % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>The secret as a person types it into an app (RFC 4648 base32; 20 bytes need no padding).</summary>
    public static string Text(byte[] secret)
    {
        var text = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var value in secret)
        {
            buffer = (buffer << 8) | value;
            for (bits += 8; bits >= 5; bits -= 5)
            {
                text.Append(Base32[(buffer >> (bits - 5)) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        return text.ToString();
    }
}
