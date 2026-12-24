namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>
/// Checks the lengths of a datagram before SharpSnmpLib decodes it. The library reserves the length an element claims, not what the
/// datagram holds: 48 random bytes can make it allocate more than 1 GB, and anyone can send to a UDP port.
/// </summary>
internal static class BerGuard
{
    private const int MaxDepth = 16;
    private const byte Sequence = 0x30;
    private const byte OctetString = 0x04;

    /// <summary>
    /// Whether the datagram is made of whole BER sequences whose elements, at every level, fit in the element around them. This includes
    /// the security parameters of a v3 message (a sequence inside an octet string). The content of an encrypted PDU is checked once
    /// decrypted (<see cref="CheckedPrivacyProvider"/>).
    /// </summary>
    public static bool IsWellFormed(ReadOnlySpan<byte> datagram)
    {
        while (!datagram.IsEmpty)
        {
            if (datagram[0] != Sequence || !TryRead(ref datagram, out _, out var message) || !Fits(message, 1))
            {
                return false;
            }

            // SNMPv3 (RFC 3412 §6): version, header, security parameters, data. The header is a sequence only in v3.
            if (TryRead(ref message, out _, out _) && TryRead(ref message, out var header, out _) && header == Sequence
                && TryRead(ref message, out var security, out var parameters) && security == OctetString && !Fits(parameters, 1))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the data starts with a whole sequence whose elements all fit in it (a decrypted scoped PDU, followed by padding).
    /// </summary>
    public static bool StartsWithWellFormedSequence(ReadOnlySpan<byte> data) =>
        TryRead(ref data, out var tag, out var content) && tag == Sequence && Fits(content, 1);

    private static bool Fits(ReadOnlySpan<byte> elements, int depth)
    {
        while (!elements.IsEmpty)
        {
            if (!TryRead(ref elements, out var tag, out var content))
            {
                return false;
            }

            // Constructed: sequences and the PDUs.
            if ((tag & 0x20) != 0 && (depth == MaxDepth || !Fits(content, depth + 1)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Reads one element: a tag byte, a definite length of at most 4 bytes, and content that is all there.</summary>
    private static bool TryRead(ref ReadOnlySpan<byte> data, out byte tag, out ReadOnlySpan<byte> content)
    {
        tag = 0;
        content = default;
        if (data.Length < 2)
        {
            return false;
        }

        long length = data[1];
        var start = 2;
        if (length >= 0x80)
        {
            var bytes = (int)length & 0x7f;
            if (bytes is 0 or > 4 || data.Length < 2 + bytes)
            {
                return false;
            }

            length = 0;
            foreach (var b in data.Slice(2, bytes))
            {
                length = (length << 8) | b;
            }

            start += bytes;
        }

        if (length > data.Length - start)
        {
            return false;
        }

        tag = data[0];
        content = data.Slice(start, (int)length);
        data = data[(start + (int)length)..];
        return true;
    }
}
