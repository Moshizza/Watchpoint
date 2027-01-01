using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Json;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal.Templates;

namespace Watchpoint.Notifications.Internal;

/// <summary>Source-generated JSON of the module's stored documents (camelCase, enums as camelCase strings).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, Converters = [typeof(CamelCaseEnumConverter<DayOfWeek>), typeof(CamelCaseEnumConverter<ChannelKind>), typeof(CamelCaseEnumConverter<NotificationPriority>),
        typeof(CamelCaseEnumConverter<SmtpSecurity>), typeof(CamelCaseEnumConverter<SmtpAuthentication>), typeof(CamelCaseEnumConverter<TemplateFormat>)])]
[JsonSerializable(typeof(Phrases))]
[JsonSerializable(typeof(ContactDocument))]
[JsonSerializable(typeof(SubscriptionDocument))]
[JsonSerializable(typeof(Rosters.RosterDocument))]
[JsonSerializable(typeof(List<List<Rosters.RecipientDocument>>))]
[JsonSerializable(typeof(UserNotificationSettings))]
[JsonSerializable(typeof(ChannelDocument))]
[JsonSerializable(typeof(Watchpoint.Notifications.Internal.Configuration.TemplateDocument))]
[JsonSerializable(typeof(NotificationContext))]
[JsonSerializable(typeof(List<ChannelKind>))]
[JsonSerializable(typeof(List<Guid>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Watchpoint.History.Contracts.AlarmNotificationStatusBody))]
internal sealed partial class NotificationsJson : JsonSerializerContext
{
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!);

    public static T? Deserialize<T>(JsonElement json) => json.Deserialize((System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!);

    public static JsonElement Element(System.Text.Json.Nodes.JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!);
}
