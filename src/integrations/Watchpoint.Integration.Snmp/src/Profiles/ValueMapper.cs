using System.Globalization;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Snmp.Profiles;

/// <summary>Turns counters into rates: wrap-around of 32 and 64 bit counters, and discontinuity when the agent restarted.</summary>
internal sealed class RateTracker
{
    private static readonly decimal _wrap32 = 4_294_967_296m;
    private static readonly decimal _wrap64 = 18_446_744_073_709_551_616m;

    private readonly Dictionary<string, (decimal Value, DateTimeOffset At)> _last = new(StringComparer.Ordinal);

    /// <summary>Gets the rate per second since the previous sample, or <see langword="null"/> for the first sample after a reset.</summary>
    public double? Rate(string key, RateKind kind, decimal value, DateTimeOffset at)
    {
        var known = _last.TryGetValue(key, out var last);
        _last[key] = (value, at);
        if (!known)
        {
            return null;
        }

        var seconds = (at - last.At).TotalSeconds;
        if (seconds <= 0)
        {
            return null;
        }

        var delta = value - last.Value;
        if (delta < 0)
        {
            delta += kind == RateKind.Counter64 ? _wrap64 : _wrap32;
        }

        return (double)delta / seconds;
    }

    /// <summary>Forgets every sample: the agent restarted (sysUpTime decreased), so counters are discontinuous.</summary>
    public void Reset() => _last.Clear();

    /// <summary>Forgets the samples whose key starts with a prefix (a device that vanished).</summary>
    public void Forget(string prefix)
    {
        foreach (var key in _last.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _last.Remove(key);
        }
    }
}

/// <summary>Maps varbind values to property values and attributes (C-SNMP §4: map, MIB enumeration labels, rate, scale, offset).</summary>
internal static class ValueMapper
{
    /// <summary>Maps a value to a property value; <see langword="null"/> when there is nothing to report (first rate sample, unmapped value).</summary>
    /// <param name="mapping">The profile mapping.</param>
    /// <param name="target">The target property.</param>
    /// <param name="value">The polled value.</param>
    /// <param name="percentOf">The value of the <c>percentOf</c> column, if the mapping has one.</param>
    /// <param name="rates">The agent's rate tracker.</param>
    /// <param name="rateKey">The key of this value's counter (device and property).</param>
    /// <param name="now">The sample time.</param>
    /// <param name="problem">Why no value was produced, when it is a configuration problem.</param>
    public static WpValue? ToProperty(
        ValueMapping mapping,
        CatalogProperty target,
        SnmpValue value,
        SnmpValue? percentOf,
        RateTracker rates,
        string rateKey,
        DateTimeOffset now,
        out string? problem)
    {
        problem = null;
        if (value.IsException || value.Type == SnmpValueType.Null)
        {
            return null;
        }

        var raw = value.Text;
        var label = Label(mapping, value);
        if (mapping.Map is { } map)
        {
            if (!map.TryGetValue(raw, out var mapped) && (label is null || !map.TryGetValue(label, out mapped)))
            {
                problem = $"value {raw} of {mapping.Symbol} is not in the map";
                return null;
            }

            return Typed(target, mapped, mapping, out problem);
        }

        switch (target.Kind)
        {
            case PropertyKind.Enum:
                if (label is not null && target.EnumCodes.Contains(label))
                {
                    return WpValue.Enum(label);
                }

                if (target.EnumCodes.Contains(raw))
                {
                    return WpValue.Enum(raw);
                }

                problem = $"value {label ?? raw} of {mapping.Symbol} has no matching value in {target.Path}";
                return null;
            case PropertyKind.Boolean:
                return label is "true" or "false" ? WpValue.Bool(label == "true")
                    : value.Number is { } n ? WpValue.Bool(n != 0)
                    : bool.TryParse(raw, out var b) ? WpValue.Bool(b)
                    : null;
            case PropertyKind.Decimal or PropertyKind.Integer:
                if (Number(value) is not { } number)
                {
                    problem = $"value of {mapping.Symbol} is not a number";
                    return null;
                }

                double result;
                if (mapping.Rate != RateKind.None)
                {
                    if (rates.Rate(rateKey, mapping.Rate, number, now) is not { } rate)
                    {
                        return null;
                    }

                    result = rate;
                }
                else if (mapping.PercentOf is not null)
                {
                    if (percentOf is null || Number(percentOf) is not { } total || total == 0)
                    {
                        return null;
                    }

                    result = (double)(number / total * 100);
                }
                else
                {
                    result = (double)number;
                }

                result = (result * mapping.Scale) + mapping.Offset;
                return target.Kind == PropertyKind.Integer
                    ? WpValue.Int((long)Math.Round(result))
                    : WpValue.Decimal(Math.Round((decimal)result, 3));
            case PropertyKind.String:
                return WpValue.String(ToAttribute(mapping, value) ?? raw);
            default:
                problem = $"{target.Path} cannot be fed by SNMP";
                return null;
        }
    }

    /// <summary>Gets the attribute text of a value: its enumeration label, hexadecimal for <c>1x</c> display hints, else its text.</summary>
    public static string? ToAttribute(ValueMapping mapping, SnmpValue value)
    {
        if (value.IsException || value.Type == SnmpValueType.Null)
        {
            return null;
        }

        if (Label(mapping, value) is { } label)
        {
            return label;
        }

        if (value.Octets is { } octets && mapping.DisplayHint is { } hint && hint.StartsWith("1x", StringComparison.Ordinal))
        {
            var separator = hint.Length > 2 ? hint[2].ToString() : string.Empty;
            return string.Join(separator, octets.Select(o => o.ToString("x2", CultureInfo.InvariantCulture)));
        }

        return value.Text;
    }

    /// <summary>Gets the MIB enumeration label of an integer value, if any.</summary>
    public static string? Label(ValueMapping mapping, SnmpValue value) =>
        mapping.Enums is { } enums && value.Number is { } n && n == decimal.Truncate(n) && enums.TryGetValue((long)n, out var label) ? label : null;

    private static decimal? Number(SnmpValue value) =>
        value.Number ?? (decimal.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null);

    private static WpValue? Typed(CatalogProperty target, string text, ValueMapping mapping, out string? problem)
    {
        problem = null;
        switch (target.Kind)
        {
            case PropertyKind.Enum:
                return WpValue.Enum(text);
            case PropertyKind.Boolean:
                return WpValue.Bool(text == "true");
            case PropertyKind.Decimal or PropertyKind.Integer:
                var number = (double.Parse(text, CultureInfo.InvariantCulture) * mapping.Scale) + mapping.Offset;
                return target.Kind == PropertyKind.Integer ? WpValue.Int((long)Math.Round(number)) : WpValue.Decimal(Math.Round((decimal)number, 3));
            case PropertyKind.String:
                return WpValue.String(text);
            default:
                problem = $"{target.Path} cannot be fed by SNMP";
                return null;
        }
    }
}
