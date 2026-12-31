using System.Text.RegularExpressions;

namespace Watchpoint.Portal.Tests.Stack;

/// <summary>What ZAP takes for the number of a credit card, and is not one.</summary>
internal static partial class CardNumbers
{
    /// <summary>Whether a number is in a page, and nowhere else than in a name of 32 hex digits or wholly inside the last group of an id (8-4-4-4-12).</summary>
    /// <param name="page">The page.</param>
    /// <param name="number">The number ZAP found.</param>
    /// <returns><see langword="false"/> also when it is not there: then nobody knows what ZAP saw.</returns>
    public static bool OnlyInNamesAndIds(string page, string number)
    {
        var ids = Id().Matches(page).Select(id => id.Groups["last"].Index).ToHashSet();
        var found = Regex.Matches(page, $"[0-9a-f]*{Regex.Escape(number)}[0-9a-f]*");
        return found.Count > 0 && found.All(f => f.Length == 32 || (f.Length == 12 && ids.Contains(f.Index)));
    }

    // A word may stand before the id, as in the licences of these tests ("L-0b6f…"); another group of digits may not.
    [GeneratedRegex("(?<![0-9a-f])(?<!(?:^|[^A-Zg-z])-)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-(?<last>[0-9a-f]{12})(?![0-9a-f-])")]
    private static partial Regex Id();
}
