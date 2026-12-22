using System.Text.Json;
using System.Xml;

namespace Watchpoint.Model.Documents;

/// <summary>
/// Writes typed documents back to JSON that conforms to the document schemas (spec MOD §5.1, §6): the inverse of
/// <see cref="DocumentReader"/>. Reading the output again gives the same document, and writing that gives the same
/// bytes. Durations are ISO 8601, parameter schemas are written as they were read, and members holding their default
/// value are left out.
/// </summary>
public static class DocumentWriter
{
    /// <summary>The <c>$schema</c> URI written at the top of a capability document.</summary>
    public const string CapabilitySchemaUri = "https://schemas.watchpoint.dev/capability/1.json";

    /// <summary>The <c>$schema</c> URI written at the top of a device type document.</summary>
    public const string DeviceTypeSchemaUri = "https://schemas.watchpoint.dev/device-type/1.json";

    /// <summary>Writes a capability document as compact UTF-8 JSON.</summary>
    /// <param name="document">The document to write.</param>
    /// <returns>The UTF-8 JSON bytes.</returns>
    public static byte[] WriteCapability(CapabilityDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", CapabilitySchemaUri);
            writer.WriteString("id", document.Id.Value);
            writer.WriteString("version", document.Version.ToString());
            WriteArray(writer, "properties", document.Properties, WriteProperty);
            WriteArray(writer, "commands", document.Commands, WriteCommand);
            WriteArray(writer, "events", document.Events, WriteEvent);
            writer.WriteEndObject();
        });
    }

    /// <summary>Writes a device type document as compact UTF-8 JSON.</summary>
    /// <param name="document">The document to write.</param>
    /// <returns>The UTF-8 JSON bytes.</returns>
    public static byte[] WriteDeviceType(DeviceTypeDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("$schema", DeviceTypeSchemaUri);
            writer.WriteString("id", document.Id.Value);
            writer.WriteString("version", document.Version.ToString());
            writer.WriteString("role", EnumName(document.Role));
            writer.WriteString("category", EnumName(document.Category));
            if (document.Extends is { } extends)
            {
                writer.WriteStartObject("extends");
                writer.WriteString("id", extends.Id.Value);
                writer.WriteString("version", extends.Version.ToString());
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("extends");
            }

            WriteArray(writer, "capabilities", document.Capabilities, WriteCapabilityUse);
            if (document.Attributes is { } attributes)
            {
                writer.WritePropertyName("attributes");
                attributes.RawElement.WriteTo(writer);
            }

            WriteStrings(writer, "allowedChildTypes", document.AllowedChildTypes);
            writer.WriteString("licenceClass", EnumName(document.LicenceClass));
            writer.WriteStartObject("display");
            writer.WriteString("icon", document.Display.Icon);
            writer.WriteString("symbol", document.Display.Symbol);
            writer.WriteString("primaryProperty", document.Display.PrimaryProperty);
            writer.WriteEndObject();
            if (document.StateSummary is { } stateSummary)
            {
                writer.WriteStartObject("stateSummary");
                if (stateSummary.Overrides is { } overrides)
                {
                    WriteArray(writer, "overrides", overrides, WriteStateOverride);
                }

                writer.WriteEndObject();
            }

            WriteStrings(writer, "defaultAlarmRules", document.DefaultAlarmRules);
            if (document.DefaultLinks is { Count: > 0 } links)
            {
                WriteArray(writer, "defaultLinks", links, WriteDefaultLink);
            }

            writer.WriteEndObject();
        });
    }

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    private static void WriteProperty(Utf8JsonWriter writer, PropertyDefinitionDoc property)
    {
        writer.WriteStartObject();
        writer.WriteString("id", property.Id.Value);
        writer.WriteString("valueType", property.ValueType);
        if (property.EnumValues is { } enumValues)
        {
            WriteArray(writer, "enumValues", enumValues, (w, v) =>
            {
                w.WriteStartObject();
                w.WriteString("code", v.Code.Value);
                w.WriteString("severity", v.Severity);
                w.WriteEndObject();
            });
        }

        WriteOptionalString(writer, "unit", property.Unit);
        if (property.Range is { } range)
        {
            writer.WriteStartObject("range");
            WriteOptionalNumber(writer, "min", range.Min);
            WriteOptionalNumber(writer, "max", range.Max);
            writer.WriteEndObject();
        }

        if (property.Decimals is { } decimals)
        {
            writer.WriteNumber("decimals", decimals);
        }

        if (property.MaxLength is { } maxLength)
        {
            writer.WriteNumber("maxLength", maxLength);
        }

        WriteOptionalString(writer, "itemType", property.ItemType);
        if (property.ObjectSchema is { } objectSchema)
        {
            writer.WritePropertyName("objectSchema");
            objectSchema.RawElement.WriteTo(writer);
        }

        if (property.Writable)
        {
            writer.WriteBoolean("writable", true);
        }

        if (property.History is { } history)
        {
            writer.WriteStartObject("history");
            writer.WriteString("mode", history.Mode);
            WriteOptionalString(writer, "type", history.Type);
            WriteOptionalNumber(writer, "threshold", history.Threshold);
            WriteOptionalDuration(writer, "interval", history.Interval);
            writer.WriteEndObject();
        }

        WriteOptionalDuration(writer, "staleAfter", property.StaleAfter);
        WriteOptionalElement(writer, "default", property.Default);
        if (property.BooleanSeverity is { } booleanSeverity)
        {
            writer.WriteStartObject("booleanSeverity");
            writer.WriteString("true", booleanSeverity.True);
            writer.WriteString("false", booleanSeverity.False);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteCommand(Utf8JsonWriter writer, CommandDefinitionDoc command)
    {
        writer.WriteStartObject();
        writer.WriteString("id", command.Id.Value);
        writer.WritePropertyName("parameters");
        command.Parameters.RawElement.WriteTo(writer);
        if (command.Risk != "normal")
        {
            writer.WriteString("risk", command.Risk);
        }

        WriteOptionalDuration(writer, "timeout", command.Timeout);
        if (command.Idempotent)
        {
            writer.WriteBoolean("idempotent", true);
        }

        if (command.Batchable)
        {
            writer.WriteBoolean("batchable", true);
        }

        if (command.RiskByArgument is { } riskByArgument)
        {
            writer.WriteStartObject("riskByArgument");
            foreach (var (argument, overrides) in riskByArgument)
            {
                writer.WriteStartObject(argument);
                foreach (var (value, risk) in overrides)
                {
                    writer.WriteString(value, risk);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        if (command.ExpectedEffect is { } effect)
        {
            writer.WriteStartObject("expectedEffect");
            writer.WriteString("property", effect.Property);
            WriteOptionalElement(writer, "equals", effect.EqualsValue);
            if (effect.In is { } values)
            {
                WriteArray(writer, "in", values, (w, v) => v.WriteTo(w));
            }

            WriteOptionalDuration(writer, "within", effect.Within);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteEvent(Utf8JsonWriter writer, EventDefinitionDoc evt)
    {
        writer.WriteStartObject();
        writer.WriteString("id", evt.Id.Value);
        if (evt.Severity != "info")
        {
            writer.WriteString("severity", evt.Severity);
        }

        if (evt.Payload is { } payload)
        {
            writer.WritePropertyName("payload");
            payload.RawElement.WriteTo(writer);
        }

        if (evt.PersonalData is { } personalData)
        {
            WriteStrings(writer, "personalData", personalData, writeEmpty: true);
        }

        writer.WriteEndObject();
    }

    private static void WriteCapabilityUse(Utf8JsonWriter writer, CapabilityUse use)
    {
        writer.WriteStartObject();
        writer.WriteString("id", use.Id.Value);
        writer.WriteString("version", use.Version.ToString());
        if (use.Optional)
        {
            writer.WriteBoolean("optional", true);
        }

        if (use.Exclude is { } exclude)
        {
            writer.WriteStartObject("exclude");
            if (exclude.Commands is { } commands)
            {
                WriteStrings(writer, "commands", commands, writeEmpty: true);
            }

            if (exclude.Events is { } events)
            {
                WriteStrings(writer, "events", events, writeEmpty: true);
            }

            if (exclude.EnumValues is { Count: > 0 } enumValues)
            {
                writer.WriteStartObject("enumValues");
                foreach (var (property, codes) in enumValues)
                {
                    WriteStrings(writer, property, codes, writeEmpty: true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteStateOverride(Utf8JsonWriter writer, StateSummaryOverride stateOverride)
    {
        writer.WriteStartObject();
        writer.WriteString("property", stateOverride.Property);
        WriteArray(writer, "values", stateOverride.Values, (w, v) => v.WriteTo(w));
        writer.WriteString("state", stateOverride.State);
        writer.WriteEndObject();
    }

    private static void WriteDefaultLink(Utf8JsonWriter writer, DefaultLink link)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", link.Kind);
        if (link.PeerCategory is { } peerCategory)
        {
            writer.WriteString("peerCategory", EnumName(peerCategory));
        }

        if (link.PeerType is { } peerType)
        {
            writer.WriteString("peerType", peerType.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray<T>(Utf8JsonWriter writer, string name, IEnumerable<T> items, Action<Utf8JsonWriter, T> writeItem)
    {
        writer.WriteStartArray(name);
        foreach (var item in items)
        {
            writeItem(writer, item);
        }

        writer.WriteEndArray();
    }

    // Optional string lists: the reader turns an absent list into an empty one, so an empty list is left out
    // unless the member keeps the difference (exclusions, personal data).
    private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string>? values, bool writeEmpty = false)
    {
        if (values is null || (values.Count == 0 && !writeEmpty))
        {
            return;
        }

        WriteArray(writer, name, values, (w, v) => w.WriteStringValue(v));
    }

    private static void WriteOptionalString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteOptionalNumber(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
    }

    private static void WriteOptionalDuration(Utf8JsonWriter writer, string name, TimeSpan? value)
    {
        if (value is { } duration)
        {
            writer.WriteString(name, XmlConvert.ToString(duration));
        }
    }

    private static void WriteOptionalElement(Utf8JsonWriter writer, string name, JsonElement? value)
    {
        if (value is { } element)
        {
            writer.WritePropertyName(name);
            element.WriteTo(writer);
        }
    }

    private static string EnumName<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
