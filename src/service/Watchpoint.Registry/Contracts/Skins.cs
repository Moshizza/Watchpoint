using System.Text.Json;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Registry.Contracts;

/// <summary>The looks the product has: the names in <c>skins.json</c> of the user interface, which is in this assembly as it is there.</summary>
public static class Skins
{
    /// <summary>Gets the whole file.</summary>
    internal static JsonElement Root { get; } = Read();

    /// <summary>Gets the names, in the order the user interface shows them.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Root.GetProperty("skins").EnumerateObject().Select(s => s.Name)];

    /// <summary>Gets the name of the look a site has that has chosen none.</summary>
    public static string Standard { get; } = Root.GetProperty("standard").GetString()!;

    /// <summary>
    /// A skin is checked when it is chosen, never afterwards: a name that is stored already stands in the way of nothing, and a client
    /// that does not know it shows the standard look.
    /// </summary>
    /// <param name="chosen">The appearance to check.</param>
    /// <param name="stored">The appearance of the site until now.</param>
    /// <param name="path">The JSON pointer of the appearance.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    public static FieldError? Check(SiteAppearance? chosen, SiteAppearance? stored, string path) =>
        chosen is null || chosen.Skin == stored?.Skin || Names.Contains(chosen.Skin) ? null : CommonErrors.NotAllowedAt(path + "/skin", Names);

    private static JsonElement Read()
    {
        using var file = typeof(Skins).Assembly.GetManifestResourceStream("Watchpoint.Registry.skins.json")!;
        using var document = JsonDocument.Parse(file);
        return document.RootElement.Clone();
    }
}
