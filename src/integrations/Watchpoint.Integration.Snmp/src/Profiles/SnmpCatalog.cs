using System.Text.Json;

namespace Watchpoint.Integration.Snmp.Profiles;

/// <summary>The value type of a capability property.</summary>
internal enum PropertyKind
{
    Enum,
    Decimal,
    Integer,
    Boolean,
    String,
    Timestamp,
    List,
}

/// <summary>A capability property a profile may write.</summary>
/// <param name="Path">The property path (<c>capability.property</c>).</param>
/// <param name="Kind">The value type.</param>
/// <param name="EnumCodes">The enumeration codes, for <see cref="PropertyKind.Enum"/>.</param>
internal sealed record CatalogProperty(string Path, PropertyKind Kind, IReadOnlySet<string> EnumCodes);

/// <summary>A device type a profile may create, with its capabilities and attributes.</summary>
/// <param name="Id">The type id.</param>
/// <param name="Capabilities">The capability ids.</param>
/// <param name="Attributes">The attribute names.</param>
/// <param name="NumericAttributes">The attributes whose schema type is <c>integer</c> or <c>number</c>.</param>
internal sealed record CatalogType(string Id, IReadOnlySet<string> Capabilities, IReadOnlySet<string> Attributes, IReadOnlySet<string> NumericAttributes);

/// <summary>
/// The device types, properties, events and commands that profiles may reference (the "known types" check of C-MODBUS §5.2):
/// the package's own types and capabilities (embedded) plus the core library types SNMP profiles commonly use.
/// </summary>
internal sealed class SnmpCatalog
{
    private static readonly Lazy<SnmpCatalog> _default = new(Load);

    private readonly Dictionary<string, CatalogType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CatalogProperty> _properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> _events = new(StringComparer.Ordinal);
    private readonly HashSet<string> _commands = new(StringComparer.Ordinal);

    private SnmpCatalog()
    {
    }

    /// <summary>Gets the catalog of this package.</summary>
    public static SnmpCatalog Default => _default.Value;

    public IReadOnlyDictionary<string, CatalogType> Types => _types;

    public IReadOnlyDictionary<string, CatalogProperty> Properties => _properties;

    public IReadOnlySet<string> Events => _events;

    public IReadOnlySet<string> Commands => _commands;

    /// <summary>Gets whether a device type has the capability a path (<c>capability.member</c>) belongs to.</summary>
    public bool TypeHas(string typeId, string path)
    {
        var dot = path.LastIndexOf('.');
        return dot > 0 && _types.TryGetValue(typeId, out var type) && type.Capabilities.Contains(path[..dot]);
    }

    private static SnmpCatalog Load()
    {
        var catalog = new SnmpCatalog();

        // Core library types and capabilities (types/ at the repository root) that SNMP profiles use.
        catalog.AddType("generic.server", ["health"], []);
        catalog.AddType("generic.analog-input", ["health", "measurement"], ["unit", "min", "max"], ["min", "max"]);
        catalog.AddType("generic.binary-input", ["health", "binaryValue"], ["trueLabel", "falseLabel"]);
        catalog.AddProperty("health.connectivity", PropertyKind.Enum, "online", "degraded", "offline", "unknown");
        catalog.AddProperty("health.lastContact", PropertyKind.Timestamp);
        catalog.AddProperty("measurement.value", PropertyKind.Decimal);
        catalog.AddProperty("binaryValue.value", PropertyKind.Boolean);
        catalog.AddProperty("battery.level", PropertyKind.Decimal);
        catalog.AddProperty("battery.low", PropertyKind.Boolean);
        catalog._events.UnionWith(["measurement.thresholdCrossed", "binaryValue.changed", "battery.low", "battery.restored"]);

        var assembly = typeof(SnmpCatalog).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (name.StartsWith("capabilities/", StringComparison.Ordinal))
            {
                using var document = Read(name);
                catalog.AddCapability(document.RootElement);
            }
            else if (name.StartsWith("types/", StringComparison.Ordinal))
            {
                using var document = Read(name);
                var root = document.RootElement;
                var properties = root.TryGetProperty("attributes", out var a) && a.TryGetProperty("properties", out var p)
                    ? p.EnumerateObject().ToArray()
                    : [];
                var numeric = properties.Where(o => o.Value.TryGetProperty("type", out var t) && t.GetString() is "integer" or "number").Select(o => o.Name);
                catalog.AddType(root.GetProperty("id").GetString()!, [.. root.GetProperty("capabilities").EnumerateArray().Select(c => c.GetProperty("id").GetString()!)],
                    [.. properties.Select(o => o.Name)], [.. numeric]);
            }
        }

        return catalog;

        JsonDocument Read(string resource)
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            return JsonDocument.Parse(stream);
        }
    }

    private void AddType(string id, string[] capabilities, string[] attributes, string[]? numeric = null) =>
        _types[id] = new CatalogType(id, new HashSet<string>(capabilities, StringComparer.Ordinal), new HashSet<string>(attributes, StringComparer.Ordinal),
            new HashSet<string>(numeric ?? [], StringComparer.Ordinal));

    private void AddProperty(string path, PropertyKind kind, params string[] codes) =>
        _properties[path] = new CatalogProperty(path, kind, new HashSet<string>(codes, StringComparer.Ordinal));

    private void AddCapability(JsonElement capability)
    {
        var id = capability.GetProperty("id").GetString()!;
        foreach (var property in capability.GetProperty("properties").EnumerateArray())
        {
            var kind = property.GetProperty("valueType").GetString() switch
            {
                "enum" => PropertyKind.Enum,
                "decimal" => PropertyKind.Decimal,
                "integer" => PropertyKind.Integer,
                "boolean" => PropertyKind.Boolean,
                "timestamp" => PropertyKind.Timestamp,
                "list" => PropertyKind.List,
                _ => PropertyKind.String,
            };
            var codes = property.TryGetProperty("enumValues", out var values) ? values.EnumerateArray().Select(v => v.GetProperty("code").GetString()!).ToArray() : [];
            AddProperty(id + "." + property.GetProperty("id").GetString(), kind, codes);
        }

        foreach (var e in capability.GetProperty("events").EnumerateArray())
        {
            _events.Add(id + "." + e.GetProperty("id").GetString());
        }

        foreach (var c in capability.GetProperty("commands").EnumerateArray())
        {
            _commands.Add(id + "." + c.GetProperty("id").GetString());
        }
    }
}
