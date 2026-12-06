using System.Globalization;
using System.Text;
using Watchpoint.Integration.Snmp.Mib;

namespace Watchpoint.Integration.Snmp.Profiles;

/// <summary>How a polled value is used.</summary>
internal enum ValueMode
{
    /// <summary>The value is mapped and reported.</summary>
    Value,

    /// <summary>The value only proves contact (updates <c>health.lastContact</c>).</summary>
    ContactOnly,
}

/// <summary>How a counter is turned into a rate.</summary>
internal enum RateKind
{
    None,
    Counter32,
    Counter64,
}

/// <summary>A polled OID and what it becomes: a property, an attribute, or a proof of contact (C-SNMP §4).</summary>
/// <param name="Symbol">The OID as written in the profile.</param>
/// <param name="Oid">The resolved numeric OID (a column for tables, an instance for scalars).</param>
/// <param name="Property">The property path, if any.</param>
/// <param name="Attribute">The device attribute, if any.</param>
/// <param name="Mode">How the value is used.</param>
/// <param name="Map">Explicit raw → property value map.</param>
/// <param name="Rate">Counter rate conversion.</param>
/// <param name="Scale">Multiplier.</param>
/// <param name="Offset">Added after scaling.</param>
/// <param name="Unit">The unit of the converted value, informative.</param>
/// <param name="PercentOf">For tables: another column; the value becomes value / other × 100 (before scale and offset).</param>
/// <param name="Enums">The MIB enumeration of the object, for automatic label mapping.</param>
/// <param name="DisplayHint">The MIB display hint of the object, for octet string formatting.</param>
internal sealed record ValueMapping(
    string Symbol,
    string Oid,
    string? Property,
    string? Attribute,
    ValueMode Mode,
    IReadOnlyDictionary<string, string>? Map,
    RateKind Rate,
    double Scale,
    double Offset,
    string? Unit,
    string? PercentOf,
    IReadOnlyDictionary<long, string>? Enums,
    string? DisplayHint = null);

/// <summary>A scalar mapping: on the agent device, or on a named profile device.</summary>
internal sealed record ScalarMapping(ValueMapping Value, string? Device);

/// <summary>A device declared by a profile and fed by scalars (for example the UPS of an UPS-MIB agent).</summary>
internal sealed record ProfileDevice(string NativeId, string Type, ProfileTemplate Name);

/// <summary>One typed varbind of a SET command.</summary>
internal sealed record SetTemplate(ProfileTemplate Oid, SnmpValueType Type, string Value);

/// <summary>A table: one device per row.</summary>
internal sealed record TableMapping(
    string Id,
    string IndexOid,
    ProfileTemplate NativeId,
    string Type,
    ProfileTemplate Name,
    ProfileFilter? Include,
    IReadOnlyList<ValueMapping> Columns,
    IReadOnlyDictionary<string, IReadOnlyList<SetTemplate>> Commands)
{
    /// <summary>Gets every column OID the table needs: mapped columns, <c>percentOf</c> columns, name, id and filter references.</summary>
    public IReadOnlyList<string> WalkColumns { get; init; } = [];
}

/// <summary>A notification mapped to a device event.</summary>
/// <param name="Notification">The notification OID.</param>
/// <param name="Symbol">The notification as written.</param>
/// <param name="Device">The device native id template over varbinds; <see langword="null"/> for the agent device.</param>
/// <param name="Event">The event path.</param>
/// <param name="Payload">Event payload field → varbind OID (prefix).</param>
internal sealed record TrapMapping(string Notification, string Symbol, ProfileTemplate? Device, string Event, IReadOnlyDictionary<string, string> Payload);

/// <summary>A device profile (C-SNMP §4).</summary>
internal sealed record DeviceProfile(
    string Id,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyList<string> Requires,
    IReadOnlyList<ProfileDevice> Devices,
    IReadOnlyList<ScalarMapping> Scalars,
    IReadOnlyList<TableMapping> Tables,
    IReadOnlyList<TrapMapping> Traps,
    bool BuiltIn)
{
    public string DisplayName => Name.TryGetValue("en", out var en) ? en : Id;
}

/// <summary>A template with literal text, <c>{index}</c> and <c>{MODULE::name[.suffix]}</c> references, resolved to OIDs.</summary>
internal sealed class ProfileTemplate
{
    private readonly IReadOnlyList<(string? Literal, string? Oid)> _parts;

    private ProfileTemplate(string text, IReadOnlyList<(string? Literal, string? Oid)> parts)
    {
        Text = text;
        _parts = parts;
    }

    /// <summary>The marker of the <c>{index}</c> reference in <see cref="References"/>.</summary>
    public const string IndexReference = "index";

    public string Text { get; }

    /// <summary>Gets the OIDs the template references (and <see cref="IndexReference"/>).</summary>
    public IEnumerable<string> References => _parts.Where(p => p.Oid is not null).Select(p => p.Oid!);

    /// <summary>Parses a template; references resolve through <paramref name="resolve"/>, which returns null and an error message when it fails.</summary>
    public static ProfileTemplate? Parse(string text, Func<string, string?> resolve, out string? error)
    {
        error = null;
        var parts = new List<(string?, string?)>();
        var literal = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '}')
            {
                error = "unbalanced '}'";
                return null;
            }

            if (text[i] != '{')
            {
                literal.Append(text[i]);
                continue;
            }

            var end = text.IndexOf('}', i);
            if (end < 0)
            {
                error = "unbalanced '{'";
                return null;
            }

            if (literal.Length > 0)
            {
                parts.Add((literal.ToString(), null));
                literal.Clear();
            }

            var reference = text[(i + 1)..end].Trim();
            if (reference == IndexReference)
            {
                parts.Add((null, IndexReference));
            }
            else if (resolve(reference) is { } oid)
            {
                parts.Add((null, oid));
            }
            else
            {
                error = $"cannot resolve {reference}";
                return null;
            }

            i = end;
        }

        if (literal.Length > 0)
        {
            parts.Add((literal.ToString(), null));
        }

        return new ProfileTemplate(text, parts);
    }

    /// <summary>Renders the template; returns null when a reference has no value.</summary>
    public string? Render(Func<string, string?> value)
    {
        var builder = new StringBuilder();
        foreach (var (literal, oid) in _parts)
        {
            if (literal is not null)
            {
                builder.Append(literal);
            }
            else if (value(oid!) is { } text)
            {
                builder.Append(text);
            }
            else
            {
                return null;
            }
        }

        return builder.ToString();
    }

    public override string ToString() => Text;
}

/// <summary>
/// A table row filter: <c>==</c>, <c>!=</c>, <c>in [..]</c>, <c>&amp;&amp;</c>, <c>||</c> and parentheses over column values; literals are
/// numbers, quoted strings or bare words (enumeration labels).
/// </summary>
internal abstract class ProfileFilter
{
    /// <summary>Gets the column OIDs the filter reads.</summary>
    public abstract IEnumerable<string> References { get; }

    /// <summary>Evaluates the filter over a row; <paramref name="value"/> gives a column's raw and label values.</summary>
    public abstract bool Evaluate(Func<string, (string? Raw, string? Label)> value);

    /// <summary>Parses a filter; references resolve through <paramref name="resolve"/>.</summary>
    public static ProfileFilter? Parse(string text, Func<string, string?> resolve, out string? error)
    {
        try
        {
            var parser = new Parser(Tokenize(text), resolve);
            var filter = parser.Or();
            if (!parser.AtEnd)
            {
                throw new FormatException($"unexpected '{parser.Current}'");
            }

            error = null;
            return filter;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '(' or ')' or '[' or ']' or ',')
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (i + 1 < text.Length && (text.AsSpan(i, 2) is "==" or "!=" or "&&" or "||"))
            {
                tokens.Add(text.Substring(i, 2));
                i += 2;
            }
            else if (c == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0)
                {
                    throw new FormatException("unterminated string");
                }

                tokens.Add(text[i..(end + 1)]);
                i = end + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or '[' or ']' or ',' or '"' or '=' or '!' or '&' or '|'))
                {
                    i++;
                }

                if (i == start)
                {
                    throw new FormatException($"unexpected '{c}'");
                }

                tokens.Add(text[start..i]);
            }
        }

        return tokens;
    }

    /// <summary>Compares a value with a literal: numerically when both are numbers, else as text; labels match enumeration labels.</summary>
    private static bool Matches((string? Raw, string? Label) value, string literal)
    {
        if (value.Raw is null)
        {
            return false;
        }

        if (decimal.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && decimal.TryParse(value.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw))
        {
            return number == raw;
        }

        return string.Equals(value.Raw, literal, StringComparison.Ordinal) || string.Equals(value.Label, literal, StringComparison.Ordinal);
    }

    private sealed class Parser(List<string> tokens, Func<string, string?> resolve)
    {
        private int _pos;

        public bool AtEnd => _pos >= tokens.Count;

        public string Current => AtEnd ? "end" : tokens[_pos];

        public ProfileFilter Or()
        {
            var items = new List<ProfileFilter> { And() };
            while (Accept("||"))
            {
                items.Add(And());
            }

            return items.Count == 1 ? items[0] : new Combined(items, any: true);
        }

        private ProfileFilter And()
        {
            var items = new List<ProfileFilter> { Primary() };
            while (Accept("&&"))
            {
                items.Add(Primary());
            }

            return items.Count == 1 ? items[0] : new Combined(items, any: false);
        }

        private ProfileFilter Primary()
        {
            if (Accept("("))
            {
                var inner = Or();
                Expect(")");
                return inner;
            }

            var symbol = Next();
            var oid = resolve(symbol) ?? throw new FormatException($"cannot resolve {symbol}");
            if (Accept("in"))
            {
                Expect("[");
                var literals = new List<string>();
                while (!Accept("]"))
                {
                    literals.Add(Literal());
                    if (!Current.Equals("]", StringComparison.Ordinal))
                    {
                        Expect(",");
                    }
                }

                return new In(oid, literals);
            }

            if (Accept("=="))
            {
                return new Compare(oid, equal: true, Literal());
            }

            if (Accept("!="))
            {
                return new Compare(oid, equal: false, Literal());
            }

            throw new FormatException($"expected ==, != or in after {symbol}");
        }

        private string Literal()
        {
            var token = Next();
            if (token is "(" or ")" or "[" or "]" or "," or "==" or "!=" or "&&" or "||")
            {
                throw new FormatException($"expected a value but found '{token}'");
            }

            return token.Length >= 2 && token[0] == '"' ? token[1..^1] : token;
        }

        private string Next() => AtEnd ? throw new FormatException("unexpected end") : tokens[_pos++];

        private bool Accept(string token)
        {
            if (!AtEnd && tokens[_pos] == token)
            {
                _pos++;
                return true;
            }

            return false;
        }

        private void Expect(string token)
        {
            if (!Accept(token))
            {
                throw new FormatException($"expected '{token}' but found '{Current}'");
            }
        }
    }

    private sealed class Combined(List<ProfileFilter> items, bool any) : ProfileFilter
    {
        public override IEnumerable<string> References => items.SelectMany(i => i.References);

        public override bool Evaluate(Func<string, (string? Raw, string? Label)> value) =>
            any ? items.Any(i => i.Evaluate(value)) : items.All(i => i.Evaluate(value));
    }

    private sealed class Compare(string oid, bool equal, string literal) : ProfileFilter
    {
        public override IEnumerable<string> References => [oid];

        public override bool Evaluate(Func<string, (string? Raw, string? Label)> value)
        {
            var v = value(oid);
            return v.Raw is not null && Matches(v, literal) == equal;
        }
    }

    private sealed class In(string oid, List<string> literals) : ProfileFilter
    {
        public override IEnumerable<string> References => [oid];

        public override bool Evaluate(Func<string, (string? Raw, string? Label)> value)
        {
            var v = value(oid);
            return literals.Any(l => Matches(v, l));
        }
    }
}

/// <summary>Helpers shared by profile code.</summary>
internal static class ProfileOids
{
    /// <summary>Resolves a profile OID through the repository: <c>MODULE::name[.suffix]</c> or numeric.</summary>
    public static string? Resolve(MibRepository mibs, string symbol) => mibs.TryResolve(symbol, out var oid) ? oid : null;
}
