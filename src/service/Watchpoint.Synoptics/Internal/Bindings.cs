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
internal sealed record Binding(BindingKind Kind, Guid Id, string Path);

/// <summary>
/// What a document points at (spec SYN §4.1): the one reading of a document for validation, file references and, on reading,
/// for what a user may see. A new field that names something is added here.
/// </summary>
internal static class Bindings
{
    public static IEnumerable<Binding> Of(JsonElement document)
    {
        if (Id(document, "location", BindingKind.Location, string.Empty) is { } place)
        {
            yield return place;
        }

        if (Object(document, "canvas") is { } canvas && Object(canvas, "background") is { } background
            && Id(background, "file", BindingKind.File, "/canvas/background") is { } plan)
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

    public static IEnumerable<Binding> OfElement(JsonElement element, string path)
    {
        var type = Text(element, "type");
        if (Id(element, "device", BindingKind.Device, path) is { } device)
        {
            yield return device;
        }

        if (Id(element, "location", BindingKind.Location, path) is { } location)
        {
            yield return location;
        }

        foreach (var binding in List(element, "devices", BindingKind.Device, path))
        {
            yield return binding;
        }

        if (Id(element, "automation", BindingKind.Automation, path) is { } automation)
        {
            yield return automation;
        }

        if (type == "image" || (type == "widget" && Text(element, "widget") == "image"))
        {
            if (Id(element, "file", BindingKind.File, path) is { } file)
            {
                yield return file;
            }
        }

        if (type == "smartSymbolInstance")
        {
            if (Id(element, "definition", BindingKind.SmartSymbol, path) is { } definition)
            {
                yield return definition;
            }

            if (Object(element, "parameters") is { } parameters)
            {
                foreach (var parameter in parameters.EnumerateObject())
                {
                    if (parameter.Value.ValueKind == JsonValueKind.String && Guid.TryParse(parameter.Value.GetString(), out var id))
                    {
                        yield return new Binding(BindingKind.Device, id, path + "/parameters/" + parameter.Name);
                    }
                }
            }
        }

        if (Object(element, "target") is { } target)
        {
            if (Id(target, "location", BindingKind.Location, path + "/target") is { } place)
            {
                yield return place;
            }

            if (Id(target, "synoptic", BindingKind.Synoptic, path + "/target") is { } synoptic)
            {
                yield return synoptic;
            }
        }

        if (Object(element, "filter") is { } filter)
        {
            foreach (var binding in List(filter, "locations", BindingKind.Location, path + "/filter")
                         .Concat(List(filter, "devices", BindingKind.Device, path + "/filter")))
            {
                yield return binding;
            }
        }

        if (Object(element, "group") is { } group && Id(group, "location", BindingKind.Location, path + "/group") is { } where)
        {
            yield return where;
        }

        var series = 0;
        foreach (var item in Items(element, "series"))
        {
            if (Id(item, "device", BindingKind.Device, path + "/series/" + series++) is { } of)
            {
                yield return of;
            }
        }
    }

    public static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static JsonElement? Object(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    public static IEnumerable<JsonElement> Items(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static Binding? Id(JsonElement owner, string name, BindingKind kind, string path) =>
        Guid.TryParse(Text(owner, name), out var id) ? new Binding(kind, id, path + "/" + name) : null;

    private static IEnumerable<Binding> List(JsonElement owner, string name, BindingKind kind, string path)
    {
        var index = 0;
        foreach (var item in Items(owner, name))
        {
            var at = path + "/" + name + "/" + index++;
            if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id))
            {
                yield return new Binding(kind, id, at);
            }
        }
    }
}
