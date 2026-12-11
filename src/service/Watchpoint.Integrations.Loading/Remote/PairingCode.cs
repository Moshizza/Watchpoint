using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Integrations.Loading.Remote;

/// <summary>
/// Remote host pairing codes (IHO §8): 10 Crockford base32 characters (50 random bits) and a Crockford mod-37 check character,
/// shown as <c>XXXXX-XXXXX-C</c>. Shared by the node (creates and checks) and the host program (rejects a mistyped code before
/// sending it).
/// </summary>
public static class PairingCode
{
    /// <summary>Number of data characters.</summary>
    public const int DataLength = 10;

    private const string Symbols = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const string CheckSymbols = Symbols + "*~$=U";

    /// <summary>Creates a random code, in its display form.</summary>
    /// <returns>The code, for example <c>7K2QX-M9ARH-~</c>.</returns>
    public static string Generate()
    {
        Span<char> data = stackalloc char[DataLength];
        for (var i = 0; i < DataLength; i++)
        {
            data[i] = Symbols[RandomNumberGenerator.GetInt32(Symbols.Length)];
        }

        var text = new string(data);
        return Display(text + CheckSymbols[Checksum(text)]);
    }

    /// <summary>
    /// Normalises what a person typed: upper case, separators (<c>-</c>, spaces) removed, <c>I</c>/<c>L</c> read as <c>1</c> and
    /// <c>O</c> as <c>0</c> (Crockford), and checks the check character.
    /// </summary>
    /// <param name="input">The typed code.</param>
    /// <param name="normalized">The 11 characters, without separators.</param>
    /// <returns>Whether it is well formed with a matching check character.</returns>
    public static bool TryNormalize(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 32)
        {
            return false;
        }

        var builder = new StringBuilder(DataLength + 1);
        foreach (var raw in input)
        {
            if (raw is '-' or ' ')
            {
                continue;
            }

            var c = char.ToUpperInvariant(raw) switch
            {
                'I' or 'L' => '1',
                'O' => '0',
                var other => other,
            };
            builder.Append(c);
        }

        if (builder.Length != DataLength + 1)
        {
            return false;
        }

        var text = builder.ToString();
        for (var i = 0; i < DataLength; i++)
        {
            if (!Symbols.Contains(text[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (text[DataLength] != CheckSymbols[Checksum(text.AsSpan(0, DataLength))])
        {
            return false;
        }

        normalized = text;
        return true;
    }

    /// <summary>The display form <c>XXXXX-XXXXX-C</c> of a normalised code.</summary>
    /// <param name="normalized">The 11 characters.</param>
    /// <returns>The display form.</returns>
    public static string Display(string normalized)
    {
        ArgumentNullException.ThrowIfNull(normalized);
        return normalized.Length == DataLength + 1
            ? $"{normalized[..5]}-{normalized[5..DataLength]}-{normalized[DataLength]}"
            : normalized;
    }

    /// <summary>SHA-256 of the normalised code (lower-case hex): what the node stores, never the code.</summary>
    /// <param name="normalized">The 11 characters.</param>
    /// <returns>The hash.</returns>
    public static string Hash(string normalized) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(normalized)));

    private static int Checksum(ReadOnlySpan<char> data)
    {
        // The value of the base32 number modulo 37, digit by digit.
        var remainder = 0;
        foreach (var c in data)
        {
            remainder = ((remainder * 32) + Symbols.IndexOf(c, StringComparison.Ordinal)) % 37;
        }

        return remainder;
    }
}
