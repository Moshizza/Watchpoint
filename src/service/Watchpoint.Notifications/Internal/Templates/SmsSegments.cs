namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>The SMS encoding of a text and its segment count (spec NOT §6.2): GSM-7 (160 / 153 per part) or UCS-2 (70 / 67 per part).</summary>
/// <param name="Encoding"><c>gsm7</c> or <c>ucs2</c>.</param>
/// <param name="Units">Septets (GSM-7, extension characters count 2) or UTF-16 code units (UCS-2).</param>
/// <param name="Segments">The number of SMS parts.</param>
internal sealed record SmsSegments(string Encoding, int Units, int Segments)
{
    private const string Basic = "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";
    private const string Extension = "^{}\\[~]|€\f";

    /// <summary>Computes the encoding and segments of a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The result.</returns>
    public static SmsSegments Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var septets = 0;
        foreach (var c in text)
        {
            if (Basic.Contains(c, StringComparison.Ordinal))
            {
                septets++;
            }
            else if (Extension.Contains(c, StringComparison.Ordinal))
            {
                septets += 2;
            }
            else
            {
                var units = text.Length;
                return new SmsSegments("ucs2", units, units <= 70 ? 1 : (units + 66) / 67);
            }
        }

        return new SmsSegments("gsm7", septets, septets <= 160 ? 1 : (septets + 152) / 153);
    }
}
