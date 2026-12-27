using System.Text.Json;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Expressions.Internal;

/// <summary>The types of device attributes in expressions, from the parameter schema of the device type (spec EXP §4.5, SCM §4.4).</summary>
internal static class AttributeTypes
{
    private const int MaxKnown = 20;

    /// <summary>The attributes a device type declares.</summary>
    public static IEnumerable<(string Key, ExprType Type)> Of(DeviceTypeDefinition type) =>
        type.Attributes.RawElement is { ValueKind: JsonValueKind.Object } schema
        && schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().Select(p => (p.Name, Map(p.Value)))
            : [];

    /// <summary>The type of values that can be of either type; <see langword="null"/> when there is none.</summary>
    public static ExprType? Common(ExprType a, ExprType b)
    {
        if (a.IsNumericWith(b))
        {
            return a.Kind == b.Kind ? a : ExprType.Decimal;
        }

        if (a.Kind != b.Kind)
        {
            return null;
        }

        return a.Kind switch
        {
            ExprTypeKind.String => a.IsEnum && b.IsEnum ? ExprType.EnumString([.. a.EnumValues!.Union(b.EnumValues!, StringComparer.Ordinal)]) : ExprType.String,
            ExprTypeKind.List => Common(a.ItemType!, b.ItemType!) is { } item ? ExprType.ListOf(item) : null,
            _ => a,
        };
    }

    /// <summary>A type as the diagnostics name it.</summary>
    public static string Word(ExprType type) =>
        type.Kind == ExprTypeKind.List ? $"list<{Word(type.ItemType!)}>" : type.Kind.ToString().ToLowerInvariant();

    /// <summary>The keys there are, as the diagnostics name them; a long list is cut.</summary>
    public static string Known(IReadOnlySet<string> keys) => keys.Count == 0
        ? "–"
        : string.Join(", ", keys.Order(StringComparer.Ordinal).Take(MaxKnown).Concat(keys.Count > MaxKnown ? ["…"] : []));

    private static ExprType Map(JsonElement field) =>
        field.ValueKind == JsonValueKind.Object && field.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() switch
            {
                "boolean" => ExprType.Bool,
                "integer" => ExprType.Int,
                "number" => ExprType.Decimal,
                "string" => field.TryGetProperty("enum", out var codes) && codes.ValueKind == JsonValueKind.Array
                    ? ExprType.EnumString([.. codes.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!)])
                    : ExprType.String,
                "entityRef" => ExprType.String,
                "timestamp" => ExprType.Timestamp,
                "duration" => ExprType.Duration,
                "array" => ExprType.ListOf(field.TryGetProperty("items", out var items) ? Map(items) : ExprType.Unknown),
                "object" => ExprType.Object,
                _ => ExprType.Unknown,
            }
            : ExprType.Unknown;
}
