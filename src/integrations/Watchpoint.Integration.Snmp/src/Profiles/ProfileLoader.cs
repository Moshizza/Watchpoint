using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using static Watchpoint.Integration.Sdk.Settings.JsonFields;

namespace Watchpoint.Integration.Snmp.Profiles;

/// <summary>Loads and validates device profiles (C-SNMP §4): OIDs resolve, types, properties, events and commands are known.</summary>
internal static class ProfileLoader
{
    public const string AgentType = "snmp.agent";

    /// <summary>The type of each agent's implicit device (native id <c>agent</c>) that carries agent-level properties and events.</summary>
    public const string AgentDeviceType = "snmp.device";

    /// <summary>The native id of each agent's implicit device.</summary>
    public const string AgentDeviceId = "agent";
    public const string MibMissingCode = "snmp.profile.mib_missing";
    public const string OidUnresolvedCode = "snmp.profile.oid_unresolved";
    public const string TypeUnknownCode = "snmp.profile.type_unknown";
    public const string PropertyUnknownCode = "snmp.profile.property_unknown";
    public const string AttributeUnknownCode = "snmp.profile.attribute_unknown";
    public const string EventUnknownCode = "snmp.profile.event_unknown";
    public const string CommandUnknownCode = "snmp.profile.command_unknown";
    public const string DeviceUnknownCode = "snmp.profile.device_unknown";
    public const string FilterInvalidCode = "snmp.profile.filter_invalid";
    public const string TemplateInvalidCode = "snmp.profile.template_invalid";
    public const string MapInvalidCode = "snmp.profile.map_invalid";
    public const string TargetRequiredCode = "snmp.profile.target_required";

    private static readonly Regex _id = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly string[] _rates = ["counter32", "counter64"];
    private static readonly string[] _modes = ["value", "contactOnly"];
    private static readonly string[] _setTypes = ["Integer32", "OctetString", "IpAddress", "Unsigned32", "TimeTicks", "Gauge32", "ObjectIdentifier"];
    private static readonly Lazy<List<(string Id, string Json)>> _builtIn = new(ReadBuiltIn);

    /// <summary>Gets the ids of the built-in profiles.</summary>
    public static IEnumerable<string> BuiltInIds => _builtIn.Value.Select(b => b.Id);

    /// <summary>Loads the built-in profiles and the site profiles; errors carry <c>/profiles/n/…</c> paths (built-ins: <c>profiles/&lt;id&gt;.json/…</c>).</summary>
    public static Dictionary<string, DeviceProfile> Load(MibRepository mibs, IReadOnlyList<JsonElement> siteProfiles, List<FieldError> errors)
    {
        var profiles = new Dictionary<string, DeviceProfile>(StringComparer.Ordinal);
        foreach (var (id, json) in _builtIn.Value)
        {
            using var document = JsonDocument.Parse(json);
            if (Parse(document.RootElement, "profiles/" + id + ".json", mibs, builtIn: true, errors) is { } profile)
            {
                profiles[profile.Id] = profile;
            }
        }

        for (var i = 0; i < siteProfiles.Count; i++)
        {
            var path = At("/profiles", i);
            if (Parse(siteProfiles[i], path, mibs, builtIn: false, errors) is not { } profile)
            {
                continue;
            }

            if (!profiles.TryAdd(profile.Id, profile))
            {
                errors.Add(CommonErrors.DuplicateAt(path + "/id", profile.Id));
            }
        }

        return profiles;
    }

    /// <summary>Parses and validates one profile.</summary>
    public static DeviceProfile? Parse(JsonElement json, string path, MibRepository mibs, bool builtIn, List<FieldError> errors)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "object"));
            return null;
        }

        var count = errors.Count;
        var context = new Context(mibs, SnmpCatalog.Default, errors);
        var id = String(json, "id", path + "/id", 64, true, errors);
        if (id is not null && !_id.IsMatch(id))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path + "/id", _id.ToString()));
        }

        var name = ParseName(json, path, errors);
        var requires = Strings(json, "requires", path + "/requires", 50, 128, errors);
        for (var i = 0; i < requires.Count; i++)
        {
            if (!mibs.Modules.ContainsKey(requires[i]))
            {
                errors.Add(FieldError.Create(At(path + "/requires", i), ErrorCode.FromTrusted(MibMissingCode), ("module", requires[i])));
            }
        }

        // Unresolvable OIDs in a profile whose required modules are missing would repeat the same cause: report the module only.
        if (errors.Count > count)
        {
            return null;
        }

        var devices = ParseDevices(json, path, context);
        var scalars = ParseScalars(json, path, devices, context);
        var tables = ParseTables(json, path, context);
        var traps = ParseTraps(json, path, context);
        return errors.Count > count || id is null
            ? null
            : new DeviceProfile(id, name ?? new Dictionary<string, string> { ["en"] = id }, requires, devices, scalars, tables, traps, builtIn);
    }

    private static List<(string Id, string Json)> ReadBuiltIn()
    {
        var assembly = typeof(ProfileLoader).Assembly;
        var list = new List<(string, string)>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("profiles/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            list.Add((resource["profiles/".Length..^".json".Length], reader.ReadToEnd()));
        }

        return list;
    }

    private static Dictionary<string, string>? ParseName(JsonElement json, string path, List<FieldError> errors)
    {
        if (!Present(json, "name"))
        {
            return null;
        }

        var value = json.GetProperty("name");
        if (value.ValueKind == JsonValueKind.String)
        {
            return new Dictionary<string, string> { ["en"] = value.GetString()! };
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path + "/name", "object"));
            return null;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var language in value.EnumerateObject())
        {
            if (String(value, language.Name, path + "/name/" + language.Name, 200, true, errors) is { } text)
            {
                names[language.Name] = text;
            }
        }

        return names;
    }

    private static List<ProfileDevice> ParseDevices(JsonElement json, string path, Context context)
    {
        var devices = new List<ProfileDevice>();
        var items = Array(json, "devices", path + "/devices", 50, context.Errors);
        for (var i = 0; i < items.Count; i++)
        {
            var at = At(path + "/devices", i);
            var nativeId = String(items[i], "nativeId", at + "/nativeId", 64, true, context.Errors);
            if (nativeId is not null && (!_id.IsMatch(nativeId) || nativeId == AgentDeviceId))
            {
                context.Errors.Add(CommonErrors.InvalidFormatAt(at + "/nativeId", _id.ToString()));
                nativeId = null;
            }

            var type = context.Type(items[i], at + "/type");
            var name = context.Template(items[i], "name", at + "/name", required: false);
            if (nativeId is not null && type is not null)
            {
                devices.Add(new ProfileDevice(nativeId, type, name ?? ProfileTemplate.Parse(nativeId, _ => null, out _)!));
            }
        }

        return devices;
    }

    private static List<ScalarMapping> ParseScalars(JsonElement json, string path, List<ProfileDevice> devices, Context context)
    {
        var scalars = new List<ScalarMapping>();
        var items = Array(json, "scalars", path + "/scalars", 200, context.Errors);
        for (var i = 0; i < items.Count; i++)
        {
            var at = At(path + "/scalars", i);
            var device = String(items[i], "device", at + "/device", 64, false, context.Errors);
            var type = AgentDeviceType;
            var attributeType = AgentType;
            if (device is not null)
            {
                if (devices.FirstOrDefault(d => d.NativeId == device) is { } declared)
                {
                    type = declared.Type;
                    attributeType = declared.Type;
                }
                else
                {
                    context.Errors.Add(FieldError.Create(at + "/device", ErrorCode.FromTrusted(DeviceUnknownCode), ("device", device)));
                    continue;
                }
            }

            if (context.Mapping(items[i], at, type, table: false, attributeType) is { } mapping)
            {
                scalars.Add(new ScalarMapping(mapping, device));
            }
        }

        return scalars;
    }

    private static List<TableMapping> ParseTables(JsonElement json, string path, Context context)
    {
        var tables = new List<TableMapping>();
        var items = Array(json, "tables", path + "/tables", 50, context.Errors);
        for (var i = 0; i < items.Count; i++)
        {
            var at = At(path + "/tables", i);
            var item = items[i];
            var count = context.Errors.Count;
            var id = String(item, "id", at + "/id", 64, true, context.Errors);
            if (id is not null && tables.Any(t => t.Id == id))
            {
                context.Errors.Add(CommonErrors.DuplicateAt(at + "/id", id));
            }

            var indexOid = context.Oid(item, "indexOid", at + "/indexOid", required: true);
            var device = Present(item, "device") ? item.GetProperty("device") : default;
            if (device.ValueKind != JsonValueKind.Object)
            {
                context.Errors.Add(CommonErrors.RequiredAt(at + "/device"));
                continue;
            }

            var type = context.Type(device, at + "/device/type");
            var nativeId = context.Template(device, "nativeId", at + "/device/nativeId", required: true);
            var name = context.Template(device, "name", at + "/device/name", required: false);
            ProfileFilter? include = null;
            if (String(device, "include", at + "/device/include", 1000, false, context.Errors) is { } filterText)
            {
                include = ProfileFilter.Parse(filterText, context.Resolve, out var error);
                if (include is null)
                {
                    context.Errors.Add(FieldError.Create(at + "/device/include", ErrorCode.FromTrusted(FilterInvalidCode), ("error", error ?? string.Empty)));
                }
            }

            var columns = new List<ValueMapping>();
            var columnItems = Array(item, "columns", at + "/columns", 100, context.Errors);
            for (var c = 0; c < columnItems.Count; c++)
            {
                if (type is not null && context.Mapping(columnItems[c], At(at + "/columns", c), type, table: true) is { } column)
                {
                    columns.Add(column);
                }
            }

            var commands = ParseCommands(item, at, type, context);
            if (context.Errors.Count > count || id is null || indexOid is null || type is null || nativeId is null)
            {
                continue;
            }

            var walk = new List<string>();
            void Need(string oid)
            {
                if (oid != ProfileTemplate.IndexReference && !walk.Contains(oid, StringComparer.Ordinal))
                {
                    walk.Add(oid);
                }
            }

            foreach (var column in columns)
            {
                Need(column.Oid);
                if (column.PercentOf is { } other)
                {
                    Need(other);
                }
            }

            foreach (var reference in nativeId.References.Concat(name?.References ?? []).Concat(include?.References ?? []))
            {
                Need(reference);
            }

            if (walk.Count == 0)
            {
                Need(indexOid);
            }

            tables.Add(new TableMapping(id, indexOid, nativeId, type, name ?? nativeId, include, columns, commands) { WalkColumns = walk });
        }

        return tables;
    }

    private static Dictionary<string, IReadOnlyList<SetTemplate>> ParseCommands(JsonElement table, string at, string? type, Context context)
    {
        var commands = new Dictionary<string, IReadOnlyList<SetTemplate>>(StringComparer.Ordinal);
        if (!Present(table, "commands"))
        {
            return commands;
        }

        var value = table.GetProperty("commands");
        if (value.ValueKind != JsonValueKind.Object)
        {
            context.Errors.Add(CommonErrors.InvalidFormatAt(at + "/commands", "object"));
            return commands;
        }

        foreach (var command in value.EnumerateObject())
        {
            var path = at + "/commands/" + command.Name;
            if (!context.Catalog.Commands.Contains(command.Name) || (type is not null && !context.Catalog.TypeHas(type, command.Name)))
            {
                context.Errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(CommandUnknownCode), ("command", command.Name)));
                continue;
            }

            var sets = new List<SetTemplate>();
            var items = Array(command.Value, "set", path + "/set", 20, context.Errors);
            if (items.Count == 0)
            {
                context.Errors.Add(CommonErrors.RequiredAt(path + "/set"));
            }

            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var itemPath = At(path + "/set", i);
                var oid = context.OidTemplate(item, "oid", itemPath + "/oid");
                var setType = Enum(item, "type", itemPath + "/type", null, _setTypes, context.Errors);
                if (setType is null && !Present(item, "type"))
                {
                    context.Errors.Add(CommonErrors.RequiredAt(itemPath + "/type"));
                }

                string? text = null;
                if (!Present(item, "value"))
                {
                    context.Errors.Add(CommonErrors.RequiredAt(itemPath + "/value"));
                }
                else
                {
                    var raw = item.GetProperty("value");
                    text = raw.ValueKind switch
                    {
                        JsonValueKind.String => raw.GetString(),
                        JsonValueKind.Number => raw.GetRawText(),
                        _ => null,
                    };
                    if (text is null)
                    {
                        context.Errors.Add(CommonErrors.InvalidFormatAt(itemPath + "/value", "string or number"));
                    }
                }

                if (oid is not null && setType is not null && text is not null)
                {
                    sets.Add(new SetTemplate(oid, System.Enum.Parse<SnmpValueType>(setType == "Unsigned32" ? "Gauge32" : setType), text));
                }
            }

            commands[command.Name] = sets;
        }

        return commands;
    }

    private static List<TrapMapping> ParseTraps(JsonElement json, string path, Context context)
    {
        var traps = new List<TrapMapping>();
        var items = Array(json, "traps", path + "/traps", 200, context.Errors);
        for (var i = 0; i < items.Count; i++)
        {
            var at = At(path + "/traps", i);
            var item = items[i];
            var count = context.Errors.Count;
            var symbol = String(item, "notification", at + "/notification", 256, true, context.Errors);
            var oid = context.Oid(item, "notification", at + "/notification", required: false);
            var device = context.Template(item, "device", at + "/device", required: false);
            var eventPath = String(item, "event", at + "/event", 128, true, context.Errors);
            if (eventPath is not null && !context.Catalog.Events.Contains(eventPath))
            {
                context.Errors.Add(FieldError.Create(at + "/event", ErrorCode.FromTrusted(EventUnknownCode), ("event", eventPath)));
            }

            var payload = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Present(item, "payload"))
            {
                var value = item.GetProperty("payload");
                if (value.ValueKind != JsonValueKind.Object)
                {
                    context.Errors.Add(CommonErrors.InvalidFormatAt(at + "/payload", "object"));
                }
                else
                {
                    foreach (var field in value.EnumerateObject())
                    {
                        if (context.Oid(value, field.Name, at + "/payload/" + field.Name, required: true) is { } fieldOid)
                        {
                            payload[field.Name] = fieldOid;
                        }
                    }
                }
            }

            if (context.Errors.Count == count && symbol is not null && oid is not null && eventPath is not null)
            {
                traps.Add(new TrapMapping(oid, symbol, device, eventPath, payload));
            }
        }

        return traps;
    }

    /// <summary>Validation context: MIB resolution and the catalog.</summary>
    private sealed class Context(MibRepository mibs, SnmpCatalog catalog, List<FieldError> errors)
    {
        public SnmpCatalog Catalog => catalog;

        public List<FieldError> Errors => errors;

        public string? Resolve(string symbol) => ProfileOids.Resolve(mibs, symbol);

        /// <summary>Resolves an OID field; failures name the missing module when the symbol's module is not loaded.</summary>
        public string? Oid(JsonElement item, string name, string path, bool required)
        {
            var symbol = String(item, name, path, 256, required, errors);
            return symbol is null ? null : Oid(symbol, path);
        }

        public string? Oid(string symbol, string path)
        {
            if (Resolve(symbol) is { } oid)
            {
                return oid;
            }

            var separator = symbol.IndexOf("::", StringComparison.Ordinal);
            if (separator > 0 && !mibs.Modules.ContainsKey(symbol[..separator]))
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(MibMissingCode), ("module", symbol[..separator])));
            }
            else
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(OidUnresolvedCode), ("oid", symbol)));
            }

            return null;
        }

        public string? Type(JsonElement item, string path)
        {
            var type = String(item, "type", path, 128, true, errors);
            if (type is not null && !catalog.Types.ContainsKey(type))
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(TypeUnknownCode), ("type", type)));
                return null;
            }

            return type;
        }

        public ProfileTemplate? Template(JsonElement item, string name, string path, bool required)
        {
            var text = String(item, name, path, 256, required, errors);
            if (text is null)
            {
                return null;
            }

            var template = ProfileTemplate.Parse(text, Resolve, out var error);
            if (template is null)
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(TemplateInvalidCode), ("error", error ?? string.Empty)));
            }

            return template;
        }

        /// <summary>
        /// Parses an OID template such as <c>IF-MIB::ifAdminStatus.{index}</c>: the literal prefix before the first reference is resolved
        /// to its numeric OID, so the rendered text is a numeric OID.
        /// </summary>
        public ProfileTemplate? OidTemplate(JsonElement item, string name, string path)
        {
            var text = String(item, name, path, 256, true, errors);
            if (text is null)
            {
                return null;
            }

            var brace = text.IndexOf('{', StringComparison.Ordinal);
            var prefix = (brace < 0 ? text : text[..brace]).TrimEnd('.');
            if (prefix.Length > 0)
            {
                if (Oid(prefix, path) is not { } numeric)
                {
                    return null;
                }

                text = brace < 0 ? numeric : numeric + "." + text[brace..];
            }

            var template = ProfileTemplate.Parse(text, Resolve, out var error);
            if (template is null)
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(TemplateInvalidCode), ("error", error ?? string.Empty)));
            }

            return template;
        }

        public ValueMapping? Mapping(JsonElement item, string path, string type, bool table, string? attributeType = null)
        {
            attributeType ??= type;
            var count = errors.Count;
            var symbol = String(item, "oid", path + "/oid", 256, true, errors);
            var oid = symbol is null ? null : Oid(symbol, path + "/oid");
            var mode = Enum(item, "mode", path + "/mode", "value", _modes, errors) == "contactOnly" ? ValueMode.ContactOnly : ValueMode.Value;
            var property = String(item, "property", path + "/property", 128, false, errors);
            var attribute = String(item, "attribute", path + "/attribute", 64, false, errors);
            CatalogProperty? target = null;
            if (property is not null)
            {
                if (!catalog.Properties.TryGetValue(property, out target) || !catalog.TypeHas(type, property))
                {
                    errors.Add(FieldError.Create(path + "/property", ErrorCode.FromTrusted(PropertyUnknownCode), ("property", property), ("type", type)));
                }
            }

            if (attribute is not null && !(catalog.Types.TryGetValue(attributeType, out var t) && t.Attributes.Contains(attribute)))
            {
                errors.Add(FieldError.Create(path + "/attribute", ErrorCode.FromTrusted(AttributeUnknownCode), ("attribute", attribute), ("type", attributeType)));
            }

            if (mode == ValueMode.Value && property is null && attribute is null)
            {
                errors.Add(FieldError.Create(path, ErrorCode.FromTrusted(TargetRequiredCode)));
            }

            var map = ParseMap(item, path, target);
            var rate = Enum(item, "rate", path + "/rate", null, _rates, errors) switch
            {
                "counter32" => RateKind.Counter32,
                "counter64" => RateKind.Counter64,
                _ => RateKind.None,
            };
            var scale = Number(item, "scale", path + "/scale", errors) ?? 1;
            var offset = Number(item, "offset", path + "/offset", errors) ?? 0;
            var unit = String(item, "unit", path + "/unit", 32, false, errors);
            string? percentOf = null;
            if (Present(item, "percentOf"))
            {
                if (!table)
                {
                    errors.Add(CommonErrors.NotAllowedAt(path + "/percentOf", []));
                }
                else
                {
                    percentOf = Oid(item, "percentOf", path + "/percentOf", required: true);
                }
            }

            if (target is not null && (rate != RateKind.None || percentOf is not null) && target.Kind is not (PropertyKind.Decimal or PropertyKind.Integer))
            {
                errors.Add(FieldError.Create(path + "/rate", ErrorCode.FromTrusted(MapInvalidCode), ("property", target.Path)));
            }

            if (errors.Count > count || oid is null)
            {
                return null;
            }

            var node = mibs.Find(oid);
            var mibType = node is null ? null : mibs.TypeOf(node);
            return new ValueMapping(symbol!, oid, property, attribute, mode, map, rate, scale, offset, unit, percentOf, mibType?.Enums, mibType?.DisplayHint);
        }

        private Dictionary<string, string>? ParseMap(JsonElement item, string path, CatalogProperty? target)
        {
            if (!Present(item, "map"))
            {
                return null;
            }

            var value = item.GetProperty("map");
            if (value.ValueKind != JsonValueKind.Object)
            {
                errors.Add(CommonErrors.InvalidFormatAt(path + "/map", "object"));
                return null;
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in value.EnumerateObject())
            {
                var text = entry.Value.ValueKind switch
                {
                    JsonValueKind.String => entry.Value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => entry.Value.GetRawText(),
                    _ => null,
                };
                var valid = text is not null && target switch
                {
                    { Kind: PropertyKind.Enum } => target.EnumCodes.Contains(text),
                    { Kind: PropertyKind.Boolean } => text is "true" or "false",
                    { Kind: PropertyKind.Decimal or PropertyKind.Integer } => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                    _ => true,
                };
                if (!valid)
                {
                    errors.Add(FieldError.Create(path + "/map/" + entry.Name, ErrorCode.FromTrusted(MapInvalidCode), ("value", text ?? entry.Value.GetRawText())));
                    continue;
                }

                map[entry.Name] = text!;
            }

            return map;
        }
    }
}
