using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Integration.Sdk.Settings;

/// <summary>Reads typed settings from JSON and collects field errors with JSON pointer paths. A field that is missing or <c>null</c> has its default.</summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Each method is named for the JSON it reads.")]
public static class JsonFields
{
    /// <summary>The ISO 8601 text of a duration.</summary>
    public static string Iso(TimeSpan value) => XmlConvert.ToString(value);

    /// <summary>The path of an element of a list.</summary>
    public static string At(string path, int index) => path + "/" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the field is there and not <c>null</c>.</summary>
    public static bool Present(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    /// <summary>Reads a text.</summary>
    public static string? String(JsonElement o, string name, string path, int maxLength, bool required, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            if (required)
            {
                errors.Add(CommonErrors.RequiredAt(path));
            }

            return null;
        }

        var v = o.GetProperty(name);
        if (v.ValueKind != JsonValueKind.String)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "string"));
            return null;
        }

        var s = v.GetString()!;
        if (s.Length > maxLength)
        {
            errors.Add(CommonErrors.TooLongAt(path, maxLength));
            return null;
        }

        if (required && string.IsNullOrWhiteSpace(s))
        {
            errors.Add(CommonErrors.RequiredAt(path));
            return null;
        }

        return s;
    }

    /// <summary>Reads one of the allowed texts.</summary>
    public static string? Enum(JsonElement o, string name, string path, string? fallback, IReadOnlyList<string> allowed, List<FieldError> errors)
    {
        var value = String(o, name, path, 64, false, errors);
        if (value is null)
        {
            return fallback;
        }

        if (!allowed.Contains(value, StringComparer.Ordinal))
        {
            errors.Add(CommonErrors.NotAllowedAt(path, allowed));
            return fallback;
        }

        return value;
    }

    /// <summary>Reads an integer within its bounds.</summary>
    public static int Int(JsonElement o, string name, string path, int fallback, int min, int max, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            return fallback;
        }

        var v = o.GetProperty(name);
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var value))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "integer"));
            return fallback;
        }

        if (value < min || value > max)
        {
            errors.Add(CommonErrors.OutOfRangeAt(path, min, max));
            return fallback;
        }

        return value;
    }

    /// <summary>Reads a number.</summary>
    public static double? Number(JsonElement o, string name, string path, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            return null;
        }

        var v = o.GetProperty(name);
        if (v.ValueKind != JsonValueKind.Number)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "number"));
            return null;
        }

        return v.GetDouble();
    }

    /// <summary>Reads a boolean.</summary>
    public static bool Bool(JsonElement o, string name, string path, bool fallback, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            return fallback;
        }

        var v = o.GetProperty(name);
        if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "boolean"));
            return fallback;
        }

        return v.GetBoolean();
    }

    /// <summary>Reads an ISO 8601 duration within its bounds.</summary>
    public static TimeSpan Duration(JsonElement o, string name, string path, TimeSpan fallback, TimeSpan min, TimeSpan max, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            return fallback;
        }

        var v = o.GetProperty(name);
        TimeSpan value;
        try
        {
            value = v.ValueKind == JsonValueKind.String ? XmlConvert.ToTimeSpan(v.GetString()!) : throw new FormatException();
        }
        catch (FormatException)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "ISO 8601 duration"));
            return fallback;
        }

        if (value < min || value > max)
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", Iso(min)), ("max", Iso(max))));
            return fallback;
        }

        return value;
    }

    /// <summary>Gets an array property, or an empty array; reports a non-array or one over <paramref name="maxItems"/>.</summary>
    public static IReadOnlyList<JsonElement> Array(JsonElement o, string name, string path, int maxItems, List<FieldError> errors)
    {
        if (!Present(o, name))
        {
            return [];
        }

        var v = o.GetProperty(name);
        if (v.ValueKind != JsonValueKind.Array)
        {
            errors.Add(CommonErrors.InvalidFormatAt(path, "array"));
            return [];
        }

        if (v.GetArrayLength() > maxItems)
        {
            errors.Add(CommonErrors.OutOfRangeAt(path, 0, maxItems));
            return [];
        }

        return [.. v.EnumerateArray()];
    }

    /// <summary>Reads a list of texts.</summary>
    public static IReadOnlyList<string> Strings(JsonElement o, string name, string path, int maxItems, int maxLength, List<FieldError> errors)
    {
        var list = new List<string>();
        var items = Array(o, name, path, maxItems, errors);
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].ValueKind != JsonValueKind.String)
            {
                errors.Add(CommonErrors.InvalidFormatAt(At(path, i), "string"));
            }
            else if (items[i].GetString()!.Length > maxLength)
            {
                errors.Add(CommonErrors.TooLongAt(At(path, i), maxLength));
            }
            else
            {
                list.Add(items[i].GetString()!);
            }
        }

        return list;
    }
}
