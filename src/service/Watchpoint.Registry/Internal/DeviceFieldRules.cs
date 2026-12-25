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
                errors.Add(CustomFieldRules.Unknown(Path(prefix, key), key));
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

    /// <summary>The errors of one direct patch, with the paths of its body.</summary>
    public static IReadOnlyList<FieldError> CheckPatch(Device device, DevicePatch patch, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition> definitions)
    {
        var errors = new List<FieldError>();
        if (patch.CustomFieldsMerge.IsSpecified)
        {
            var after = device with { CustomFields = Merge(device.CustomFields, patch.CustomFieldsMerge.Value!, definitions, string.Empty, errors) };
            CheckValues(after, device, after.CustomFields, definitions, string.Empty, errors);
        }

        if (patch.GeometryMerge.IsSpecified)
        {
            CheckGeometry(device with { Geometry = DeviceGeometries.Merge(device.Geometry, patch.GeometryMerge.Value) }, device, string.Empty, errors);
        }

        return errors;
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
                    if (CustomFieldRules.CheckOptions(definition, $"/changes/{index}/definition/options") is { } options)
                    {
                        errors.Add(options);
                    }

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

            if (CustomFieldRules.Lost(was, now) is not { } lost)
            {
                continue;
            }

            var count = devices.Values.Count(d => d.CustomFields.TryGetValue(id, out var value)
                && before.Devices.TryGetValue(d.Id, out var old) && old.CustomFields.TryGetValue(id, out var stored) && stored == value && lost(value));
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
                errors.Add(CustomFieldRules.Unknown(Path(prefix, name), name));
            }
            else if (CustomFieldRules.CheckValue(definition, value, Path(prefix, definition.Key)) is { } error)
            {
                errors.Add(error);
            }
        }
    }

    private static void CheckGeometry(Device device, Device? was, string prefix, List<FieldError> errors)
    {
        if (device.Geometry is { } geometry && geometry != was?.Geometry)
        {
            errors.AddRange(CustomFieldRules.CheckGeometry(geometry, prefix + "/geometry"));
        }
    }
}
