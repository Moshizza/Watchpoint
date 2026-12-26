using System.Text.Json;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>What whoever starts an automation gives it (spec AUT §6).</summary>
internal static class GivenValues
{
    /// <summary>The longest text a parameter can have.</summary>
    public const int MaxText = 1000;

    /// <summary>The values of <c>trigger</c> from what was given, each checked against its declaration.</summary>
    /// <param name="parameters">The declarations.</param>
    /// <param name="given">What was given.</param>
    /// <param name="errors">Where errors go.</param>
    /// <returns>The values.</returns>
    public static Dictionary<string, WpValue> Read(IReadOnlyList<Parameter> parameters, JsonElement? given, List<FieldError> errors)
    {
        Dictionary<string, WpValue> values = new(StringComparer.Ordinal);
        Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
        if (given is { ValueKind: JsonValueKind.Object } body)
        {
            foreach (var field in body.EnumerateObject())
            {
                fields[field.Name] = field.Value;
            }
        }
        else if (given is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            errors.Add(CommonErrors.InvalidFormatAt("/parameters", "object"));
            return values;
        }

        foreach (var parameter in parameters)
        {
            var path = "/parameters/" + parameter.Name;
            if (!fields.Remove(parameter.Name, out var field) || field.ValueKind == JsonValueKind.Null)
            {
                if (parameter.Required)
                {
                    errors.Add(CommonErrors.RequiredAt(path));
                }

                continue;
            }

            if (field is { ValueKind: JsonValueKind.String } && field.GetString()!.Length > MaxText)
            {
                errors.Add(CommonErrors.TooLongAt(path, MaxText));
            }
            else if (ValueOf(parameter.Type.Kind, field) is { } value)
            {
                values["parameters." + parameter.Name] = value;
            }
            else
            {
                errors.Add(CommonErrors.InvalidFormatAt(path, NameOf(parameter.Type)));
            }
        }

        errors.AddRange(fields.Keys.Select(name => CommonErrors.NotAllowedAt("/parameters", [.. parameters.Select(p => p.Name)])).Take(1));
        return values;
    }

    /// <summary>The name of a type as documents write it.</summary>
    /// <param name="type">The type.</param>
    /// <returns>The name.</returns>
    public static string NameOf(ExprType type) => JsonNamingPolicy.CamelCase.ConvertName(type.Kind.ToString());

    private static WpValue? ValueOf(ExprTypeKind type, JsonElement field) => (type, field.ValueKind) switch
    {
        (ExprTypeKind.Bool, JsonValueKind.True or JsonValueKind.False) => WpValue.Bool(field.GetBoolean()),
        (ExprTypeKind.Int, JsonValueKind.Number) when field.TryGetInt64(out var number) => WpValue.Int(number),
        (ExprTypeKind.Decimal, JsonValueKind.Number) when field.TryGetDecimal(out var number) => WpValue.Decimal(number),
        (ExprTypeKind.String, JsonValueKind.String) => WpValue.String(field.GetString()!),
        _ => null,
    };
}
