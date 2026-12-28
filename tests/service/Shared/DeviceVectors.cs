using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Testing.Shared;

/// <summary>A case: an expression about a device, and what it gives.</summary>
/// <param name="Id">The id.</param>
/// <param name="Type">The type of the device.</param>
/// <param name="CompiledFor">The types the expression is compiled for: all, or only that of the device.</param>
/// <param name="State">Its state, when it has one.</param>
/// <param name="Source">The expression.</param>
/// <param name="Result">What it gives.</param>
/// <param name="Stored">It is refused as new text, and goes on when it is stored.</param>
/// <param name="NewPlan">Whether a new plan with it is accepted.</param>
internal sealed record DeviceVector(string Id, DeviceTypeDefinition Type, IReadOnlyList<DeviceTypeDefinition> CompiledFor, DeviceState? State, string Source, bool Result, bool Stored, bool NewPlan)
{
    /// <summary>The registry entry of the device.</summary>
    /// <param name="device">Any device.</param>
    /// <returns>That device as the case has it.</returns>
    public Device Of(Device device) => device with
    {
        Type = Type.Ref, DisplayName = LocalizedName.Of("Main"), Enabled = true, Maintenance = false, Attributes = new Dictionary<string, WpValue> { ["wing"] = WpValue.String("north") },
    };
}

/// <summary>What <c>device</c> answers, the same wherever expressions run (spec EXP §9, <c>tests/expressions/devices</c>); the plans of the UI read the same file.</summary>
internal sealed class DeviceVectors
{
    private static readonly SemVersion _version = new(1, 0, 0);

    /// <summary>The cases.</summary>
    public required IReadOnlyList<DeviceVector> Vectors { get; init; }

    /// <summary>Reads the cases.</summary>
    /// <param name="now">The time of the evaluation.</param>
    /// <returns>The vectors.</returns>
    public static DeviceVectors Read(DateTimeOffset now)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(directory.FullName, "tests", "expressions", "devices")))
        {
            directory = directory.Parent ?? throw new DirectoryNotFoundException("tests/expressions/devices");
        }

        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(directory.FullName, "tests", "expressions", "devices", "members.json")))!;
        var types = root["types"]!.AsObject().ToDictionary(t => t.Key, t => TypeOf(t.Key, t.Value!), StringComparer.Ordinal);
        return new DeviceVectors
        {
            Vectors = [.. root["vectors"]!.AsArray().Select(v =>
            {
                var device = root["devices"]![(string)v!["device"]!]!;
                var type = types[(string)device["type"]!];
                return new DeviceVector((string)v["id"]!, type, (bool?)v["ownType"] == true ? [type] : [.. types.Values], device["state"] is { } state ? StateOf(type, state, now) : null, (string)v["source"]!, (bool)v["result"]!,
                    (bool?)v["stored"] == true, (string?)v["newPlan"] != "refused");
            })],
        };
    }

    private static DeviceTypeDefinition TypeOf(string id, JsonNode node)
    {
        var type = new TypeRef(TypeId.FromTrusted(id), _version);
        return new DeviceTypeDefinition
        {
            Ref = type,
            Role = TypeRole.Device,
            Category = Category.AccessControl,
            Source = "standard",
            Lineage = [.. node["lineage"]!.AsArray().Select(t => new TypeRef(TypeId.FromTrusted((string)t!), _version))],
            Capabilities = node["capabilities"]!.AsArray().Select(c => CapabilityId.FromTrusted((string)c!)).ToDictionary(c => c, c => new CapabilityUseDefinition(c, _version, false)),
            Properties = node["properties"]!.AsObject().Select(p => new PropertyDefinition(PropertyPath.FromTrusted(p.Key), (string)p.Value!["valueType"]!,
                [.. (p.Value["enumValues"]?.AsArray() ?? []).Select(v => new EnumValueDefinition((string)v!, Severity.Normal))], null, null, null, null, null, null, false,
                new HistoryPolicy("all"), null, null, null)).ToDictionary(p => p.Path),
            Commands = new Dictionary<CommandPath, CommandDefinition>(),
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = new ParameterSchema(JsonDocument.Parse(node["attributes"]?.ToJsonString() ?? "{}").RootElement),
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay(id, id, string.Empty),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }

    private static DeviceState StateOf(DeviceTypeDefinition type, JsonNode state, DateTimeOffset now)
    {
        var properties = new Dictionary<PropertyPath, PropertyState>();
        foreach (var (key, value) in state["properties"]!.AsObject())
        {
            var (path, at) = (PropertyPath.FromTrusted(key), now.AddSeconds(-(double)value!["receivedSecondsAgo"]!));
            properties[path] = new PropertyState(path, JsonSerializer.Deserialize<WpValue>(value["value"]!.ToJsonString()), Enum.Parse<Quality>((string)value["quality"]!, ignoreCase: true), at, at, at, 1, null);
        }

        var health = new HealthState(Enum.Parse<Connectivity>((string?)state["connectivity"] ?? "online", ignoreCase: true),
            [.. (state["faults"]?.AsArray() ?? []).Select(f => (string)f!)], null, null, null);
        return new DeviceState(Guid.Parse("00000000-0000-0000-0000-0000000000d1"), EntityKind.Device, type.Ref, properties, health,
            new StateSummary(OverallState.Normal, OverallState.Normal, null, new Dictionary<PropertyPath, Severity>()), (bool?)state["serverUnavailable"] == true,
            new Dictionary<EventPath, LastEvent>(), 1, now);
    }
}
