using System.Text;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications.Internal.Channels.Sms.Modem;

/// <summary>One part of a message as a modem takes it (3GPP TS 27.005).</summary>
/// <param name="Hex">The PDU in hexadecimal digits, with the empty address of the service centre: the SIM knows it.</param>
/// <param name="Length">Its octets without that address, for <c>AT+CMGS</c>.</param>
internal sealed record SmsPdu(string Hex, int Length);

/// <summary>Writes SMS-SUBMIT PDUs (3GPP TS 23.040): GSM-7 (TS 23.038) when the alphabet has every character, else UCS-2; several parts carry a header.</summary>
internal static class PduEncoder
{
    /// <summary>One day: an alarm that comes later helps nobody (TP-VP, relative).</summary>
    private const byte OneDay = 0xA7;

    private const byte Submit = 0x01, RelativeValidity = 0x10, HasHeader = 0x40;

    /// <summary>The code of each character of <see cref="SmsSegments.Extension"/>, in its order.</summary>
    private static ReadOnlySpan<byte> ExtensionCodes => [0x14, 0x28, 0x29, 0x2F, 0x3C, 0x3D, 0x3E, 0x40, 0x65, 0x0A];

    /// <summary>Encodes a message.</summary>
    /// <param name="number">The number, E.164 with <c>+</c>.</param>
    /// <param name="text">The text.</param>
    /// <param name="reference">What the parts of one message have in common.</param>
    /// <returns>The parts in order.</returns>
    public static IReadOnlyList<SmsPdu> Encode(string number, string text, byte reference)
    {
        ArgumentNullException.ThrowIfNull(number);
        var gsm = SmsSegments.IsGsm7(text);
        var parts = SmsSegments.Split(text);
        List<SmsPdu> pdus = [];
        for (var i = 0; i < parts.Count; i++)
        {
            byte[] header = parts.Count == 1 ? [] : [5, 0, 3, reference, (byte)parts.Count, (byte)(i + 1)];
            List<byte> octets = [(byte)(Submit | RelativeValidity | (header.Length > 0 ? HasHeader : 0)), 0];
            Address(octets, number.TrimStart('+'));
            octets.Add(0);
            octets.Add(gsm ? (byte)0 : (byte)8);
            octets.Add(OneDay);
            octets.AddRange(gsm ? Gsm7(header, parts[i]) : Ucs2(header, parts[i]));
            pdus.Add(new SmsPdu("00" + Convert.ToHexString([.. octets]), octets.Count));
        }

        return pdus;
    }

    /// <summary>The destination: its digits in swapped pairs, an odd one filled with F.</summary>
    private static void Address(List<byte> octets, string digits)
    {
        octets.Add((byte)digits.Length);
        octets.Add(0x91); // International, E.164.
        for (var i = 0; i < digits.Length; i += 2)
        {
            octets.Add((byte)((digits[i] - '0') | ((i + 1 < digits.Length ? digits[i + 1] - '0' : 0xF) << 4)));
        }
    }

    private static List<byte> Ucs2(byte[] header, string text)
    {
        var body = Encoding.BigEndianUnicode.GetBytes(text);
        return [(byte)(header.Length + body.Length), .. header, .. body];
    }

    /// <summary>Seven bits a character, without gaps; after a header the text begins at the next multiple of seven bits. The length counts septets.</summary>
    private static List<byte> Gsm7(byte[] header, string text)
    {
        List<byte> septets = [];
        foreach (var c in text)
        {
            var code = SmsSegments.Basic.IndexOf(c, StringComparison.Ordinal);
            if (code < 0)
            {
                septets.Add(0x1B);
                code = ExtensionCodes[SmsSegments.Extension.IndexOf(c, StringComparison.Ordinal)];
            }

            septets.Add((byte)code);
        }

        var first = ((header.Length * 8) + 6) / 7;
        var length = first + septets.Count;
        var octets = new byte[((length * 7) + 7) / 8];
        header.CopyTo(octets, 0);
        for (var i = 0; i < septets.Count; i++)
        {
            var bit = (first + i) * 7;
            var value = septets[i] << (bit % 8);
            octets[bit / 8] |= (byte)value;
            if (value > 0xFF)
            {
                octets[(bit / 8) + 1] |= (byte)(value >> 8);
            }
        }

        return [(byte)length, .. octets];
    }
}
