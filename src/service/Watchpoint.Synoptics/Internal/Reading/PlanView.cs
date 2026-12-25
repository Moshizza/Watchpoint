using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Kernel.Paging;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>
/// What of a published plan one user gets (spec SYN §5.2). The one rule: an element that binds anything the user may not see is
/// left out whole, with no placeholder, count or id; lists are filtered and an element with an emptied list goes. What is gone
/// (deleted) is a bare "missing" box for a user who sees the whole location of the plan, else left out as well.
/// </summary>
internal sealed class PlanView(ISight sight, IRegistryReader registry, ITypeCatalog types, Func<Guid, bool> opens, Func<Guid, bool> fileExists, bool covers)
{
    public const string Missing = "missing";

    private static readonly string[] _geometry = ["id", "layer", "x", "y", "w", "h", "lon", "lat", "rotation", "scale", "size", "points", "minZoom", "maxZoom"];

    private enum Verdict
    {
        Shown,
        Hidden,
        Gone,
    }

    public JsonObject Of(JsonElement document)
    {
        var plan = JsonObject.Create(document)!;
        var elements = new List<JsonObject>();
        foreach (var element in plan["elements"]!.AsArray().Select(e => e!.AsObject()).ToList())
        {
            var verdict = Judge(element);
            if (verdict == Verdict.Shown)
            {
                elements.Add(element);
            }
            else if (verdict == Verdict.Gone && covers)
            {
                elements.Add(Box(element));
            }
        }

        DropFromGroups(elements);
        var used = elements.Select(e => (string?)e["definition"]).ToHashSet(StringComparer.Ordinal);
        var list = plan["elements"]!.AsArray();
        list.Clear();
        foreach (var element in elements)
        {
            list.Add(element);
        }

        if (plan["smartSymbols"] is JsonArray definitions)
        {
            foreach (var unused in definitions.Where(d => !used.Contains((string?)d!["id"])).ToList())
            {
                definitions.Remove(unused);
            }
        }

        if (plan["canvas"] is JsonObject canvas && canvas["background"] is JsonObject background && !fileExists(Guid.Parse((string)background["file"]!)))
        {
            canvas.Remove("background");
            if (covers)
            {
                canvas["backgroundMissing"] = true;
            }
        }

        return plan;
    }

    private static JsonObject Box(JsonObject element)
    {
        var box = new JsonObject { ["type"] = Missing };
        foreach (var name in _geometry)
        {
            if (element[name] is { } value)
            {
                box[name] = value.DeepClone();
            }
        }

        return box;
    }

    /// <summary>Groups hold the elements that are left; one that holds none goes, and so on up.</summary>
    private static void DropFromGroups(List<JsonObject> elements)
    {
        bool changed;
        do
        {
            var left = elements.Select(e => (string)e["id"]!).ToHashSet(StringComparer.Ordinal);
            changed = false;
            foreach (var group in elements.Where(e => (string?)e["type"] == "group").ToList())
            {
                var children = group["children"]!.AsArray();
                foreach (var gone in children.Where(c => !left.Contains((string)c!)).ToList())
                {
                    children.Remove(gone);
                }

                if (children.Count == 0)
                {
                    elements.Remove(group);
                    changed = true;
                }
            }
        }
        while (changed);
    }

    /// <summary>Judges an element, filtering its lists. Hidden wins over gone: nothing is said about what the user may not see.</summary>
    private Verdict Judge(JsonObject element)
    {
        var verdicts = new List<Verdict>();
        var type = (string?)element["type"];
        if (Id(element, "device") is { } device)
        {
            verdicts.Add(Device(device));
        }

        if (Id(element, "location") is { } location)
        {
            verdicts.Add(Location(location));
        }

        if (element["target"] is JsonObject target)
        {
            if (Id(target, "location") is { } to)
            {
                verdicts.Add(Location(to));
            }

            if (Id(target, "synoptic") is { } synoptic)
            {
                verdicts.Add(opens(synoptic) ? Verdict.Shown : Verdict.Hidden);
            }
        }

        if (Id(element, "file") is { } file)
        {
            verdicts.Add(fileExists(file) ? Verdict.Shown : Verdict.Gone);
        }

        if (element["parameters"] is JsonObject parameters && type == "smartSymbolInstance")
        {
            verdicts.AddRange(parameters.Where(p => p.Value is JsonValue v && v.TryGetValue<string>(out var text) && Guid.TryParse(text, out _))
                .Select(p => Device(Guid.Parse((string)p.Value!))));
        }

        verdicts.Add(Filter(element, "devices", item => Device(Guid.Parse((string)item!))));
        verdicts.Add(Filter(element, "series", item => Device(Guid.Parse((string)item!["device"]!))));
        if (element["filter"] is JsonObject filter)
        {
            // An emptied filter would mean everything: the element goes with it.
            verdicts.Add(Filter(filter, "devices", item => Device(Guid.Parse((string)item!))));
            verdicts.Add(Filter(filter, "locations", item => Location(Guid.Parse((string)item!))));
        }

        if (type == "commandButton" && verdicts.All(v => v == Verdict.Shown))
        {
            verdicts.Add(Command(element));
        }

        if (type == "automationButton" && !(covers && sight.MayRunAutomations()))
        {
            verdicts.Add(Verdict.Hidden);
        }

        return verdicts.Contains(Verdict.Hidden) ? Verdict.Hidden : verdicts.Contains(Verdict.Gone) ? Verdict.Gone : Verdict.Shown;
    }

    private static Guid? Id(JsonObject owner, string name) => owner[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null;

    private static Verdict Filter(JsonObject owner, string name, Func<JsonNode?, Verdict> judge)
    {
        if (owner[name] is not JsonArray list || list.Count == 0)
        {
            return Verdict.Shown;
        }

        var worst = Verdict.Gone;
        foreach (var (item, verdict) in list.Select(i => (i, judge(i))).ToList())
        {
            if (verdict != Verdict.Shown)
            {
                list.Remove(item);
                worst = verdict == Verdict.Hidden ? Verdict.Hidden : worst;
            }
        }

        return list.Count > 0 ? Verdict.Shown : worst;
    }

    private Verdict Device(Guid id)
    {
        var device = DeviceId.From(id);
        return !registry.GetDevice(device).IsSuccess ? Verdict.Gone : sight.Sees(device) ? Verdict.Shown : Verdict.Hidden;
    }

    private Verdict Location(Guid id)
    {
        var location = LocationId.From(id);
        return !registry.GetLocation(location).IsSuccess ? Verdict.Gone : sight.SeesLocation(location) ? Verdict.Shown : Verdict.Hidden;
    }

    /// <summary>A command button is for those who may give the command to everything it would reach.</summary>
    private Verdict Command(JsonObject element)
    {
        var command = (string)element["command"]!;
        if (Id(element, "device") is { } device)
        {
            return sight.MayCommand(DeviceId.From(device), command) ? Verdict.Shown : Verdict.Hidden;
        }

        var group = element["group"]!.AsObject();
        var within = Id(group, "location") is { } location ? (IReadOnlyList<LocationId>)[LocationId.From(location)] : null;
        if (within is not null && Location(within[0].Value) is var place && place != Verdict.Shown)
        {
            return place;
        }

        var wanted = group["types"]!.AsArray().Select(t => (string)t!).ToHashSet(StringComparer.Ordinal);
        var tags = group["tags"] is JsonArray list && list.Count > 0 ? list.Select(t => TagId.From(Guid.Parse((string)t!))).ToList() : null;
        var query = new DeviceQuery(LocationsSubtree: within, TagsAll: tags, Types: [.. types.List(new TypeQuery()).Select(t => t.Ref.Id).Where(t => wanted.Contains(t.Value)).Distinct()]);
        if (query.Types!.Count == 0)
        {
            return covers ? Verdict.Shown : Verdict.Hidden;
        }

        var any = false;
        var page = new PageRequest(1000);
        while (true)
        {
            var found = registry.QueryDevices(query, page);
            foreach (var target in found.Items)
            {
                any = true;
                if (!sight.Sees(target.Id) || !sight.MayCommand(target.Id, command))
                {
                    return Verdict.Hidden;
                }
            }

            if (found.NextCursor is not { } next)
            {
                return any || covers ? Verdict.Shown : Verdict.Hidden;
            }

            page = new PageRequest(1000, next);
        }
    }
}
