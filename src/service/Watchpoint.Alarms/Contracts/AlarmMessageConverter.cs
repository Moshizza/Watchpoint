using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Stores the title of an alarm in snapshots: writes a message as <c>{ "key": …, "args": { name: text } }</c>; arguments come back as text.</summary>
public sealed class AlarmMessageConverter : JsonConverter<Message>
{
    /// <inheritdoc />
    public override Message? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object
            ? a.EnumerateObject().Select(p => (p.Name, (object?)p.Value.ToString())).ToArray()
            : [];
        return Message.Of(root.GetProperty("key").GetString()!, args);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Message value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("key", value.Key);
        writer.WriteStartObject("args");
        foreach (var (name, argument) in value.Args)
        {
            writer.WriteString(name, Convert.ToString(argument, System.Globalization.CultureInfo.InvariantCulture));
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
