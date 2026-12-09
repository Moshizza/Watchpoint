using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpProfileTests
{
    private static readonly MibRepository _mibs = MibRepository.Create();
    private static readonly DateTimeOffset _t0 = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SNMP_U_004_Built_in_profiles_validate_against_the_bundled_MIBs()
    {
        var errors = new List<FieldError>();

        var profiles = ProfileLoader.Load(_mibs, [], errors);

        errors.ShouldBeEmpty(string.Join("; ", errors.Select(e => e.Path + " " + e.Code.Value)));
        profiles.Keys.ShouldBe(["generic-mib2", "host-resources", "if-mib-ports", "ups-mib-rfc1628"], ignoreOrder: true);
        var ports = profiles["if-mib-ports"].Tables.ShouldHaveSingleItem();
        ports.WalkColumns.ShouldContain("1.3.6.1.2.1.2.2.1.2");
        ports.WalkColumns.ShouldContain("1.3.6.1.2.1.2.2.1.3");
        ports.WalkColumns.ShouldContain("1.3.6.1.2.1.31.1.1.1.6");
        ports.Commands.Keys.ShouldBe(["net.interface.disable", "net.interface.enable"], ignoreOrder: true);
        profiles["if-mib-ports"].Traps.Select(t => t.Notification).ShouldBe(["1.3.6.1.6.3.1.1.5.3", "1.3.6.1.6.3.1.1.5.4"]);
        profiles["ups-mib-rfc1628"].Devices.ShouldHaveSingleItem().Type.ShouldBe("ups.unit");
        profiles["host-resources"].Tables[1].Columns[0].PercentOf.ShouldBe("1.3.6.1.2.1.25.2.3.1.5");
    }

    [Fact]
    public void SNMP_U_004_Invalid_profiles_report_errors_with_paths_and_missing_modules()
    {
        const string json = """
            [
              {
                "id": "broken",
                "devices": [ { "nativeId": "probe", "type": "env.probe" } ],
                "scalars": [
                  { "oid": "SNMPv2-MIB::nope.0", "property": "snmp.upTime" },
                  { "oid": "VENDOR-MIB::temp.0", "device": "probe", "property": "measurement.value" },
                  { "oid": "SNMPv2-MIB::sysUpTime.0", "property": "net.interface.speed" },
                  { "oid": "SNMPv2-MIB::sysUpTime.0", "device": "ghost", "property": "measurement.value" },
                  { "oid": "SNMPv2-MIB::sysUpTime.0" },
                  { "oid": "SNMPv2-MIB::sysUpTime.0", "attribute": "colour" }
                ],
                "tables": [
                  {
                    "id": "ports",
                    "indexOid": "IF-MIB::ifIndex",
                    "device": { "nativeId": "if{index", "type": "net.router", "include": "IF-MIB::ifType in [6" },
                    "columns": [ { "oid": "IF-MIB::ifOperStatus", "property": "net.interface.operStatus", "map": { "1": "sideways" } } ],
                    "commands": { "net.interface.explode": { "set": [ { "oid": "IF-MIB::ifAdminStatus.{index}", "type": "Integer32", "value": 2 } ] } }
                  }
                ],
                "traps": [ { "notification": "IF-MIB::linkDown", "event": "net.interface.exploded" } ]
              },
              { "id": "needs-vendor", "requires": [ "VENDOR-MIB" ] },
              { "id": "if-mib-ports" }
            ]
            """;
        using var document = JsonDocument.Parse(json);
        var errors = new List<FieldError>();

        var profiles = ProfileLoader.Load(_mibs, [.. document.RootElement.EnumerateArray()], errors);

        profiles.Keys.ShouldNotContain("broken");
        var byPath = errors.Select(e => (e.Path, e.Code.Value)).ToList();
        byPath.ShouldContain(("/profiles/0/scalars/0/oid", ProfileLoader.OidUnresolvedCode));
        byPath.ShouldContain(("/profiles/0/scalars/1/oid", ProfileLoader.MibMissingCode));
        errors.First(e => e.Path == "/profiles/0/scalars/1/oid").Args["module"].ShouldBe("VENDOR-MIB");
        byPath.ShouldContain(("/profiles/0/scalars/2/property", ProfileLoader.PropertyUnknownCode));
        byPath.ShouldContain(("/profiles/0/scalars/3/device", ProfileLoader.DeviceUnknownCode));
        byPath.ShouldContain(("/profiles/0/scalars/4", ProfileLoader.TargetRequiredCode));
        byPath.ShouldContain(("/profiles/0/scalars/5/attribute", ProfileLoader.AttributeUnknownCode));
        byPath.ShouldContain(("/profiles/0/tables/0/device/type", ProfileLoader.TypeUnknownCode));
        byPath.ShouldContain(("/profiles/0/tables/0/device/nativeId", ProfileLoader.TemplateInvalidCode));
        byPath.ShouldContain(("/profiles/0/tables/0/device/include", ProfileLoader.FilterInvalidCode));
        byPath.ShouldContain(("/profiles/0/tables/0/commands/net.interface.explode", ProfileLoader.CommandUnknownCode));
        byPath.ShouldContain(("/profiles/0/traps/0/event", ProfileLoader.EventUnknownCode));
        byPath.ShouldContain(("/profiles/1/requires/0", ProfileLoader.MibMissingCode));
        byPath.ShouldContain(("/profiles/2/id", CommonErrorCodes.ValueDuplicate.Value));
    }

    [Fact]
    public void SNMP_U_004_Include_filters_combine_comparisons_and_enumeration_labels()
    {
        var filter = ProfileFilter.Parse(
            "(IF-MIB::ifType in [6, \"117\"] || IF-MIB::ifType == ieee80211) && IF-MIB::ifAdminStatus != down",
            s => ProfileOids.Resolve(_mibs, s),
            out var error)!;
        error.ShouldBeNull();

        bool Row(string type, string? typeLabel, string admin, string adminLabel) => filter.Evaluate(oid => oid switch
        {
            "1.3.6.1.2.1.2.2.1.3" => (type, typeLabel),
            "1.3.6.1.2.1.2.2.1.7" => (admin, adminLabel),
            _ => (null, null),
        });

        Row("6", "ethernetCsmacd", "1", "up").ShouldBeTrue();
        Row("117", "gigabitEthernet", "1", "up").ShouldBeTrue();
        Row("71", "ieee80211", "1", "up").ShouldBeTrue();
        Row("24", "softwareLoopback", "1", "up").ShouldBeFalse();
        Row("6", "ethernetCsmacd", "2", "down").ShouldBeFalse();
        filter.References.Distinct().ShouldBe(["1.3.6.1.2.1.2.2.1.3", "1.3.6.1.2.1.2.2.1.7"]);

        ProfileFilter.Parse("IF-MIB::ifType ~ 6", s => ProfileOids.Resolve(_mibs, s), out error).ShouldBeNull();
        error.ShouldNotBeNull();
    }

    [Fact]
    public void SNMP_U_005_Values_map_through_MIB_labels_explicit_maps_scale_offset_and_display_hints()
    {
        var profiles = ProfileLoader.Load(_mibs, [], []);
        var ports = profiles["if-mib-ports"].Tables[0];
        var ups = profiles["ups-mib-rfc1628"];
        var system = profiles["generic-mib2"];
        var rates = new RateTracker();

        WpValue? Map(ValueMapping mapping, SnmpValue value, SnmpValue? percentOf = null) =>
            ValueMapper.ToProperty(mapping, SnmpCatalog.Default.Properties[mapping.Property!], value, percentOf, rates, "k", _t0, out _);

        Map(ports.Columns.Single(c => c.Property == "net.interface.operStatus"), SnmpValue.Int(7)).ShouldBe(WpValue.Enum("lowerLayerDown"));
        Map(ports.Columns.Single(c => c.Property == "net.interface.adminStatus"), SnmpValue.Int(2)).ShouldBe(WpValue.Enum("down"));
        Map(ups.Scalars.Single(s => s.Value.Property == "power.ups.batteryStatus").Value, SnmpValue.Int(3)).ShouldBe(WpValue.Enum("low"));
        Map(ups.Scalars.Single(s => s.Value.Property == "battery.low").Value, SnmpValue.Int(4)).ShouldBe(WpValue.Bool(true));
        Map(ups.Scalars.Single(s => s.Value.Property == "power.ups.outputSource").Value, SnmpValue.Int(5)).ShouldBe(WpValue.Enum("battery"));
        Map(system.Scalars.Single(s => s.Value.Property == "snmp.upTime").Value, SnmpValue.Int(12345, SnmpValueType.TimeTicks)).ShouldBe(WpValue.Decimal(123.45m));

        var offset = ports.Columns[0] with { Property = "net.interface.speed", Map = null, Enums = null, Scale = 0.5, Offset = 10 };
        Map(offset, SnmpValue.Unsigned(1000, SnmpValueType.Gauge32)).ShouldBe(WpValue.Decimal(510m));

        var unmapped = ValueMapper.ToProperty(ups.Scalars.Single(s => s.Value.Property == "power.ups.batteryStatus").Value,
            SnmpCatalog.Default.Properties["power.ups.batteryStatus"], SnmpValue.Int(9), null, rates, "k", _t0, out var problem);
        unmapped.ShouldBeNull();
        problem.ShouldNotBeNull().ShouldContain("not in the map");
        Map(ports.Columns[0], SnmpValue.Exception(SnmpValueType.NoSuchInstance)).ShouldBeNull();

        ValueMapper.ToAttribute(ports.Columns.Single(c => c.Attribute == "ifType"), SnmpValue.Int(6)).ShouldBe("ethernetCsmacd");
        ValueMapper.ToAttribute(ports.Columns.Single(c => c.Attribute == "physAddress"), SnmpValue.FromOctets([0x00, 0x1a, 0x2b, 0x3c, 0x4d, 0x5e]))
            .ShouldBe("00:1a:2b:3c:4d:5e");
        ValueMapper.ToAttribute(ports.Columns.Single(c => c.Attribute == "alias"), SnmpValue.String("uplink")).ShouldBe("uplink");

        var storage = profiles["host-resources"].Tables[1].Columns[0];
        Map(storage, SnmpValue.Int(50), SnmpValue.Int(200)).ShouldBe(WpValue.Decimal(25m));
        Map(storage, SnmpValue.Int(50), SnmpValue.Int(0)).ShouldBeNull();
    }

    [Fact]
    public void SNMP_U_006_Counter_rates_handle_wrap_and_reset_on_discontinuity()
    {
        var rates = new RateTracker();

        rates.Rate("in", RateKind.Counter64, 1_000, _t0).ShouldBeNull();
        rates.Rate("in", RateKind.Counter64, 61_000, _t0.AddSeconds(60)).ShouldBe(1_000);
        rates.Rate("err", RateKind.Counter32, 4_294_967_000m, _t0).ShouldBeNull();
        rates.Rate("err", RateKind.Counter32, 104, _t0.AddSeconds(100)).ShouldBe(4);
        rates.Rate("big", RateKind.Counter64, 18_446_744_073_709_551_000m, _t0).ShouldBeNull();
        rates.Rate("big", RateKind.Counter64, 384, _t0.AddSeconds(10)).ShouldBe(100);

        rates.Reset();
        rates.Rate("in", RateKind.Counter64, 5, _t0.AddSeconds(120)).ShouldBeNull();
        rates.Rate("in", RateKind.Counter64, 605, _t0.AddSeconds(130)).ShouldBe(60);
        rates.Rate("in", RateKind.Counter64, 700, _t0.AddSeconds(130)).ShouldBeNull();

        var profiles = ProfileLoader.Load(_mibs, [], []);
        var inBits = profiles["if-mib-ports"].Tables[0].Columns.Single(c => c.Property == "net.interface.inBitsPerSecond");
        var target = SnmpCatalog.Default.Properties[inBits.Property!];
        ValueMapper.ToProperty(inBits, target, SnmpValue.Unsigned(0, SnmpValueType.Counter64), null, rates, "if1", _t0, out _).ShouldBeNull();
        ValueMapper.ToProperty(inBits, target, SnmpValue.Unsigned(7_500_000, SnmpValueType.Counter64), null, rates, "if1", _t0.AddSeconds(60), out _)
            .ShouldBe(WpValue.Decimal(1_000_000m));
    }
}
