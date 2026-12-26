using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Alarms.Internal.Configuration;

/// <summary>
/// The configuration documents of the alarms module (spec CFG §4: <c>alarms.rule</c>, <c>alarms.override</c>, <c>alarms.procedure</c>,
/// <c>alarms.settings</c>). A rule, override or procedure document is the module's stored JSON of the object without <c>id</c> and
/// <c>version</c> (they are the document's reference and version); the settings are one document of the site, <c>{ priorityBands }</c>.
/// </summary>
internal static class AlarmDocuments
{
    /// <summary>The module name.</summary>
    public const string Module = "Alarms";

    /// <summary>The rule type.</summary>
    public const string RuleType = "alarms.rule";

    /// <summary>The override type.</summary>
    public const string OverrideType = "alarms.override";

    /// <summary>The procedure type.</summary>
    public const string ProcedureType = "alarms.procedure";

    /// <summary>The settings type.</summary>
    public const string SettingsType = "alarms.settings";

    /// <summary>The id of the site's one settings document.</summary>
    public static readonly Guid SettingsId = Guid.Parse("a1a7a1a7-5e77-4000-8000-000000000001");

    /// <summary>The document of a rule.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Of(AlarmRule rule) => new(new ConfigObjectRef(RuleType, rule.Id.Value), rule.Version, Strip(JsonSerializer.SerializeToNode(rule, AlarmJson.Info<AlarmRule>())));

    /// <summary>The document of an override.</summary>
    /// <param name="value">The override.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Of(RuleOverride value) => new(new ConfigObjectRef(OverrideType, value.Id), value.Version,
        Strip(JsonSerializer.SerializeToNode(value, AlarmJson.Info<RuleOverride>())));

    /// <summary>The document of a procedure (its current version).</summary>
    /// <param name="procedure">The procedure.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Of(Procedure procedure) => new(new ConfigObjectRef(ProcedureType, procedure.Id.Value), procedure.Version,
        Strip(JsonSerializer.SerializeToNode(procedure, AlarmJson.Info<Procedure>())));

    /// <summary>The settings document.</summary>
    /// <param name="bands">The priority bands.</param>
    /// <param name="version">The version.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Settings(IReadOnlyList<PriorityBand> bands, long version) =>
        new(new ConfigObjectRef(SettingsType, SettingsId), version, Element(new JsonObject { ["priorityBands"] = BandsNode(bands) }));

    /// <summary>Reads a rule document.</summary>
    /// <param name="id">The rule.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The rule.</returns>
    /// <exception cref="JsonException">The document is not a rule.</exception>
    public static AlarmRule ReadRule(Guid id, long version, JsonElement content) => Read(id, version, content, AlarmJson.Info<AlarmRule>());

    /// <summary>Reads an override document.</summary>
    /// <param name="id">The override.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The override.</returns>
    /// <exception cref="JsonException">The document is not an override.</exception>
    public static RuleOverride ReadOverride(Guid id, long version, JsonElement content) => Read(id, version, content, AlarmJson.Info<RuleOverride>());

    /// <summary>Reads a procedure document.</summary>
    /// <param name="id">The procedure.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The procedure.</returns>
    /// <exception cref="JsonException">The document is not a procedure.</exception>
    public static Procedure ReadProcedure(Guid id, long version, JsonElement content) => Read(id, version, content, AlarmJson.Info<Procedure>());

    /// <summary>Reads the bands of a settings document.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The bands, ordered, or <see langword="null"/> when they are missing or do not cover 1 to 1000 without gaps or overlaps.</returns>
    public static IReadOnlyList<PriorityBand>? ReadBands(JsonElement content)
    {
        try
        {
            return content.ValueKind == JsonValueKind.Object && content.TryGetProperty("priorityBands", out var bands)
                && bands.Deserialize(AlarmJson.Info<List<PriorityBand>>()) is { } list
                ? PriorityBands.Ordered(list)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The references of a rule document (CFG §4): its procedure and the registry objects of its scope.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    public static IReadOnlyList<ConfigObjectRef> RuleReferences(JsonElement content) => [.. Ids(content, "procedure", ProcedureType), .. ScopeReferences(content, "scope"),
        .. Automations(content, "actions", "automationId")];

    /// <summary>The references of a procedure document: the automations its steps start.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    public static IReadOnlyList<ConfigObjectRef> ProcedureReferences(JsonElement content) => [.. Automations(content, "steps", "automation")];

    /// <summary>The automations named in the parameters of actions or steps: none of them is deleted while a rule or a procedure starts it.</summary>
    private static IEnumerable<ConfigObjectRef> Automations(JsonElement content, string list, string field) =>
        content.ValueKind == JsonValueKind.Object && content.TryGetProperty(list, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("parameters", out _))
                .SelectMany(i => Ids(i.GetProperty("parameters"), field, "automations.automation"))
            : [];

    /// <summary>The references of an override document: its rule, its procedure and the registry objects it applies to.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    public static IReadOnlyList<ConfigObjectRef> OverrideReferences(JsonElement content) =>
        [.. Ids(content, "rule", RuleType), .. Ids(content, "procedure", ProcedureType), .. ScopeReferences(content, "appliesTo")];

    private static IEnumerable<ConfigObjectRef> ScopeReferences(JsonElement content, string field) =>
        content.ValueKind == JsonValueKind.Object && content.TryGetProperty(field, out var scope)
            ? Ids(scope, "devices", "registry.device").Concat(Ids(scope, "locationsSubtree", "registry.location")).Concat(Ids(scope, "servers", "registry.server"))
                .Concat(Ids(scope, "tagsAll", "registry.tag")).Concat(Ids(scope, "tagsAny", "registry.tag")).Concat(Ids(scope, "tagsExclude", "registry.tag"))
            : [];

    private static IEnumerable<ConfigObjectRef> Ids(JsonElement content, string field, string type)
    {
        if (content.ValueKind != JsonValueKind.Object || !content.TryGetProperty(field, out var value))
        {
            yield break;
        }

        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
        foreach (var item in items)
        {
            if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id))
            {
                yield return new ConfigObjectRef(type, id);
            }
        }
    }

    private static T Read<T>(Guid id, long version, JsonElement content, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        if (JsonNode.Parse(content.GetRawText()) is not JsonObject o)
        {
            throw new JsonException("The document is not an object.");
        }

        o["id"] = id.ToString("D");
        o["version"] = version;
        return JsonSerializer.Deserialize(o, info) ?? throw new JsonException("The document is empty.");
    }

    private static JsonElement Strip(JsonNode? node)
    {
        var o = node as JsonObject ?? throw new InvalidOperationException("An alarm object serializes as a JSON object.");
        o.Remove("id");
        o.Remove("version");
        return Element(o);
    }

    private static JsonNode? BandsNode(IReadOnlyList<PriorityBand> bands) => JsonSerializer.SerializeToNode([.. bands], AlarmJson.Info<List<PriorityBand>>());

    private static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
