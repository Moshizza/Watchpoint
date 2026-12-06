using Shouldly;
using Watchpoint.Integration.Snmp.Mib;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpMibTests
{
    private const string AcmeMib = """
        ACME-TEST-MIB DEFINITIONS ::= BEGIN

        IMPORTS
            MODULE-IDENTITY, OBJECT-TYPE, NOTIFICATION-TYPE, Integer32, Counter64, enterprises
                FROM SNMPv2-SMI
            TEXTUAL-CONVENTION, DisplayString
                FROM SNMPv2-TC
            TRAP-TYPE
                FROM RFC-1215;

        acme MODULE-IDENTITY
            LAST-UPDATED "202601010000Z"
            ORGANIZATION "Acme" -- an inline comment -- CONTACT-INFO "nobody"
            DESCRIPTION "Test module.
                         Spans lines."
            ::= { enterprises 99999 }

        -- A full-line comment with OBJECT-TYPE inside it.
        AcmeState ::= TEXTUAL-CONVENTION
            DISPLAY-HINT "d"
            STATUS current
            DESCRIPTION "State."
            SYNTAX INTEGER { ok(1), warning(2), failed(3) }

        acmeObjects OBJECT IDENTIFIER ::= { acme 1 }

        acmeName OBJECT-TYPE
            SYNTAX DisplayString (SIZE (0..64))
            MAX-ACCESS read-write
            STATUS current
            DESCRIPTION "Name."
            ::= { acmeObjects 1 }

        acmeTable OBJECT-TYPE
            SYNTAX SEQUENCE OF AcmeEntry
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Table."
            ::= { acmeObjects 2 }

        acmeEntry OBJECT-TYPE
            SYNTAX AcmeEntry
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Row."
            INDEX { acmeIndex, IMPLIED acmeKey }
            ::= { acmeTable 1 }

        AcmeEntry ::= SEQUENCE { acmeIndex Integer32, acmeKey OCTET STRING, acmeState AcmeState, acmeBytes Counter64 }

        acmeIndex OBJECT-TYPE
            SYNTAX Integer32 (1..2147483647)
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Index."
            ::= { acmeEntry 1 }

        acmeKey OBJECT-TYPE
            SYNTAX OCTET STRING (SIZE (1..16))
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Key."
            ::= { acmeEntry 2 }

        acmeState OBJECT-TYPE
            SYNTAX AcmeState
            MAX-ACCESS read-only
            STATUS current
            DESCRIPTION "State."
            ::= { acmeEntry 3 }

        acmeBytes OBJECT-TYPE
            SYNTAX Counter64
            UNITS "bytes"
            MAX-ACCESS read-only
            STATUS current
            DESCRIPTION "Bytes."
            ::= { acmeEntry 4 }

        acmeExtTable OBJECT-TYPE
            SYNTAX SEQUENCE OF AcmeExtEntry
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Extension."
            ::= { acmeObjects 3 }

        acmeExtEntry OBJECT-TYPE
            SYNTAX AcmeExtEntry
            MAX-ACCESS not-accessible
            STATUS current
            DESCRIPTION "Extension row."
            AUGMENTS { acmeEntry }
            ::= { acmeExtTable 1 }

        AcmeExtEntry ::= SEQUENCE { acmeColour INTEGER }

        acmeColour OBJECT-TYPE
            SYNTAX INTEGER { red(1), green(2) }
            MAX-ACCESS read-only
            STATUS current
            DESCRIPTION "Colour."
            ::= { acmeExtEntry 1 }

        acmeAlarm NOTIFICATION-TYPE
            OBJECTS { acmeName, acmeState }
            STATUS current
            DESCRIPTION "Alarm."
            ::= { acme 0 1 }

        acmeOldTrap TRAP-TYPE
            ENTERPRISE acme
            VARIABLES { acmeName }
            DESCRIPTION "SMIv1 trap."
            ::= 7

        END
        """;

    [Fact]
    public void SNMP_U_001_Parser_reads_object_types_conventions_enumerations_tables_notifications_traps_imports_and_comments()
    {
        var modules = MibParser.Parse(AcmeMib);

        var module = modules.ShouldHaveSingleItem();
        module.Name.ShouldBe("ACME-TEST-MIB");
        module.Problems.ShouldBeEmpty();
        module.Imports["Counter64"].ShouldBe("SNMPv2-SMI");
        module.Imports["DisplayString"].ShouldBe("SNMPv2-TC");
        module.Imports["TRAP-TYPE"].ShouldBe("RFC-1215");

        var convention = module.Types["AcmeState"];
        convention.DisplayHint.ShouldBe("d");
        convention.Syntax.Enums!.ShouldBe(new Dictionary<long, string> { [1] = "ok", [2] = "warning", [3] = "failed" });
        module.Types["AcmeEntry"].Syntax.Name.ShouldBe("SEQUENCE");

        var nodes = module.Nodes.ToDictionary(n => n.Name);
        nodes["acme"].Kind.ShouldBe(MibNodeKind.Identifier);
        nodes["acme"].Description.ShouldStartWith("Test module.");
        nodes["acmeName"].Syntax!.Name.ShouldBe("DisplayString");
        nodes["acmeName"].Access.ShouldBe("read-write");
        nodes["acmeTable"].Syntax!.SequenceOf.ShouldBe("AcmeEntry");
        nodes["acmeEntry"].Index.ShouldBe(["acmeIndex", "acmeKey"]);
        nodes["acmeEntry"].ImpliedLast.ShouldBeTrue();
        nodes["acmeExtEntry"].Augments.ShouldBe("acmeEntry");
        nodes["acmeBytes"].Units.ShouldBe("bytes");
        nodes["acmeColour"].Syntax!.Enums![2].ShouldBe("green");
        nodes["acmeAlarm"].Kind.ShouldBe(MibNodeKind.Notification);
        nodes["acmeAlarm"].Objects.ShouldBe(["acmeName", "acmeState"]);
        nodes["acmeOldTrap"].TrapEnterprise.ShouldBe("acme");
        nodes["acmeOldTrap"].Objects.ShouldBe(["acmeName"]);
        nodes.ShouldNotContainKey("OBJECT-TYPE");

        var repository = MibRepository.Create([AcmeMib], out var imports);
        imports.ShouldHaveSingleItem().Problems.ShouldBeEmpty();
        imports[0].Objects.ShouldBe(10);
        imports[0].Notifications.ShouldBe(2);
        repository.TryResolve("ACME-TEST-MIB::acmeState.5.3.97.98.99", out var oid).ShouldBeTrue();
        oid.ShouldBe("1.3.6.1.4.1.99999.1.2.1.3.5.3.97.98.99");
        repository.TryResolve("acmeAlarm", out var alarm).ShouldBeTrue();
        alarm.ShouldBe("1.3.6.1.4.1.99999.0.1");
        repository.TryResolve("acmeOldTrap", out var trap).ShouldBeTrue();
        trap.ShouldBe("1.3.6.1.4.1.99999.0.7");

        var state = repository.Find("acmeState")!;
        var type = repository.TypeOf(state)!;
        type.BaseType.ShouldBe("INTEGER");
        type.TextualConvention.ShouldBe("AcmeState");
        type.DisplayHint.ShouldBe("d");
        type.Enums![3].ShouldBe("failed");
        repository.TypeOf(repository.Find("acmeName")!)!.BaseType.ShouldBe("OCTET STRING");
        repository.TypeOf(repository.Find("acmeBytes")!)!.BaseType.ShouldBe("Counter64");

        var table = repository.TableOf(state)!;
        table.Table.Name.ShouldBe("acmeTable");
        table.Entry.Name.ShouldBe("acmeEntry");
        table.Columns.Select(c => c.Name).ShouldBe(["acmeIndex", "acmeKey", "acmeState", "acmeBytes"]);
        table.Index.Select(c => c.Name).ShouldBe(["acmeIndex", "acmeKey"]);
        table.ImpliedLast.ShouldBeTrue();

        var augmented = repository.TableOf(repository.Find("acmeExtTable")!)!;
        augmented.Index.Select(c => c.Name).ShouldBe(["acmeIndex", "acmeKey"]);
        augmented.Columns.ShouldHaveSingleItem().Name.ShouldBe("acmeColour");
    }

    [Fact]
    public void SNMP_U_001_Unknown_constructs_are_warnings_and_parsing_continues()
    {
        const string text = """
            ODD-MIB DEFINITIONS ::= BEGIN
            IMPORTS OBJECT-TYPE, enterprises FROM SNMPv2-SMI;
            odd OBJECT IDENTIFIER ::= { enterprises 4242 }
            weird SOMETHING-ELSE whatever { odd 1 }
            oddValue OBJECT-TYPE
                SYNTAX INTEGER
                MAX-ACCESS read-only
                STATUS current
                DESCRIPTION "Value."
                ::= { odd 2 }
            END
            """;

        var repository = MibRepository.Create([text], out var imports);

        imports[0].HasErrors.ShouldBeFalse();
        imports[0].Problems.ShouldHaveSingleItem().Message.ShouldContain("weird");
        repository.TryResolve("ODD-MIB::oddValue.0", out var oid).ShouldBeTrue();
        oid.ShouldBe("1.3.6.1.4.1.4242.2.0");
    }

    [Fact]
    public void SNMP_U_002_Bundled_IETF_MIBs_parse_without_errors_and_resolve_names_and_OIDs_both_ways()
    {
        var repository = MibRepository.Create();

        repository.Problems.ShouldBeEmpty(string.Join(Environment.NewLine, repository.Problems));
        repository.Modules.Keys.ShouldBe(
            [
                "ENTITY-MIB", "HOST-RESOURCES-MIB", "IANA-ENTITY-MIB", "IANAifType-MIB", "IF-MIB", "RFC-1215", "RFC1155-SMI", "RFC1213-MIB",
                "SNMP-FRAMEWORK-MIB", "SNMPv2-CONF", "SNMPv2-MIB", "SNMPv2-SMI", "SNMPv2-TC", "UPS-MIB", "UUID-TC-MIB",
            ],
            ignoreOrder: true);

        repository.TryResolve("IF-MIB::ifDescr", out var ifDescr).ShouldBeTrue();
        ifDescr.ShouldBe("1.3.6.1.2.1.2.2.1.2");
        repository.TryResolve("ifHCInOctets.3", out var octets).ShouldBeTrue();
        octets.ShouldBe("1.3.6.1.2.1.31.1.1.1.6.3");
        repository.TryResolve(".1.3.6.1.2.1.1.3.0", out var numeric).ShouldBeTrue();
        numeric.ShouldBe("1.3.6.1.2.1.1.3.0");
        repository.TryResolve("SNMPv2-MIB::sysUpTime.0", out var upTime).ShouldBeTrue();
        upTime.ShouldBe("1.3.6.1.2.1.1.3.0");
        repository.TryResolve("UPS-MIB::upsBatteryStatus.0", out var battery).ShouldBeTrue();
        battery.ShouldBe("1.3.6.1.2.1.33.1.2.1.0");
        repository.TryResolve("nope::ifDescr", out _).ShouldBeFalse();
        repository.TryResolve("ifDescr.x", out _).ShouldBeFalse();

        repository.NameOf("1.3.6.1.2.1.2.2.1.2").ShouldBe("IF-MIB::ifDescr");
        repository.NameOf(".1.3.6.1.2.1.2.2.1.2.12").ShouldBe("IF-MIB::ifDescr.12");
        repository.NameOf("1.3.6.1.6.3.1.1.5.3").ShouldBe("IF-MIB::linkDown");
        repository.NameOf("1.3.6.1.2.1.25.2.3.1.6.1").ShouldBe("HOST-RESOURCES-MIB::hrStorageUsed.1");
        repository.NameOf("1.3.6.1.2.1.47.1.1.1.1.7.1").ShouldBe("ENTITY-MIB::entPhysicalName.1");
        repository.NameOf("2.999").ShouldBe("2.999");

        var operStatus = repository.TypeOf(repository.Find("ifOperStatus")!)!;
        operStatus.BaseType.ShouldBe("INTEGER");
        operStatus.Enums![1].ShouldBe("up");
        operStatus.Enums[7].ShouldBe("lowerLayerDown");
        var ifType = repository.TypeOf(repository.Find("ifType")!)!;
        ifType.TextualConvention.ShouldBe("IANAifType");
        ifType.Enums![6].ShouldBe("ethernetCsmacd");
        repository.TypeOf(repository.Find("ifPhysAddress")!)!.DisplayHint.ShouldBe("1x:");
        repository.TypeOf(repository.Find("sysUpTime")!)!.BaseType.ShouldBe("TimeTicks");

        var ifX = repository.TableOf(repository.Find("ifName")!)!;
        ifX.Entry.Name.ShouldBe("ifXEntry");
        ifX.Index.ShouldHaveSingleItem().Name.ShouldBe("ifIndex");
    }

    [Fact]
    public void SNMP_U_003_Missing_imports_are_reported_by_module_name()
    {
        const string text = """
            VENDOR-MIB DEFINITIONS ::= BEGIN
            IMPORTS
                OBJECT-TYPE, enterprises FROM SNMPv2-SMI
                vendorRoot, VendorStatus FROM VENDOR-SMI
                CiscoAlias FROM CISCO-TC;
            vendorStatus OBJECT-TYPE
                SYNTAX VendorStatus
                MAX-ACCESS read-only
                STATUS current
                DESCRIPTION "Status."
                ::= { vendorRoot 1 }
            END
            """;

        var repository = MibRepository.Create([text], out var imports);

        var result = imports.ShouldHaveSingleItem();
        result.Modules.ShouldBe(["VENDOR-MIB"]);
        result.MissingModules.ShouldBe(["CISCO-TC", "VENDOR-SMI"]);
        result.HasErrors.ShouldBeTrue();
        result.Problems.ShouldContain(p => p.Message.Contains("missing module VENDOR-SMI", StringComparison.Ordinal));
        repository.TryResolve("vendorStatus", out _).ShouldBeFalse();

        var completed = MibRepository.Create(
            [
                text,
                """
                VENDOR-SMI DEFINITIONS ::= BEGIN
                IMPORTS enterprises FROM SNMPv2-SMI;
                vendorRoot OBJECT IDENTIFIER ::= { enterprises 7 }
                VendorStatus ::= INTEGER { up(1), down(2) }
                END
                CISCO-TC DEFINITIONS ::= BEGIN
                CiscoAlias ::= OCTET STRING
                END
                """,
            ],
            out var completedImports);

        completedImports.SelectMany(i => i.MissingModules).ShouldBeEmpty();
        completedImports.ShouldAllBe(i => !i.HasErrors);
        completed.TryResolve("vendorStatus.0", out var oid).ShouldBeTrue();
        oid.ShouldBe("1.3.6.1.4.1.7.1.0");
        completed.TypeOf(completed.Find("vendorStatus")!)!.Enums![2].ShouldBe("down");
    }
}
