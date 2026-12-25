using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;

namespace Watchpoint.Reports.Internal.Model;

/// <summary>The stored form of templates: camelCase, enums as camelCase strings. The database does not keep the order of members, so a block's type may come last.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowOutOfOrderMetadataProperties = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32)]
[JsonSerializable(typeof(ReportTemplate))]
[JsonSerializable(typeof(List<ReportOutput>))]
[JsonSerializable(typeof(List<ReportFormat>))]
[JsonSerializable(typeof(ScheduleDocument))]
[JsonSerializable(typeof(ScheduleDetails))]
[JsonSerializable(typeof(ReportMessage))]
[JsonSerializable(typeof(ReportSentDetails))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(ReportRunResult))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(ReportRunDetails))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
internal sealed partial class ReportJson : JsonSerializerContext
{
    public static JsonTypeInfo<ReportTemplate> Template => Default.ReportTemplate;
}
