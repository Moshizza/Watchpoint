using System.Text.Json;
using System.Text.RegularExpressions;

namespace Watchpoint.Reports.Internal.Model;

/// <summary>Placeholders in texts and arguments: <c>{{param.x}}</c>, <c>{{site.name}}</c>, <c>{{range.from}}</c>, <c>{{range.to}}</c>, <c>{{group}}</c>.</summary>
internal static partial class Placeholders
{
    public const string SiteName = "site.name";
    public const string RangeFrom = "range.from";
    public const string RangeTo = "range.to";
    public const string Group = "group";
    private const string Parameter = "param.";

    private static readonly HashSet<string> _known = new([SiteName, RangeFrom, RangeTo, Group], StringComparer.Ordinal);

    public static IEnumerable<string> ParametersOf(string text) =>
        Names(text).Where(n => n.StartsWith(Parameter, StringComparison.Ordinal)).Select(n => n[Parameter.Length..]).Distinct(StringComparer.Ordinal);

    public static IEnumerable<string> UnknownOf(string text) => Names(text).Where(n => !n.StartsWith(Parameter, StringComparison.Ordinal) && !_known.Contains(n)).Distinct(StringComparer.Ordinal);

    /// <summary>The parameter when the argument is nothing but one, else <see langword="null"/>.</summary>
    public static string? WholeParameter(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Pattern().Match(value.GetString()!) is { Success: true } m && m.Length == value.GetString()!.Length
            && m.Groups[1].Value.StartsWith(Parameter, StringComparison.Ordinal)
            ? m.Groups[1].Value[Parameter.Length..]
            : null;

    /// <summary>Replaces the placeholders once: what a value holds is not read again.</summary>
    public static string Fill(string text, Func<string, string?> value) => Pattern().Replace(text, m => value(m.Groups[1].Value) ?? string.Empty);

    private static IEnumerable<string> Names(string text) => Pattern().Matches(text).Select(m => m.Groups[1].Value);

    [GeneratedRegex(@"\{\{\s*([^{}\s]{1,64})\s*\}\}")]
    private static partial Regex Pattern();
}
