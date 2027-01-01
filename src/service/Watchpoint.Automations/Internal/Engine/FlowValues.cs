using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>An object of a flow (<c>trigger</c>, <c>vars</c>, <c>steps</c>) as expressions and placeholders see it: values by the path below its name.</summary>
/// <param name="values">The values, such as <c>payload.openFor</c>.</param>
internal sealed class ValueBag(IReadOnlyDictionary<string, WpValue> values) : IExprObject
{
    /// <inheritdoc />
    public bool TryGetMember(string name, out WpValue value)
    {
        if (values.TryGetValue(name, out value))
        {
            return true;
        }

        value = WpValue.Null;
        return false;
    }

    /// <inheritdoc />
    public bool HasMember(string name) => TryGetMember(name, out var value) && value.Kind != WpValueKind.Null;

    /// <inheritdoc />
    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        return false;
    }
}

/// <summary>A device as expressions see it (spec EXP §4.5), every member the compiler accepts included: none is silently empty.</summary>
/// <param name="state">Its state; <see langword="null"/> while it has none: then only what the registry and the type know is there.</param>
/// <param name="device">Its registry entry.</param>
/// <param name="type">Its type.</param>
/// <param name="registry">Its place and tags.</param>
/// <param name="now">The time of the evaluation.</param>
/// <param name="seen">What of the value of a property may be known (<see cref="PersonalValues"/>).</param>
/// <param name="then">The properties with another value than in the state: what they were at the moment looked at.</param>
internal sealed class DeviceObject(DeviceState? state, Device device, DeviceTypeDefinition type, IRegistryReader registry, DateTimeOffset now, Func<PropertyPath, WpValue, WpValue> seen,
    IReadOnlyDictionary<PropertyPath, WpValue>? then = null) : IExprObject
{
    /// <inheritdoc />
    public bool TryGetMember(string name, out WpValue value)
    {
        var found = name switch
        {
            "overall" => state is null ? null : Word(state.Summary.State),
            "name" => WpValue.String(NameOf(device)),
            "type" => WpValue.String(device.Type.Id.Value),
            "enabled" => WpValue.Bool(device.Enabled),
            "maintenance" => WpValue.Bool(device.Maintenance),
            "tags" => WpValue.List([.. registry.GetTags().Where(t => device.Tags.Contains(t.Id)).Select(t => WpValue.String(t.Key))]),
            "location" => WpValue.List([.. registry.GetAncestors(device.LocationId).Select(l => l.Id).Append(device.LocationId).Select(l => WpValue.String(l.Value.ToString("D")))]),
            "health.connectivity" => state is null ? null : Word(state.Health.Connectivity),
            "health.faults" => state is null ? null : WpValue.List([.. state.Health.Faults.Select(WpValue.String)]),
            _ => Property(name),
        };
        value = found ?? WpValue.Null;
        return found is not null;
    }

    /// <inheritdoc />
    public bool HasMember(string name) =>
        (TryGetMember(name, out var value) && value.Kind != WpValueKind.Null) || type.Capabilities.Keys.Any(c => c.Value == name);

    /// <inheritdoc />
    public bool TryCallMethod(string name, IReadOnlyList<WpValue> arguments, out WpValue result)
    {
        result = WpValue.Null;
        if (arguments is not [{ Kind: WpValueKind.String } text])
        {
            return false;
        }

        if (name == "isA")
        {
            result = WpValue.Bool(type.Lineage.Any(t => t.Id.Value == text.AsString()));
            return true;
        }

        if (name is not ("quality" or "changedAgo") || !PropertyPath.Parse(text.AsString()).TryGetValue(out var path, out _))
        {
            return false;
        }

        if (state?.Properties.GetValueOrDefault(path) is { } property)
        {
            // As in alarm rules: nothing of a server that is gone is current, and a clock that is behind makes no negative time.
            result = name == "quality" ? Word(state.ServerUnavailable ? Quality.Stale : property.Quality)
                : property.ReceivedTime is { } at ? WpValue.Duration(now > at ? now - at : TimeSpan.Zero) : WpValue.Null;
        }

        return true;
    }

    /// <summary>The name people know a device by.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The name.</returns>
    public static string NameOf(Device device) => device.DisplayName?.Default ?? device.VendorName;

    private static WpValue Word<T>(T value)
        where T : struct, Enum => WpValue.String(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));

    private WpValue? Property(string name)
    {
        if (name.StartsWith("attributes.", StringComparison.Ordinal))
        {
            return device.Attributes.TryGetValue(name["attributes.".Length..], out var attribute) ? attribute : null;
        }

        if (!PropertyPath.Parse(name).TryGetValue(out var path, out _))
        {
            return null;
        }

        return (then?.TryGetValue(path, out var earlier) == true ? earlier : state?.Properties.GetValueOrDefault(path)?.Value) is { } value ? seen(path, value) : null;
    }
}

/// <summary>What an expression of a flow is evaluated with.</summary>
/// <param name="now">The time: that of the record for a trigger, so that a replay gives the same answer.</param>
/// <param name="zone">The time zone of the site.</param>
/// <param name="objects">The objects by name.</param>
/// <param name="inSchedule">Whether a calendar is active.</param>
internal sealed class FlowContext(DateTimeOffset now, SiteTimeZone zone, IReadOnlyDictionary<string, IExprObject> objects, Func<string, DateTimeOffset, bool> inSchedule) : IEvaluationContext
{
    /// <inheritdoc />
    public DateTimeOffset Now => now;

    /// <inheritdoc />
    public SiteTimeZone SiteTimeZone => zone;

    /// <inheritdoc />
    public bool TryGetVariable(string name, out IExprObject value) => objects.TryGetValue(name, out value!);

    /// <inheritdoc />
    public bool InSchedule(string calendarKey, DateTimeOffset at) => inSchedule(calendarKey, at);

    /// <summary>Fills the placeholders of a text: a single one keeps its value, else everything becomes text.</summary>
    /// <param name="template">The text.</param>
    /// <returns>The value.</returns>
    public WpValue Fill(TextTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (template.Single is { } single)
        {
            return Value(single);
        }

        var text = new StringBuilder();
        foreach (var part in template.Parts)
        {
            text.Append(part.Text ?? TextOf(Value(part.Placeholder!)));
        }

        return WpValue.String(text.ToString());
    }

    /// <summary>Fills the placeholders in the arguments of a command.</summary>
    /// <param name="value">The arguments as written.</param>
    /// <returns>The arguments to send.</returns>
    public JsonElement Fill(JsonElement value)
    {
        using var json = JsonDocument.Parse(Filled(value)?.ToJsonString() ?? "null");
        return json.RootElement.Clone();
    }

    /// <summary>A value as people read it; nothing for an unknown one.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The text.</returns>
    public static string TextOf(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => string.Empty,
        WpValueKind.String => value.AsString(),
        WpValueKind.Enum => value.AsEnum(),
        WpValueKind.Bool => value.AsBool() ? "true" : "false",
        WpValueKind.Timestamp => value.AsTimestamp().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        WpValueKind.Duration => XmlConvert.ToString(value.AsDuration()),
        _ => NodeOf(value)?.ToJsonString() ?? string.Empty,
    };

    private static JsonNode? NodeOf(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => null,
        WpValueKind.Bool => JsonValue.Create(value.AsBool()),
        WpValueKind.Int => JsonValue.Create(value.AsInt()),
        WpValueKind.Decimal => JsonValue.Create(value.AsDecimal()),
        WpValueKind.List => new JsonArray([.. value.AsList().Select(NodeOf)]),
        WpValueKind.Object => JsonNode.Parse(value.AsObject().GetRawText()),
        WpValueKind.String or WpValueKind.Enum or WpValueKind.Timestamp or WpValueKind.Duration => JsonValue.Create(TextOf(value)),
        _ => null,
    };

    private JsonNode? Filled(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => TextTemplate.Parse(value.GetString()!) is { IsPlain: false } text ? NodeOf(Fill(text)) : JsonValue.Create(value.GetString()),
        JsonValueKind.Object => new JsonObject(value.EnumerateObject().Select(m => KeyValuePair.Create(m.Name, Filled(m.Value)))),
        JsonValueKind.Array => new JsonArray([.. value.EnumerateArray().Select(Filled)]),
        _ => JsonNode.Parse(value.GetRawText()),
    };

    private WpValue Value(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return objects.TryGetValue(name[..dot], out var from) && from.TryGetMember(name[(dot + 1)..], out var value) ? value : WpValue.Null;
    }
}
