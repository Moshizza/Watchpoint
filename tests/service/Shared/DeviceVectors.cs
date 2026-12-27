using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.State.Contracts;

namespace Watchpoint.Testing.Shared;

/// <summary>What <c>device</c> answers, the same wherever expressions run (spec EXP §9, <c>tests/expressions/devices</c>); the plans of the UI read the same file.</summary>
internal sealed class DeviceVectors
{
    private static readonly SemVersion _version = new(1, 0, 0);

    /// <summary>The time of every value.</summary>
    public static DateTimeOffset At { get; } = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The types; every expression is compiled for all of them.</summary>
    public required IReadOnlyList<DeviceTypeDefinition> Types { get; init; }

    /// <summary>The vectors.</summary>
    public required IReadOnlyList<(string Id, DeviceTypeDefinition Type, DeviceState State, string Source, bool Result)> Vectors { get; init; }

    /// <summary>Reads a file.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>The vectors.</returns>
    public static DeviceVectors Read(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(directory.FullName, "tests", "expressions", "devices")))
        {
            directory = directory.Parent ?? throw new DirectoryNotFoundException("tests/expressions/devices");
        }

        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(directory.FullName, "tests", "expressions", "devices", name)))!;
        var types = root["types"]!.AsObject().ToDictionary(t => t.Key, t => TypeOf(t.Key, t.Value!), StringComparer.Ordinal);
        return new DeviceVectors
        {
            Types = [.. types.Values],
            Vectors = [.. root["vectors"]!.AsArray().Select(v => ((string)v!["id"]!, types[(string)v["type"]!], StateOf(types[(string)v["type"]!], root["values"]![(string)v["type"]!]!),
                (string)v["source"]!, (bool)v["result"]!))],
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
            Lineage = [type],
            Capabilities = node["capabilities"]!.AsArray().Select(c => CapabilityId.FromTrusted((string)c!)).ToDictionary(c => c, c => new CapabilityUseDefinition(c, _version, false)),
            Properties = node["properties"]!.AsObject().Select(p => new PropertyDefinition(PropertyPath.FromTrusted(p.Key), (string)p.Value!["valueType"]!,
                [.. (p.Value["enumValues"]?.AsArray() ?? []).Select(v => new EnumValueDefinition((string)v!, Severity.Normal))], null, null, null, null, null, null, false,
                new HistoryPolicy("all"), null, null, null)).ToDictionary(p => p.Path),
            Commands = new Dictionary<CommandPath, CommandDefinition>(),
            Events = new Dictionary<EventPath, EventDefinition>(),
            Attributes = new ParameterSchema(JsonDocument.Parse("{}").RootElement),
            AllowedChildTypes = [],
            LicenceClass = LicenceClass.Full,
            Display = new TypeDisplay(id, id, string.Empty),
            StateOverrides = [],
            DefaultAlarmRules = [],
            DefaultLinks = [],
        };
    }

    private static DeviceState StateOf(DeviceTypeDefinition type, JsonNode values) =>
        new(Guid.Parse("00000000-0000-0000-0000-0000000000d1"), EntityKind.Device, type.Ref,
            values.AsObject().ToDictionary(v => PropertyPath.FromTrusted(v.Key),
                v => new PropertyState(PropertyPath.FromTrusted(v.Key), JsonSerializer.Deserialize<WpValue>(v.Value!.ToJsonString()), Quality.Good, At, At, At, 1, null)),
            HealthState.Unknown, new StateSummary(OverallState.Normal, OverallState.Normal, null, new Dictionary<PropertyPath, Severity>()), false, new Dictionary<EventPath, LastEvent>(), 1, At);
}
