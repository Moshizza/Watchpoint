using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Watchpoint.Integration.Modbus.Mapping;

/// <summary>Loads, validates, and expands Modbus mapping templates.</summary>
public static partial class TemplateLoader
{
    private static readonly JsonSerializerOptions _serializerOptions = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex NameRegex();

    /// <summary>Reads a template of the package by its name, with or without <c>.json</c>. The templates are in the assembly: no file is opened.</summary>
    /// <param name="name">The name: letters, digits, <c>.</c>, <c>-</c> and <c>_</c>.</param>
    /// <returns>The document, or null when the package has no such template.</returns>
    public static string? ReadBuiltIn(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!NameRegex().IsMatch(name))
        {
            return null;
        }

        var resource = "templates/" + (name.EndsWith(".json", StringComparison.Ordinal) ? name : name + ".json");
        using var stream = typeof(TemplateLoader).Assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The id by which a unit names a template of the site.</summary>
    /// <param name="document">The template document.</param>
    /// <returns>The id, or null when it has none.</returns>
    public static string? IdOf(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document["id"] is JsonValue id && id.TryGetValue<string>(out var name) ? name : null;
    }

    /// <summary>Parses template JSON text into a strongly-typed <see cref="MappingTemplate"/>.</summary>
    public static MappingTemplate ParseTemplate(string json)
    {
        return JsonSerializer.Deserialize<MappingTemplate>(json, _serializerOptions)
            ?? throw new InvalidOperationException("Failed to deserialize template JSON.");
    }

    /// <summary>The most devices of a unit, and so the most a <c>repeat</c> can make.</summary>
    public const int MaxDevices = 10_000;

    private const int LastAddress = ushort.MaxValue;

    /// <summary>Resolves an address of a template to its table and its zero-based address (C-MODBUS §4).</summary>
    /// <param name="tableStr">The table; the traditional numbers say it too, and have to agree.</param>
    /// <param name="addressObj">A number, or an expression of <c>index</c> in braces.</param>
    /// <param name="index">Which of the repeated devices.</param>
    /// <param name="offset">What the unit adds.</param>
    /// <param name="length">How many addresses the value takes.</param>
    /// <returns>The table and the first address.</returns>
    /// <exception cref="TemplateException">It is no address, or the value does not lie within 0 to 65535.</exception>
    public static (ModbusTable Table, ushort Address) ResolveAddress(string tableStr, object addressObj, int index = 1, int offset = 0, int length = 1)
    {
        var number = EvaluateAddressExpression(addressObj, index);
        var (table, zeroBased) = tableStr.ToUpperInvariant() switch
        {
            // Without a table, 1 to 65536 is the traditional number of a coil.
            "" when number is >= 1 and <= 10000 => (ModbusTable.Coil, number - 1),
            "" => Traditional(number) ?? throw new TemplateException($"a table for address {number.ToString(CultureInfo.InvariantCulture)}"),
            "COIL" => (ModbusTable.Coil, number),
            "DISCRETEINPUT" => Of(ModbusTable.DiscreteInput),
            "HOLDING" => Of(ModbusTable.Holding),
            "INPUT" => Of(ModbusTable.Input),
            _ => throw new TemplateException("the table coil, discreteInput, holding or input"),
        };

        var first = (long)zeroBased + offset;
        return first >= 0 && first + length - 1 <= LastAddress
            ? (table, (ushort)first)
            : throw new TemplateException($"an address from 0 to 65535 instead of {Shown(addressObj)}, which is {first.ToString(CultureInfo.InvariantCulture)} with the offset");

        (ModbusTable Table, int Address) Of(ModbusTable said) => Traditional(number) switch
        {
            null => (said, number),
            { } other when other.Table == said => other,
            { } other => throw new TemplateException($"an address of the table {tableStr} instead of {Shown(addressObj)}, which is one of {other.Table}"),
        };
    }

    /// <summary>Evaluates an address: a number, or an expression of <c>index</c> in braces with <c>+ - * /</c> and parentheses.</summary>
    /// <param name="addressObj">The address as written.</param>
    /// <param name="index">Which of the repeated devices.</param>
    /// <returns>The number.</returns>
    /// <exception cref="TemplateException">It is neither.</exception>
    public static int EvaluateAddressExpression(object addressObj, int index)
    {
        var text = (addressObj is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : Convert.ToString(addressObj, CultureInfo.InvariantCulture))?.Trim() ?? "";
        var value = text is ['{', .. var inner, '}']
            ? AddressExpression.Evaluate(inner, index)
            : int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;
        return value ?? throw new TemplateException($"a number or an expression of index as the address instead of {Shown(addressObj)}");
    }

    /// <summary>The table and zero-based address of a traditional number, or null when it is none.</summary>
    private static (ModbusTable Table, int Address)? Traditional(int number) => number switch
    {
        >= 400001 and <= 465536 => (ModbusTable.Holding, number - 400001),
        >= 300001 and <= 365536 => (ModbusTable.Input, number - 300001),
        >= 100001 and <= 165536 => (ModbusTable.DiscreteInput, number - 100001),
        >= 40001 and <= 49999 => (ModbusTable.Holding, number - 40001),
        >= 30001 and <= 39999 => (ModbusTable.Input, number - 30001),
        >= 10001 and <= 19999 => (ModbusTable.DiscreteInput, number - 10001),
        _ => null,
    };

    /// <summary>What a template says, short enough for a message.</summary>
    private static string Shown(object? written)
    {
        var text = Convert.ToString(written, CultureInfo.InvariantCulture) ?? "";
        return $"\"{(text.Length > 60 ? text[..60] + "…" : text)}\"";
    }

    /// <summary>Expands templates by processing repeats, offsets, exclusions, and custom names.</summary>
    public static IReadOnlyList<(DeviceTemplate Device, IReadOnlyList<PointDefinition> Points)> ExpandTemplate(
        MappingTemplate template,
        int globalOffset = 0,
        string prefix = "",
        IReadOnlyDictionary<string, string>? customNames = null,
        ISet<string>? excludeKeys = null)
    {
        var result = new List<(DeviceTemplate, IReadOnlyList<PointDefinition>)>();

        if (template.Devices.Sum(d => (long)Math.Max(1, d.Repeat?.Count ?? 1)) > MaxDevices)
        {
            throw new TemplateException($"at most {MaxDevices.ToString(CultureInfo.InvariantCulture)} devices of a template");
        }

        foreach (var dev in template.Devices)
        {
            var repeatCount = dev.Repeat?.Count ?? 1;
            if (repeatCount < 1)
            {
                throw new TemplateException($"a repeat count of 1 or more (device {Shown(dev.Key)})");
            }

            for (var idx = 1; idx <= repeatCount; idx++)
            {
                var expandedKey = dev.Key.Replace("{index}", idx.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
                var fullKey = string.IsNullOrEmpty(prefix) ? expandedKey : $"{prefix}{expandedKey}";

                if (excludeKeys?.Contains(fullKey) == true || excludeKeys?.Contains(expandedKey) == true)
                {
                    continue;
                }

                // The addresses of a command are written for the first device, as those of the points.
                var commands = dev.Commands?.ToDictionary(c => c.Key, c => c.Value with { Index = idx, AddressOffset = globalOffset });
                var points = new List<PointDefinition>();
                try
                {
                    points.AddRange(dev.Points.Select(pt => PointOf(pt, idx, globalOffset, fullKey)));
                    foreach (var command in commands?.Values.AsEnumerable() ?? [])
                    {
                        CheckCommand(command);
                    }
                }
                catch (TemplateException ex)
                {
                    throw new TemplateException($"{ex.Message} (device {Shown(fullKey)})");
                }

                var customName = customNames is not null && customNames.TryGetValue(fullKey, out var cn) ? cn : null;
                var names = dev.Name is null ? new Dictionary<string, string>() : new Dictionary<string, string>(dev.Name);
                if (customName is not null)
                {
                    names["en"] = customName;
                }
                else
                {
                    foreach (var lang in names.Keys.ToList())
                    {
                        names[lang] = names[lang].Replace("{index}", idx.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
                    }
                }

                var expandedDevice = dev with { Key = fullKey, Name = names, Commands = commands };
                result.Add((expandedDevice, points));
            }
        }

        return result;
    }

    private static PointDefinition PointOf(TemplatePoint point, int index, int offset, string device)
    {
        var registers = GetRegisterCount(point.DataType);
        var (table, address) = ResolveAddress(point.Table, point.Address, index, offset);
        if (table is ModbusTable.Holding or ModbusTable.Input)
        {
            ResolveAddress(point.Table, point.Address, index, offset, registers);
        }

        return new PointDefinition(point.Property, table, address, point.DataType, registers, point.WordOrder ?? "bigEndian", point.ByteOrder ?? "bigEndian",
            point.Bit, point.Scale ?? 1m, point.Offset ?? 0m, point.EnumMap, DeviceKey: device);
    }

    private static int GetRegisterCount(string dataType)
    {
        return dataType.ToLowerInvariant() switch
        {
            "bit" => 1,
            "int16" => 1,
            "uint16" => 1,
            "bcd16" => 1,
            "int32" => 2,
            "uint32" => 2,
            "float32" => 2,
            "bcd32" => 2,
            "int64" => 4,
            "uint64" => 4,
            "float64" => 4,
            "stringascii" => 1,
            "stringutf8" => 1,
            _ => throw new TemplateException($"a data type of a register or bit instead of {Shown(dataType)}"),
        };
    }

    /// <summary>Every address of the commands of a device is one that can be written or read.</summary>
    private static void CheckCommand(CommandDefinition command)
    {
        foreach (var write in command.Write.Concat(command.Pulse?.ThenWrite ?? []))
        {
            var (table, _) = ResolveAddress(write.Table, write.Address, command.Index, command.AddressOffset);
            if (table is not (ModbusTable.Coil or ModbusTable.Holding))
            {
                throw new TemplateException($"the table coil or holding for a write instead of {table}");
            }

            // A value taken for another one switches an output the wrong way. A signed register may be written as a negative number.
            var fits = write.Value switch
            {
                null => false,
                JsonElement value when table == ModbusTable.Coil => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                JsonElement value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= short.MinValue and <= ushort.MaxValue,
                _ => true,
            };
            if (!fits)
            {
                throw new TemplateException(table == ModbusTable.Coil
                    ? $"true or false as the value of a coil instead of {Shown(write.Value)}"
                    : $"a whole number from -32768 to 65535 as the value of a register instead of {Shown(write.Value)}");
            }
        }

        if (command.Verify is { } verify)
        {
            if (verify.Expected is null or JsonElement { ValueKind: not (JsonValueKind.True or JsonValueKind.False) })
            {
                throw new TemplateException($"true or false as the expected value instead of {Shown(verify.Expected)}");
            }

            ResolveAddress(verify.Table, verify.Address, command.Index, command.AddressOffset);
        }
    }
}
