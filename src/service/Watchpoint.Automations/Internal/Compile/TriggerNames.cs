using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>What <c>trigger</c> means in the expressions and placeholders of an automation, by the kind of its trigger (spec AUT §4.1).</summary>
internal static class TriggerNames
{
    /// <summary>The members of <c>trigger</c>.</summary>
    /// <param name="trigger">The trigger.</param>
    /// <param name="types">The device types of its scope.</param>
    /// <param name="scriptEvents">The fields of the events of scripts; <see langword="null"/>: not known, so any field is accepted.</param>
    /// <returns>The object type.</returns>
    public static ExprType Of(Trigger trigger, IReadOnlyList<DeviceTypeDefinition> types, Func<string, JsonElement?>? scriptEvents = null)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(types);
        Dictionary<string, ExprType> members = new(StringComparer.Ordinal) { ["time"] = ExprType.Timestamp };
        if (trigger.HasDevice)
        {
            members["device"] = ExprType.String;
            members["deviceName"] = ExprType.String;
            members["type"] = ExprType.String;
            members["location"] = ExprType.String;
        }

        switch (trigger)
        {
            case Trigger.Event e:
                members["event"] = ExprType.String;
                members["severity"] = ExprType.String;
                members["payload"] = ExprType.ObjectOf(Payload(types.SelectMany(t => e.Kinds.Select(k => t.Events.GetValueOrDefault(k)?.Payload)).OfType<ParameterSchema>()));
                break;
            case Trigger.ScriptEvent s:
                members["event"] = ExprType.String;
                members["severity"] = ExprType.String;
                members["payload"] = scriptEvents is null ? ExprType.Object
                    : ExprType.ObjectOf(Payload(s.Kinds.Select(scriptEvents).OfType<JsonElement>().Select(f => new ParameterSchema(f))));
                break;
            case Trigger.Alarm:
                members["alarm"] = ExprType.String;
                members["transition"] = ExprType.EnumString([.. Enum.GetValues<AlarmChange>().Select(c => JsonNamingPolicy.CamelCase.ConvertName(c.ToString()))]);
                members["rule"] = ExprType.String;
                members["ruleKey"] = ExprType.String;
                members["priority"] = ExprType.Int;
                break;
            case Trigger.CommandResult r:
                members["command"] = ExprType.String;
                members["commandId"] = ExprType.String;
                members["outcome"] = ExprType.EnumString([.. r.Outcomes.Select(o => JsonNamingPolicy.CamelCase.ConvertName(o.ToString()))]);
                break;
            case Trigger.Manual:
                members["user"] = ExprType.String;
                members["parameters"] = Parameters();
                break;
            case Trigger.Webhook:
                members["request"] = ExprType.String;
                members["parameters"] = Parameters();
                break;
            case Trigger.Called:
                members["caller"] = ExprType.String;
                members["callerRun"] = ExprType.String;
                members["alarm"] = ExprType.String;
                members["parameters"] = Parameters();
                break;
            case Trigger.Schedule { When: AutomationTimes.Calendar }:
                members["edge"] = ExprType.EnumString(["start", "end"]);
                break;
            case Trigger.Maintenance:
                members["change"] = ExprType.EnumString(["started", "ended"]);
                members["period"] = ExprType.String;
                members["wholeSite"] = ExprType.Bool;
                break;
        }

        return ExprType.ObjectOf(members);

        ExprType Parameters() => ExprType.ObjectOf(trigger.Given.ToDictionary(p => p.Name, p => p.Type, StringComparer.Ordinal));
    }

    /// <summary>The fields of a parameter schema and their types; <see cref="ExprType.Unknown"/> for what expressions do not have.</summary>
    /// <param name="schema">The schema.</param>
    /// <returns>The fields.</returns>
    public static IReadOnlyDictionary<string, ExprType> Fields(ParameterSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return schema.RawElement.ValueKind == JsonValueKind.Object && schema.RawElement.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().ToDictionary(p => p.Name, p => TypeOf(p.Value), StringComparer.Ordinal)
            : new Dictionary<string, ExprType>(StringComparer.Ordinal);
    }

    private static Dictionary<string, ExprType> Payload(IEnumerable<ParameterSchema> events)
    {
        // A field some of the events lack is empty for those.
        Dictionary<string, ExprType> fields = new(StringComparer.Ordinal);
        foreach (var payload in events)
        {
            foreach (var (name, type) in Fields(payload))
            {
                fields[name] = fields.TryGetValue(name, out var other) && other.Kind != type.Kind ? ExprType.Unknown : type;
            }
        }

        return fields;
    }

    private static ExprType TypeOf(JsonElement field) =>
        (field.ValueKind == JsonValueKind.Object && field.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null) switch
        {
            "boolean" => ExprType.Bool,
            "integer" => ExprType.Int,
            "number" => ExprType.Decimal,
            "string" when field.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array => ExprType.EnumString([.. values.EnumerateArray().Select(v => v.ToString())]),
            "string" or "entityRef" => ExprType.String,
            "timestamp" => ExprType.Timestamp,
            "duration" => ExprType.Duration,
            _ => ExprType.Unknown,
        };
}
