using System.Collections.Frozen;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The configuration documents of the registry (spec CFG §4, types <c>registry.*</c> of <see cref="ModuleObjectTypes.Registry"/>):
/// live documents read from the registry, and the mapping of documents back to registry changes. A document holds the
/// fields an operator configures; fields owned by the integration (native ids, vendor names, attributes) stay as they are.
/// </summary>
public static class RegistryDocuments
{
    /// <summary>The registry document of an object, or <see langword="null"/> when it does not exist.</summary>
    /// <param name="registry">The registry (live, or staged).</param>
    /// <param name="type">The object type.</param>
    /// <param name="id">The object id.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument? Load(IRegistryReader registry, string type, Guid id)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(type);
        var reference = new ConfigObjectRef(type, id);
        return type switch
        {
            "registry.site" => registry.Site is { } site && site.Id.Value == id ? Doc(reference, site.Version, Site(site)) : null,
            "registry.location" => registry.GetLocation(LocationId.From(id)).TryGetValue(out var l, out _) ? Doc(reference, l.Version, Location(registry, l)) : null,
            "registry.tagFamily" => registry.GetTagFamilies().FirstOrDefault(f => f.Id.Value == id) is { } f ? Doc(reference, f.Version, TagFamily(f)) : null,
            "registry.tag" => registry.GetTag(TagId.From(id)).TryGetValue(out var t, out _) ? Doc(reference, t.Version, Tag(t)) : null,
            "registry.server" => registry.GetServer(ServerId.From(id)).TryGetValue(out var s, out _) ? Doc(reference, s.Version, Server(s)) : null,
            "registry.device" => registry.GetDevice(DeviceId.From(id)).TryGetValue(out var d, out _) ? Doc(reference, d.Version, Device(registry, d)) : null,
            "registry.link" => registry.GetLink(LinkId.From(id)).TryGetValue(out var k, out _) ? Doc(reference, k.Version, Link(k)) : null,
            "registry.customField" => CustomFields(registry).FirstOrDefault(c => c.Id.Value == id) is { } c ? Doc(reference, c.Version, CustomField(c)) : null,
            _ => null,
        };
    }

    /// <summary>The documents of these objects in one state of the registry, those there are.</summary>
    internal static Dictionary<ConfigObjectRef, ConfigDocument> LoadAll(IRegistryReader registry, IEnumerable<ConfigObjectRef> objects)
    {
        var documents = new Dictionary<ConfigObjectRef, ConfigDocument>();
        foreach (var reference in objects)
        {
            if (Load(registry, reference.Type, reference.Id) is { } document)
            {
                documents[reference] = document;
            }
        }

        return documents;
    }

    /// <summary>Every live document of a type.</summary>
    /// <param name="registry">The registry.</param>
    /// <param name="type">The object type.</param>
    /// <returns>The documents.</returns>
    public static IEnumerable<ConfigDocument> List(IRegistryReader registry, string type)
    {
        ArgumentNullException.ThrowIfNull(registry);
        IEnumerable<Guid> ids = type switch
        {
            "registry.site" => [registry.Site.Id.Value],
            "registry.location" => registry.GetLocationTree().Select(l => l.Id.Value),
            "registry.tagFamily" => registry.GetTagFamilies().Select(f => f.Id.Value),
            "registry.tag" => registry.GetTags().Select(t => t.Id.Value),
            "registry.server" => Servers(registry).Select(s => s.Id.Value),
            "registry.device" => Devices(registry).Select(d => d.Id.Value),
            "registry.link" => Links(registry).Select(k => k.Id.Value),
            "registry.customField" => CustomFields(registry).Select(c => c.Id.Value),
            _ => [],
        };
        foreach (var id in ids)
        {
            if (Load(registry, type, id) is { } document)
            {
                yield return document;
            }
        }
    }

    /// <summary>
    /// The registry change of a draft entry against the live registry, or the reason it cannot be applied (servers are created by
    /// their integration: only updated or deleted here; a device is created from a discovered one, see <see cref="DiscoveredImport"/>).
    /// </summary>
    /// <param name="registry">The live registry.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="published">The custom field definitions as the publish leaves them (<see cref="Definitions"/>), or <see langword="null"/>: the live ones.</param>
    /// <returns>The change.</returns>
    public static Result<RegistryChange> ToChange(IRegistryReader registry, DraftEntry entry, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition>? published = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(entry);
        var id = entry.Ref.Id;
        var c = entry.Content is { } content ? JsonNode.Parse(content.GetRawText())!.AsObject() : null;
        var expected = entry.BaseVersion;
        try
        {
            return (entry.Ref.Type, entry.Operation) switch
            {
                ("registry.site", EntryOperation.Update) => new RegistryChange.UpdateSite(registry.Site with
                {
                    Name = Name(c!) ?? registry.Site.Name,
                    DefaultTimezone = Text(c!, "timeZone") ?? registry.Site.DefaultTimezone,
                    Address = Text(c!, "address"),
                    Coordinates = CoordinatesOf(c!, registry.Site.Coordinates),
                    Appearance = AppearanceOf(c!, registry.Site.Appearance),
                }, expected),
                ("registry.location", EntryOperation.Create or EntryOperation.Update) => new RegistryChange.UpsertLocation(
                    LocationOf(registry, id, c!, published), entry.Operation == EntryOperation.Create ? null : expected),
                ("registry.location", EntryOperation.Delete) => new RegistryChange.DeleteLocation(LocationId.From(id), null, expected),
                ("registry.tagFamily", EntryOperation.Create or EntryOperation.Update) => new RegistryChange.UpsertTagFamily(
                    new TagFamily(TagFamilyId.From(id), Text(c!, "key")!, Name(c!)!, Text(c!, "color"),
                        c!["exclusive"]?.GetValue<bool>() == true ? TagCardinality.ZeroOrOne : TagCardinality.ZeroOrMore, 0),
                    entry.Operation == EntryOperation.Create ? null : expected),
                ("registry.tagFamily", EntryOperation.Delete) => new RegistryChange.DeleteTagFamily(TagFamilyId.From(id), expected),
                ("registry.tag", EntryOperation.Create or EntryOperation.Update) => new RegistryChange.UpsertTag(
                    new Tag(TagId.From(id), TagFamilyId.From(Guid.Parse(Text(c!, "familyId")!)), Text(c!, "key")!, Name(c!)!, Text(c!, "color"), 0),
                    entry.Operation == EntryOperation.Create ? null : expected),
                ("registry.tag", EntryOperation.Delete) => new RegistryChange.DeleteTag(TagId.From(id)),
                ("registry.server", EntryOperation.Update) => new RegistryChange.UpsertServer(ServerOf(registry, id, c!), expected),
                ("registry.server", EntryOperation.Delete) => new RegistryChange.DeleteServer(ServerId.From(id), DeleteDevices: false),
                ("registry.device", EntryOperation.Update) => DeviceChange(registry, id, c!, expected, published),
                ("registry.device", EntryOperation.Delete) => new RegistryChange.DeleteDevice(DeviceId.From(id), DeleteChildren: false),
                ("registry.link", EntryOperation.Create or EntryOperation.Update) => new RegistryChange.UpsertLink(new DeviceLink(LinkId.From(id),
                    Enum.Parse<LinkKind>(Text(c!, "kind")!, ignoreCase: true), DeviceId.From(Guid.Parse(Text(c!, "from")!)), DeviceId.From(Guid.Parse(Text(c!, "to")!)), 0)),
                ("registry.link", EntryOperation.Delete) => new RegistryChange.DeleteLink(LinkId.From(id)),
                ("registry.customField", EntryOperation.Create or EntryOperation.Update) => new RegistryChange.UpsertCustomField(
                    CustomFieldOf(id, c!),
                    entry.Operation == EntryOperation.Create ? null : expected),
                ("registry.customField", EntryOperation.Delete) => new RegistryChange.DeleteCustomField(CustomFieldId.From(id), expected),
                _ => NotSupported(entry),
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or NullReferenceException or KeyNotFoundException or JsonException)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "content_invalid"), ("type", entry.Ref.Type), ("id", id));
        }
    }

    private static Error NotSupported(DraftEntry entry) =>
        Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type), ("module", "Registry"),
            ("operation", entry.Operation.ToString().ToLowerInvariant()));

    private static Location LocationOf(IRegistryReader registry, Guid id, JsonObject c, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition>? published)
    {
        var existing = registry.GetLocation(LocationId.From(id)).TryGetValue(out var l, out _) ? l : null;
        var parent = Text(c, "parentId") is { } p ? LocationId.From(Guid.Parse(p)) : (LocationId?)null;
        var kind = Text(c, "kind") is { } k ? Enum.Parse<LocationKind>(k, ignoreCase: true) : existing?.Kind ?? LocationKind.Zone;
        return new Location(LocationId.From(id), parent, Name(c)!, kind, existing?.Path ?? string.Empty, existing?.Depth ?? 0, Text(c, "timeZone"),
            Text(c, "address"), existing?.Notes, existing?.SortOrder ?? 0, existing?.Version ?? 0)
        {
            CustomFields = LocationFieldsOf(c, published ?? CustomFields(registry).ToDictionary(f => f.Id)),
            Coordinates = CoordinatesOf(c, existing?.Coordinates),
        };
    }

    /// <summary>
    /// The appearance of a site document: without the member the one there is, <c>{}</c> is the standard look. Without <c>colours</c> the
    /// colours there are stay: who does not know them, a client or a document of the version before, does not delete them unseen.
    /// </summary>
    internal static SiteAppearance? AppearanceOf(JsonObject c, SiteAppearance? live)
    {
        if (c["appearance"] is not JsonObject { Count: > 0 } given)
        {
            return c["appearance"] is JsonObject ? null : live;
        }

        var colours = given["colours"] is not JsonObject chosen
            ? live?.Colours
            : chosen.Where(t => t.Value is JsonObject { Count: > 0 })
                .ToDictionary(t => t.Key, t => (IReadOnlyDictionary<string, string>)ColoursOf((JsonObject)t.Value!), StringComparer.Ordinal) is { Count: > 0 } some ? some : null;
        var skin = given["skin"] is JsonValue s && s.TryGetValue(out string? name) ? name : null;
        // Colours are chosen for what is behind them: with the first one the standard skin is a choice too.
        return skin is null && colours is null ? null : new SiteAppearance(skin ?? Skins.Standard) { Colours = colours };
    }

    private static Dictionary<string, string> ColoursOf(JsonObject colours) =>
        colours.Where(c => c.Value is JsonValue v && v.TryGetValue(out string? _)).ToDictionary(c => c.Key, c => c.Value!.GetValue<string>(), StringComparer.Ordinal);

    /// <summary>The coordinates of a document; without the member those there are, half of them is refused.</summary>
    private static GeoPoint? CoordinatesOf(JsonObject c, GeoPoint? live)
    {
        if (GeometryOf(c, "coordinates") is not { } given)
        {
            return live;
        }

        if (given.Latitude is null != given.Longitude is null)
        {
            throw new FormatException("latitude and longitude only together");
        }

        return given.Latitude is { } latitude ? new GeoPoint(latitude, given.Longitude!.Value, null) : null;
    }

    /// <summary>The custom fields of a location document, the whole set by definition; <see langword="null"/>, which leaves them as they are, without the member.</summary>
    private static Dictionary<CustomFieldId, WpValue>? LocationFieldsOf(JsonObject c, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions)
    {
        if (c["customFields"] is not JsonObject fields)
        {
            return null;
        }

        var byKey = definitions.Values.Where(f => f.Target == CustomFieldTarget.Location).DistinctBy(f => f.Key, StringComparer.Ordinal).ToDictionary(f => f.Key, f => f.Id, StringComparer.Ordinal);
        return fields.Where(f => f.Value is not null).ToDictionary(f => byKey[f.Key], f => f.Value!.Deserialize<WpValue>());
    }

    private static CustomFieldDefinition CustomFieldOf(Guid id, JsonObject c) => new(
        CustomFieldId.From(id), Enum.Parse<CustomFieldTarget>(Text(c, "target")!, ignoreCase: true), Text(c, "key")!, Name(c)!, ValueKind(Text(c, "valueType")!),
        c["required"]?.GetValue<bool>() ?? false, c["options"] is JsonArray options ? [.. options.Select(o => o!.GetValue<string>())] : [], 0);

    /// <summary>
    /// The custom field definitions once the creates and updates among <paramref name="entries"/> are applied; an entry that cannot be read
    /// changes nothing here (the document schema reports it). A deleted definition is still there: it goes after the locations and devices are written.
    /// </summary>
    /// <param name="registry">The live registry.</param>
    /// <param name="entries">The entries of the draft.</param>
    /// <returns>The definitions by id.</returns>
    public static IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> Definitions(IRegistryReader registry, IEnumerable<DraftEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(entries);
        var definitions = CustomFields(registry).ToDictionary(f => f.Id);
        foreach (var entry in entries.Where(e => e.Ref.Type == "registry.customField" && e.Operation != EntryOperation.Delete))
        {
            if (ToChange(registry, entry).TryGetValue(out var change, out _) && change is RegistryChange.UpsertCustomField { Definition: var definition })
            {
                definitions[definition.Id] = definition;
            }
        }

        return definitions;
    }

    private static Server ServerOf(IRegistryReader registry, Guid id, JsonObject c)
    {
        var server = registry.GetServer(ServerId.From(id)).Value;
        Same(server.Type.ToString(), Text(c, "type"), "type");
        Same(server.ConnectionId.Value.ToString("D"), Text(c, "connectionId"), "connectionId");
        return server with
        {
            DisplayName = Name(c),
            LocationId = LocationId.From(Guid.Parse(Text(c, "locationId")!)),
            Tags = Ids(c, "tags", TagId.From),
            Enabled = c["enabled"]?.GetValue<bool>() ?? true,
        };
    }

    private static RegistryChange.PatchDevice DeviceChange(IRegistryReader registry, Guid id, JsonObject c, long? expected,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition>? published)
    {
        var device = registry.GetDevice(DeviceId.From(id)).Value;
        Same(device.Type.ToString(), Text(c, "type"), "type");
        Same(device.ServerId.Value.ToString("D"), Text(c, "serverId"), "serverId");
        Same(device.ParentId?.Value.ToString("D"), Text(c, "parentId"), "parentId");

        // Documents from before T3.02i do not name them.
        if (c["nativeId"] is not null)
        {
            Same(device.NativeId, Text(c, "nativeId"), "nativeId");
        }

        if (c["connectionId"] is not null)
        {
            Same(registry.GetServer(device.ServerId).Value.ConnectionId.Value.ToString("D"), Text(c, "connectionId"), "connectionId");
        }

        var patch = new DevicePatch(
            Name: new Optional<LocalizedName?>(Name(c)),
            Location: new Optional<LocationId>(LocationId.From(Guid.Parse(Text(c, "locationId")!))),
            TagsSet: new Optional<IReadOnlyList<TagId>>(Ids(c, "tags", TagId.From)),
            Enabled: new Optional<bool>(c["enabled"]?.GetValue<bool>() ?? true),
            Maintenance: new Optional<bool>(c["maintenance"]?.GetValue<bool>() ?? false),
            AttributesMerge: AttributesOf(device, c),
            CustomFieldsMerge: CustomFieldsOf(device, c, published ?? CustomFields(registry).ToDictionary(f => f.Id)),
            GeometryMerge: GeometryOf(c) is { } g
                ? new Optional<DeviceGeometryPatch?>(new DeviceGeometryPatch(new(g.Latitude), new(g.Longitude), new(g.Azimuth), new(g.FieldOfView), new(g.Range)))
                : default);
        return new RegistryChange.PatchDevice(device.Id, patch, expected);
    }

    /// <summary>The device a draft creates from a discovered one (<see cref="DiscoveredImport"/>): the document's fields, and the rest from the discovered device.</summary>
    internal static Result<Device> NewDevice(IRegistryReader registry, DraftEntry entry, DiscoveredItem item, ServerId server, DeviceId? parent,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition>? published)
    {
        try
        {
            var c = JsonNode.Parse(entry.Content!.Value.GetRawText())!.AsObject();
            var fields = new Dictionary<CustomFieldId, WpValue>();
            foreach (var (key, value) in (c["customFields"] as JsonObject ?? []).Where(f => f.Value is not null))
            {
                if ((published?.Values ?? CustomFields(registry)).FirstOrDefault(f => f.Target == CustomFieldTarget.Device && f.Key == key) is { } definition)
                {
                    fields[definition.Id] = value.Deserialize<WpValue>();
                }
            }

            return new Device(DeviceId.From(entry.Ref.Id), item.Type, server, parent, item.NativeId, Name(c), item.VendorName, LocationId.From(Guid.Parse(Text(c, "locationId")!)),
                Ids(c, "tags", TagId.From), InventoryDevice.AttributesOfDevice(item.VendorAttributes), fields, new HashSet<CapabilityId>(), GeometryOf(c), c["enabled"]?.GetValue<bool>() ?? true,
                c["maintenance"]?.GetValue<bool>() ?? false, Orphaned: false, CreatedAt: default, Version: 0);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or JsonException)
        {
            return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "content_invalid"), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
        }
    }

    /// <summary>
    /// The attributes of a device document as a merge: the document's values, and a null for each live attribute the
    /// document no longer has (removed). A document without <c>attributes</c> leaves them as they are.
    /// </summary>
    private static Optional<IReadOnlyDictionary<string, WpValue>> AttributesOf(Device device, JsonObject c)
    {
        if (c["attributes"] is not JsonObject attributes)
        {
            return default;
        }

        var merge = new Dictionary<string, WpValue>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            merge[key] = value is null ? WpValue.Null : value.Deserialize<WpValue>();
        }

        foreach (var key in device.Attributes.Keys.Where(k => !merge.ContainsKey(k)))
        {
            merge[key] = WpValue.Null;
        }

        return new Optional<IReadOnlyDictionary<string, WpValue>>(merge);
    }

    /// <summary>
    /// The custom fields of a device document as a merge: the member is the whole set (REG §6), so a live value the document does not have is
    /// removed; <c>null</c> counts as left out. A document without the member leaves them as they are.
    /// </summary>
    private static Optional<IReadOnlyDictionary<string, WpValue>> CustomFieldsOf(Device device, JsonObject c, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions)
    {
        if (c["customFields"] is not JsonObject fields)
        {
            return default;
        }

        var merge = device.CustomFields.Keys.Where(definitions.ContainsKey).ToDictionary(id => definitions[id].Key, _ => WpValue.Null, StringComparer.Ordinal);
        foreach (var (key, value) in fields)
        {
            if (value is not null)
            {
                merge[key] = value.Deserialize<WpValue>();
            }
        }

        return new Optional<IReadOnlyDictionary<string, WpValue>>(merge);
    }

    /// <summary>The geometry of a device document, the whole of it (an empty one for a device without), or <see langword="null"/> when the document does not have the member.</summary>
    /// <param name="document">The document.</param>
    /// <param name="name">The member; <c>coordinates</c> of a place are the first two members of a geometry.</param>
    /// <returns>The geometry.</returns>
    internal static DeviceGeometry? GeometryOf(JsonObject document, string name = "geometry")
    {
        if (document[name] is not JsonObject g)
        {
            return null;
        }

        double? Of(string member) => g[member]?.GetValue<double>();
        return new DeviceGeometry(Of("latitude"), Of("longitude"), Of("azimuth"), Of("fieldOfView"), Of("range"));
    }

    /// <summary>Fields owned by the integration cannot change through configuration.</summary>
    private static void Same(string? live, string? document, string field)
    {
        if (!string.Equals(live, document, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"'{field}' is owned by the integration.");
        }
    }

    private static ConfigDocument Doc(ConfigObjectRef reference, long version, JsonObject content) =>
        new(reference, version, Internal.NodeJson.ToElement(content));

    private static JsonObject Site(Site s)
    {
        var o = new JsonObject { ["name"] = NameJson(s.Name), ["timeZone"] = s.DefaultTimezone, ["coordinates"] = CoordinatesJson(s.Coordinates), ["appearance"] = new JsonObject() };
        if (s.Appearance is { } appearance)
        {
            o["appearance"]!["skin"] = appearance.Skin;
            // Always there, so that an older version of the site that is brought back takes them away again.
            o["appearance"]!["colours"] = new JsonObject((appearance.Colours ?? FrozenDictionary<string, IReadOnlyDictionary<string, string>>.Empty).Select(t =>
                KeyValuePair.Create<string, JsonNode?>(t.Key, new JsonObject(t.Value.Select(c => KeyValuePair.Create<string, JsonNode?>(c.Key, c.Value))))));
        }

        if (s.Address is { } address)
        {
            o["address"] = address;
        }

        return o;
    }

    private static JsonObject CoordinatesJson(GeoPoint? point) => GeometryJson(point is { } p ? new DeviceGeometry(p.Latitude, p.Longitude) : null);

    private static JsonObject Location(IRegistryReader registry, Location l)
    {
        var o = new JsonObject { ["name"] = NameJson(l.Name), ["kind"] = Camel(l.Kind.ToString()) };
        if (l.ParentId is { } parent)
        {
            o["parentId"] = parent.Value.ToString("D");
        }

        if (l.Tz is { } tz)
        {
            o["timeZone"] = tz;
        }

        if (l.Address is { } address)
        {
            o["address"] = address;
        }

        // Always there, also when empty (see the device).
        o["customFields"] = CustomFieldsJson(registry, CustomFieldTarget.Location, l.CustomFields);
        o["coordinates"] = CoordinatesJson(l.Coordinates);
        return o;
    }

    private static JsonObject TagFamily(TagFamily f) =>
        new() { ["key"] = f.Key, ["name"] = NameJson(f.Name), ["exclusive"] = f.Cardinality == TagCardinality.ZeroOrOne };

    private static JsonObject Tag(Tag t)
    {
        var o = new JsonObject { ["key"] = t.Key, ["name"] = NameJson(t.Name), ["familyId"] = t.FamilyId.Value.ToString("D") };
        if (t.Color is { } color)
        {
            o["color"] = color;
        }

        return o;
    }

    private static JsonObject Server(Server s)
    {
        var o = new JsonObject
        {
            ["type"] = s.Type.ToString(),
            ["connectionId"] = s.ConnectionId.Value.ToString("D"),
            ["locationId"] = s.LocationId.Value.ToString("D"),
            ["tags"] = new JsonArray([.. s.Tags.Select(t => (JsonNode)t.Value.ToString("D"))]),
            ["enabled"] = s.Enabled,
        };
        if (s.DisplayName is { } name)
        {
            o["name"] = NameJson(name);
        }

        return o;
    }

    private static JsonObject Device(IRegistryReader registry, Device d)
    {
        var o = new JsonObject
        {
            ["type"] = d.Type.ToString(),
            ["serverId"] = d.ServerId.Value.ToString("D"),
            ["nativeId"] = d.NativeId,
            ["locationId"] = d.LocationId.Value.ToString("D"),
            ["tags"] = new JsonArray([.. d.Tags.Select(t => (JsonNode)t.Value.ToString("D"))]),
            ["enabled"] = d.Enabled,
            ["maintenance"] = d.Maintenance,
            ["attributes"] = new JsonObject([.. d.Attributes.OrderBy(a => a.Key, StringComparer.Ordinal)
                .Select(a => KeyValuePair.Create(a.Key, JsonSerializer.SerializeToNode(a.Value)))]),

            // Always there, also when empty: a document without them leaves the device's as they are, and a rollback could not clear them.
            ["customFields"] = CustomFieldsJson(registry, CustomFieldTarget.Device, d.CustomFields),
            ["geometry"] = GeometryJson(d.Geometry),
        };
        if (registry.GetServer(d.ServerId).TryGetValue(out var server, out _))
        {
            o["connectionId"] = server.ConnectionId.Value.ToString("D");
        }

        if (d.ParentId is { } parent)
        {
            o["parentId"] = parent.Value.ToString("D");
        }

        if (d.DisplayName is { } name)
        {
            o["name"] = NameJson(name);
        }

        return o;
    }

    /// <summary>The document of a device to import: what names the discovered device, and what whoever imports it decides.</summary>
    internal static JsonObject ImportDocument(DiscoveredItem item, ServerId server, Guid? parent, Guid location, ImportOverrides? overrides)
    {
        var o = new JsonObject
        {
            ["type"] = item.Type.ToString(),
            ["serverId"] = server.Value.ToString("D"),
            ["connectionId"] = item.ConnectionId.Value.ToString("D"),
            ["nativeId"] = item.NativeId,
            ["locationId"] = location.ToString("D"),
            ["tags"] = new JsonArray([.. (overrides?.Tags ?? []).Select(t => (JsonNode)t.Value.ToString("D"))]),
            ["enabled"] = true,
        };
        if (parent is { } p)
        {
            o["parentId"] = p.ToString("D");
        }

        if (overrides?.DisplayName is { } name)
        {
            o["name"] = NameJson(name);
        }

        return o;
    }

    private static JsonObject Link(DeviceLink k) =>
        new() { ["from"] = k.From.Value.ToString("D"), ["to"] = k.To.Value.ToString("D"), ["kind"] = Camel(k.Kind.ToString()) };

    private static JsonObject CustomFieldsJson(IRegistryReader registry, CustomFieldTarget target, IReadOnlyDictionary<CustomFieldId, WpValue>? values) => values is not { Count: > 0 }
        ? []
        : new JsonObject([.. registry.GetCustomFields(target).Where(f => values.ContainsKey(f.Id)).OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => KeyValuePair.Create(f.Key, JsonSerializer.SerializeToNode(values[f.Id])))]);

    internal static JsonObject GeometryJson(DeviceGeometry? geometry)
    {
        var o = new JsonObject();
        foreach (var (member, value) in new[]
                 {
                     ("latitude", geometry?.Latitude), ("longitude", geometry?.Longitude), ("azimuth", geometry?.Azimuth),
                     ("fieldOfView", geometry?.FieldOfView), ("range", geometry?.Range),
                 })
        {
            if (value is { } number)
            {
                o[member] = number;
            }
        }

        return o;
    }

    private static JsonObject CustomField(CustomFieldDefinition c)
    {
        var o = new JsonObject
        {
            ["key"] = c.Key,
            ["name"] = NameJson(c.Label),
            ["target"] = Camel(c.Target.ToString()),
            ["valueType"] = ValueType(c.Kind),
            ["required"] = c.Required,
        };
        if (c.Kind == CustomFieldKind.Enum)
        {
            o["options"] = new JsonArray([.. c.Options.Select(v => (JsonNode)v)]);
        }

        return o;
    }

    private static JsonObject NameJson(LocalizedName name)
    {
        var o = new JsonObject { ["default"] = name.Default };
        if (name.Translations.Count > 0)
        {
            o["translations"] = new JsonObject([.. name.Translations.OrderBy(t => t.Key, StringComparer.Ordinal)
                .Select(t => KeyValuePair.Create(t.Key, (JsonNode?)t.Value))]);
        }

        return o;
    }

    private static LocalizedName? Name(JsonObject c)
    {
        if (c["name"] is not JsonObject name || name["default"]?.GetValue<string>() is not { } text)
        {
            return null;
        }

        var translations = name["translations"] is JsonObject t
            ? t.ToDictionary(p => p.Key, p => p.Value?.GetValue<string>() ?? string.Empty, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return new LocalizedName(text, translations);
    }

    private static string? Text(JsonObject c, string field) => c[field]?.GetValue<string>();

    private static List<T> Ids<T>(JsonObject c, string field, Func<Guid, T> make) =>
        c[field] is JsonArray items ? [.. items.Select(i => make(Guid.Parse(i!.GetValue<string>())))] : [];

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static string ValueType(CustomFieldKind kind) => kind switch
    {
        CustomFieldKind.Int => "integer",
        CustomFieldKind.Decimal => "decimal",
        CustomFieldKind.Bool => "boolean",
        CustomFieldKind.Date => "date",
        CustomFieldKind.Enum => "enum",
        _ => "string",
    };

    private static CustomFieldKind ValueKind(string type) => type switch
    {
        "integer" => CustomFieldKind.Int,
        "decimal" => CustomFieldKind.Decimal,
        "boolean" => CustomFieldKind.Bool,
        "date" => CustomFieldKind.Date,
        "enum" => CustomFieldKind.Enum,
        _ => CustomFieldKind.String,
    };

    private static IEnumerable<Server> Servers(IRegistryReader registry) =>
        registry.QueryServers(new ServerQuery(), new Kernel.Paging.PageRequest(Kernel.Paging.PageRequest.MaxLimit)).Items;

    internal static IEnumerable<Device> Devices(IRegistryReader registry)
    {
        string? cursor = null;
        do
        {
            var page = registry.QueryDevices(new DeviceQuery(), new Kernel.Paging.PageRequest(Kernel.Paging.PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                yield return device;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private static IEnumerable<DeviceLink> Links(IRegistryReader registry) =>
        Devices(registry).SelectMany(d => registry.GetLinks(d.Id, null, LinkDirection.Outgoing)).DistinctBy(k => k.Id);

    private static IEnumerable<CustomFieldDefinition> CustomFields(IRegistryReader registry) =>
        Enum.GetValues<CustomFieldTarget>().SelectMany(registry.GetCustomFields);
}

/// <summary>The live documents of the registry for <see cref="DocumentObjectType"/> (spec CFG §4).</summary>
/// <param name="registry">The registry.</param>
public sealed class RegistryConfigSource(IRegistryReader registry) : IConfigDocumentSource
{
    /// <inheritdoc />
    public Task<ConfigDocument?> LoadAsync(string type, Guid id, CancellationToken ct) => Task.FromResult(RegistryDocuments.Load(registry, type, id));

    /// <inheritdoc />
    public async IAsyncEnumerable<ConfigDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var document in RegistryDocuments.List(registry, type))
        {
            ct.ThrowIfCancellationRequested();
            yield return document;
            await Task.Yield();
        }
    }
}

/// <summary>
/// Applies the published <c>registry.*</c> entries (spec CFG §7.1) as one registry batch written in the publish
/// transaction (revision and <c>registry.changed</c> outbox record included); the registry shows it after the commit.
/// </summary>
/// <param name="registry">The live registry.</param>
/// <param name="writer">The registry's transactional writer.</param>
/// <param name="discovered">The discovered devices a draft can import.</param>
public sealed class RegistryConfigApplier(IRegistryReader registry, IRegistryTransactionalWriter writer, IDiscoveredDevices discovered) : IConfigApplier
{
    private const string LocationType = "registry.location";

    private readonly Dictionary<ChangeSetId, IPreparedRegistryBatch> _prepared = [];

    /// <inheritdoc />
    public string Module => "Registry";

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var changes = new List<RegistryChange>(entries.Count);
        var definitions = RegistryDocuments.Definitions(registry, entries);

        // Looked at again in this transaction, and marked as imported with it: what the draft was checked against may be gone.
        var creates = DiscoveredImport.Creates(entries).ToList();
        var import = creates.Count == 0 ? null : new DiscoveredImport(registry,
            await discovered.TakeAsync([.. creates.Select(DiscoveredDeviceRules.KeyOf).OfType<DiscoveredKey>()], connection, transaction, ct).ConfigureAwait(false), entries);
        foreach (var entry in InOrder(entries))
        {
            var made = import is not null && entry is { Ref.Type: DiscoveredDeviceRules.DeviceType, Operation: EntryOperation.Create }
                ? import.DeviceOf(entry, definitions).Map(RegistryChange (device) => new RegistryChange.UpsertDevice(device))
                : RegistryDocuments.ToChange(registry, entry, definitions);
            if (!made.TryGetValue(out var change, out var error))
            {
                return error;
            }

            changes.Add(change);
        }

        var before = RegistryDocuments.LoadAll(registry, entries.Select(e => e.Ref));
        var batchContext = new ChangeContext(context.Actor, context.Origin, context.ChangeSet, context.Comment);
        if (!(await writer.PrepareAsync(new RegistryChangeBatch(changes), batchContext, connection, transaction, ct).ConfigureAwait(false))
            .TryGetValue(out var prepared, out var refused))
        {
            return refused;
        }

        lock (_prepared)
        {
            _prepared[context.ChangeSet] = prepared;
        }

        // The registry shows the state before until the commit, and no other write comes between.
        var cleared = entries.Where(e => e is { Ref.Type: "registry.customField", Operation: EntryOperation.Delete }).ToDictionary(e => e.Ref, _ => 0);
        if (cleared.Count > 0)
        {
            var held = RegistryDocuments.Devices(registry).Where(d => prepared.Staged.GetDevice(d.Id).IsSuccess).SelectMany(d => d.CustomFields.Keys)
                .Concat(registry.GetLocationTree().Where(l => prepared.Staged.GetLocation(l.Id).IsSuccess).SelectMany(l => l.CustomFields?.Keys ?? []));
            foreach (var field in held.Select(f => new ConfigObjectRef("registry.customField", f.Value)).Where(cleared.ContainsKey))
            {
                cleared[field]++;
            }
        }

        var written = RegistryDocuments.LoadAll(prepared.Staged, entries.Where(e => e.Operation != EntryOperation.Delete).Select(e => e.Ref));
        return entries.Select(e =>
        {
            var after = written.GetValueOrDefault(e.Ref);
            return new AppliedEntry(e.Ref, e.Operation, after?.Version ?? 0, before.GetValueOrDefault(e.Ref)?.Content, after?.Content) { ValuesDeleted = cleared.TryGetValue(e.Ref, out var count) ? count : null };
        }).ToList();
    }

    /// <summary>
    /// The entries in an order the registry takes: a location is written after the one it is in, and a location or device is deleted after what
    /// is under it. The ids do not say so: those of an import are made in the same moment.
    /// </summary>
    private IEnumerable<DraftEntry> InOrder(IReadOnlyList<DraftEntry> entries)
    {
        var parents = entries.Where(e => e.Ref.Type == LocationType && e.Operation != EntryOperation.Delete)
            .ToDictionary(e => e.Ref.Id, e => Guid.TryParse(DiscoveredDeviceRules.Text(e.Content, "parentId"), out var parent) ? parent : (Guid?)null);
        return
        [
            .. entries.Where(e => e.Operation != EntryOperation.Delete).GroupBy(e => e.Ref.Type, StringComparer.Ordinal)
                .SelectMany(g => g.Key == LocationType ? g.OrderBy(e => Depth(e.Ref.Id, id => parents.GetValueOrDefault(id))) : g.AsEnumerable()),
            .. entries.Where(e => e.Operation == EntryOperation.Delete).GroupBy(e => e.Ref.Type, StringComparer.Ordinal)
                .SelectMany(g => g.Key switch
                {
                    LocationType => g.OrderByDescending(e => Depth(e.Ref.Id, id => registry.GetLocation(LocationId.From(id)).TryGetValue(out var l, out _) ? l.ParentId?.Value : null)),
                    DiscoveredDeviceRules.DeviceType => g.OrderByDescending(e => Depth(e.Ref.Id, id => registry.GetDevice(DeviceId.From(id)).TryGetValue(out var d, out _) ? d.ParentId?.Value : null)),
                    _ => g.AsEnumerable(),
                }),
        ];
    }

    /// <summary>How many objects are above one; a circle (which the registry refuses) ends too.</summary>
    private static int Depth(Guid id, Func<Guid, Guid?> parentOf)
    {
        const int max = 64;
        var depth = 0;
        for (var at = parentOf(id); at is { } parent && depth < max; at = parentOf(parent))
        {
            depth++;
        }

        return depth;
    }

    /// <inheritdoc />
    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        Take(context.ChangeSet)?.Complete();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        Take(context.ChangeSet)?.Abort();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct) => ValueTask.CompletedTask; // the registry reloads from its own records (M9)

    private IPreparedRegistryBatch? Take(ChangeSetId changeSet)
    {
        lock (_prepared)
        {
            return _prepared.Remove(changeSet, out var prepared) ? prepared : null;
        }
    }
}
