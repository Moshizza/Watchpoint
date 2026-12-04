using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Events.Internal;

/// <summary>JSON conversions of event payloads.</summary>
internal static class PayloadJson
{
    private static readonly JsonSerializerOptions _log = WatchpointJson.Create(JsonProfile.Log, EventsJsonContext.Default);

    /// <summary>Converts a payload to the plain JSON object a parameter schema validates (durations as seconds, timestamps as ISO text).</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The object.</returns>
    public static JsonElement ToPlain(IReadOnlyDictionary<string, WpValue> payload)
    {
        var node = new JsonObject();
        foreach (var (name, value) in payload)
        {
            node[name] = ToNode(value);
        }

        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>Reads the typed JSON (Log profile) of a stored payload; empty when absent.</summary>
    /// <param name="json">The JSON object, or <see langword="null"/>.</param>
    /// <returns>The fields.</returns>
    public static Dictionary<string, WpValue> FromStored(JsonElement? json) =>
        json is { ValueKind: JsonValueKind.Object } e
            ? e.Deserialize((System.Text.Json.Serialization.Metadata.JsonTypeInfo<Dictionary<string, WpValue>>)_log.GetTypeInfo(typeof(Dictionary<string, WpValue>))) ?? []
            : [];

    private static JsonNode? ToNode(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => null,
        WpValueKind.Bool => JsonValue.Create(value.AsBool()),
        WpValueKind.Int => JsonValue.Create(value.AsInt()),
        WpValueKind.Decimal => JsonValue.Create(value.AsDecimal()),
        WpValueKind.Enum => JsonValue.Create(value.AsEnum()),
        WpValueKind.String => JsonValue.Create(value.AsString()),
        WpValueKind.Timestamp => JsonValue.Create(value.AsTimestamp().ToString("O", CultureInfo.InvariantCulture)),
        WpValueKind.Duration => JsonValue.Create(value.AsDuration().TotalSeconds),
        WpValueKind.Geo => new JsonObject { ["lat"] = value.AsGeo().Latitude, ["lon"] = value.AsGeo().Longitude },
        WpValueKind.List => new JsonArray([.. value.AsList().Select(ToNode)]),
        _ => JsonNode.Parse(value.AsObject().GetRawText()),
    };

    /// <summary>A short text of a value for CSV, XLSX and text search.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string Text(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => string.Empty,
        WpValueKind.Bool => value.AsBool() ? "true" : "false",
        WpValueKind.Int => value.AsInt().ToString(CultureInfo.InvariantCulture),
        WpValueKind.Decimal => value.AsDecimal().ToString(CultureInfo.InvariantCulture),
        WpValueKind.Enum => value.AsEnum(),
        WpValueKind.String => value.AsString(),
        WpValueKind.Timestamp => value.AsTimestamp().ToString("O", CultureInfo.InvariantCulture),
        WpValueKind.Duration => value.AsDuration().ToString("c", CultureInfo.InvariantCulture),
        _ => ToNode(value)?.ToJsonString() ?? string.Empty,
    };
}
