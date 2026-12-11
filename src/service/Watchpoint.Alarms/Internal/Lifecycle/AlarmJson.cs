using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Alarms.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Json;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>Source-generated serialisation of the alarm records and snapshot items (JSON profile <c>Log</c>).</summary>
[JsonSerializable(typeof(AlarmTransitionBody))]
[JsonSerializable(typeof(Alarm))]
[JsonSerializable(typeof(AlarmOwner))]
[JsonSerializable(typeof(List<Watchpoint.Alarms.Internal.Service.PriorityBand>))]
[JsonSerializable(typeof(AlarmRule))]
[JsonSerializable(typeof(RuleTrigger.OnEvent), TypeInfoPropertyName = "RuleTriggerOnEvent")]
[JsonSerializable(typeof(EndMode.OnEvent), TypeInfoPropertyName = "EndModeOnEvent")]
[JsonSerializable(typeof(RuleOverride))]
[JsonSerializable(typeof(Procedure))]
[JsonSerializable(typeof(System.Text.Json.Nodes.JsonNode))]
[JsonSerializable(typeof(Watchpoint.Alarms.Internal.Engine.EvaluationSnapshot))]
[JsonSerializable(typeof(AlarmFilter))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
internal sealed partial class AlarmJsonContext : JsonSerializerContext;

/// <summary>JSON of the alarm records.</summary>
internal static class AlarmJson
{
    /// <remarks>
    /// Stored documents live in <c>jsonb</c> columns, which do not keep the order of the properties: the <c>type</c> discriminator of a
    /// polymorphic trigger or end mode is then no longer first, so reading must accept it anywhere.
    /// </remarks>
    public static JsonSerializerOptions Options { get; } = new(WatchpointJson.Create(JsonProfile.Log, AlarmJsonContext.Default))
    {
        AllowOutOfOrderMetadataProperties = true,
    };

    public static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
}
