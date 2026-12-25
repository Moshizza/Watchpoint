using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Portal.Orders;

/// <summary>
/// Activation codes (spec LPT §5): 19 random characters and a check character in Crockford's base32, in four groups. The check finds
/// every wrong character and every two characters that changed places.
/// </summary>
internal static class ActivationCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Length = 20;

    public static string Create()
    {
        var code = new StringBuilder(RandomNumberGenerator.GetString(Alphabet, Length - 1));
        code.Append(Alphabet[Times2(Sum(code.ToString()))]);
        return code.Insert(15, '-').Insert(10, '-').Insert(5, '-').ToString();
    }

    /// <summary>The code without its groups and with the letters that people mix up corrected, or <see langword="null"/> when it is none.</summary>
    public static string? Normalize(string text)
    {
        if (text.Length > 100)
        {
            return null;
        }

        var code = new StringBuilder(Length);
        foreach (var c in text.ToUpperInvariant())
        {
            if (c is not ('-' or ' '))
            {
                code.Append(c switch { 'O' => '0', 'I' or 'L' => '1', _ => c });
            }
        }

        var normal = code.ToString();
        return normal.Length == Length && normal.All(Alphabet.Contains) && Sum(normal) == 0 ? normal : null;
    }

    /// <summary>What the database keeps of a normalized code. It is random and long, so a plain hash is enough.</summary>
    public static byte[] Hash(string normal) => SHA256.HashData(Encoding.ASCII.GetBytes(normal));

    // The characters are elements of GF(32): each position has a different factor (a power of 2), so no single change and no swap
    // leaves the sum as it was.
    private static int Sum(string code) => code.Aggregate(0, (sum, c) => Times2(sum) ^ Alphabet.IndexOf(c, StringComparison.Ordinal));

    private static int Times2(int value) => (value & 16) == 0 ? value << 1 : ((value << 1) ^ 0b100101) & 31;
}
