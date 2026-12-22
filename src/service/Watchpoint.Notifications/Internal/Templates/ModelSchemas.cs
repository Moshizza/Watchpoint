using System.Collections.Frozen;
using System.Text.Json;
using Watchpoint.Notifications.Contracts;

namespace Watchpoint.Notifications.Internal.Templates;

/// <summary>
/// The documented placeholder models per kind (<c>schemas/notification-models/*.json</c>, embedded): the paths a template may use, and for
/// array paths the paths of their items (sections).
/// </summary>
internal sealed class ModelSchemas
{
    private const string Prefix = "Watchpoint.Notifications.Models.";

    private readonly FrozenDictionary<string, ModelPaths> _byKind;

    public ModelSchemas()
    {
        var assembly = typeof(ModelSchemas).Assembly;
        var map = new Dictionary<string, ModelPaths>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var document = JsonDocument.Parse(stream);
            var kind = name[Prefix.Length..^".json".Length];
            var paths = new ModelPaths();
            Collect(document.RootElement, string.Empty, paths, paths.Root);
            map[kind] = paths;
        }

        _byKind = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>Gets the kinds that have a documented model.</summary>
    public IEnumerable<string> Kinds => _byKind.Keys;

    /// <summary>Gets the paths of a kind; custom kinds without schema accept any path (<see langword="null"/>).</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The paths.</returns>
    public ModelPaths? For(NotificationKind kind) => kind.Value is { } k && _byKind.TryGetValue(k, out var paths) ? paths : null;

    private static void Collect(JsonElement schema, string prefix, ModelPaths all, HashSet<string> into)
    {
        if (!schema.TryGetProperty("properties", out var properties))
        {
            return;
        }

        foreach (var property in properties.EnumerateObject())
        {
            var path = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
            into.Add(path);
            var type = property.Value.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "object")
            {
                Collect(property.Value, path, all, into);
            }
            else if (type == "array" && property.Value.TryGetProperty("items", out var items))
            {
                var itemPaths = new HashSet<string>(StringComparer.Ordinal);
                Collect(items, string.Empty, all, itemPaths);
                all.Items[path] = itemPaths;
            }
        }
    }
}

/// <summary>The paths of one model: from the root, and per array path the paths relative to its items.</summary>
internal sealed class ModelPaths
{
    public HashSet<string> Root { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, HashSet<string>> Items { get; } = new(StringComparer.Ordinal);
}
