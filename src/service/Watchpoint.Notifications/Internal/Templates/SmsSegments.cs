namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>The SMS encoding of a text and its segment count (spec NOT §6.2): GSM-7 (160 / 153 per part) or UCS-2 (70 / 67 per part).</summary>
/// <param name="Encoding"><c>gsm7</c> or <c>ucs2</c>.</param>
/// <param name="Units">Septets (GSM-7, extension characters count 2) or UTF-16 code units (UCS-2).</param>
/// <param name="Segments">The number of SMS parts.</param>
internal sealed record SmsSegments(string Encoding, int Units, int Segments)
{
    /// <summary>The GSM 7-bit alphabet by code; 0x1B leads to <see cref="Extension"/>.</summary>
    public const string Basic = "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ\u001BÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

    /// <summary>The characters that take two septets.</summary>
    public const string Extension = "^{}\\[~]|€\f";

    /// <summary>Computes the encoding and segments of a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The result.</returns>
    public static SmsSegments Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var gsm = IsGsm7(text);
        return new SmsSegments(gsm ? "gsm7" : "ucs2", gsm ? text.Sum(Septets) : text.Length, Split(text).Count);
    }

    /// <summary>Whether a text needs no more than the GSM 7-bit alphabet.</summary>
    public static bool IsGsm7(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.All(c => Septets(c) > 0);
    }

    /// <summary>Splits a text into the parts it is sent in; no part begins within a character.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The parts, at least one.</returns>
    public static IReadOnlyList<string> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var gsm = IsGsm7(text);
        if ((gsm ? text.Sum(Septets) : text.Length) <= (gsm ? 160 : 70))
        {
            return [text];
        }

        List<string> parts = [];
        var (start, used, room) = (0, 0, gsm ? 153 : 67);
        for (var i = 0; i < text.Length;)
        {
            var length = !gsm && char.IsSurrogatePair(text, i) ? 2 : 1;
            var units = gsm ? Septets(text[i]) : length;
            if (used + units > room)
            {
                parts.Add(text[start..i]);
                (start, used) = (i, 0);
            }

            used += units;
            i += length;
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>The septets of a character: 0 when the alphabet does not have it.</summary>
    private static int Septets(char c) => c == '\u001B' ? 0 : Basic.Contains(c, StringComparison.Ordinal) ? 1 : Extension.Contains(c, StringComparison.Ordinal) ? 2 : 0;
}
