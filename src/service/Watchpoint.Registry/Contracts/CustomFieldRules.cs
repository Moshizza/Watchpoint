using System.Globalization;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// The rules of custom fields and of a device's geometry (REG §4), for the registry's writer and for whoever checks an edit before it is
/// written (the drafts of the configuration).
/// </summary>
public static class CustomFieldRules
{
    /// <summary>The longest text value.</summary>
    public const int MaxText = 1_000;

    /// <summary>The longest option of a choice.</summary>
    public const int MaxOption = 100;

    /// <summary>The most options of a choice.</summary>
    public const int MaxOptions = 200;

    /// <summary>The longest range of a device, metres.</summary>
    public const double MaxRange = 10_000;

    /// <summary>The error of a value whose definition does not exist.</summary>
    /// <param name="path">The path of the value.</param>
    /// <param name="key">The key.</param>
    /// <returns>The error.</returns>
    public static FieldError Unknown(string path, string key) => FieldError.Create(path, RegistryErrors.CustomFieldNotFound(key).Code, ("id", key));

    /// <summary>Checks the options of a definition: a choice has some, no other kind has any.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="path">The path of the options.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    public static FieldError? CheckOptions(CustomFieldDefinition definition, string path)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var options = definition.Options;
        if (definition.Kind != CustomFieldKind.Enum)
        {
            return options.Count > 0 ? FieldError.Create(path, CommonErrorCodes.ValueNotAllowed) : null;
        }

        if (options.Count == 0 || options.Any(string.IsNullOrWhiteSpace))
        {
            return FieldError.Create(path, CommonErrorCodes.ValueRequired);
        }

        if (options.Count > MaxOptions)
        {
            return FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", 1L), ("max", (long)MaxOptions));
        }

        if (options.Any(o => o.Length > MaxOption))
        {
            return FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", (long)MaxOption));
        }

        return options.GroupBy(o => o, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice
            ? FieldError.Create(path, CommonErrorCodes.ValueDuplicate, ("value", twice.Key))
            : null;
    }

    /// <summary>Checks a value against its definition.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="value">The value.</param>
    /// <param name="path">The path of the value.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    public static FieldError? CheckValue(CustomFieldDefinition definition, WpValue value, string path)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var (kind, expected) = definition.Kind switch
        {
            CustomFieldKind.Int => (WpValueKind.Int, "integer"),
            CustomFieldKind.Decimal => (WpValueKind.Decimal, "decimal"),
            CustomFieldKind.Bool => (WpValueKind.Bool, "boolean"),
            CustomFieldKind.Date => (WpValueKind.String, "yyyy-MM-dd"),
            _ => (WpValueKind.String, "string"),
        };
        if (value.Kind != kind)
        {
            return FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat, ("expected", expected));
        }

        return definition.Kind switch
        {
            CustomFieldKind.String when string.IsNullOrWhiteSpace(value.AsString()) => FieldError.Create(path, CommonErrorCodes.ValueRequired),
            CustomFieldKind.String when value.AsString().Length > MaxText => FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", (long)MaxText)),
            CustomFieldKind.Date when !DateOnly.TryParseExact(value.AsString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) =>
                FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat, ("expected", expected)),
            CustomFieldKind.Enum when !definition.Options.Contains(value.AsString(), StringComparer.Ordinal) =>
                FieldError.Create(path, CommonErrorCodes.ValueNotAllowed, ("value", value.AsString())),
            _ => null,
        };
    }

    /// <summary>
    /// Which values a changed definition would leave behind it (REG §6 step 9): every value when the kind or the target changes, the
    /// values of removed options, else none.
    /// </summary>
    /// <param name="was">The definition as it is.</param>
    /// <param name="now">The definition as it will be.</param>
    /// <returns>Whether a value is one of them, or <see langword="null"/> when there can be none.</returns>
    public static Func<WpValue, bool>? Lost(CustomFieldDefinition was, CustomFieldDefinition now)
    {
        ArgumentNullException.ThrowIfNull(was);
        ArgumentNullException.ThrowIfNull(now);
        if (was.Kind != now.Kind || was.Target != now.Target)
        {
            return _ => true;
        }

        var removed = was.Options.Except(now.Options, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        return removed.Count == 0 ? null : value => value.Kind == WpValueKind.String && removed.Contains(value.AsString());
    }

    /// <summary>Checks a geometry: every member in its bounds, latitude and longitude only together.</summary>
    /// <param name="geometry">The geometry.</param>
    /// <param name="path">The path of the geometry.</param>
    /// <returns>The errors.</returns>
    public static IReadOnlyList<FieldError> CheckGeometry(DeviceGeometry geometry, string path)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var errors = new List<FieldError>();
        Bounds("latitude", geometry.Latitude, v => v is >= -90 and <= 90, -90, 90);
        Bounds("longitude", geometry.Longitude, v => v is >= -180 and <= 180, -180, 180);
        Bounds("azimuth", geometry.Azimuth, v => v is >= 0 and < 360, 0, 360);
        Bounds("fieldOfView", geometry.FieldOfView, v => v is > 0 and <= 360, 0, 360);
        Bounds("range", geometry.Range, v => v is > 0 and <= MaxRange, 0, MaxRange);
        if (geometry.Latitude is null != geometry.Longitude is null)
        {
            errors.Add(FieldError.Create($"{path}/{(geometry.Latitude is null ? "latitude" : "longitude")}", CommonErrorCodes.ValueRequired));
        }

        return errors;

        void Bounds(string member, double? value, Func<double, bool> allowed, double min, double max)
        {
            if (value is { } v && !allowed(v))
            {
                errors.Add(FieldError.Create($"{path}/{member}", CommonErrorCodes.ValueOutOfRange, ("min", min), ("max", max)));
            }
        }
    }
}
