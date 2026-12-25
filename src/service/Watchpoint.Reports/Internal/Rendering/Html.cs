using System.Text;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>The one place where text goes into a document (HTML or SVG): always encoded, never markup.</summary>
internal static class Html
{
    /// <summary>Encodes text for an element or a quoted attribute; characters that no document may hold are replaced.</summary>
    public static string Encode(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '&':
                    result.Append("&amp;");
                    break;
                case '<':
                    result.Append("&lt;");
                    break;
                case '>':
                    result.Append("&gt;");
                    break;
                case '"':
                    result.Append("&quot;");
                    break;
                case '\'':
                    result.Append("&#39;");
                    break;
                case '\n' or '\t':
                    result.Append(c);
                    break;
                case < ' ' or '\u007f' or (>= '\u0080' and <= '\u009f') or '\ufffe' or '\uffff':
                    result.Append('\ufffd');
                    break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        result.Append(c).Append(text[++i]);
                    }
                    else
                    {
                        result.Append(char.IsSurrogate(c) ? '\ufffd' : c);
                    }

                    break;
            }
        }

        return result.ToString();
    }
}
