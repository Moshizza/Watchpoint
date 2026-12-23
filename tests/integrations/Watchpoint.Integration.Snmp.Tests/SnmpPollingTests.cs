using Lextm.SharpSnmpLib;
using Shouldly;
using Watchpoint.Integration.Snmp.Mib;
using Watchpoint.Integration.Snmp.Polling;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpPollingTests
{
    internal static readonly MibRepository Mibs = MibRepository.Create();
    internal static readonly IReadOnlyDictionary<string, DeviceProfile> Profiles = ProfileLoader.Load(Mibs, [], []);

    /// <summary>Fills an agent with SNMPv2-MIB system values and IF-MIB ports (index, type).</summary>
    internal static void Switch(TestAgent agent, params (int Index, int Type)[] ports)
    {
        agent.Set("1.3.6.1.2.1.1.1.0", SnmpValue.String("Test switch"));
        agent.Set("1.3.6.1.2.1.1.2.0", SnmpValue.Oid("1.3.6.1.4.1.9.1.1"));
        agent.Set("1.3.6.1.2.1.1.3.0", SnmpValue.Unsigned(100_000, SnmpValueType.TimeTicks));
        agent.Set("1.3.6.1.2.1.1.4.0", SnmpValue.String("noc@example.org"));
        agent.Set("1.3.6.1.2.1.1.5.0", SnmpValue.String("sw-1"));
        agent.Set("1.3.6.1.2.1.1.6.0", SnmpValue.String("Hall A"));
        foreach (var (index, type) in ports)
        {
            Port(agent, index, type, up: true, inOctets: 1_000);
        }
    }

    internal static void Port(TestAgent agent, int index, int type, bool up, ulong inOctets)
    {
        var i = "." + index;
        agent.Set("1.3.6.1.2.1.2.2.1.1" + i, SnmpValue.Int(index));
        agent.Set("1.3.6.1.2.1.2.2.1.2" + i, SnmpValue.String("Port " + index));
        agent.Set("1.3.6.1.2.1.2.2.1.3" + i, SnmpValue.Int(type));
        agent.Set("1.3.6.1.2.1.2.2.1.6" + i, SnmpValue.FromOctets([0, 0x1a, 0x2b, 0, 0, (byte)index]));
        agent.Set("1.3.6.1.2.1.2.2.1.7" + i, SnmpValue.Int(1));
        agent.Set("1.3.6.1.2.1.2.2.1.8" + i, SnmpValue.Int(up ? 1 : 2));
        agent.Set("1.3.6.1.2.1.2.2.1.14" + i, SnmpValue.Unsigned(0, SnmpValueType.Counter32));
        agent.Set("1.3.6.1.2.1.2.2.1.20" + i, SnmpValue.Unsigned(0, SnmpValueType.Counter32));
        agent.Set("1.3.6.1.2.1.31.1.1.1.1" + i, SnmpValue.String("Gi0/" + index));
        agent.Set("1.3.6.1.2.1.31.1.1.1.6" + i, SnmpValue.Unsigned(inOctets, SnmpValueType.Counter64));
        agent.Set("1.3.6.1.2.1.31.1.1.1.10" + i, SnmpValue.Unsigned(0, SnmpValueType.Counter64));
        agent.Set("1.3.6.1.2.1.31.1.1.1.15" + i, SnmpValue.Unsigned(1000, SnmpValueType.Gauge32));
        agent.Set("1.3.6.1.2.1.31.1.1.1.18" + i, SnmpValue.String("uplink " + index));
    }

    internal static AgentSession Session(TestAgent agent, SnmpVersionCode version = SnmpVersionCode.V2c, int maxVarbinds = 30, int maxRepetitions = 10) =>
        new(SnmpTransportTests.Agent(agent.Port, version) with { MaxVarbinds = maxVarbinds, MaxRepetitions = maxRepetitions }, new OctetString("public"), null, null, null);

    [Fact]
    public async Task SNMP_U_007_Planner_batches_gets_and_walks_only_the_profile_columns_with_getbulk_or_getnext()
    {
        var profiles = new[] { Profiles["generic-mib2"], Profiles["if-mib-ports"] };
        var agentSettings = SnmpTransportTests.Agent(161, SnmpVersionCode.V2c) with { MaxVarbinds = 2 };

        var plan = PollPlanner.Plan(agentSettings, profiles);

        plan.Scalars[0].ShouldBe(PollPlanner.SysUpTime);
        plan.Scalars.Count.ShouldBe(6, "sysUpTime is shared by generic-mib2 and if-mib-ports");
        plan.GetBatches.ShouldAllBe(b => b.Count <= 2);
        plan.GetBatches.Sum(b => b.Count).ShouldBe(6);
        var ports = plan.Tables.ShouldHaveSingleItem();
        ports.Key.ShouldBe("if-mib-ports/ports");
        ports.Columns.ShouldContain("1.3.6.1.2.1.2.2.1.2", "the name template column is walked");
        ports.Columns.ShouldContain("1.3.6.1.2.1.2.2.1.3", "the include filter column is walked");
        PollPlanner.Plan(agentSettings, profiles, oid => oid.StartsWith("1.3.6.1.2.1.1.", StringComparison.Ordinal)).Scalars.ShouldBeEmpty();

        await using var agent = new TestAgent();
        Switch(agent, (1, 6), (2, 6), (3, 24));
        agent.Set("1.3.6.1.2.1.4.1.0", SnmpValue.Int(1));
        var time = TestTime.CreateProvider();
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var ct = TestContext.Current.CancellationToken;

        var v2 = await new AgentPoller(client, Session(agent, maxVarbinds: 4, maxRepetitions: 2), profiles, time).PollAsync(ct);

        v2.Scalars["1.3.6.1.2.1.1.5.0"].Text.ShouldBe("sw-1");
        var walked = v2.Tables["if-mib-ports/ports"];
        walked["1.3.6.1.2.1.2.2.1.2"].Keys.ShouldBe(["1", "2", "3"]);
        walked["1.3.6.1.2.1.31.1.1.1.6"]["2"].Number.ShouldBe(1_000m);
        agent.Log.Where(l => l.Kind == SnmpType.GetRequestPdu).ShouldAllBe(l => l.Oids.Count <= 4);
        var bulks = agent.Log.Where(l => l.Kind == SnmpType.GetBulkRequestPdu).ToList();
        bulks.ShouldNotBeEmpty();
        bulks.ShouldAllBe(l => l.Oids.Count <= 4 && l.Oids.All(o => o.StartsWith("1.3.6.1.2.1.2.2.1.", StringComparison.Ordinal) || o.StartsWith("1.3.6.1.2.1.31.1.1.1.", StringComparison.Ordinal)));
        agent.Log.ShouldNotContain(l => l.Kind == SnmpType.GetNextRequestPdu);

        agent.Log.Clear();
        var v1 = await new AgentPoller(client, Session(agent, SnmpVersionCode.V1), profiles, time).PollAsync(ct);
        v1.Tables["if-mib-ports/ports"]["1.3.6.1.2.1.31.1.1.1.18"].Values.Select(v => v.Text).ShouldBe(["uplink 1", "uplink 2", "uplink 3"]);
        agent.Log.ShouldNotContain(l => l.Kind == SnmpType.GetBulkRequestPdu);
        agent.Log.ShouldContain(l => l.Kind == SnmpType.GetNextRequestPdu);
    }

    [Fact]
    public async Task SNMP_U_008_Table_rows_become_devices_filtered_and_follow_row_changes()
    {
        await using var agent = new TestAgent();
        Switch(agent, (1, 6), (2, 117), (3, 24));
        var time = TestTime.CreateProvider();
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var profiles = new[] { Profiles["generic-mib2"], Profiles["if-mib-ports"] };
        var poller = new AgentPoller(client, Session(agent), profiles, time);
        var mapper = new AgentMapper(Mibs, profiles);
        var ct = TestContext.Current.CancellationToken;

        var first = mapper.Map(await poller.PollAsync(ct), time.GetUtcNow());

        first.Problems.ShouldBeEmpty();
        first.ServerAttributes["sysName"].ShouldBe("sw-1");
        first.ServerAttributes["sysObjectId"].ShouldBe("1.3.6.1.4.1.9.1.1");
        first.Devices.Select(d => d.NativeId).ShouldBe(["if1", "if2"], "ifType 24 (softwareLoopback) is filtered out");
        var port = first.Devices[0];
        port.Type.ShouldBe("net.switch-port");
        port.Name.ShouldBe("Port 1");
        port.Index.ShouldBe("1");
        port.Attributes["ifName"].ShouldBe("Gi0/1");
        port.Attributes["alias"].ShouldBe("uplink 1");
        port.Attributes["ifType"].ShouldBe("ethernetCsmacd");
        port.Attributes["physAddress"].ShouldBe("00:1a:2b:00:00:01");
        first.Properties.ShouldContain(new PropertyUpdate("if1", "net.interface.operStatus", WpValue.Enum("up")));
        first.Properties.ShouldContain(new PropertyUpdate("if2", "net.interface.speed", WpValue.Decimal(1000m)));
        first.Properties.ShouldContain(new PropertyUpdate(null, "snmp.upTime", WpValue.Decimal(1000m)));
        first.Properties.ShouldNotContain(p => p.Path == "net.interface.inBitsPerSecond", "the first counter sample gives no rate");

        Port(agent, 2, 117, up: false, inOctets: 76_000);
        foreach (var oid in new[] { "1.3.6.1.2.1.2.2.1.1.1", "1.3.6.1.2.1.2.2.1.2.1", "1.3.6.1.2.1.2.2.1.3.1", "1.3.6.1.2.1.2.2.1.7.1", "1.3.6.1.2.1.2.2.1.8.1" })
        {
            agent.Remove(oid);
        }

        Port(agent, 4, 6, up: true, inOctets: 0);
        agent.Set("1.3.6.1.2.1.1.3.0", SnmpValue.Unsigned(106_000, SnmpValueType.TimeTicks));
        time.Advance(TimeSpan.FromSeconds(60));
        var second = mapper.Map(await poller.PollAsync(ct), time.GetUtcNow());

        second.Devices.Select(d => d.NativeId).ShouldBe(["if2", "if4"], "row 1 vanished from the walked columns, row 4 appeared");
        second.Properties.ShouldContain(new PropertyUpdate("if2", "net.interface.operStatus", WpValue.Enum("down")));
        second.Properties.ShouldContain(new PropertyUpdate("if2", "net.interface.inBitsPerSecond", WpValue.Decimal(10_000m)));
        second.Restarted.ShouldBeFalse();

        agent.Set("1.3.6.1.2.1.1.3.0", SnmpValue.Unsigned(500, SnmpValueType.TimeTicks));
        Port(agent, 2, 117, up: true, inOctets: 100);
        time.Advance(TimeSpan.FromSeconds(60));
        var restarted = mapper.Map(await poller.PollAsync(ct), time.GetUtcNow());
        restarted.Restarted.ShouldBeTrue();
        restarted.Properties.ShouldNotContain(p => p.Path == "net.interface.inBitsPerSecond", "counters restarted with the agent");
    }

    [Fact]
    public async Task SNMP_U_009_Unsupported_objects_are_skipped_then_retried_after_30_minutes()
    {
        await using var agent = new TestAgent();
        Switch(agent);
        var time = TestTime.CreateProvider();
        await using var client = new UdpSnmpClient(TimeProvider.System);
        var profiles = new[] { Profiles["generic-mib2"], Profiles["ups-mib-rfc1628"] };
        var poller = new AgentPoller(client, Session(agent), profiles, time);
        var mapper = new AgentMapper(Mibs, profiles);
        var ct = TestContext.Current.CancellationToken;

        var first = await poller.PollAsync(ct);

        first.Unsupported.ShouldContain("1.3.6.1.2.1.33.1.2.1.0");
        poller.Unsupported.Keys.ShouldContain("1.3.6.1.2.1.33.1.4.1.0");
        first.Scalars.ShouldContainKey("1.3.6.1.2.1.1.5.0");
        var ups = mapper.Map(first, time.GetUtcNow()).Devices.ShouldHaveSingleItem();
        ups.NativeId.ShouldBe("ups");
        ups.Name.ShouldBe("ups", "the model is unknown, so the name falls back to the native id");

        agent.Log.Clear();
        time.Advance(TimeSpan.FromMinutes(10));
        (await poller.PollAsync(ct)).Unsupported.ShouldBeEmpty();
        agent.Log.SelectMany(l => l.Oids).ShouldNotContain(o => o.StartsWith("1.3.6.1.2.1.33.", StringComparison.Ordinal));

        agent.Set("1.3.6.1.2.1.33.1.2.1.0", SnmpValue.Int(2));
        agent.Set("1.3.6.1.2.1.33.1.1.2.0", SnmpValue.String("Smart-UPS 1500"));
        time.Advance(TimeSpan.FromMinutes(21));
        var retried = await poller.PollAsync(ct);
        retried.Scalars["1.3.6.1.2.1.33.1.2.1.0"].Number.ShouldBe(2m);
        var mapped = mapper.Map(retried, time.GetUtcNow());
        mapped.Devices.ShouldHaveSingleItem().Name.ShouldBe("Smart-UPS 1500");
        mapped.Properties.ShouldContain(new PropertyUpdate("ups", "power.ups.batteryStatus", WpValue.Enum("normal")));
        mapped.Properties.ShouldContain(new PropertyUpdate("ups", "battery.low", WpValue.Bool(false)));

        // SNMPv1: noSuchName fails the whole request; the poller drops the OID and asks again for the others.
        var v1 = await new AgentPoller(client, Session(agent, SnmpVersionCode.V1), profiles, time).PollAsync(ct);
        v1.Scalars["1.3.6.1.2.1.1.5.0"].Text.ShouldBe("sw-1");
        v1.Scalars["1.3.6.1.2.1.33.1.2.1.0"].Number.ShouldBe(2m);
        v1.Unsupported.ShouldContain("1.3.6.1.2.1.33.1.4.1.0");
    }
}
