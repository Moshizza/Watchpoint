using System.Text.Json;

namespace Watchpoint.Synoptics.Internal;

internal enum BindingKind
{
    Device,
    Location,
    File,
    Synoptic,
    SmartSymbol,
    Automation,
}

/// <summary>Something a document points at.</summary>
internal sealed record Binding(BindingKind Kind, Guid Id, string Path)
{
    /// <summary>Gets the list the binding is an item of, as a path below the element; <see langword="null"/> for a single field.</summary>
    public string? List { get; init; }

    /// <summary>Gets the item of <see cref="List"/>.</summary>
    public int Index { get; init; }
}

/// <summary>
/// What a document points at (spec SYN §4.1): the one reading of a document for validation, file references and, on reading,
/// for what a user may see. A new field that names something is added here.
/// </summary>
internal static class Bindings
{
    public static IEnumerable<Binding> Of(JsonElement document)
    {
        if (document.TryGetProperty("location", out var at) && Id(at, BindingKind.Location, string.Empty, "/location") is { } place)
        {
            yield return place;
        }

        if (Object(document, "canvas") is { } canvas && Object(canvas, "background") is { } background
            && background.TryGetProperty("file", out var drawing) && Id(drawing, BindingKind.File, "/canvas/background", "/file") is { } plan)
        {
            yield return plan;
        }

        var local = Items(document, "smartSymbols").Select(d => Text(d, "id")).ToHashSet(StringComparer.Ordinal);
        var index = 0;
        foreach (var element in Items(document, "elements"))
        {
            var path = "/elements/" + index++;
            foreach (var binding in OfElement(element, path))
            {
                if (binding.Kind != BindingKind.SmartSymbol || !local.Contains(Text(element, "definition")))
                {
                    yield return binding;
                }
            }
        }
    }

    /// <summary>What one element points at, read in one pass over its properties: a plan has many elements and is read often.</summary>
    public static IEnumerable<Binding> OfElement(JsonElement element, string path)
    {
        foreach (var property in element.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case "device" when Id(value, BindingKind.Device, path, "/device") is { } device:
                    yield return device;
                    break;
                case "location" when Id(value, BindingKind.Location, path, "/location") is { } location:
                    yield return location;
                    break;
                case "automation" when Id(value, BindingKind.Automation, path, "/automation") is { } automation:
                    yield return automation;
                    break;

                // Any element that names a file, whatever it does with it: the schema lets every widget carry one.
                case "file" when Id(value, BindingKind.File, path, "/file") is { } file:
                    yield return file;
                    break;
                case "definition" when Id(value, BindingKind.SmartSymbol, path, "/definition") is { } definition:
                    yield return definition;
                    break;
                case "devices":
                    foreach (var binding in List(value, BindingKind.Device, path, "devices"))
                    {
                        yield return binding;
                    }

                    break;
                case "series" when value.ValueKind == JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("device", out var named) && TryId(named, out var of))
                        {
                            yield return new Binding(BindingKind.Device, of, path + "/series/" + index + "/device") { List = "series", Index = index };
                        }

                        index++;
                    }

                    break;
                case "parameters" when value.ValueKind == JsonValueKind.Object && Text(element, "type") == "smartSymbolInstance":
                    foreach (var parameter in value.EnumerateObject())
                    {
                        if (Id(parameter.Value, BindingKind.Device, path + "/parameters/", parameter.Name) is { } slot)
                        {
                            yield return slot;
                        }
                    }

                    break;
                case "target" when value.ValueKind == JsonValueKind.Object:
                    foreach (var target in value.EnumerateObject())
                    {
                        if (target.Name == "location" && Id(target.Value, BindingKind.Location, path, "/target/location") is { } to)
                        {
                            yield return to;
                        }
                        else if (target.Name == "synoptic" && Id(target.Value, BindingKind.Synoptic, path, "/target/synoptic") is { } plan)
                        {
                            yield return plan;
                        }
                    }

                    break;
                case "filter" when value.ValueKind == JsonValueKind.Object:
                    foreach (var filter in value.EnumerateObject())
                    {
                        if (filter.Name is "locations" or "devices")
                        {
                            var kind = filter.Name == "devices" ? BindingKind.Device : BindingKind.Location;
                            foreach (var binding in List(filter.Value, kind, path, "filter/" + filter.Name))
                            {
                                yield return binding;
                            }
                        }
                    }

                    break;
                case "group" when value.ValueKind == JsonValueKind.Object:
                    if (value.TryGetProperty("location", out var within) && Id(within, BindingKind.Location, path, "/group/location") is { } where)
                    {
                        yield return where;
                    }

                    break;
            }
        }
    }

    public static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static JsonElement? Object(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    public static IEnumerable<JsonElement> Items(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    /// <summary>
    /// An id in whatever form it is written: the schema asks for one, but what is not read here would be given out unjudged.
    /// </summary>
    private static bool TryId(JsonElement value, out Guid id)
    {
        id = Guid.Empty;
        return value.ValueKind == JsonValueKind.String && (value.TryGetGuid(out id) || Guid.TryParse(value.GetString(), out id));
    }

    private static Binding? Id(JsonElement value, BindingKind kind, string path, string field) =>
        TryId(value, out var id) ? new Binding(kind, id, path + field) : null;

    private static IEnumerable<Binding> List(JsonElement value, BindingKind kind, string path, string list)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var at = index++;
            if (TryId(item, out var id))
            {
                yield return new Binding(kind, id, path + "/" + list + "/" + at) { List = list, Index = at };
            }
        }
    }
}
