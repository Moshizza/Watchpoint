using System.Globalization;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// R8 for custom fields, and the bounds of the geometry (REG §4, §6): only what a change writes is checked, so a value an
/// older version stored never blocks another write, e.g. a reconcile.
/// </summary>
internal static class DeviceFieldRules
{
    /// <summary>The longest text value.</summary>
    public const int MaxText = 1_000;

    /// <summary>The longest option of a choice.</summary>
    public const int MaxOption = 100;

    /// <summary>The most options of a choice.</summary>
    public const int MaxOptions = 200;

    private const double MaxRange = 10_000;

    /// <summary>Merges values given by key into the values of a device (by definition id); an unknown key is an error at its path.</summary>
    public static IReadOnlyDictionary<CustomFieldId, WpValue> Merge(
        IReadOnlyDictionary<CustomFieldId, WpValue> current,
        IReadOnlyDictionary<string, WpValue> merge,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions,
        string prefix,
        List<FieldError> errors)
    {
        var merged = new Dictionary<CustomFieldId, WpValue>(current);
        foreach (var (key, value) in merge)
        {
            if (ByKey(definitions, key) is not { } definition)
            {
                errors.Add(Unknown(Path(prefix, key), key));
            }
            else if (value.IsNull)
            {
                merged.Remove(definition.Id);
            }
            else
            {
                merged[definition.Id] = value;
            }
        }

        return merged;
    }

    /// <summary>Checks the definitions, values and geometries the batch writes, in the state after the whole batch.</summary>
    public static void Check(
        RegistryChangeBatch batch,
        RegistrySnapshot before,
        IReadOnlyDictionary<DeviceId, Device> devices,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions,
        List<FieldError> errors)
    {
        for (var index = 0; index < batch.Changes.Count; index++)
        {
            switch (batch.Changes[index])
            {
                case RegistryChange.UpsertCustomField { Definition: var definition }:
                    CheckOptions(definition, $"/changes/{index}/definition/options", errors);
                    break;
                case RegistryChange.UpsertDevice { Device: { Id: var id } given } when devices.TryGetValue(id, out var device):
                    var was = before.Devices.GetValueOrDefault(id);
                    CheckValues(device, was, given.CustomFields, definitions, $"/changes/{index}/device", errors);
                    CheckGeometry(device, was, $"/changes/{index}/device", errors);
                    break;
                case RegistryChange.PatchDevice patch when devices.TryGetValue(patch.Id, out var device):
                    var old = before.Devices.GetValueOrDefault(patch.Id);
                    if (patch.Patch.CustomFieldsMerge.IsSpecified)
                    {
                        var written = patch.Patch.CustomFieldsMerge.Value!.Select(v => (Field: ByKey(definitions, v.Key), v.Value))
                            .Where(v => v.Field is not null).Select(v => KeyValuePair.Create(v.Field!.Id, v.Value));
                        CheckValues(device, old, written, definitions, $"/changes/{index}/device", errors);
                    }

                    if (patch.Patch.GeometryMerge.IsSpecified)
                    {
                        CheckGeometry(device, old, $"/changes/{index}/device", errors);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// A changed definition that leaves values behind it would not allow: another kind or target while a device keeps a
    /// value, or a removed option a device still has. The key, the name and <c>required</c> are free.
    /// </summary>
    public static Error? FirstInUse(RegistrySnapshot before, IReadOnlyDictionary<DeviceId, Device> devices,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions)
    {
        foreach (var (id, now) in definitions)
        {
            if (!before.CustomFields.TryGetValue(id, out var was) || ReferenceEquals(was, now))
            {
                continue;
            }

            var other = was.Kind != now.Kind || was.Target != now.Target;
            var removed = was.Options.Except(now.Options, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            if (!other && removed.Count == 0)
            {
                continue;
            }

            var count = devices.Values.Count(d => d.CustomFields.TryGetValue(id, out var value)
                && before.Devices.TryGetValue(d.Id, out var old) && old.CustomFields.TryGetValue(id, out var stored) && stored == value
                && (other || (value.Kind == WpValueKind.String && removed.Contains(value.AsString()))));
            if (count > 0)
            {
                return RegistryErrors.CustomFieldInUse(now.Key, count);
            }
        }

        return null;
    }

    private static CustomFieldDefinition? ByKey(IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions, string key) =>
        definitions.Values.FirstOrDefault(d => d.Target == CustomFieldTarget.Device && d.Key == key);

    private static string Path(string prefix, string key) => prefix + "/customFields/" + key;

    private static FieldError Unknown(string path, string key) =>
        FieldError.Create(path, RegistryErrors.CustomFieldNotFound(key).Code, ("id", key));

    private static void CheckOptions(CustomFieldDefinition definition, string path, List<FieldError> errors)
    {
        var options = definition.Options;
        if (definition.Kind != CustomFieldKind.Enum)
        {
            if (options.Count > 0)
            {
                errors.Add(FieldError.Create(path, CommonErrorCodes.ValueNotAllowed));
            }
        }
        else if (options.Count == 0 || options.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueRequired));
        }
        else if (options.Count > MaxOptions)
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueOutOfRange, ("min", 1L), ("max", (long)MaxOptions)));
        }
        else if (options.Any(o => o.Length > MaxOption))
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueTooLong, ("max", (long)MaxOption)));
        }
        else if (options.GroupBy(o => o, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            errors.Add(FieldError.Create(path, CommonErrorCodes.ValueDuplicate, ("value", twice.Key)));
        }
    }

    private static void CheckValues(Device device, Device? was, IEnumerable<KeyValuePair<CustomFieldId, WpValue>> written,
        IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions, string prefix, List<FieldError> errors)
    {
        foreach (var (id, value) in written)
        {
            // Not what a later change of the batch wrote instead, nor what the device had before.
            if (!device.CustomFields.TryGetValue(id, out var final) || final != value || (was?.CustomFields.TryGetValue(id, out var stored) == true && stored == value))
            {
                continue;
            }

            if (!definitions.TryGetValue(id, out var definition) || definition.Target != CustomFieldTarget.Device)
            {
                var name = id.Value.ToString("D");
                errors.Add(Unknown(Path(prefix, name), name));
            }
            else if (CheckValue(definition, value, Path(prefix, definition.Key)) is { } error)
            {
                errors.Add(error);
            }
        }
    }

    private static FieldError? CheckValue(CustomFieldDefinition definition, WpValue value, string path)
    {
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

    private static void CheckGeometry(Device device, Device? was, string prefix, List<FieldError> errors)
    {
        if (device.Geometry is not { } g || g == was?.Geometry)
        {
            return;
        }

        Bounds("latitude", g.Latitude, v => v is >= -90 and <= 90, -90, 90);
        Bounds("longitude", g.Longitude, v => v is >= -180 and <= 180, -180, 180);
        Bounds("azimuth", g.Azimuth, v => v is >= 0 and < 360, 0, 360);
        Bounds("fieldOfView", g.FieldOfView, v => v is > 0 and <= 360, 0, 360);
        Bounds("range", g.Range, v => v is > 0 and <= MaxRange, 0, MaxRange);
        if (g.Latitude is null != g.Longitude is null)
        {
            errors.Add(FieldError.Create($"{prefix}/geometry/{(g.Latitude is null ? "latitude" : "longitude")}", CommonErrorCodes.ValueRequired));
        }

        void Bounds(string member, double? value, Func<double, bool> allowed, double min, double max)
        {
            if (value is { } v && !allowed(v))
            {
                errors.Add(FieldError.Create($"{prefix}/geometry/{member}", CommonErrorCodes.ValueOutOfRange, ("min", min), ("max", max)));
            }
        }
    }
}
