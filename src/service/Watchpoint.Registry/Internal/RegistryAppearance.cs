using System.Text.Json;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>The appearance of the site in its column: JSON, so that what it gets later needs no column of its own.</summary>
internal static class RegistryAppearance
{
    public static string? Write(SiteAppearance? appearance) => appearance is null ? null : JsonSerializer.Serialize(appearance, JsonSerializerOptions.Web);

    /// <summary>The stored appearance; what cannot be read is the standard look, never a reason not to start.</summary>
    public static SiteAppearance? Read(string? json)
    {
        try
        {
            return json is not null && JsonSerializer.Deserialize<SiteAppearance>(json, JsonSerializerOptions.Web) is { Skin: { } } appearance ? appearance : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
