using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>
/// The schema a script gives for the body of a webhook (SCR §8): the keywords of <c>watchpoint.d.ts</c> and no others. A script and a sender write what is checked here, in
/// the node, while the request waits. So a body is gone through once, and each value costs the same however long the lists of the schema are; the library for schemas
/// compares every item with every value of an <c>enum</c> and every name of <c>required</c>, which takes more than a second for the largest bodies.
/// </summary>
internal sealed class HookSchema
{
    /// <summary>The largest schema, in characters of its JSON.</summary>
    public const int MaxLength = 16 * 1024;

    /// <summary>The most values of an <c>enum</c>.</summary>
    public const int MaxValues = 200;

    private const int MaxViolations = 10;

    private static readonly FrozenSet<string> _types = new[] { "object", "array", "string", "number", "integer", "boolean", "null" }.ToFrozenSet(StringComparer.Ordinal);

    private readonly FrozenDictionary<string, HookSchema> _properties;
    private readonly string[] _required;
    private readonly string[]? _allowedTypes;
    private readonly FrozenSet<object>? _values;
    private readonly HookSchema? _items;
    private readonly bool _closed;
    private readonly decimal? _minimum;
    private readonly decimal? _maximum;
    private readonly int _minLength;
    private readonly int _maxLength;
    private readonly int _minItems;
    private readonly int _maxItems;

    private HookSchema(JsonElement schema)
    {
        JsonElement? Of(string keyword) => schema.TryGetProperty(keyword, out var value) ? value : null;
        int Count(string keyword, int without) => Of(keyword)?.GetInt32() ?? without;
        _allowedTypes = Of("type") is { } type ? type.ValueKind == JsonValueKind.Array ? [.. type.EnumerateArray().Select(t => t.GetString()!)] : [type.GetString()!] : null;
        _values = Of("enum")?.EnumerateArray().Select(ValueOf).ToFrozenSet();
        _properties = (Of("properties")?.EnumerateObject() ?? default).ToFrozenDictionary(p => p.Name, p => new HookSchema(p.Value), StringComparer.Ordinal);
        _required = [.. (Of("required")?.EnumerateArray() ?? default).Select(r => r.GetString()!).Distinct(StringComparer.Ordinal)];
        _closed = Of("additionalProperties")?.ValueKind == JsonValueKind.False;
        _items = Of("items") is { } items ? new HookSchema(items) : null;
        (_minimum, _maximum) = (Of("minimum")?.GetDecimal(), Of("maximum")?.GetDecimal());
        (_minLength, _maxLength) = (Count("minLength", 0), Count("maxLength", int.MaxValue));
        (_minItems, _maxItems) = (Count("minItems", 0), Count("maxItems", int.MaxValue));
    }

    /// <summary>Reads a schema.</summary>
    /// <param name="schema">What the script gives.</param>
    /// <param name="wrong">Where it is not one, or has a keyword that is not taken.</param>
    /// <returns>The schema, or <see langword="null"/>.</returns>
    public static HookSchema? Read(JsonElement schema, out string? wrong)
    {
        wrong = schema.GetRawText().Length > MaxLength ? $": {CommonErrorCodes.ValueTooLong.Value}" : Wrong(schema, string.Empty) is { } path ? $"{path}: {CommonErrorCodes.ValueNotAllowed.Value}" : null;
        return wrong is null ? new HookSchema(schema) : null;
    }

    /// <summary>Checks a body.</summary>
    /// <param name="body">The body.</param>
    /// <returns>What does not fit, at most ten places; empty when everything does.</returns>
    public IReadOnlyList<FieldError> Check(JsonElement body)
    {
        List<FieldError> wrong = [];
        try
        {
            Check(body, wrong);
            return wrong;
        }
        catch (InvalidOperationException)
        {
            // A text with half a character, as "\ud800": it is JSON, and no text.
            return [CommonErrors.InvalidFormatAt(string.Empty, "JSON object")];
        }
    }

    private void Check(JsonElement value, List<FieldError> wrong)
    {
        if (Misfit(value) is { } code)
        {
            wrong.Add(FieldError.Create(string.Empty, code));
        }

        if (value.ValueKind == JsonValueKind.Object && (_closed || _properties.Count > 0))
        {
            foreach (var member in value.EnumerateObject())
            {
                if (wrong.Count >= MaxViolations)
                {
                    return;
                }

                if (_properties.TryGetValue(member.Name, out var known))
                {
                    known.CheckAt(member.Name, member.Value, wrong);
                }
                else if (_closed)
                {
                    wrong.Add(FieldError.Create(At(member.Name, string.Empty), CommonErrorCodes.ValueNotAllowed));
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && _items is not null)
        {
            var at = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (wrong.Count >= MaxViolations)
                {
                    return;
                }

                _items.CheckAt(at++, item, wrong);
            }
        }
    }

    /// <summary>Checks what is in a value. Only what is wrong gets its place, so the names cost nothing for the rest.</summary>
    private void CheckAt(object at, JsonElement value, List<FieldError> wrong)
    {
        var before = wrong.Count;
        Check(value, wrong);
        for (var i = before; i < wrong.Count; i++)
        {
            wrong[i] = wrong[i] with { Path = At(string.Create(CultureInfo.InvariantCulture, $"{at}"), wrong[i].Path) };
        }
    }

    /// <summary>What is wrong with a value itself, not with what is in it.</summary>
    private ErrorCode? Misfit(JsonElement value)
    {
        if (_allowedTypes is not null && !_allowedTypes.Any(t => IsOf(value, t)))
        {
            return CommonErrorCodes.ValueInvalidFormat;
        }

        if (_values is not null && !_values.Contains(ValueOf(value)))
        {
            return CommonErrorCodes.ValueNotAllowed;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Number when _minimum is not null || _maximum is not null:
                // What is outside of a decimal is outside of every limit on its side; what is too small to be one is nothing.
                var number = value.TryGetDecimal(out var exact) ? exact : value.GetDouble() switch { >= 1 => decimal.MaxValue, <= -1 => decimal.MinValue, _ => 0 };
                return number < _minimum || number > _maximum ? CommonErrorCodes.ValueOutOfRange : null;
            case JsonValueKind.String when _minLength > 0 || _maxLength < int.MaxValue:
                var length = value.GetString()!.EnumerateRunes().Count();
                return length < _minLength ? CommonErrorCodes.ValueTooShort : length > _maxLength ? CommonErrorCodes.ValueTooLong : null;
            case JsonValueKind.Array:
                var count = value.GetArrayLength();
                return count < _minItems ? CommonErrorCodes.ValueRequired : count > _maxItems ? CommonErrorCodes.ValueTooLong : null;
            case JsonValueKind.Object when _required.Length > 0:
                var names = value.EnumerateObject().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                return _required.All(names.Contains) ? null : CommonErrorCodes.ValueRequired;
            default:
                return null;
        }
    }

    private static bool IsOf(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number,
        _ => value.ValueKind == JsonValueKind.Number && (value.TryGetDecimal(out var number) ? number == decimal.Truncate(number) : double.IsInteger(value.GetDouble())),
    };

    /// <summary>A value as it is compared: 1 and 1.0 are the same number, and no number is a text.</summary>
    private static object ValueOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.TryGetDecimal(out var number) ? number : value.GetDouble(),
        var kind => kind,
    };

    private static string At(string name, string rest) => $"/{name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)}{rest}";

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
                "type" => value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() is > 0 and <= 7 && value.EnumerateArray().All(IsType) : IsType(value),
                "enum" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= MaxValues
                    && value.EnumerateArray().All(v => v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)),
                "required" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String),
                "additionalProperties" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "properties" => value.ValueKind == JsonValueKind.Object,
                "items" => true,
                "title" or "description" => value.ValueKind == JsonValueKind.String,
                "minLength" or "maxLength" or "minItems" or "maxItems" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0,
                "minimum" or "maximum" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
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
