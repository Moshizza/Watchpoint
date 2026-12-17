using System.Text.Json;
using System.Text.Json.Serialization;

namespace Watchpoint.Notifications.Internal;

/// <summary>Serialises the module's Guid ids (<c>ContactId</c>, <c>RosterId</c>, <c>SubscriptionId</c>) as lowercase UUID strings.</summary>
/// <typeparam name="T">The id type.</typeparam>
internal sealed class GuidIdConverter<T> : JsonConverter<T>
    where T : struct
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        (T)Activator.CreateInstance(typeof(T), reader.GetGuid())!;

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue((Guid)typeof(T).GetProperty("Value")!.GetValue(value)!);
    }
}
