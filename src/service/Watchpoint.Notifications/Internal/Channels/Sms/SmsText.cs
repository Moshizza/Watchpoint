using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications.Internal.Channels.Sms;

/// <summary>Texts of SMS: their length, and the placeholders of a request to a provider.</summary>
internal static partial class SmsText
{
    /// <summary>The longest message: every part is paid for, and many phones and gateways refuse more.</summary>
    public const int MaxParts = 6;

    private const string Cut = "...";

    /// <summary>The placeholders of a request to a provider, with a sample each.</summary>
    public static IReadOnlyDictionary<string, string> Samples { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["to"] = "+15550100",
        ["toDigits"] = "15550100",
        ["from"] = "Watchpoint",
        ["text"] = "Text \"1\"",
        ["id"] = "01940000-0000-7000-8000-000000000001",
        ["callback"] = "https://wp.example.com/callback",
        ["username"] = "name",
        ["secret"] = "secret",
    };

    /// <summary>Shortens a text to <see cref="MaxParts"/> parts.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text, with "..." at its end when it was cut.</returns>
    public static string Fit(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (SmsSegments.Of(text).Segments <= MaxParts)
        {
            return text;
        }

        var (low, high) = (0, text.Length);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (SmsSegments.Of(string.Concat(text.AsSpan(0, middle), Cut)).Segments <= MaxParts)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        // Never half of a character.
        return string.Concat(text.AsSpan(0, low > 0 && char.IsHighSurrogate(text[low - 1]) ? low - 1 : low), Cut);
    }

    /// <summary>The names of the placeholders in a text.</summary>
    public static IEnumerable<string> Placeholders(string text) => PlaceholderRegex().Matches(text).Select(m => m.Groups[1].Value);

    /// <summary>Puts values in the place of the placeholders, in one pass: a value is never read as a placeholder.</summary>
    /// <param name="text">The text.</param>
    /// <param name="values">The values by name.</param>
    /// <param name="json">Escape for JSON; otherwise for a form or an address.</param>
    /// <returns>The text with the values.</returns>
    public static string Fill(string text, IReadOnlyDictionary<string, string> values, bool json) => PlaceholderRegex().Replace(text, m =>
    {
        var value = values.GetValueOrDefault(m.Groups[1].Value) ?? string.Empty;
        return json ? JsonEncodedText.Encode(value).ToString() : Uri.EscapeDataString(value);
    });

    [GeneratedRegex(@"\{\{\s*([A-Za-z]+)\s*\}\}")]
    private static partial Regex PlaceholderRegex();
}
