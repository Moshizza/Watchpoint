using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Model;

/// <summary>The JSON form of parameter values and arguments (spec RPT §4).</summary>
internal static class ParameterValues
{
    public const int MaxItems = 200;
    public const int MaxTextLength = 200;

    /// <summary>The most devices of one value: each is a line of its own in a chart (spec RPT §5).</summary>
    public const int MaxDevices = 8;

    /// <summary>Checks a value.</summary>
    /// <returns>A stable word for what is wrong, or <see langword="null"/>.</returns>
    public static string? Check(ParameterKind kind, IReadOnlyList<string>? options, JsonElement value) => kind switch
    {
        ParameterKind.TimeRange => ReportRange.Parse(value) is null ? "range" : null,
        ParameterKind.Scope or ParameterKind.Users or ParameterKind.UserGroups => Ids(value) is null ? "ids" : null,
        ParameterKind.Priority => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var p) && p is >= 1 and <= 1000 ? null : "priority",
        ParameterKind.Text => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= MaxTextLength ? null : "text",
        ParameterKind.Number => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n) ? null : "number",
        ParameterKind.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "boolean",
        ParameterKind.Enum => value.ValueKind == JsonValueKind.String && options?.Contains(value.GetString()!, StringComparer.Ordinal) == true ? null : "option_unknown",
        ParameterKind.Devices => Ids(value) switch { null => "ids", { Count: 0 } => "missing", { Count: > MaxDevices } => "too_many", _ => null },
        ParameterKind.Property => value.ValueKind == JsonValueKind.String && PropertyPath.Parse(value.GetString()).IsSuccess ? null : "property",
        _ => "kind",
    };

    /// <summary>The ids of a list, or <see langword="null"/> when it is not one.</summary>
    public static IReadOnlyList<Guid>? Ids(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxItems)
        {
            return null;
        }

        var ids = new List<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id) || id == Guid.Empty)
            {
                return null;
            }

            ids.Add(id);
        }

        return ids;
    }
}
