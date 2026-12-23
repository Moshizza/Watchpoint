using System.Net;
using System.Text.RegularExpressions;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>Derives the plain-text alternative of an HTML e-mail: block ends become line breaks, tags go, entities decode.</summary>
internal static partial class HtmlText
{
    public static string ToText(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var withoutHead = HeadRegex().Replace(html, string.Empty);
        var links = LinkRegex().Replace(withoutHead, m => m.Groups["text"].Value + " (" + m.Groups["href"].Value + ")");
        var breaks = BlockRegex().Replace(links, "\n");
        var text = WebUtility.HtmlDecode(TagRegex().Replace(breaks, string.Empty));
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
        return string.Join("\n", lines) + "\n";
    }

    [GeneratedRegex("<head>.*?</head>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HeadRegex();

    [GeneratedRegex("<a\\s[^>]*href=\"(?<href>[^\"]*)\"[^>]*>(?<text>.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("</(p|h[1-6]|li|div|tr)>|<br\\s*/?>|<hr\\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();
}
