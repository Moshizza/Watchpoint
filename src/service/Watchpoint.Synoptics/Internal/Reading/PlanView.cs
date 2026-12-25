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
internal sealed class PlanView(
    ISight sight, IRegistryReader registry, ITypeCatalog types, Func<Guid, bool> planExists, Func<Guid, bool> opens, Func<Guid, bool> fileExists, bool covers)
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
        if (Id(plan, "location") is { } place && Location(place) != Verdict.Shown)
        {
            plan.Remove("location");
        }

        var elements = new List<JsonObject>();
        // The same elements twice, in one order: what was parsed is what Bindings reads, what is answered is what is edited.
        foreach (var (source, element) in document.GetProperty("elements").EnumerateArray().Zip(plan["elements"]!.AsArray().Select(e => e!.AsObject()).ToList()))
        {
            var verdict = Judge(source, element);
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

    /// <summary>
    /// Judges an element by what <see cref="Bindings"/> says it points at, the one reading of a document: a field that names
    /// something is added there and nowhere else. An item of a list that may not be shown leaves the list; an emptied list
    /// takes its element with it. Hidden wins over gone: nothing is said about what the user may not see.
    /// </summary>
    private Verdict Judge(JsonElement source, JsonObject element)
    {
        var verdicts = new List<Verdict>();
        Dictionary<string, Dictionary<int, Verdict>>? lists = null;
        foreach (var binding in Bindings.OfElement(source, string.Empty))
        {
            var verdict = Of(binding);
            if (binding.List is not { } list)
            {
                verdicts.Add(verdict);
            }
            else if (verdict != Verdict.Shown)
            {
                lists ??= new(StringComparer.Ordinal);
                if (!lists.TryGetValue(list, out var items))
                {
                    lists[list] = items = [];
                }

                items[binding.Index] = verdict;
            }
        }

        foreach (var (path, refused) in lists ?? [])
        {
            var list = path.Split('/').Aggregate((JsonNode)element, (node, step) => node[step]!).AsArray();
            foreach (var index in refused.Keys.OrderDescending())
            {
                list.RemoveAt(index);
            }

            // An emptied list takes the element: an emptied filter, for one, would mean everything.
            if (list.Count == 0)
            {
                verdicts.Add(refused.ContainsValue(Verdict.Hidden) ? Verdict.Hidden : Verdict.Gone);
            }
        }

        var type = (string?)element["type"];
        if (type == "commandButton" && verdicts.All(v => v == Verdict.Shown))
        {
            verdicts.Add(Command(element));
        }

        return verdicts.Contains(Verdict.Hidden) ? Verdict.Hidden : verdicts.Contains(Verdict.Gone) ? Verdict.Gone : Verdict.Shown;
    }

    private Verdict Of(Binding binding) => binding.Kind switch
    {
        BindingKind.Device => Device(binding.Id),
        BindingKind.Location => Location(binding.Id),
        BindingKind.File => fileExists(binding.Id) ? Verdict.Shown : Verdict.Gone,
        BindingKind.Synoptic => !planExists(binding.Id) ? Verdict.Gone : opens(binding.Id) ? Verdict.Shown : Verdict.Hidden,

        // A smart symbol is a drawing with slots: it names nothing of the site.
        BindingKind.SmartSymbol => Verdict.Shown,

        // What starts an automation, for those who may start one and see the whole place.
        BindingKind.Automation => covers && sight.MayRunAutomations() ? Verdict.Shown : Verdict.Hidden,

        // A kind nobody has a rule for is shown to nobody.
        _ => Verdict.Hidden,
    };

    private static Guid? Id(JsonObject owner, string name) => owner[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : null;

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
