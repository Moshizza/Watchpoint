using System.Text.Json;
using System.Text.RegularExpressions;

namespace Watchpoint.Portal.Tests.Stack;

/// <summary>What ZAP takes for the number of a credit card, and is not one.</summary>
internal static partial class CardNumbers
{
    /// <summary>Whether a number is in a page, and nowhere else than in a name of 32 hex digits or wholly inside the last group of an id (8-4-4-4-12).</summary>
    /// <param name="page">The page. Of JSON, each text and number counts as it reads, also of JSON that is in a text: a quote in it is written <c>\u0022</c>.</param>
    /// <param name="number">The number ZAP found.</param>
    /// <returns><see langword="false"/> also when it is not there: then nobody knows what ZAP saw.</returns>
    public static bool OnlyInNamesAndIds(string page, string number)
    {
        var found = Texts(page).SelectMany(text => Judge(text, number)).ToList();
        return found.Count > 0 && found.TrueForAll(harmless => harmless);
    }

    /// <summary>The characters around each place of a number in a page as it came, for the message of a test that fails.</summary>
    /// <param name="page">The page.</param>
    /// <param name="number">The number ZAP found.</param>
    /// <returns>One line for each place, or that there is none.</returns>
    public static string Around(string page, string number)
    {
        const int Beside = 60;
        var places = Regex.Matches(page, Regex.Escape(number)).Select(f => page[Math.Max(0, f.Index - Beside)..Math.Min(page.Length, f.Index + f.Length + Beside)]).ToList();
        return places.Count == 0 ? $"It is not in the page, which has {page.Length} characters." : string.Join('\n', places);
    }

    private static IEnumerable<bool> Judge(string text, string number)
    {
        var ids = Id().Matches(text).Select(id => id.Groups["last"].Index).ToHashSet();
        return Regex.Matches(text, $"[0-9a-f]*{Regex.Escape(number)}[0-9a-f]*").Select(f => f.Length == 32 || (f.Length == 12 && ids.Contains(f.Index)));
    }

    // What is no JSON object or list is one text.
    private static List<string> Texts(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith('{') && !text.AsSpan().TrimStart().StartsWith('['))
        {
            return [text];
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            return [.. Texts(json.RootElement)];
        }
        catch (JsonException)
        {
            return [text];
        }
    }

    private static IEnumerable<string> Texts(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Texts(p.Value).Prepend(p.Name)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Texts),
        JsonValueKind.String => Texts(element.GetString()!),
        _ => [element.GetRawText()],
    };

    // A word may stand before the id, as in the licences of these tests ("L-0b6f…"); another group of digits may not.
    [GeneratedRegex("(?<![0-9a-f])(?<!(?:^|[^A-Zg-z])-)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-(?<last>[0-9a-f]{12})(?![0-9a-f-])")]
    private static partial Regex Id();
}
