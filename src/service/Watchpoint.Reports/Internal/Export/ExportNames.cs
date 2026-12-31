using System.Globalization;
using System.Text;

namespace Watchpoint.Reports.Internal.Export;

/// <summary>
/// The name of a file in an export folder (spec RPT §8.4): a pattern with placeholders becomes one name. Only what is allowed gets into it, so there is
/// no way to another folder, on Linux or on Windows, whatever a schedule or a template is called.
/// </summary>
internal static class ExportNames
{
    public const string Default = "{schedule} {date}";

    public const int MaxPattern = 100;

    /// <summary>Linux allows 255 bytes; this leaves room for a number and the ending.</summary>
    private const int MaxBytes = 200;

    private static readonly string[] _placeholders = ["schedule", "template", "date", "time"];

    /// <summary>Names that Windows takes for a device, with any ending.</summary>
    private static readonly HashSet<string> _devices = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a pattern has known placeholders only and, between them, characters that a name may have.</summary>
    public static bool IsValid(string pattern) => pattern.Length is > 0 and <= MaxPattern && Fill(pattern, _ => "x") is { } name && name.All(IsAllowed) && Clean(name).Length > 0;

    /// <summary>The name without its ending.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="schedule">The name of the schedule.</param>
    /// <param name="template">The key of the template.</param>
    /// <param name="at">When the report was due, in the time zone of the schedule.</param>
    public static string Of(string pattern, string schedule, string template, DateTime at)
    {
        var name = Clean(Fill(pattern, key => key switch
        {
            "schedule" => schedule,
            "template" => template,
            "date" => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => at.ToString("HHmm", CultureInfo.InvariantCulture),
        }) ?? schedule);
        name = name.Length == 0 ? "report" : name;
        return _devices.Contains(name.Split('.')[0].Trim()) ? "_" + name : name;
    }

    /// <summary>The pattern with its placeholders replaced; <see langword="null"/> when one is unknown or not closed.</summary>
    private static string? Fill(string pattern, Func<string, string> value)
    {
        var result = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '{')
            {
                result.Append(pattern[i]);
                continue;
            }

            var end = pattern.IndexOf('}', i);
            if (end < 0 || pattern[(i + 1)..end] is var key && !_placeholders.Contains(key))
            {
                return null;
            }

            result.Append(value(key));
            i = end;
        }

        return result.ToString();
    }

    private static bool IsAllowed(char c) => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or ',' or '(' or ')' || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static string Clean(string text)
    {
        var clean = new StringBuilder();
        var bytes = 0;
        foreach (var c in (text.IsNormalized() ? text : Normalized(text)).Select(c => IsAllowed(c) ? c : '-'))
        {
            // Windows drops dots and spaces at the end; at the start a dot hides the file. Two dots in a row say nothing useful in a name.
            if ((clean.Length == 0 && c is '.' or ' ') || (c is '.' or ' ' or '-' && clean.Length > 0 && clean[^1] == c))
            {
                continue;
            }

            bytes += Encoding.UTF8.GetByteCount([c]);
            if (bytes > MaxBytes)
            {
                break;
            }

            clean.Append(c);
        }

        return clean.ToString().TrimEnd('.', ' ');
    }

    /// <summary>One form of the same letters; a text with half a character has none and is cleaned as it is.</summary>
    private static string Normalized(string text)
    {
        try
        {
            return text.Normalize();
        }
        catch (ArgumentException)
        {
            return text;
        }
    }
}
