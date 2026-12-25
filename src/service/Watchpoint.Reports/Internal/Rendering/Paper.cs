using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Text;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;

namespace Watchpoint.Reports.Internal.Rendering;

/// <summary>The style of a printed report: paper, fonts, and what stands at the head and foot of each page.</summary>
internal static partial class Paper
{
    private static readonly Lazy<string> _fonts = new(Fonts);

    public static string Css(ReportData report, Func<LocalizedName, string> fill, ValueFormatter format)
    {
        var page = report.Template.Page;
        var footer = page.Footer is { } own ? fill(own) : format.Time(report.GeneratedAt) + " " + report.TimeZone;
        var (start, end) = format.RightToLeft ? ("right", "left") : ("left", "right");
        return $$"""
            {{_fonts.Value}}
            @page{size:{{(page.Size == PaperSize.Letter ? "letter" : "A4")}} {{(page.Orientation == PageOrientation.Landscape ? "landscape" : "portrait")}};margin:18mm 14mm 16mm;
            @top-{{start}}{content:{{Text(Isolated(report.SiteName))}};{{Box(start)}};}
            @top-{{end}}{content:{{Text(Isolated(report.Template.Name.Resolve(format.Culture)))}};{{Box(end)}};}
            @bottom-{{start}}{content:{{Text(Isolated(footer))}};{{Box(start)}};}
            @bottom-{{end}}{content:counter(page) " / " counter(pages);direction:ltr;{{Box(end)}};}
            }
            svg{max-height:{{(page.Orientation == PageOrientation.Landscape ? 140 : 220)}}mm}
            body{font-family:"Noto Sans","Noto Sans Arabic",sans-serif;font-size:11px}

            """;
    }

    /// <summary>
    /// A text as a CSS string. Everything but letters and digits of ASCII is written as a code point, so that nothing in it can end the string, the
    /// rule or the style element.
    /// </summary>
    internal static string Text(string text)
    {
        var css = new StringBuilder("\"");
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                css.Append(' ');
            }
            else if (rune.IsAscii && Rune.IsLetterOrDigit(rune))
            {
                css.Append((char)rune.Value);
            }
            else
            {
                css.Append('\\').Append(rune.Value.ToString("x6", CultureInfo.InvariantCulture));
            }
        }

        return css.Append('"').ToString();
    }

    /// <summary>In its own direction, whatever the direction of the page.</summary>
    private static string Isolated(string text) => "\u2068" + text + "\u2069";

    private static string Box(string side) =>
        $"text-align:{side};font:9px \"Noto Sans\",\"Noto Sans Arabic\",sans-serif;color:#666";

    private static string Fonts() => FontFile().Replace(HtmlRenderer.Resource("fonts.css"), m =>
    {
        using var stream = typeof(Paper).Assembly.GetManifestResourceStream("Watchpoint.Reports.fonts." + m.Groups[1].Value)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return $"url(data:font/woff2;base64,{Convert.ToBase64String(memory.GetBuffer(), 0, (int)memory.Length)})";
    });

    [GeneratedRegex(@"url\(([a-z0-9-]+\.woff2)\)")]
    private static partial Regex FontFile();
}
