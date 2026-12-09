using System.Globalization;
using System.Text.RegularExpressions;

namespace Watchpoint.Expressions.Internal;

/// <summary>
/// Parses the text of <c>timestamp("...")</c>: ISO 8601 only (spec EXP §4.4), so that the TypeScript
/// implementation accepts exactly the same strings; a missing offset means UTC.
/// </summary>
internal static partial class IsoTimestamp
{
    public static bool TryParse(string text, out DateTimeOffset value)
    {
        value = default;
        return Pattern().IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}(?:T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
