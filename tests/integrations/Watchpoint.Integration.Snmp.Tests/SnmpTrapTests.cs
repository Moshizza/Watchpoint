using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Shouldly;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Integration.Snmp.Traps;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpTrapTests
{
    private const string LinkDown = "1.3.6.1.6.3.1.1.5.3";
    private const string ColdStart = "1.3.6.1.6.3.1.1.5.1";
    private const string IfIndex = "1.3.6.1.2.1.2.2.1.1";

    private static readonly IPEndPoint _agent = new(IPAddress.Loopback, 40162);
    private static readonly OctetString _senderEngine = new(Convert.FromHexString("80001F8880AABBCCDDEE"));

    private static List<Variable> Vars(params (string Oid, ISnmpData Value)[] values) => [.. values.Select(v => new Variable(new ObjectIdentifier(v.Oid), v.Value))];

    private static byte[] V2Trap(string oid, string community = "public", int requestId = 42, params (string Oid, ISnmpData Value)[] values) =>
        new TrapV2Message(requestId, VersionCode.V2, new OctetString(community), new ObjectIdentifier(oid), 100, Vars(values)).ToBytes();

    private static byte[] V2Inform(string oid, int requestId, params (string Oid, ISnmpData Value)[] values) =>
        new InformRequestMessage(requestId, VersionCode.V2, new OctetString("public"), new ObjectIdentifier(oid), 100, Vars(values)).ToBytes();

    private static IPrivacyProvider Ops(string auth = "authpass123") => AgentSessions.Privacy(AuthProtocol.Sha256, auth, PrivProtocol.Aes128, "privpass123");

    private static TrapReceiver Receiver(out UserRegistry users)
    {
        users = new UserRegistry();
        users.Add(new OctetString("ops"), Ops());
        return new TrapReceiver(users, TrapReceiver.EngineIdOf(Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff")), 3, TestTime.CreateProvider());
    }

    private sealed class Replies
    {
        public List<byte[]> Sent { get; } = [];

        public List<int> FlushCountAtReply { get; } = [];

        public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> Into(TestObservationSink sink) => (data, _) =>
        {
            Sent.Add(data.ToArray());
            FlushCountAtReply.Add(sink.FlushCount);
            return ValueTask.CompletedTask;
        };
    }

    private static async Task<SnmpHarness> SwitchAsync(TestAgent agent, object? traps = null)
    {
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6));
        var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) }, traps = traps ?? new { enabled = true } });
        await h.StartAsync();
        await h.PollAsync();
        return h;
    }

    private static TestInboundEndpoints Inbound(SnmpHarness h) => (TestInboundEndpoints)h.Context.Inbound;

    [Fact]
    public void SNMP_U_014_Traps_decode_in_v1_v2c_and_v3_and_bad_datagrams_are_problems()
    {
        var receiver = Receiver(out _);

        var v1Generic = receiver.Decode(new TrapV1Message(VersionCode.V1, IPAddress.Loopback, new OctetString("public"), new ObjectIdentifier("1.3.6.1.4.1.9"),
            GenericCode.LinkDown, 0, 100, Vars((IfIndex + ".1", new Integer32(1)))).ToBytes()).Notification.ShouldNotBeNull();
        v1Generic.Version.ShouldBe(SnmpVersionCode.V1);
        v1Generic.Oid.ShouldBe(LinkDown, "RFC 3584: generic trap n is snmpTraps.(n+1)");
        v1Generic.Community.ShouldBe("public");
        v1Generic.Varbinds.ShouldHaveSingleItem().Oid.ShouldBe(IfIndex + ".1");
        receiver.Decode(new TrapV1Message(VersionCode.V1, IPAddress.Loopback, new OctetString("public"), new ObjectIdentifier("1.3.6.1.4.1.9"),
            GenericCode.EnterpriseSpecific, 17, 100, []).ToBytes()).Notification!.Oid.ShouldBe("1.3.6.1.4.1.9.0.17");

        var v2 = receiver.Decode(V2Trap(LinkDown, values: (IfIndex + ".2", new Integer32(2)))).Notification.ShouldNotBeNull();
        v2.Version.ShouldBe(SnmpVersionCode.V2c);
        v2.Oid.ShouldBe(LinkDown);
        v2.Varbinds.ShouldHaveSingleItem().Oid.ShouldBe(IfIndex + ".2", "sysUpTime.0 and snmpTrapOID.0 are not payload");
        v2.IsInform.ShouldBeFalse();

        // v3 traps: the sender is the authoritative engine; the key is localised with its engine id.
        var v3Bytes = new TrapV2Message(VersionCode.V3, 7, 8, new OctetString("ops"), new ObjectIdentifier(LinkDown), 100, Vars((IfIndex + ".1", new Integer32(1))),
            Ops(), Messenger.MaxMessageSize, _senderEngine, 1, 100).ToBytes();
        var v3 = receiver.Decode(v3Bytes).Notification.ShouldNotBeNull();
        v3.Version.ShouldBe(SnmpVersionCode.V3);
        v3.User.ShouldBe("ops");
        v3.Oid.ShouldBe(LinkDown);

        var forged = new TrapV2Message(VersionCode.V3, 7, 8, new OctetString("ops"), new ObjectIdentifier(LinkDown), 100, [], Ops("wrongpass123"),
            Messenger.MaxMessageSize, _senderEngine, 1, 100).ToBytes();
        receiver.Decode(forged).Notification.ShouldBeNull("a wrong authentication key fails the digest");
        var downgraded = new TrapV2Message(VersionCode.V3, 7, 8, new OctetString("ops"), new ObjectIdentifier(LinkDown), 100, [], DefaultPrivacyProvider.DefaultPair,
            Messenger.MaxMessageSize, _senderEngine, 1, 100).ToBytes();
        receiver.Decode(downgraded).Problem.ShouldNotBeNull("a noAuth message cannot pass for an authenticated user");
        receiver.Decode(new byte[] { 0x30, 0x03, 0x02, 0x01 }).Problem.ShouldNotBeNull();
        receiver.Decode(new GetRequestMessage(1, VersionCode.V2, new OctetString("public"), []).ToBytes()).Problem!.ShouldContain("not a notification");
    }

    [Fact]
    public async Task SNMP_U_014_Sources_select_the_agent_and_unknown_sources_follow_the_policy()
    {
        await using var agent = new TestAgent();
        await using var h = await SwitchAsync(agent);
        var inbound = Inbound(h);
        inbound.Udp.ShouldHaveSingleItem().ShareKey.ShouldBe(SnmpConnector.TrapShareKey);
        inbound.Udp[0].Port.ShouldBe(162);

        h.Connector.AgentOf(IPAddress.Loopback).ShouldNotBeNull().Agent.Id.ShouldBe("sw1");
        h.Connector.AgentOf(IPAddress.Loopback.MapToIPv6()).ShouldNotBeNull("IPv4-mapped sources match IPv4 networks");
        h.Connector.AgentOf(IPAddress.Parse("10.9.9.9")).ShouldBeNull();

        var stranger = new IPEndPoint(IPAddress.Parse("10.9.9.9"), 162);
        await inbound.DeliverUdpAsync(V2Trap(ColdStart), stranger, ct: TestContext.Current.CancellationToken);
        await inbound.DeliverUdpAsync(V2Trap(ColdStart), stranger, ct: TestContext.Current.CancellationToken);
        h.Connector.TrapCounters.UnknownSources.ShouldBe(2);
        h.Logs.WithEventId(5421).ShouldHaveSingleItem("an unknown source is logged once per interval");
        h.Context.Sink.Events.ShouldBeEmpty();

        await inbound.DeliverUdpAsync(V2Trap(ColdStart, community: "guess"), _agent, ct: TestContext.Current.CancellationToken);
        h.Connector.TrapCounters.BadCommunity.ShouldBe(1);
        h.Context.Sink.Events.ShouldBeEmpty();

        await using var open = await SnmpHarness.CreateAsync(new
        {
            agents = new[] { SnmpHarness.Agent(agent) },
            traps = new { acceptUnknownSources = true },
        });
        await open.StartAsync();
        open.Connector.Describe().Servers.Select(s => s.NativeId).ShouldBe(["sw1", SnmpConnector.UnknownSourcesServer]);
        await Inbound(open).DeliverUdpAsync(V2Trap(ColdStart, community: "anything"), stranger, ct: TestContext.Current.CancellationToken);
        var received = open.Context.Sink.Events.ShouldHaveSingleItem();
        received.Device.ShouldBe(new Abstractions.Model.DeviceKey(SnmpConnector.UnknownSourcesServer, "agent"));
        received.EventPath.ShouldBe(TrapMapper.TrapReceived);
        received.Payload!["source"].ShouldBe(WpValue.String("10.9.9.9"));
    }

    [Fact]
    public void SNMP_U_014_Random_and_damaged_datagrams_never_throw()
    {
        var receiver = Receiver(out _);
        var random = new Random(370);
        var trap = V2Trap(LinkDown, values: (IfIndex + ".1", new Integer32(1)));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 5_000; i++)
        {
            var bytes = new byte[random.Next(0, 200)];
            random.NextBytes(bytes);
            Should.NotThrow(() => receiver.Decode(bytes));

            var damaged = trap.ToArray();
            damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            Should.NotThrow(() => receiver.Decode(damaged.AsMemory(0, random.Next(1, damaged.Length + 1))));
        }

        // The library alone reserves the length an element claims: gigabytes for a datagram of 48 bytes.
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(500_000_000, "50 KB per datagram on average");
    }

    [Fact]
    public async Task SNMP_U_015_Traps_map_to_device_events_and_unmapped_ones_to_trapReceived()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        await using var h = await SwitchAsync(agent);
        var inbound = Inbound(h);

        await inbound.DeliverUdpAsync(V2Trap(LinkDown, values: (IfIndex + ".2", new Integer32(2))), _agent, ct: ct);
        var linkDown = h.Context.Sink.Events.ShouldHaveSingleItem();
        linkDown.Device.ShouldBe(new Abstractions.Model.DeviceKey("sw1", "if2"));
        linkDown.EventPath.ShouldBe("net.interface.linkDown");

        await inbound.DeliverUdpAsync(new TrapV1Message(VersionCode.V1, IPAddress.Loopback, new OctetString("public"), new ObjectIdentifier("1.3.6.1.4.1.9"),
            GenericCode.ColdStart, 0, 5, []).ToBytes(), _agent, ct: ct);
        h.Context.Sink.Events[^1].Device.NativeId.ShouldBe("agent");
        h.Context.Sink.Events[^1].EventPath.ShouldBe("snmp.restarted");

        // A port the inventory does not know, and a notification no profile maps: the generic event on the agent device.
        await inbound.DeliverUdpAsync(V2Trap(LinkDown, values: (IfIndex + ".9", new Integer32(9))), _agent, ct: ct);
        var fallback = h.Context.Sink.Events[^1];
        fallback.Device.NativeId.ShouldBe("agent");
        fallback.EventPath.ShouldBe(TrapMapper.TrapReceived);
        fallback.Payload!["oid"].ShouldBe(WpValue.String(LinkDown));
        fallback.Payload["varbinds"].ShouldBe(WpValue.String("IF-MIB::ifIndex.9 = 9"));

        var many = Enumerable.Range(1, 25).Select(i => ("1.3.6.1.4.1.99.1." + i, (ISnmpData)new OctetString("v" + i))).ToArray();
        await inbound.DeliverUdpAsync(V2Trap("1.3.6.1.4.1.99.0.1", values: many), _agent, ct: ct);
        var vendor = h.Context.Sink.Events[^1];
        vendor.Payload!["oid"].ShouldBe(WpValue.String("1.3.6.1.4.1.99.0.1"));
        vendor.Payload["varbinds"].ToString().Split("; ").Length.ShouldBe(TrapMapper.MaxVarbinds);
        h.Connector.TrapCounters.Mapped.ShouldBe(2);
        h.Connector.TrapCounters.Unmapped.ShouldBe(2);
    }

    [Fact]
    public async Task SNMP_U_016_Informs_are_acknowledged_after_the_sink_accepted_and_duplicates_only_acknowledged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        await using var h = await SwitchAsync(agent);
        var inbound = Inbound(h);
        var replies = new Replies();

        var inform = V2Inform(LinkDown, 77, (IfIndex + ".1", new Integer32(1)));
        await inbound.DeliverUdpAsync(inform, _agent, replies.Into(h.Context.Sink), ct);
        h.Context.Sink.Events.ShouldHaveSingleItem().Device.NativeId.ShouldBe("if1");
        var ack = MessageFactory.ParseMessages(replies.Sent.ShouldHaveSingleItem(), new UserRegistry())[0];
        ack.TypeCode().ShouldBe(SnmpType.ResponsePdu);
        ack.RequestId().ShouldBe(77);
        replies.FlushCountAtReply[0].ShouldBeGreaterThan(0, "the event was flushed before the acknowledgement");

        // A retransmission within 30 s: acknowledged again, not reported again.
        await inbound.DeliverUdpAsync(inform, _agent, replies.Into(h.Context.Sink), ct);
        replies.Sent.Count.ShouldBe(2);
        h.Context.Sink.Events.Count.ShouldBe(1);
        h.Connector.TrapCounters.Duplicates.ShouldBe(1);

        h.Context.FakeTime.Advance(SnmpConnector.DuplicateWindow + TimeSpan.FromSeconds(1));
        await inbound.DeliverUdpAsync(inform, _agent, replies.Into(h.Context.Sink), ct);
        h.Context.Sink.Events.Count.ShouldBe(2, "after the window the same request id is a new inform");
    }

    [Fact]
    public async Task SNMP_U_016_An_inform_of_a_device_not_imported_yet_is_acknowledged_once_settled_and_delays_no_other()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        await using var h = await SwitchAsync(agent);
        var inbound = Inbound(h);
        var replies = new Replies();
        var known = V2Inform(LinkDown, 70, (IfIndex + ".1", new Integer32(1)));
        await inbound.DeliverUdpAsync(known, _agent, replies.Into(h.Context.Sink), ct);
        var port = h.Context.Sink.Events.ShouldHaveSingleItem().Device;
        h.Context.Sink.Hold(port);

        var held = V2Inform(LinkDown, 77, (IfIndex + ".1", new Integer32(1)));
        await inbound.DeliverUdpAsync(held, _agent, replies.Into(h.Context.Sink), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        await inbound.DeliverUdpAsync(V2Inform(LinkDown, 78, (IfIndex + ".2", new Integer32(2))), _agent, replies.Into(h.Context.Sink), ct);
        Acknowledged(replies).ShouldBe([70, 78], "a crash now loses the held event: the agent must send it again");
        h.Context.Sink.Events.Count.ShouldBe(3);

        // The agent's retransmissions, however late: neither acknowledged nor reported again.
        await inbound.DeliverUdpAsync(held, _agent, replies.Into(h.Context.Sink), ct);
        h.Context.FakeTime.Advance(SnmpConnector.DuplicateWindow + TimeSpan.FromSeconds(1));
        await inbound.DeliverUdpAsync(held, _agent, replies.Into(h.Context.Sink), ct);
        Acknowledged(replies).ShouldBe([70, 78]);
        h.Context.Sink.Events.Count.ShouldBe(3);

        h.Context.Sink.Settle(port);
        await UntilAsync(() => replies.Sent.Count == 3, ct);
        Acknowledged(replies)[2].ShouldBe(77);
        await inbound.DeliverUdpAsync(held, _agent, replies.Into(h.Context.Sink), ct);
        replies.Sent.Count.ShouldBe(4, "a retransmission under way is acknowledged again");
        h.Context.Sink.Events.Count.ShouldBe(3);
    }

    [Fact]
    public async Task SNMP_U_016_An_inform_is_not_acknowledged_when_the_connection_stops_within_the_hold()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        await using var h = await SwitchAsync(agent);
        var inbound = Inbound(h);
        var replies = new Replies();
        await inbound.DeliverUdpAsync(V2Inform(LinkDown, 70, (IfIndex + ".1", new Integer32(1))), _agent, replies.Into(h.Context.Sink), ct);
        h.Context.Sink.Hold(h.Context.Sink.Events.ShouldHaveSingleItem().Device);
        await inbound.DeliverUdpAsync(V2Inform(LinkDown, 77, (IfIndex + ".1", new Integer32(1))), _agent, replies.Into(h.Context.Sink), ct);
        h.Connector.HeldInforms.ShouldBe(1);

        h.Context.Sink.Close();

        await UntilAsync(() => h.Connector.HeldInforms == 0, ct);
        Acknowledged(replies).ShouldBe([70]);
    }

    private static int[] Acknowledged(Replies replies) =>
        [.. replies.Sent.Select(r => MessageFactory.ParseMessages(r, new UserRegistry())[0].RequestId())];

    private static async Task UntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var started = TimeProvider.System.GetTimestamp(); !condition(); await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, ct))
        {
            TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void SNMP_U_016_V3_informs_discover_the_receiver_engine_then_are_acknowledged()
    {
        var receiver = Receiver(out var users);
        var senderUsers = new UserRegistry();
        senderUsers.Add(new OctetString("ops"), Ops());

        var discovery = receiver.Decode(new Discovery(11, 12, Messenger.MaxMessageSize, SnmpType.InformRequestPdu).ToBytes());
        discovery.Notification.ShouldBeNull();
        var report = MessageFactory.ParseMessages(discovery.Reply.ShouldNotBeNull(), senderUsers)[0];
        report.TypeCode().ShouldBe(SnmpType.ReportPdu);
        report.Parameters!.EngineId!.ShouldBe(receiver.EngineId);
        report.Parameters!.EngineBoots!.ToInt32().ShouldBe(3);

        var inform = new InformRequestMessage(VersionCode.V3, 13, 14, new OctetString("ops"), OctetString.Empty, new ObjectIdentifier(LinkDown), 100,
            Vars((IfIndex + ".1", new Integer32(1))), Ops(), Messenger.MaxMessageSize, report);
        var decoded = receiver.Decode(inform.ToBytes()).Notification.ShouldNotBeNull();
        decoded.IsInform.ShouldBeTrue();
        decoded.User.ShouldBe("ops");

        var ack = MessageFactory.ParseMessages(receiver.Acknowledge(decoded), senderUsers)[0];
        ack.TypeCode().ShouldBe(SnmpType.ResponsePdu);
        ack.RequestId().ShouldBe(14);
        ack.MessageId().ShouldBe(13);
        users.Find(new OctetString("ops")).ShouldNotBeNull();
    }
}
