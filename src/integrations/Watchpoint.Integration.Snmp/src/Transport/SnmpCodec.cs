using System.Globalization;
using System.Net;
using Lextm.SharpSnmpLib;

namespace Watchpoint.Integration.Snmp.Transport;

/// <summary>Converts between SharpSnmpLib data and <see cref="SnmpValue"/>.</summary>
internal static class SnmpCodec
{
    /// <summary>Decodes a library value.</summary>
    public static SnmpValue Decode(ISnmpData data) => data switch
    {
        Integer32 i => SnmpValue.Int(i.ToInt32()),
        Counter32 c => SnmpValue.Unsigned(c.ToUInt32(), SnmpValueType.Counter32),
        Gauge32 g => SnmpValue.Unsigned(g.ToUInt32(), SnmpValueType.Gauge32),
        TimeTicks t => SnmpValue.Unsigned(t.ToUInt32(), SnmpValueType.TimeTicks),
        Counter64 c => SnmpValue.Unsigned(c.ToUInt64(), SnmpValueType.Counter64),
        OctetString s => SnmpValue.FromOctets(s.GetRaw()),
        ObjectIdentifier o => SnmpValue.Oid(Oid(o)),
        IP ip => SnmpValue.Ip(ip.ToString()),
        Opaque o => new SnmpValue(SnmpValueType.Opaque, Convert.ToHexString(o.GetRaw()), null, o.GetRaw()),
        NoSuchObject => SnmpValue.Exception(SnmpValueType.NoSuchObject),
        NoSuchInstance => SnmpValue.Exception(SnmpValueType.NoSuchInstance),
        EndOfMibView => SnmpValue.Exception(SnmpValueType.EndOfMibView),
        _ => new SnmpValue(SnmpValueType.Null, string.Empty, null),
    };

    /// <summary>Encodes a value for a SET (or for the test agent).</summary>
    public static ISnmpData Encode(SnmpValue value) => value.Type switch
    {
        SnmpValueType.Integer32 => new Integer32((int)(value.Number ?? 0)),
        SnmpValueType.Counter32 => new Counter32((uint)(value.Number ?? 0)),
        SnmpValueType.Gauge32 => new Gauge32((uint)(value.Number ?? 0)),
        SnmpValueType.TimeTicks => new TimeTicks((uint)(value.Number ?? 0)),
        SnmpValueType.Counter64 => new Counter64((ulong)(value.Number ?? 0)),
        SnmpValueType.OctetString => new OctetString(value.Octets ?? []),
        SnmpValueType.ObjectIdentifier => new ObjectIdentifier(value.Text),
        SnmpValueType.IpAddress => new IP(IPAddress.Parse(value.Text).GetAddressBytes()),
        SnmpValueType.NoSuchObject => new NoSuchObject(),
        SnmpValueType.NoSuchInstance => new NoSuchInstance(),
        SnmpValueType.EndOfMibView => new EndOfMibView(),
        _ => new Null(),
    };

    /// <summary>Parses the text of a typed SET value (C-SNMP §6.4); <see langword="null"/> when the text does not fit the type.</summary>
    public static SnmpValue? Parse(SnmpValueType type, string text)
    {
        var invariant = CultureInfo.InvariantCulture;
        return type switch
        {
            SnmpValueType.Integer32 when int.TryParse(text, NumberStyles.Integer, invariant, out var i) => SnmpValue.Int(i),
            SnmpValueType.Gauge32 or SnmpValueType.TimeTicks or SnmpValueType.Counter32 when uint.TryParse(text, NumberStyles.Integer, invariant, out var u) =>
                SnmpValue.Unsigned(u, type),
            SnmpValueType.OctetString => SnmpValue.String(text),
            SnmpValueType.IpAddress when IPAddress.TryParse(text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork =>
                SnmpValue.Ip(ip.ToString()),
            SnmpValueType.ObjectIdentifier when IsOid(text) => SnmpValue.Oid(text.TrimStart('.')),
            _ => null,
        };
    }

    public static string Oid(ObjectIdentifier oid) => oid.ToString().TrimStart('.');

    public static Variable Variable(SnmpVarbind varbind) => new(new ObjectIdentifier(varbind.Oid), Encode(varbind.Value));

    public static Variable Variable(string oid) => new(new ObjectIdentifier(oid));

    public static SnmpVarbind Varbind(Variable variable) => new(Oid(variable.Id), Decode(variable.Data));

    private static bool IsOid(string text)
    {
        var parts = text.TrimStart('.').Split('.');
        return parts.Length >= 2 && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit));
    }
}
