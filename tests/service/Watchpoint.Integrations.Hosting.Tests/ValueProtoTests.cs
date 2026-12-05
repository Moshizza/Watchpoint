using System.Text.Json;
using Google.Protobuf;
using Shouldly;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "IHO")]
public sealed class ValueProtoTests
{
    public static TheoryData<string> Kinds => [.. Samples().Keys];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void IHO_U_005_Every_value_kind_round_trips_through_protobuf(string kind)
    {
        var value = Samples()[kind];

        var bytes = value.ToProto().ToByteArray();
        var back = Value.Parser.ParseFrom(bytes).ToWpValue();

        back.Kind.ShouldBe(value.Kind);
        back.ShouldBe(value);
    }

    [Fact]
    public void IHO_U_005_Decimals_keep_precision_and_scale_and_timestamps_keep_microseconds()
    {
        var precise = 79228162514264337593543950335m;
        Value.Parser.ParseFrom(WpValue.Decimal(precise).ToProto().ToByteArray()).ToWpValue().AsDecimal().ShouldBe(precise);
        var small = 0.0000000000000000000000000001m;
        Value.Parser.ParseFrom(WpValue.Decimal(small).ToProto().ToByteArray()).ToWpValue().AsDecimal().ShouldBe(small);
        WpValue.Decimal(1.50m).ToProto().DecimalValue.ShouldBe("1.50");

        var instant = new DateTimeOffset(2026, 12, 5, 10, 30, 15, TimeSpan.FromHours(1)).AddTicks(1_234_567);
        WpValueProto.FromMicroseconds(WpValueProto.ToMicroseconds(instant)).ShouldBe(instant.AddTicks(-7));
        WpValueProto.FromMicroseconds(WpValueProto.ToMicroseconds(instant)).Offset.ShouldBe(TimeSpan.Zero);
        WpValueProto.ToMicroseconds(DateTimeOffset.UnixEpoch.AddTicks(-10)).ShouldBe(-1);

        // Named values keep their keys; an empty message is Null.
        var map = WpValueProto.ToProto(new Dictionary<string, WpValue> { ["a"] = WpValue.Int(1), ["b"] = WpValue.Null });
        ValueMap.Parser.ParseFrom(map.ToByteArray()).ToWpValues().ShouldBe(new Dictionary<string, WpValue> { ["a"] = WpValue.Int(1), ["b"] = WpValue.Null });
        ((Value?)null).ToWpValue().ShouldBe(WpValue.Null);
    }

    [Fact]
    public void IHO_U_005_Invalid_messages_are_format_errors()
    {
        Should.Throw<FormatException>(() => new Value { DecimalValue = "1,5" }.ToWpValue());
        Should.Throw<FormatException>(() => new Value { GeoValue = new GeoValue { Latitude = 91 } }.ToWpValue());
        Should.Throw<FormatException>(() => new Value { ObjectJson = "[1]" }.ToWpValue());
        Should.Throw<FormatException>(() => new Value { ObjectJson = "{" }.ToWpValue());
        Should.Throw<FormatException>(() => new Value { EnumValue = "Not an enum" }.ToWpValue());
    }

    private static Dictionary<string, WpValue> Samples()
    {
        using var doc = JsonDocument.Parse("""{"a":1,"b":[true,"x"],"c":{"d":null}}""");
        return new Dictionary<string, WpValue>(StringComparer.Ordinal)
        {
            ["null"] = WpValue.Null,
            ["bool"] = WpValue.Bool(true),
            ["int"] = WpValue.Int(long.MinValue),
            ["decimal"] = WpValue.Decimal(-12345.6789m),
            ["enum"] = WpValue.Enum("doorOpen"),
            ["string"] = WpValue.String("Porte nord — العربية"),
            ["timestamp"] = WpValue.Timestamp(new DateTimeOffset(2026, 12, 5, 9, 0, 0, 123, TimeSpan.Zero)),
            ["duration"] = WpValue.Duration(TimeSpan.FromTicks(-98_765_432_101)),
            ["geo"] = WpValue.Geo(48.8566, 2.3522, 35.5),
            ["geoNoAltitude"] = WpValue.Geo(-33.9, 151.2),
            ["list"] = WpValue.List([WpValue.Int(1), WpValue.String("x"), WpValue.List([WpValue.Bool(false)])]),
            ["object"] = WpValue.Object(doc.RootElement),
        };
    }
}
