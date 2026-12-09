using System.Diagnostics;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

/// <summary>Runs alone: the load test (SNMP-I-006) would otherwise starve the timing of the unit tests.</summary>
[CollectionDefinition(nameof(SnmpRunsAlone), DisableParallelization = true)]
public sealed class SnmpRunsAlone;

/// <summary>SNMP-I-001…006. The net-snmp container tests need Docker (CI); the others use in-process test agents on a real clock.</summary>
[Collection(nameof(SnmpRunsAlone))]
public sealed class SnmpIntegrationTests(NetSnmpFixture netSnmp) : IClassFixture<NetSnmpFixture>
{
    private const string LinkDown = "1.3.6.1.6.3.1.1.5.3";
    private const string LinkUp = "1.3.6.1.6.3.1.1.5.4";
    private const string IfIndex = "1.3.6.1.2.1.2.2.1.1";
    private const string V3Options = $"-v3 -u ops -l authPriv -a SHA-256 -A {NetSnmpFixture.AuthKey} -x AES -X {NetSnmpFixture.PrivKey}";

    private static readonly string[] _containerProfiles = ["generic-mib2", "if-mib-ports", "host-resources"];
    private static readonly string[] _switchProfiles = ["generic-mib2", "if-mib-ports"];

    private static readonly Dictionary<string, string> _v3Secrets = new(StringComparer.Ordinal)
    {
        ["authKey:ops"] = NetSnmpFixture.AuthKey,
        ["privKey:ops"] = NetSnmpFixture.PrivKey,
    };

    private static readonly object[] _opsSet = [new { id = "ops", version = "v3", user = "ops", authProtocol = "sha256", privProtocol = "aes128" }];

    private object ContainerSettings(string version) => new
    {
        agents = new[]
        {
            new
            {
                id = "srv",
                address = "127.0.0.1",
                port = netSnmp.Port,
                version,
                credentials = version == "v3" ? "ops" : "default",
                profiles = _containerProfiles,
                trapSources = new[] { netSnmp.Address },
            },
        },
        credentialSets = version == "v3" ? _opsSet : null,
    };

    private Task<LiveSnmp> ContainerConnectorAsync(string version) =>
        LiveSnmp.StartAsync(ContainerSettings(version), version == "v3" ? _v3Secrets : SnmpHarness.Public);

    private static void SkipWithoutDocker()
    {
        if (!DockerAvailability.IsAvailable())
        {
            Assert.Skip(DockerAvailability.SkipReason);
        }
    }

    /// <summary>The first Ethernet port the connector found on the container (its ifIndex differs between hosts).</summary>
    private static string FirstPort(LiveSnmp live) =>
        live.Connector.Describe().Devices.First(d => d.TypeId == "net.switch-port").NativeId;

    [Fact]
    public async Task SNMP_I_001_Net_snmp_v2c_and_v3_authPriv_polling_of_ports_and_host_resources()
    {
        SkipWithoutDocker();
        var ct = TestContext.Current.CancellationToken;
        foreach (var version in new[] { "v2c", "v3" })
        {
            await using var live = await ContainerConnectorAsync(version);
            await live.RefreshAsync(ct);

            live.Context.Sink.ServerHealths[^1].Connectivity.ShouldBe(Connectivity.Online, version);
            var inventory = live.Connector.Describe();
            inventory.Servers.Single().VendorAttributes["sysName"].ShouldBe(WpValue.String("netsnmp-test"), version);
            var port = inventory.Devices.First(d => d.TypeId == "net.switch-port");
            inventory.Devices.ShouldContain(d => d.NativeId.StartsWith("storage", StringComparison.Ordinal), version);
            live.Context.Sink.Properties.ShouldContain(p => p.Device.NativeId == port.NativeId && p.PropertyPath == "net.interface.operStatus"
                && p.Value == WpValue.Enum("up"), version);
            live.Context.Sink.Properties.ShouldContain(p => p.Device.NativeId == "agent" && p.PropertyPath == "snmp.upTime", version);
        }
    }

    [Fact]
    public async Task SNMP_I_002_Snmptrap_linkDown_and_linkUp_become_events_on_the_right_port()
    {
        SkipWithoutDocker();
        var ct = TestContext.Current.CancellationToken;
        await using var live = await ContainerConnectorAsync("v2c");
        await live.RefreshAsync(ct);
        var port = FirstPort(live);
        var index = port[2..];

        foreach (var (oid, eventPath) in new[] { (LinkDown, "net.interface.linkDown"), (LinkUp, "net.interface.linkUp") })
        {
            var (exit, output) = await netSnmp.ExecAsync(
                $"snmptrap -v2c -c public host.docker.internal:{live.TrapPort} '' {oid} {IfIndex}.{index} i {index}", ct);
            exit.ShouldBe(0L, output);
            await SnmpHarness.Eventually(() => live.Context.Sink.Events.Any(e => e.EventPath == eventPath), 10_000);
            live.Context.Sink.Events.Single(e => e.EventPath == eventPath).Device.NativeId.ShouldBe(port);
        }
    }

    [Fact]
    public async Task SNMP_I_003_Informs_in_v2c_and_v3_are_acknowledged()
    {
        SkipWithoutDocker();
        var ct = TestContext.Current.CancellationToken;
        foreach (var version in new[] { "v2c", "v3" })
        {
            await using var live = await ContainerConnectorAsync(version);
            await live.RefreshAsync(ct);
            var index = FirstPort(live)[2..];
            var options = version == "v3" ? V3Options : "-v2c -c public";

            // snmpinform exits 0 only once the receiver acknowledged (v3: after discovering the receiver's engine).
            var (exit, output) = await netSnmp.ExecAsync(
                $"snmpinform {options} -r 2 -t 3 host.docker.internal:{live.TrapPort} '' {LinkUp} {IfIndex}.{index} i {index}", ct);

            exit.ShouldBe(0L, version + ": " + output);
            live.Context.Sink.Events.ShouldContain(e => e.EventPath == "net.interface.linkUp", version);
            live.Connector.TrapCounters.Acknowledged.ShouldBeGreaterThan(0, version);
        }
    }

    [Fact]
    public async Task SNMP_I_004_Set_ifAdminStatus_through_a_command_with_read_back_on_a_writable_v3_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        agent.AddUser("ops", AgentSessions.Privacy(AuthProtocol.Sha256, NetSnmpFixture.AuthKey, PrivProtocol.Aes128, NetSnmpFixture.PrivKey));
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6));
        agent.Writable.Add("1.3.6.1.2.1.2.2.1.7.2");
        await using var live = await LiveSnmp.StartAsync(new
        {
            agents = new[] { new { id = "sw1", address = "127.0.0.1", port = agent.Port, version = "v3", credentials = "ops", profiles = _switchProfiles } },
            credentialSets = _opsSet,
        }, _v3Secrets);
        await live.RefreshAsync(ct);

        var command = new ConnectorCommand(Guid.NewGuid(),
            new DeviceHandle(new DeviceKey("sw1", "if2"), "net.switch-port", "1.0.0", new Dictionary<string, WpValue>(), []), "net.interface.disable",
            new Dictionary<string, WpValue>(), DateTimeOffset.UtcNow.AddSeconds(10), 1, CommandPriority.Normal);
        var result = await live.Connector.ExecuteAsync(command, ct);

        result.Outcome.ShouldBe(CommandOutcome.Succeeded);
        agent.Get("1.3.6.1.2.1.2.2.1.7.2")!.Number.ShouldBe(2);
        live.Context.Sink.Properties.ShouldContain(p => p.Device.NativeId == "if2" && p.PropertyPath == "net.interface.adminStatus"
            && p.Value == WpValue.Enum("down") && p.CausedByCommand == command.CommandId);
        (await live.Connector.ExecuteAsync(command with { CommandId = Guid.NewGuid(), Target = command.Target with { Key = new DeviceKey("sw1", "if1") } }, ct))
            .Failure.ShouldBe(FailureCategory.RefusedBySystem, "if1 is not writable");
    }

    private const string VendorSmi = """
        ACME-SMI DEFINITIONS ::= BEGIN
        IMPORTS MODULE-IDENTITY, enterprises FROM SNMPv2-SMI
            TEXTUAL-CONVENTION FROM SNMPv2-TC;
        acme MODULE-IDENTITY
            LAST-UPDATED "202601010000Z" ORGANIZATION "Acme" CONTACT-INFO "support" DESCRIPTION "Acme root."
            ::= { enterprises 4242 }
        acmeProducts OBJECT IDENTIFIER ::= { acme 1 }
        AcmeTenths ::= TEXTUAL-CONVENTION
            DISPLAY-HINT "d-1"
            STATUS current
            DESCRIPTION "Tenths of a unit."
            SYNTAX Integer32
        END
        """;

    private const string VendorEnvMib = """
        ACME-ENV-MIB DEFINITIONS ::= BEGIN
        IMPORTS OBJECT-TYPE, Integer32 FROM SNMPv2-SMI
            DisplayString FROM SNMPv2-TC
            acmeProducts, AcmeTenths FROM ACME-SMI;
        acmeEnv OBJECT IDENTIFIER ::= { acmeProducts 7 }
        probeTable OBJECT-TYPE
            SYNTAX SEQUENCE OF ProbeEntry MAX-ACCESS not-accessible STATUS current DESCRIPTION "Probes." ::= { acmeEnv 1 }
        probeEntry OBJECT-TYPE
            SYNTAX ProbeEntry MAX-ACCESS not-accessible STATUS current DESCRIPTION "A probe." INDEX { probeIndex } ::= { probeTable 1 }
        ProbeEntry ::= SEQUENCE { probeIndex Integer32, probeName DisplayString, probeTemperature AcmeTenths }
        probeIndex OBJECT-TYPE SYNTAX Integer32 (1..64) MAX-ACCESS read-only STATUS current DESCRIPTION "Index." ::= { probeEntry 1 }
        probeName OBJECT-TYPE SYNTAX DisplayString MAX-ACCESS read-only STATUS current DESCRIPTION "Name." ::= { probeEntry 2 }
        probeTemperature OBJECT-TYPE SYNTAX AcmeTenths UNITS "degrees Celsius" MAX-ACCESS read-only STATUS current
            DESCRIPTION "Temperature." ::= { probeEntry 3 }
        END
        """;

    private static readonly string[] _vendorRequires = ["ACME-ENV-MIB"];

    [Fact]
    public async Task SNMP_I_005_A_vendor_MIB_with_dependencies_imports_and_a_site_profile_using_it_polls()
    {
        var ct = TestContext.Current.CancellationToken;
        const string probes = "1.3.6.1.4.1.4242.1.7.1.1";
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent);
        foreach (var (index, name, tenths) in new[] { (1, "Rack A", 215), (2, "Rack B", 198) })
        {
            agent.Set($"{probes}.1.{index}", SnmpValue.Int(index));
            agent.Set($"{probes}.2.{index}", SnmpValue.String(name));
            agent.Set($"{probes}.3.{index}", SnmpValue.Int(tenths));
        }

        var settings = new
        {
            agents = new[] { new { id = "room", address = "127.0.0.1", port = agent.Port, profiles = new[] { "generic-mib2", "acme-env" } } },
            mibs = new[] { new { name = "ACME-SMI", text = VendorSmi }, new { name = "ACME-ENV-MIB", text = VendorEnvMib } },
            profiles = new object[]
            {
                new
                {
                    id = "acme-env",
                    name = new { en = "Acme probes" },
                    requires = _vendorRequires,
                    tables = new object[]
                    {
                        new
                        {
                            id = "probes",
                            indexOid = "ACME-ENV-MIB::probeIndex",
                            device = new { nativeId = "probe{index}", type = "env.probe", name = "{ACME-ENV-MIB::probeName}" },
                            columns = new object[]
                            {
                                new { oid = "ACME-ENV-MIB::probeTemperature", property = "measurement.value", scale = 0.1 },
                            },
                        },
                    },
                },
            },
        };
        await using var live = await LiveSnmp.StartAsync(settings, SnmpHarness.Public);

        live.Connector.Imports.ShouldAllBe(i => !i.HasErrors);
        var import = await live.Connector.RunActionAsync(SnmpConnector.ImportMibAction,
            System.Text.Json.JsonSerializer.SerializeToElement(new { text = VendorEnvMib }), ct);
        import.Value.Args["missingModules"].ShouldBe(string.Empty, "ACME-SMI comes from the site MIBs");
        await live.RefreshAsync(ct);

        live.Connector.Describe().Devices.Where(d => d.TypeId == "env.probe").Select(d => d.VendorName).Order().ShouldBe(["Rack A", "Rack B"]);
        live.Context.Sink.Properties.Last(p => p.Device.NativeId == "probe1" && p.PropertyPath == "measurement.value").Value.AsDecimal().ShouldBe(21.5m);
    }

    [Fact]
    public async Task SNMP_I_006_Load_one_thousand_agents_with_fifty_OIDs_each_poll_well_within_the_interval()
    {
        const int count = 1000;
        var ct = TestContext.Current.CancellationToken;
        var agents = new List<TestAgent>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var agent = new TestAgent();
                SnmpPollingTests.Switch(agent, (1, 6), (2, 6), (3, 6), (4, 6)); // 6 scalars + 4 rows × 13 columns: 58 OIDs
                agents.Add(agent);
            }

            var settings = new
            {
                agents = agents.Select((a, i) => new { id = "a" + i, address = "127.0.0.1", port = a.Port, profiles = _switchProfiles, interval = "PT60S" }).ToArray(),
                traps = new { enabled = false },
            };
            await using var live = await LiveSnmp.StartAsync(settings, SnmpHarness.Public, gate: 64);

            var watch = Stopwatch.StartNew();
            await live.RefreshAsync(ct);
            watch.Stop();

            TestContext.Current.SendDiagnosticMessage($"SNMP-I-006: {count} agents polled in {watch.Elapsed.TotalSeconds:0.0} s");
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "a round must leave room in the 60 s interval");
            live.Connector.Agents.Values.ShouldAllBe(a => a.State == AgentState.Online);
            live.Connector.SkippedPolls.ShouldBe(0);
            live.Connector.Agents.Values.Sum(a => a.Devices.Count).ShouldBe(count * 4); // 4 ports per agent (the agent device is implicit)
        }
        finally
        {
            foreach (var agent in agents)
            {
                await agent.DisposeAsync();
            }
        }
    }
}
