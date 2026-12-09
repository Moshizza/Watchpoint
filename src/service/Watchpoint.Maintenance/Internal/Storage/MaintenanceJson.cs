using System.Text.Json;
using System.Text.Json.Serialization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;

namespace Watchpoint.Maintenance.Internal.Storage;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScopeDto))]
internal sealed partial class MaintenanceJsonContext : JsonSerializerContext;

/// <summary>JSON form of <see cref="MaintenanceScope"/>.</summary>
internal sealed record ScopeDto(bool WholeSite, List<Guid>? Locations = null);

/// <summary>Converts a <see cref="MaintenanceScope"/> to and from its stored JSON.</summary>
internal static class MaintenanceJson
{
    public static string Scope(MaintenanceScope scope) =>
        JsonSerializer.Serialize(new ScopeDto(scope.WholeSite, scope.Locations?.Select(x => x.Value).ToList()), MaintenanceJsonContext.Default.ScopeDto);

    public static MaintenanceScope Scope(string json)
    {
        var d = JsonSerializer.Deserialize(json, MaintenanceJsonContext.Default.ScopeDto) ?? new ScopeDto(true);
        return new MaintenanceScope(d.WholeSite, d.Locations?.Select(LocationId.From).ToList());
    }
}
