using System.Text.Json;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The name a configuration document has for people (spec CFG §4).</summary>
public static class DocumentName
{
    private static readonly string[] _members = ["name", "displayName", "key"];

    /// <summary>Reads the name: the first of <c>name</c>, <c>displayName</c> and <c>key</c> that holds one, as a text, as a name with translations or as one text for each language.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The name, or <see langword="null"/>.</returns>
    public static LocalizedName? Of(JsonElement content) =>
        content.ValueKind != JsonValueKind.Object ? null
            : _members.Select(m => content.TryGetProperty(m, out var value) ? Read(value) : null).FirstOrDefault(n => n is not null);

    private static LocalizedName? Read(JsonElement value)
    {
        if (Text(value) is { } plain)
        {
            return LocalizedName.Of(plain);
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!value.TryGetProperty("default", out var first))
        {
            // One text for each language (synoptics, SYN §4).
            var languages = Texts(value);
            return languages.Count == 0 ? null : new LocalizedName(languages.GetValueOrDefault(SupportedCultures.Default) ?? languages.First().Value, languages);
        }

        if (Text(first) is not { } text)
        {
            return null;
        }

        return value.TryGetProperty("translations", out var translations) && translations.ValueKind == JsonValueKind.Object
            ? new LocalizedName(text, Texts(translations))
            : LocalizedName.Of(text);
    }

    private static Dictionary<string, string> Texts(JsonElement languages) =>
        languages.EnumerateObject().Where(t => SupportedCultures.IsSupported(t.Name) && Text(t.Value) is not null).ToDictionary(t => t.Name, t => t.Value.GetString()!, StringComparer.Ordinal);

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
