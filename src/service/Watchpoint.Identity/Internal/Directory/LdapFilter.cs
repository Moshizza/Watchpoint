using System.Formats.Asn1;
using System.Globalization;
using System.Text;

namespace Watchpoint.Identity.Internal.Directory;

/// <summary>
/// An LDAP search filter parsed from its string form (RFC 4515) and encoded as the BER <c>Filter</c> of RFC 4511 §4.5.1.
/// Values arrive already escaped (<see cref="LdapEscaping.EscapeFilterValue"/>); the parser decodes <c>\XX</c>.
/// </summary>
internal abstract record LdapFilter
{
    private const int MaxLength = 4096;
    private const int MaxDepth = 32;

    internal sealed record And(IReadOnlyList<LdapFilter> Filters) : LdapFilter;

    internal sealed record Or(IReadOnlyList<LdapFilter> Filters) : LdapFilter;

    internal sealed record Not(LdapFilter Filter) : LdapFilter;

    internal sealed record Compare(int Tag /* 3 equality, 5 ge, 6 le, 8 approx */, string Attribute, byte[] Value) : LdapFilter;

    internal sealed record Present(string Attribute) : LdapFilter;

    internal sealed record Substrings(string Attribute, byte[]? Initial, IReadOnlyList<byte[]> Any, byte[]? Final) : LdapFilter;

    internal sealed record Extensible(string? MatchingRule, string? Attribute, byte[] Value, bool DnAttributes) : LdapFilter;

    /// <summary>Parses a filter.</summary>
    /// <param name="text">The filter, with its outer parentheses.</param>
    /// <param name="filter">The parsed filter.</param>
    /// <returns>True when the filter is valid.</returns>
    public static bool TryParse(string? text, out LdapFilter filter)
    {
        filter = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        var pos = 0;
        try
        {
            filter = ParseFilter(text, ref pos, 0);
            return pos == text.Length;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Parses a filter or throws <see cref="FormatException"/>.</summary>
    /// <param name="text">The filter.</param>
    /// <returns>The filter.</returns>
    public static LdapFilter Parse(string text) =>
        TryParse(text, out var filter) ? filter : throw new FormatException("Invalid LDAP filter.");

    /// <summary>Writes the BER encoding.</summary>
    /// <param name="writer">The writer.</param>
    public void Encode(AsnWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (this)
        {
            case And and:
                EncodeSet(writer, 0, and.Filters);
                break;
            case Or or:
                EncodeSet(writer, 1, or.Filters);
                break;
            case Not not:
                using (writer.PushSequence(Context(2)))
                {
                    not.Filter.Encode(writer);
                }

                break;
            case Compare compare:
                using (writer.PushSequence(Context(compare.Tag)))
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(compare.Attribute));
                    writer.WriteOctetString(compare.Value);
                }

                break;
            case Present present:
                writer.WriteOctetString(Encoding.UTF8.GetBytes(present.Attribute), Context(7, constructed: false));
                break;
            case Substrings sub:
                using (writer.PushSequence(Context(4)))
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(sub.Attribute));
                    using (writer.PushSequence())
                    {
                        if (sub.Initial is not null)
                        {
                            writer.WriteOctetString(sub.Initial, Context(0, constructed: false));
                        }

                        foreach (var any in sub.Any)
                        {
                            writer.WriteOctetString(any, Context(1, constructed: false));
                        }

                        if (sub.Final is not null)
                        {
                            writer.WriteOctetString(sub.Final, Context(2, constructed: false));
                        }
                    }
                }

                break;
            case Extensible ext:
                using (writer.PushSequence(Context(9)))
                {
                    if (ext.MatchingRule is not null)
                    {
                        writer.WriteOctetString(Encoding.UTF8.GetBytes(ext.MatchingRule), Context(1, constructed: false));
                    }

                    if (ext.Attribute is not null)
                    {
                        writer.WriteOctetString(Encoding.UTF8.GetBytes(ext.Attribute), Context(2, constructed: false));
                    }

                    writer.WriteOctetString(ext.Value, Context(3, constructed: false));
                    if (ext.DnAttributes)
                    {
                        writer.WriteBoolean(true, Context(4, constructed: false));
                    }
                }

                break;
            default:
                throw new InvalidOperationException("Unknown filter node.");
        }
    }

    private static void EncodeSet(AsnWriter writer, int tag, IReadOnlyList<LdapFilter> filters)
    {
        using (writer.PushSequence(Context(tag)))
        {
            foreach (var f in filters)
            {
                f.Encode(writer);
            }
        }
    }

    private static Asn1Tag Context(int tag, bool constructed = true) => new(TagClass.ContextSpecific, tag, constructed);

    private static LdapFilter ParseFilter(string s, ref int pos, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new FormatException("Filter too deep.");
        }

        Expect(s, ref pos, '(');
        if (pos >= s.Length)
        {
            throw new FormatException("Truncated filter.");
        }

        LdapFilter result;
        switch (s[pos])
        {
            case '&':
                pos++;
                result = new And(ParseList(s, ref pos, depth));
                break;
            case '|':
                pos++;
                result = new Or(ParseList(s, ref pos, depth));
                break;
            case '!':
                pos++;
                result = new Not(ParseFilter(s, ref pos, depth + 1));
                break;
            default:
                result = ParseItem(s, ref pos);
                break;
        }

        Expect(s, ref pos, ')');
        return result;
    }

    private static List<LdapFilter> ParseList(string s, ref int pos, int depth)
    {
        var list = new List<LdapFilter>();
        while (pos < s.Length && s[pos] == '(')
        {
            list.Add(ParseFilter(s, ref pos, depth + 1));
        }

        if (list.Count == 0)
        {
            throw new FormatException("Empty filter list.");
        }

        return list;
    }

    private static LdapFilter ParseItem(string s, ref int pos)
    {
        // The item runs to the next unescaped ')': values cannot hold a raw parenthesis (RFC 4515).
        var end = pos;
        while (end < s.Length && s[end] != ')')
        {
            if (s[end] == '(')
            {
                throw new FormatException("Unescaped parenthesis in a value.");
            }

            end++;
        }

        var item = s[pos..end];
        pos = end;

        var eq = item.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0)
        {
            throw new FormatException("Missing '='.");
        }

        var left = item[..eq];
        var right = item[(eq + 1)..];

        if (left.EndsWith(':'))
        {
            return ParseExtensible(left[..^1], right);
        }

        if (left.EndsWith('~') || left.EndsWith('>') || left.EndsWith('<'))
        {
            var attr = CheckAttribute(left[..^1]);
            var tag = left[^1] switch { '>' => 5, '<' => 6, _ => 8 };
            return new Compare(tag, attr, Unescape(right));
        }

        var attribute = CheckAttribute(left);
        if (right == "*")
        {
            return new Present(attribute);
        }

        if (!right.Contains('*', StringComparison.Ordinal))
        {
            return new Compare(3, attribute, Unescape(right));
        }

        var pieces = right.Split('*');
        var initial = pieces[0].Length > 0 ? Unescape(pieces[0]) : null;
        var final = pieces[^1].Length > 0 ? Unescape(pieces[^1]) : null;
        var any = pieces[1..^1].Select(p => p.Length > 0 ? Unescape(p) : throw new FormatException("Empty substring.")).ToList();
        return new Substrings(attribute, initial, any, final);
    }

    private static Extensible ParseExtensible(string left, string value)
    {
        // attr[:dn][:rule] or [:dn]:rule (the trailing ':' of ':=' is already removed)
        var parts = left.Split(':');
        string? attribute = parts[0].Length > 0 ? CheckAttribute(parts[0]) : null;
        var dn = false;
        string? rule = null;
        foreach (var part in parts.Skip(1))
        {
            if (part.Equals("dn", StringComparison.OrdinalIgnoreCase) && !dn && rule is null)
            {
                dn = true;
            }
            else if (rule is null && IsOid(part))
            {
                rule = part;
            }
            else
            {
                throw new FormatException("Invalid extensible match.");
            }
        }

        if (attribute is null && rule is null)
        {
            throw new FormatException("Extensible match needs a type or a rule.");
        }

        return new Extensible(rule, attribute, Unescape(value), dn);
    }

    private static string CheckAttribute(string attribute)
    {
        // attributedescription: a descriptor (letters, digits, hyphens) or a numeric OID, with options (;lang-en).
        if (attribute.Length == 0 || attribute.Length > 128 ||
            !attribute.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or ';'))
        {
            throw new FormatException("Invalid attribute description.");
        }

        return attribute;
    }

    private static bool IsOid(string text) =>
        text.Length is > 0 and <= 128 && (text.All(c => char.IsAsciiDigit(c) || c == '.') || text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    private static byte[] Unescape(string value)
    {
        var bytes = new List<byte>(value.Length);
        Span<byte> utf8 = stackalloc byte[4];
        var i = 0;
        while (i < value.Length)
        {
            var c = value[i];
            if (c == '\\')
            {
                if (i + 2 >= value.Length ||
                    !byte.TryParse(value.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
                {
                    throw new FormatException("Invalid escape.");
                }

                bytes.Add(b);
                i += 3;
                continue;
            }

            if (c is '*' or '(' or ')' or '\0' || Rune.DecodeFromUtf16(value.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                throw new FormatException("Unescaped special or invalid character.");
            }

            var written = rune.EncodeToUtf8(utf8);
            for (var k = 0; k < written; k++)
            {
                bytes.Add(utf8[k]);
            }

            i += consumed;
        }

        return [.. bytes];
    }

    private static void Expect(string s, ref int pos, char c)
    {
        if (pos >= s.Length || s[pos] != c)
        {
            throw new FormatException($"Expected '{c}'.");
        }

        pos++;
    }
}
