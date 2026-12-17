using System.Globalization;
using System.Text;

namespace Watchpoint.Identity.Internal.Directory;

/// <summary>Escaping of untrusted values put into LDAP filters (RFC 4515) and DNs (RFC 4514) — spec IDN §14.</summary>
internal static class LdapEscaping
{
    /// <summary>
    /// Escapes a value for a filter assertion: <c>*</c>, <c>(</c>, <c>)</c>, <c>\</c>, NUL and every other control
    /// character become <c>\XX</c> (hex of the UTF-8 byte), so the value can never close the filter or add a wildcard.
    /// </summary>
    /// <param name="value">The untrusted value.</param>
    /// <returns>The escaped value.</returns>
    public static string EscapeFilterValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var sb = new StringBuilder(value.Length + 8);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b is (byte)'*' or (byte)'(' or (byte)')' or (byte)'\\' or < 0x20 or 0x7f)
            {
                sb.Append('\\').Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
            else if (b < 0x80)
            {
                sb.Append((char)b);
            }
            else
            {
                // Non-ASCII UTF-8 bytes are escaped too: the result is plain ASCII whatever the input.
                sb.Append('\\').Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Escapes an attribute value of a DN (RFC 4514 §2.4): <c>, + " \ &lt; &gt; ;</c> and <c>=</c> are backslash-escaped,
    /// a leading <c>#</c> or space and a trailing space are escaped, NUL and control characters become <c>\XX</c>.
    /// </summary>
    /// <param name="value">The untrusted value.</param>
    /// <returns>The escaped value.</returns>
    public static string EscapeDnValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var sb = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' ||
                (i == 0 && c is '#' or ' ') || (i == value.Length - 1 && c == ' '))
            {
                sb.Append('\\').Append(c);
            }
            else if (c < 0x20 || c == 0x7f)
            {
                sb.Append('\\').Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Normal form of a DN for comparisons (group mappings): RDNs split on unescaped commas, spaces around <c>,</c>,
    /// <c>=</c> and <c>+</c> removed, lower case (attribute types and the values of the usual directory schemas are
    /// case-insensitive).
    /// </summary>
    /// <param name="dn">The DN.</param>
    /// <returns>The normal form.</returns>
    public static string NormalizeDn(string dn) =>
        string.Join(',', SplitRdns(dn).Select(NormalizeRdn)).ToLowerInvariant();

    // Splits a DN on unescaped commas (and semicolons, RFC 2253 legacy).
    private static List<string> SplitRdns(string dn)
    {
        ArgumentNullException.ThrowIfNull(dn);
        var parts = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < dn.Length; i++)
        {
            var c = dn[i];
            if (c == '\\' && i + 1 < dn.Length)
            {
                current.Append(c).Append(dn[++i]);
                continue;
            }

            if (c is ',' or ';')
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        parts.Add(current.ToString());
        return parts;
    }

    private static string NormalizeRdn(string rdn)
    {
        var avas = rdn.Split('+').Select(ava =>
        {
            var eq = ava.IndexOf('=', StringComparison.Ordinal);
            return eq < 0 ? ava.Trim() : ava[..eq].Trim() + "=" + ava[(eq + 1)..].Trim();
        });
        return string.Join('+', avas);
    }

    /// <summary>Whether a DN is syntactically plausible: non-empty RDNs of the form <c>type=value</c>.</summary>
    /// <param name="dn">The DN.</param>
    /// <returns>True when every RDN has a type and a value.</returns>
    public static bool IsValidDn(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn) || dn.Length > 1024)
        {
            return false;
        }

        return SplitRdns(dn).Select(NormalizeRdn).All(rdn =>
        {
            var eq = rdn.IndexOf('=', StringComparison.Ordinal);
            return eq > 0 && eq < rdn.Length - 1;
        });
    }
}
