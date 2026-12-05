using System.Globalization;
using System.Text.RegularExpressions;

namespace Watchpoint.ArchitectureTests;

/// <summary>
/// Markdown helpers for ARCH-9…ARCH-11 (TST §6, T0.17): locating a spec section by heading text and expanding the
/// slash-abbreviated code lists used throughout <c>Architecture/specs/*.md</c> (e.g. <c>`a.b.c` / `d.c`</c>).
/// </summary>
internal static partial class SpecText
{
    /// <summary>Returns the text of the first <c>## N. &lt;heading containing <paramref name="titleContains"/>&gt;</c> section, or <c>""</c> if there is none.</summary>
    public static string Section(string specText, string titleContains)
    {
        var headings = Heading().Matches(specText).Select(m => m).ToList();
        for (var i = 0; i < headings.Count; i++)
        {
            if (!headings[i].Groups["title"].Value.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var start = headings[i].Index + headings[i].Length;
            var end = i + 1 < headings.Count ? headings[i + 1].Index : specText.Length;
            return specText[start..end];
        }

        return string.Empty;
    }

    /// <summary>
    /// Expands every backtick-code chain of a section's text (<c>`a.b.c` / `d.c` / `e`</c> → <c>a.b.c</c>, <c>a.d.c</c>,
    /// <c>a.b.e</c>) into the set of fully-qualified codes it documents. A chain member with fewer dot-segments than the
    /// chain's head replaces that many of the head's trailing segments; codes not matching the id shape are ignored.
    /// </summary>
    public static IReadOnlySet<string> ExpandCodes(string sectionText)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match chain in CodeChain().Matches(sectionText))
        {
            var head = chain.Groups["head"].Value;
            var headSegments = head.Split('.');
            if (IsCodeShaped(head))
            {
                codes.Add(head);
            }

            foreach (Capture alt in chain.Groups["alt"].Captures)
            {
                var altSegments = alt.Value.Split('.');
                var keep = Math.Max(0, headSegments.Length - altSegments.Length);
                var expanded = keep == 0 ? alt.Value : string.Join('.', headSegments.Take(keep)) + "." + alt.Value;
                if (IsCodeShaped(expanded))
                {
                    codes.Add(expanded);
                }
            }
        }

        return codes;
    }

    /// <summary>Returns the module's own LoggerMessage event id range declared in its spec (e.g. <c>event ids 1500–1599</c>), or <c>null</c>.</summary>
    public static (int Min, int Max)? EventIdRange(string specText)
    {
        var match = RangeDeclaration().Match(specText);
        return match.Success
            ? (int.Parse(match.Groups["min"].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups["max"].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>
    /// Returns the event ids listed in the first column of an observability <c>| EventId | ... |</c> table: a single id
    /// (<c>1502</c>), optionally annotated (<c>1820 (T1.16)</c>), or a range (<c>1821–1826 (T1.16)</c>, every id in it).
    /// </summary>
    public static IReadOnlySet<int> ObservabilityEventIds(string sectionText)
    {
        var ids = new HashSet<int>();
        foreach (Match m in TableEventIdRow().Matches(sectionText))
        {
            var min = int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture);
            var max = m.Groups["max"].Success ? int.Parse(m.Groups["max"].Value, CultureInfo.InvariantCulture) : min;
            for (var id = min; id <= max; id++)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Returns the permission codes of RGT §4.1 (backtick tokens shaped like <see cref="Kernel.Ids.PermissionCode.Pattern"/>),
    /// split into exact codes and the prefixes of a <c>family.*</c> entry (without the trailing <c>.*</c>).
    /// </summary>
    public static (IReadOnlySet<string> Exact, IReadOnlySet<string> Prefixes) PermissionCodes(string sectionText)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PermissionToken().Matches(sectionText))
        {
            var token = m.Groups["code"].Value;
            if (token.EndsWith(".*", StringComparison.Ordinal))
            {
                prefixes.Add(token[..^2]);
            }
            else
            {
                exact.Add(token);
            }
        }

        return (exact, prefixes);
    }

    private static bool IsCodeShaped(string code) => ErrorCodeShape().IsMatch(code);

    [GeneratedRegex(@"`(?<code>[a-z][a-zA-Z0-9]*(\.([a-z][a-zA-Z0-9]*|\*)){1,5})`")]
    private static partial Regex PermissionToken();

    [GeneratedRegex(@"^##\s+(?<title>[^\n]+)\n", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"`(?<head>[a-zA-Z][a-zA-Z0-9_.]*)`(?:\s*/\s*`(?<alt>[a-zA-Z][a-zA-Z0-9_.]*)`)*")]
    private static partial Regex CodeChain();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,4}$")]
    private static partial Regex ErrorCodeShape();

    [GeneratedRegex(@"[Ee]vent ids:?\s*(?<min>\d+)\s*[–-]\s*(?<max>\d+)")]
    private static partial Regex RangeDeclaration();

    [GeneratedRegex(@"^\|\s*(?<min>\d+)(?:\s*[–-]\s*(?<max>\d+))?(?:\s*\([^)|]*\))?\s*\|", RegexOptions.Multiline)]
    private static partial Regex TableEventIdRow();
}
