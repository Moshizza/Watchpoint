using System.Collections.Frozen;
using System.Text.Json;
using Json.Schema;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Internal.Gateway;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>
/// The schema a script gives for the body of a webhook (SCR §8): the keywords of <c>watchpoint.d.ts</c> and no others. A script and a sender write what is checked here, in
/// the node, so nothing may take long: no expressions, no references, no alternatives.
/// </summary>
internal sealed class HookSchema
{
    /// <summary>The largest schema, in characters of its JSON.</summary>
    public const int MaxLength = 16 * 1024;

    private static readonly FrozenSet<string> _texts = new[] { "title", "description" }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string> _counts = new[] { "minLength", "maxLength", "minItems", "maxItems" }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string> _numbers = new[] { "minimum", "maximum" }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly FrozenSet<string> _types = new[] { "object", "array", "string", "number", "integer", "boolean", "null" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly JsonSchema _schema;

    private HookSchema(JsonSchema schema) => _schema = schema;

    /// <summary>Reads a schema.</summary>
    /// <param name="schema">What the script gives.</param>
    /// <param name="wrong">Where it is not one, or has a keyword that is not taken.</param>
    /// <returns>The schema, or <see langword="null"/>.</returns>
    public static HookSchema? Read(JsonElement schema, out string? wrong)
    {
        wrong = schema.GetRawText().Length > MaxLength ? $": {CommonErrorCodes.ValueTooLong.Value}" : Wrong(schema, string.Empty) is { } path ? $"{path}: {CommonErrorCodes.ValueNotAllowed.Value}" : null;
        return wrong is null ? new HookSchema(JsonSchema.FromText(schema.GetRawText(), new BuildOptions { SchemaRegistry = new SchemaRegistry() })) : null;
    }

    /// <summary>Checks a body.</summary>
    /// <param name="body">The body.</param>
    /// <returns>What does not fit; empty when everything does.</returns>
    public IReadOnlyList<FieldError> Check(JsonElement body) => ScriptSchemas.Check(_schema, body);

    private static string? Wrong(JsonElement schema, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return path;
        }

        foreach (var keyword in schema.EnumerateObject())
        {
            var (name, value, at) = (keyword.Name, keyword.Value, $"{path}/{keyword.Name}");
            var fits = name switch
            {
                "type" => value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() > 0 && value.EnumerateArray().All(IsType) : IsType(value),
                "enum" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
                "required" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String),
                "additionalProperties" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "properties" => value.ValueKind == JsonValueKind.Object,
                "items" => true,
                _ when _texts.Contains(name) => value.ValueKind == JsonValueKind.String,
                _ when _counts.Contains(name) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0,
                _ when _numbers.Contains(name) => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
                _ => false,
            };
            if (!fits)
            {
                return at;
            }

            var inner = name switch
            {
                "items" => Wrong(value, at),
                "properties" => value.EnumerateObject().Select(p => Wrong(p.Value, $"{at}/{p.Name}")).FirstOrDefault(w => w is not null),
                _ => null,
            };
            if (inner is not null)
            {
                return inner;
            }
        }

        return null;
    }

    private static bool IsType(JsonElement value) => value.ValueKind == JsonValueKind.String && _types.Contains(value.GetString()!);
}
