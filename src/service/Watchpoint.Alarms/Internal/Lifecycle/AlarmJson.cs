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
[JsonSerializable(typeof(AutomationAlarm))]
[JsonSerializable(typeof(Service.AutomationAlarmOutcome))]
[JsonSerializable(typeof(Watchpoint.Alarms.Internal.Actions.AlarmNotifications))]
[JsonSerializable(typeof(Watchpoint.Alarms.Internal.Actions.AlarmNote))]
[JsonSerializable(typeof(AlarmOwner))]
[JsonSerializable(typeof(Watchpoint.Alarms.Internal.Service.AlarmAction))]
[JsonSerializable(typeof(Watchpoint.Alarms.Contracts.AlarmActor), TypeInfoPropertyName = "ActingPerson")]
[JsonSerializable(typeof(Watchpoint.Alarms.Internal.Service.AlarmActionOutcome))]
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
[JsonSerializable(typeof(Dictionary<string, Watchpoint.Alarms.Internal.Rules.TemplateState>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
internal sealed partial class AlarmJsonContext : JsonSerializerContext;

/// <summary>JSON of the alarm records.</summary>
internal static class AlarmJson
{
    /// <summary>
    /// Gets the options. Type discriminators may come after other members: rule documents are stored as PostgreSQL <c>jsonb</c>,
    /// which orders the members of an object by key length, not as written.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = Create();

    private static readonly JsonSerializerOptions _strict = CreateStrict();

    /// <summary>As <see cref="Info{T}"/>, but a member that the type does not have is an error: for documents that people write.</summary>
    public static JsonTypeInfo<T> StrictInfo<T>() => (JsonTypeInfo<T>)_strict.GetTypeInfo(typeof(T));

    private static JsonSerializerOptions CreateStrict()
    {
        var options = new JsonSerializerOptions(Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.MakeReadOnly();
        return options;
    }

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(WatchpointJson.Create(JsonProfile.Log, AlarmJsonContext.Default)) { AllowOutOfOrderMetadataProperties = true };
        options.MakeReadOnly();
        return options;
    }

    public static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
}
