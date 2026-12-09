using System.Text;

namespace Watchpoint.Integration.Snmp.Mib;

/// <summary>The kinds of MIB tokens.</summary>
internal enum MibTokenKind
{
    /// <summary>An identifier or keyword (letters, digits, hyphens; may contain spaces only in the known two-word keywords).</summary>
    Word,

    /// <summary>A decimal number (possibly negative).</summary>
    Number,

    /// <summary>A quoted string.</summary>
    Text,

    /// <summary>A binary or hexadecimal string (<c>'0A'H</c>, <c>'01'B</c>).</summary>
    BinaryString,

    /// <summary>A symbol: <c>::=</c>, <c>{</c>, <c>}</c>, <c>(</c>, <c>)</c>, <c>[</c>, <c>]</c>, <c>,</c>, <c>;</c>, <c>..</c>, <c>|</c>, <c>.</c>.</summary>
    Symbol,

    /// <summary>The end of the text.</summary>
    End,
}

/// <summary>A MIB token with its line for problem messages.</summary>
internal readonly record struct MibToken(MibTokenKind Kind, string Value, int Line)
{
    public bool Is(string value) => (Kind == MibTokenKind.Word || Kind == MibTokenKind.Symbol) && Value == value;

    public override string ToString() => Kind == MibTokenKind.End ? "end of text" : Value;
}

/// <summary>Splits SMIv1/SMIv2 text into tokens; <c>--</c> comments run to the end of the line or the next <c>--</c>.</summary>
internal static class MibLexer
{
    public static List<MibToken> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<MibToken>(text.Length / 6);
        var line = 1;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n')
            {
                line++;
                i++;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && At(text, i + 1) == '-')
            {
                i = SkipComment(text, i + 2);
            }
            else if (c == '"')
            {
                var start = line;
                var end = text.IndexOf('"', i + 1);
                end = end < 0 ? text.Length : end;
                var value = text[(i + 1)..end];
                line += value.Count(ch => ch == '\n');
                tokens.Add(new MibToken(MibTokenKind.Text, value, start));
                i = Math.Min(end + 1, text.Length);
            }
            else if (c == '\'')
            {
                var end = text.IndexOf('\'', i + 1);
                end = end < 0 ? text.Length : end;
                var suffix = At(text, end + 1);
                tokens.Add(new MibToken(MibTokenKind.BinaryString, text[(i + 1)..end] + "'" + suffix, line));
                i = Math.Min(end + 2, text.Length);
            }
            else if (c == ':' && At(text, i + 1) == ':' && At(text, i + 2) == '=')
            {
                tokens.Add(new MibToken(MibTokenKind.Symbol, "::=", line));
                i += 3;
            }
            else if (c == '.' && At(text, i + 1) == '.')
            {
                tokens.Add(new MibToken(MibTokenKind.Symbol, "..", line));
                i += 2;
            }
            else if (char.IsAsciiDigit(c) || (c == '-' && char.IsAsciiDigit(At(text, i + 1))))
            {
                var start = i++;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    i++;
                }

                tokens.Add(new MibToken(MibTokenKind.Number, text[start..i], line));
            }
            else if (char.IsAsciiLetter(c))
            {
                var start = i++;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'
                    || (text[i] == '-' && At(text, i + 1) != '-' && (char.IsAsciiLetterOrDigit(At(text, i + 1))))))
                {
                    i++;
                }

                tokens.Add(new MibToken(MibTokenKind.Word, text[start..i], line));
            }
            else
            {
                tokens.Add(new MibToken(MibTokenKind.Symbol, c.ToString(), line));
                i++;
            }
        }

        tokens.Add(new MibToken(MibTokenKind.End, string.Empty, line));
        return tokens;
    }

    private static char At(string text, int index) => index < text.Length ? text[index] : '\0';

    private static int SkipComment(string text, int i)
    {
        while (i < text.Length && text[i] != '\n')
        {
            if (text[i] == '-' && At(text, i + 1) == '-')
            {
                return i + 2;
            }

            i++;
        }

        return i;
    }

    /// <summary>Joins tokens back to text (problem messages and DEFVAL).</summary>
    public static string Join(IEnumerable<MibToken> tokens) => new StringBuilder().AppendJoin(' ', tokens.Select(t => t.Value)).ToString();
}
