using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// What a draft is told about custom fields and geometry before it is published (spec CFG §4, REG §4 and §6 step 9): the values of a device or
/// location document against the definitions as the draft leaves them, and what a changed or deleted definition does to the values that are there.
/// </summary>
/// <param name="registry">The live registry.</param>
internal sealed class RegistryFieldRules(IRegistryReader registry)
{
    private const string CustomFieldType = "registry.customField";
    private const string DeviceType = "registry.device";
    private const string LocationType = "registry.location";
    private const string SiteType = "registry.site";

    // The definitions, device and location entries of a draft are the same for all its entries.
    private readonly ConditionalWeakTable<IDraftView, Draft> _drafts = [];

    /// <summary>The rule of the registry's object types.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="draft">The draft.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The problems.</returns>
    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        IReadOnlyList<Problem> problems = entry.Ref.Type switch
        {
            DeviceType when entry.Content is { ValueKind: JsonValueKind.Object } content => [.. Device(entry.Ref.Id, JsonObject.Create(content)!, Of(draft))],
            LocationType when entry.Content is { ValueKind: JsonValueKind.Object } content => [.. Coordinates(JsonObject.Create(content)!), .. Values(CustomFieldTarget.Location,
                JsonObject.Create(content)!, registry.GetLocation(LocationId.From(entry.Ref.Id)).TryGetValue(out var location, out _) ? location.CustomFields : null, Of(draft))],
            SiteType when entry.Content is { ValueKind: JsonValueKind.Object } content => [.. Site(JsonObject.Create(content)!)],
            CustomFieldType => [.. Definition(entry, Of(draft))],
            _ => [],
        };
        return ValueTask.FromResult(problems);
    }

    private Draft Of(IDraftView draft) => _drafts.GetValue(draft, d => new Draft(
        RegistryDocuments.Definitions(registry, d.Entries),
        [.. d.Entries.Where(e => e.Ref.Type == CustomFieldType && e.Operation == EntryOperation.Delete).Select(e => CustomFieldId.From(e.Ref.Id))],
        d.Entries.Where(e => e.Ref.Type is DeviceType or LocationType).ToDictionary(e => (e.Ref.Type == LocationType ? CustomFieldTarget.Location : CustomFieldTarget.Device, e.Ref.Id))));

    private IEnumerable<Problem> Site(JsonObject document)
    {
        var live = registry.Site.DefaultTimezone;
        if (document["timeZone"] is JsonValue given && given.TryGetValue(out string? zone) && zone != live)
        {
            // Whoever publishes has to have read it: more than this document changes.
            yield return new Problem(ProblemSeverity.Warning, RegistryErrors.SiteTimeZoneMoves, Args.Of(("from", live), ("to", zone)), null, "/timeZone", []);
        }

        if (document["appearance"] is JsonObject)
        {
            var stored = registry.Site.Appearance;
            var chosen = RegistryDocuments.AppearanceOf(document, stored);
            if (Skins.Check(chosen, stored, "/appearance") is { } skin)
            {
                yield return Problem(skin);
            }

            // What is no colour the schema has said already.
            foreach (var colour in SiteColours.Check(chosen, stored, "/appearance").Where(c => c.Code != CommonErrorCodes.ValueInvalidFormat))
            {
                yield return Problem(colour);
            }
        }

        foreach (var problem in Coordinates(document))
        {
            yield return problem;
        }
    }

    private static IEnumerable<Problem> Coordinates(JsonObject document) =>
        Geometry(document, "coordinates") is { } point ? CustomFieldRules.CheckGeometry(point, "/coordinates").Select(Problem) : [];

    private IEnumerable<Problem> Device(Guid id, JsonObject document, Draft draft)
    {
        var live = registry.GetDevice(DeviceId.From(id)).TryGetValue(out var device, out _) ? device : null;
        if (document["geometry"] is JsonObject && Geometry(document) is { } geometry && geometry != (live?.Geometry ?? new DeviceGeometry()))
        {
            foreach (var error in CustomFieldRules.CheckGeometry(geometry, "/geometry"))
            {
                yield return Problem(error);
            }
        }

        foreach (var problem in Values(CustomFieldTarget.Device, document, live?.CustomFields, draft))
        {
            yield return problem;
        }
    }

    private static IEnumerable<Problem> Values(CustomFieldTarget target, JsonObject document, IReadOnlyDictionary<CustomFieldId, WpValue>? live, Draft draft)
    {
        if (document["customFields"] is not JsonObject fields)
        {
            yield break;
        }

        var before = live ?? new Dictionary<CustomFieldId, WpValue>();
        var given = new HashSet<CustomFieldId>();
        var changed = false;
        foreach (var (key, node) in fields.Where(f => f.Value is not null))
        {
            var path = "/customFields/" + key;
            if (draft.ByKey(target, key) is not { } definition)
            {
                yield return Problem(CustomFieldRules.Unknown(path, key));
                continue;
            }

            given.Add(definition.Id);
            if (!TryRead(node!, out var value))
            {
                yield return Problem(FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat));
            }
            else if (!before.TryGetValue(definition.Id, out var stored) || stored != value)
            {
                changed = true;
                if (CustomFieldRules.CheckValue(definition, value, path) is { } error)
                {
                    yield return Problem(error);
                }
            }
        }

        // Whoever edits the custom fields fills in the required ones; a device moved or put in maintenance is not held up by them.
        changed |= before.Keys.Any(f => draft.Definitions.ContainsKey(f) && !given.Contains(f));
        foreach (var definition in draft.Definitions.Values.Where(d => d.Required && d.Target == target && !given.Contains(d.Id) && !draft.Deleted.Contains(d.Id))
                     .OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            yield return Problem(FieldError.Create("/customFields/" + definition.Key, CommonErrorCodes.ValueRequired)) with
            {
                Severity = changed ? ProblemSeverity.Error : ProblemSeverity.Warning,
            };
        }
    }

    private IEnumerable<Problem> Definition(DraftEntry entry, Draft draft)
    {
        var id = CustomFieldId.From(entry.Ref.Id);
        var live = Enum.GetValues<CustomFieldTarget>().SelectMany(registry.GetCustomFields).FirstOrDefault(f => f.Id == id);
        if (entry.Operation == EntryOperation.Delete)
        {
            var holders = live is null ? 0 : Holders(live.Target).Count(h => h.Values.ContainsKey(id));
            if (holders > 0)
            {
                yield return new Problem(ProblemSeverity.Warning, RegistryErrors.CustomFieldValuesDeleted, Args.Of(("key", live!.Key), ("target", live.Target == CustomFieldTarget.Location ? "location" : "device"), ("count", holders)), null, null, []);
            }

            yield break;
        }

        if (!draft.Definitions.TryGetValue(id, out var definition) || ReferenceEquals(definition, live))
        {
            yield break; // the document cannot be read: the schema says why
        }

        if (CustomFieldRules.CheckOptions(definition, "/options") is { } options)
        {
            yield return Problem(options);
        }

        // Also when the other one goes with this draft: a document could not say which of the two it means.
        if (draft.Definitions.Values.Any(d => d.Id != id && d.Target == definition.Target && d.Key == definition.Key))
        {
            yield return Problem(FieldError.Create("/key", CommonErrorCodes.ValueDuplicate, ("value", definition.Key)));
        }

        if (live is not null && CustomFieldRules.Lost(live, definition) is { } lost)
        {
            var count = Holders(live.Target).Count(h => h.Values.TryGetValue(id, out var value) && lost(value) && !draft.Changes(live.Target, h.Id, definition.Key, value));
            if (count > 0)
            {
                var error = RegistryErrors.CustomFieldInUse(definition.Key, live.Target, count);
                yield return new Problem(ProblemSeverity.Error, error.Code.Value, error.Args, null, live.Kind == definition.Kind && live.Target == definition.Target ? "/options" : null, []);
            }
        }
    }

    /// <summary>The live objects of a target with their values.</summary>
    private IEnumerable<(Guid Id, IReadOnlyDictionary<CustomFieldId, WpValue> Values)> Holders(CustomFieldTarget target) => target switch
    {
        CustomFieldTarget.Device => RegistryDocuments.Devices(registry).Select(d => (d.Id.Value, d.CustomFields)),
        CustomFieldTarget.Location => registry.GetLocationTree().Where(l => l.CustomFields is not null).Select(l => (l.Id.Value, l.CustomFields!)),
        _ => [], // nothing carries the values of server fields yet
    };

    private static Problem Problem(FieldError error) => new(ProblemSeverity.Error, error.Code.Value, error.Args, null, error.Path, []);

    /// <summary>The geometry, or <see langword="null"/> when the schema refuses it already.</summary>
    private static DeviceGeometry? Geometry(JsonObject document, string name = "geometry")
    {
        try
        {
            return RegistryDocuments.GeometryOf(document, name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static bool TryRead(JsonNode node, out WpValue value)
    {
        try
        {
            value = node.Deserialize<WpValue>();
            return !value.IsNull;
        }
        catch (JsonException)
        {
            value = WpValue.Null;
            return false;
        }
    }

    private sealed record Draft(IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> Definitions, HashSet<CustomFieldId> Deleted,
        Dictionary<(CustomFieldTarget Target, Guid Id), DraftEntry> Objects)
    {
        private readonly Dictionary<(CustomFieldTarget, string), CustomFieldDefinition> _byKey = Definitions.Values
            .GroupBy(d => (d.Target, d.Key)).ToDictionary(g => g.Key, g => g.First());

        public CustomFieldDefinition? ByKey(CustomFieldTarget target, string key) => _byKey.GetValueOrDefault((target, key));

        /// <summary>Whether the draft gives the object another value, takes it away or deletes the object.</summary>
        public bool Changes(CustomFieldTarget target, Guid id, string key, WpValue live)
        {
            if (!Objects.TryGetValue((target, id), out var entry))
            {
                return false;
            }

            if (entry.Content is not { ValueKind: JsonValueKind.Object } content)
            {
                return entry.Operation == EntryOperation.Delete;
            }

            return JsonObject.Create(content)!["customFields"] is JsonObject fields && (fields[key] is not { } node || !TryRead(node, out var value) || value != live);
        }
    }
}
