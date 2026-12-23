using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>The JSON of node snapshots between nodes: the API profile, and <see cref="Message"/> arguments kept as numbers, booleans or strings.</summary>
internal static class HealthJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(WatchpointJson.Create(JsonProfile.Api, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()));
        options.Converters.Insert(0, new MessageConverter());
        options.MakeReadOnly();
        return options;
    }

    private sealed class MessageConverter : JsonConverter<Message>
    {
        public override Message? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var args = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in a.EnumerateObject())
                {
                    args[p.Name] = p.Value.ValueKind switch
                    {
                        JsonValueKind.Number => p.Value.GetDecimal(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        JsonValueKind.String => p.Value.GetString(),
                        _ => p.Value.GetRawText(),
                    };
                }
            }

            return new Message(root.GetProperty("key").GetString()!, args);
        }

        public override void Write(Utf8JsonWriter writer, Message value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("key", value.Key);
            writer.WritePropertyName("args");
            JsonSerializer.Serialize(writer, value.Args, options);
            writer.WriteEndObject();
        }
    }
}
