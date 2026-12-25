using System.Text.Json;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The name a configuration document has for people (spec CFG §4).</summary>
public static class DocumentName
{
    private static readonly string[] _members = ["name", "displayName", "key"];

    /// <summary>Reads the name: the first of <c>name</c>, <c>displayName</c> and <c>key</c> that holds one, as a text or as a name with translations.</summary>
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

        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("default", out var first) || Text(first) is not { } text)
        {
            return null;
        }

        return value.TryGetProperty("translations", out var translations) && translations.ValueKind == JsonValueKind.Object
            ? new LocalizedName(text, translations.EnumerateObject().Where(t => Text(t.Value) is not null).ToDictionary(t => t.Name, t => t.Value.GetString()!, StringComparer.Ordinal))
            : LocalizedName.Of(text);
    }

    private static string? Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
