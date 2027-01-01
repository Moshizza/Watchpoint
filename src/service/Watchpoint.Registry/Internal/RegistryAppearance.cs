using System.Text.Json;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// The appearance of the site in its columns: JSON, so that what it gets later needs no column of its own. The colours have one: a node of a
/// version before them writes only what it knows, and would lose them from a shared one.
/// </summary>
internal static class RegistryAppearance
{
    public static string? Write(SiteAppearance? appearance) => appearance is null ? null : JsonSerializer.Serialize(appearance with { Colours = null }, JsonSerializerOptions.Web);

    public static string? WriteColours(SiteAppearance? appearance) => appearance?.Colours is { } colours ? JsonSerializer.Serialize(colours, JsonSerializerOptions.Web) : null;

    /// <summary>The stored appearance; what cannot be read is the standard look, or no colours, never a reason not to start.</summary>
    public static SiteAppearance? Read(string? json, string? colours = null) =>
        Parse<SiteAppearance>(json) is { Skin: { } } appearance ? appearance with { Colours = ReadColours(colours) } : null;

    private static Dictionary<string, IReadOnlyDictionary<string, string>>? ReadColours(string? json) =>
        Parse<Dictionary<string, Dictionary<string, string>>>(json)?.Where(t => t.Value is not null).ToDictionary(
            t => t.Key, t => (IReadOnlyDictionary<string, string>)t.Value.Where(c => c.Value is not null).ToDictionary(StringComparer.Ordinal), StringComparer.Ordinal);

    private static T? Parse<T>(string? json)
        where T : class
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
