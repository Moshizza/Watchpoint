using System.Globalization;
using System.Text;

namespace Watchpoint.Integration.Snmp;

/// <summary>The SMI type of a varbind value, including the v2 exception values.</summary>
internal enum SnmpValueType
{
    Integer32,
    OctetString,
    ObjectIdentifier,
    IpAddress,
    Counter32,
    Gauge32,
    TimeTicks,
    Counter64,
    Opaque,
    Null,
    NoSuchObject,
    NoSuchInstance,
    EndOfMibView,
}

/// <summary>A decoded varbind value: its type, its text form, its number when numeric, and its raw octets for strings.</summary>
internal sealed record SnmpValue(SnmpValueType Type, string Text, decimal? Number, byte[]? Octets = null)
{
    public bool IsException => Type is SnmpValueType.NoSuchObject or SnmpValueType.NoSuchInstance or SnmpValueType.EndOfMibView;

    public static SnmpValue Int(long value, SnmpValueType type = SnmpValueType.Integer32) =>
        new(type, value.ToString(CultureInfo.InvariantCulture), value);

    public static SnmpValue Unsigned(ulong value, SnmpValueType type) => new(type, value.ToString(CultureInfo.InvariantCulture), value);

    public static SnmpValue Exception(SnmpValueType type) => new(type, type.ToString(), null);

    public static SnmpValue Oid(string oid) => new(SnmpValueType.ObjectIdentifier, oid, null);

    public static SnmpValue Ip(string address) => new(SnmpValueType.IpAddress, address, null);

    public static SnmpValue FromOctets(byte[] octets) => new(SnmpValueType.OctetString, Display(octets), null, octets);

    public static SnmpValue String(string text) => FromOctets(Encoding.UTF8.GetBytes(text));

    /// <summary>Gets the octets as UTF-8 text when they are printable, otherwise as colon-separated hexadecimal.</summary>
    public static string Display(byte[] octets)
    {
        var length = octets.Length;
        while (length > 0 && octets[length - 1] == 0)
        {
            length--;
        }

        try
        {
            var text = new UTF8Encoding(false, true).GetString(octets, 0, length);
            if (text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t'))
            {
                return text;
            }
        }
        catch (DecoderFallbackException)
        {
        }

        return Convert.ToHexString(octets).Chunk(2).Aggregate(new StringBuilder(), (b, pair) => (b.Length > 0 ? b.Append(':') : b).Append(pair)).ToString();
    }

    public override string ToString() => Text;
}

/// <summary>An OID and its value.</summary>
internal sealed record SnmpVarbind(string Oid, SnmpValue Value);
