using System.Globalization;
using System.Text.Json;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Kernel.Protobuf;

/// <summary>Conversions between <see cref="WpValue"/> and its protobuf form <see cref="Value"/> (schemas/proto/values.proto).</summary>
public static class WpValueProto
{
    private const long UnixEpochTicks = 621_355_968_000_000_000;
    private const long TicksPerMicrosecond = 10;

    /// <summary>Encodes a value.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The protobuf message.</returns>
    public static Value ToProto(this WpValue value) => value.Kind switch
    {
        WpValueKind.Null => new Value(),
        WpValueKind.Bool => new Value { BoolValue = value.AsBool() },
        WpValueKind.Int => new Value { IntValue = value.AsInt() },
        WpValueKind.Decimal => new Value { DecimalValue = value.AsDecimal().ToString(CultureInfo.InvariantCulture) },
        WpValueKind.Enum => new Value { EnumValue = value.AsEnum() },
        WpValueKind.String => new Value { StringValue = value.AsString() },
        WpValueKind.Timestamp => new Value { TimestampUs = ToMicroseconds(value.AsTimestamp()) },
        WpValueKind.Duration => new Value { DurationTicks = value.AsDuration().Ticks },
        WpValueKind.Geo => new Value { GeoValue = ToProto(value.AsGeo()) },
        WpValueKind.List => new Value { ListValue = ToProto(value.AsList()) },
        WpValueKind.Object => new Value { ObjectJson = value.AsObject().GetRawText() },
        _ => throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "Unknown value kind."),
    };

    /// <summary>Decodes a value.</summary>
    /// <param name="value">The protobuf message (<see langword="null"/> is <see cref="WpValue.Null"/>).</param>
    /// <returns>The value.</returns>
    /// <exception cref="FormatException">The message is not a valid value (bad decimal, coordinates out of range, object JSON not an object).</exception>
    public static WpValue ToWpValue(this Value? value)
    {
        if (value is null)
        {
            return WpValue.Null;
        }

        try
        {
            return value.KindCase switch
            {
                Value.KindOneofCase.None => WpValue.Null,
                Value.KindOneofCase.BoolValue => WpValue.Bool(value.BoolValue),
                Value.KindOneofCase.IntValue => WpValue.Int(value.IntValue),
                Value.KindOneofCase.DecimalValue => WpValue.Decimal(decimal.Parse(value.DecimalValue, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture)),
                Value.KindOneofCase.EnumValue => WpValue.Enum(value.EnumValue),
                Value.KindOneofCase.StringValue => WpValue.String(value.StringValue),
                Value.KindOneofCase.TimestampUs => WpValue.Timestamp(FromMicroseconds(value.TimestampUs)),
                Value.KindOneofCase.DurationTicks => WpValue.Duration(TimeSpan.FromTicks(value.DurationTicks)),
                Value.KindOneofCase.GeoValue => WpValue.Geo(value.GeoValue.Latitude, value.GeoValue.Longitude, value.GeoValue.HasAltitude ? value.GeoValue.Altitude : null),
                Value.KindOneofCase.ListValue => WpValue.List([.. value.ListValue.Items.Select(ToWpValue)]),
                Value.KindOneofCase.ObjectJson => ParseObject(value.ObjectJson),
                _ => throw new FormatException($"Unknown value kind {value.KindCase}."),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or JsonException)
        {
            throw new FormatException($"Invalid {value.KindCase} value: {ex.Message}", ex);
        }
    }

    /// <summary>Encodes named values.</summary>
    /// <param name="values">The values (<see langword="null"/> gives an empty map).</param>
    /// <returns>The protobuf message.</returns>
    public static ValueMap ToProto(IReadOnlyDictionary<string, WpValue>? values)
    {
        var map = new ValueMap();
        if (values is not null)
        {
            foreach (var (name, value) in values)
            {
                map.Entries.Add(name, value.ToProto());
            }
        }

        return map;
    }

    /// <summary>Decodes named values.</summary>
    /// <param name="map">The protobuf message.</param>
    /// <returns>The values (ordinal keys).</returns>
    public static Dictionary<string, WpValue> ToWpValues(this ValueMap? map) =>
        map?.Entries.ToDictionary(e => e.Key, e => e.Value.ToWpValue(), StringComparer.Ordinal) ?? new Dictionary<string, WpValue>(StringComparer.Ordinal);

    /// <summary>Microseconds since the Unix epoch (sub-microsecond ticks are dropped).</summary>
    /// <param name="instant">The instant.</param>
    /// <returns>The microseconds.</returns>
    public static long ToMicroseconds(DateTimeOffset instant) => (instant.UtcTicks - UnixEpochTicks) / TicksPerMicrosecond;

    /// <summary>The UTC instant <paramref name="microseconds"/> after the Unix epoch.</summary>
    /// <param name="microseconds">Microseconds since 1970-01-01T00:00:00Z.</param>
    /// <returns>The instant.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Outside the range of <see cref="DateTimeOffset"/>.</exception>
    public static DateTimeOffset FromMicroseconds(long microseconds) =>
        new(checked((microseconds * TicksPerMicrosecond) + UnixEpochTicks), TimeSpan.Zero);

    private static GeoValue ToProto(GeoPoint point)
    {
        var geo = new GeoValue { Latitude = point.Latitude, Longitude = point.Longitude };
        if (point.Altitude is { } altitude)
        {
            geo.Altitude = altitude;
        }

        return geo;
    }

    private static ValueList ToProto(IReadOnlyList<WpValue> items)
    {
        var list = new ValueList();
        foreach (var item in items)
        {
            list.Items.Add(item.ToProto());
        }

        return list;
    }

    private static WpValue ParseObject(string json)
    {
        using var document = JsonDocument.Parse(json);
        return WpValue.Object(document.RootElement);
    }
}
