using System.Net;
using System.Text.Json;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Tests.Support;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpDiagnosticsTests
{
    private const string AdminStatus1 = "1.3.6.1.2.1.2.2.1.7.1";

    private const string OddMib = """
        ODD-MIB DEFINITIONS ::= BEGIN
        IMPORTS OBJECT-TYPE, enterprises FROM SNMPv2-SMI
            MissingType FROM MISSING-MIB;
        odd OBJECT IDENTIFIER ::= { enterprises 4242 }
        oddValue OBJECT-TYPE
            SYNTAX INTEGER { low(1), high(2) }
            MAX-ACCESS read-only
            STATUS current
            DESCRIPTION "Value."
            ::= { odd 2 }
        oddLost OBJECT-TYPE
            SYNTAX MissingType
            MAX-ACCESS read-only
            STATUS current
            DESCRIPTION "Unknown syntax."
            ::= { odd 3 }
        END
        """;

    private static readonly string[] _getOids = ["SNMPv2-MIB::sysDescr.0", "1.3.6.1.2.1.2.2.1.8.2"];
    private static readonly string[] _anyOid = ["1.3"];
    private static readonly string[] _unknownOid = ["NO-MIB::thing"];

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static async Task<ConnectorMessage> RunAsync(SnmpHarness h, string action, object args)
    {
        var result = await h.Connector.RunActionAsync(action, Args(args), TestContext.Current.CancellationToken);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.ToString());
        return result.Value;
    }

    private static async Task<string> FieldErrorAsync(SnmpHarness h, string action, object args)
    {
        var result = await h.Connector.RunActionAsync(action, Args(args), TestContext.Current.CancellationToken);
        result.IsSuccess.ShouldBeFalse();
        return result.Error.FieldErrors.ShouldHaveSingleItem().Code.Value;
    }

    private static string Text(ConnectorMessage message, string arg) => message.Args[arg]?.ToString() ?? string.Empty;

    [Fact]
    public async Task SNMP_U_019_Test_reports_reachability_security_profiles_and_the_trap_port_per_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6), (3, 24));
        await using var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) }, traps = new { enabled = true } });

        var ok = await h.Connector.TestAsync(ct);
        ok.Success.ShouldBeTrue();
        ok.Message!.Key.ShouldBe(SnmpMessages.TestSummary);
        ok.Message.Args["reachable"].ShouldBe(1);
        ok.Identity!.Model.ShouldBe("Test switch");
        var steps = ok.Identity.Extra;
        steps["agent.sw1"].ShouldBe("reachable (Test switch)");
        steps["agent.sw1.security"].ShouldStartWith("warning:", Case.Sensitive, "v2c communities travel in clear text");
        steps.Where(s => s.Key.StartsWith("agent.sw1.profile.", StringComparison.Ordinal)).Select(s => s.Value).ShouldContain("3 rows");
        steps.ShouldContainKey("traps");

        h.Client.Fail = SnmpFailure.Authentication;
        var auth = await h.Connector.TestAsync(ct);
        auth.Success.ShouldBeFalse();
        auth.Failure.ShouldBe(FailureCategory.AuthenticationFailed);
        auth.Message!.Key.ShouldBe(SnmpMessages.AuthenticationFailed);

        h.Client.Fail = SnmpFailure.Timeout;
        var down = await h.Connector.TestAsync(ct);
        down.Failure.ShouldBe(FailureCategory.Unreachable);
        down.Message!.Key.ShouldBe(SnmpMessages.AgentUnreachable);

        // A missing secret fails the test as invalid settings, before any request.
        await using var missing = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) } }, new Dictionary<string, string>());
        var invalid = await missing.Connector.TestAsync(ct);
        invalid.Failure.ShouldBe(FailureCategory.InvalidSettings);
        invalid.Message!.Key.ShouldBe(SnmpMessages.SecretMissing);
    }

    [Fact]
    public async Task SNMP_U_020_Diagnostics_get_walk_set_import_lookup_traps_and_stats_with_audited_set()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new TestAgent();
        SnmpPollingTests.Switch(agent, (1, 6), (2, 6), (3, 6));
        agent.Writable.Add(AdminStatus1);
        await using var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) }, traps = new { enabled = true } },
            new Dictionary<string, string> { ["community:default"] = "private" });
        await h.StartAsync();
        await h.PollAsync();

        // Summary items.
        var items = await h.Connector.GetDiagnosticsAsync(ct);
        items.Single(i => i.Id == "agentsOnline").Value.ShouldBe(WpValue.Int(1));
        items.Single(i => i.Id == "agentsUnreachable").Level.ShouldBe(DiagnosticLevel.Info);
        items.Single(i => i.Id == "trapPort").Value.ShouldBe(WpValue.String("listening"));
        items.ShouldAllBe(i => SnmpMessages.All.Contains(i.Label.Key));

        // get: symbolic names, enum labels and types.
        var get = await RunAsync(h, SnmpConnector.GetAction, new { agentId = "sw1", oids = _getOids });
        get.Key.ShouldBe(SnmpMessages.GetResult);
        Text(get, "values").ShouldContain("SNMPv2-MIB::sysDescr.0 = Test switch [OctetString]");
        Text(get, "values").ShouldContain("IF-MIB::ifOperStatus.2 = up (1) [Integer32]");
        (await FieldErrorAsync(h, SnmpConnector.GetAction, new { agentId = "nope", oids = _anyOid })).ShouldBe(SnmpConnector.UnknownAgentCode);
        (await FieldErrorAsync(h, SnmpConnector.GetAction, new { agentId = "sw1", oids = _unknownOid })).ShouldBe(SnmpConnector.OidUnresolvedCode);

        // walk: bounded by max.
        var walk = await RunAsync(h, SnmpConnector.WalkAction, new { agentId = "sw1", rootOid = "IF-MIB::ifDescr", max = 2 });
        walk.Args["count"].ShouldBe(2);
        walk.Args["truncated"].ShouldBe(true);
        Text(walk, "values").ShouldContain("IF-MIB::ifDescr.1 = Port 1");
        Text(walk, "values").ShouldNotContain("ifDescr.3");

        // set: written, logged for the audit trail, and errors are mapped.
        var set = await RunAsync(h, SnmpConnector.SetAction, new { agentId = "sw1", oid = "IF-MIB::ifAdminStatus.1", type = "Integer32", value = 2 });
        Text(set, "status").ShouldBe("noError");
        agent.Get(AdminStatus1)!.Number.ShouldBe(2);
        h.Logs.WithEventId(5440).ShouldHaveSingleItem().RenderedMessage.ShouldContain("IF-MIB::ifAdminStatus.1");
        var refused = await RunAsync(h, SnmpConnector.SetAction, new { agentId = "sw1", oid = "IF-MIB::ifAdminStatus.2", type = "Integer32", value = "2" });
        Text(refused, "status").ShouldBe("notWritable");
        (await FieldErrorAsync(h, SnmpConnector.SetAction, new { agentId = "sw1", oid = "IF-MIB::ifAdminStatus.1", type = "Integer32", value = "abc" }))
            .ShouldBe(SnmpConnector.InvalidValueCode);
        (await FieldErrorAsync(h, SnmpConnector.SetAction, new { agentId = "sw1", oid = "IF-MIB::ifAdminStatus.1", type = "Float", value = "1" }))
            .ShouldNotBeNullOrEmpty();

        // importMib: parse result and problems, nothing stored.
        var import = await RunAsync(h, SnmpConnector.ImportMibAction, new { text = OddMib });
        Text(import, "modules").ShouldBe("ODD-MIB");
        Text(import, "missingModules").ShouldBe("MISSING-MIB");
        Text(import, "problems").ShouldContain("MISSING-MIB");
        (await FieldErrorAsync(h, SnmpConnector.LookupAction, new { nameOrOid = "ODD-MIB::oddValue" })).ShouldBe(SnmpConnector.OidUnresolvedCode);

        // lookup: MIB node details.
        var lookup = await RunAsync(h, SnmpConnector.LookupAction, new { nameOrOid = "1.3.6.1.2.1.2.2.1.8" });
        Text(lookup, "name").ShouldBe("IF-MIB::ifOperStatus");
        Text(lookup, "enums").ShouldContain("up(1)");
        Text(lookup, "index").ShouldBe("ifIndex");
        Text(lookup, "access").ShouldBe("read-only");

        // traps: the last notifications with their outcome.
        var inbound = (TestInboundEndpoints)h.Context.Inbound;
        var trap = new TrapV2Message(7, VersionCode.V2, new OctetString("public"), new ObjectIdentifier("1.3.6.1.6.3.1.1.5.3"), 100,
            [new Variable(new ObjectIdentifier("1.3.6.1.2.1.2.2.1.1.2"), new Integer32(2))]).ToBytes();
        await inbound.DeliverUdpAsync(trap, agent.EndPoint, ct: ct);
        await inbound.DeliverUdpAsync(trap, new IPEndPoint(IPAddress.Parse("192.0.2.77"), 162), ct: ct);
        var traps = await RunAsync(h, SnmpConnector.TrapsAction, new { last = 10 });
        traps.Args["count"].ShouldBe(2);
        Text(traps, "traps").Split('\n')[0].ShouldContain("192.0.2.77");
        Text(traps, "traps").ShouldContain("IF-MIB::linkDown");

        // stats: per agent and per trap source.
        var stats = await RunAsync(h, SnmpConnector.StatsAction, new { });
        Text(stats, "agents").ShouldStartWith("sw1: Online, polls ");
        stats.Args["trapsReceived"].ShouldBe(1L, "unknown sources are counted apart");
        stats.Args["trapsUnknownSource"].ShouldBe(1L);
        stats.Args["requests"].ShouldNotBeNull();
        Text(stats, "trapsBySource").ShouldContain("192.0.2.77 1");

        (await FieldErrorAsync(h, "reboot", new { })).ShouldBe(SnmpConnector.UnknownActionCode);
        new[] { get, walk, set, import, lookup, traps, stats }.ShouldAllBe(m => SnmpMessages.All.Contains(m.Key));
    }

    [Fact]
    public async Task SCM_U_042_Manifest_declares_the_actions_the_connector_runs()
    {
        var declared = DeclaredActions();
        declared.Select(a => a.Id).ShouldBe([SnmpConnector.GetAction, SnmpConnector.WalkAction, SnmpConnector.SetAction, SnmpConnector.ImportMibAction,
            SnmpConnector.LookupAction, SnmpConnector.TrapsAction, SnmpConnector.StatsAction], ignoreOrder: true);
        declared.Where(a => a.Writes).Select(a => a.Id).ShouldBe([SnmpConnector.SetAction], "only set changes an agent");

        // Each one is known, and asks for a declared required argument first (or needs none).
        await using var agent = new TestAgent();
        await using var h = await SnmpHarness.CreateAsync(new { agents = new[] { SnmpHarness.Agent(agent) } });
        foreach (var (id, parameters, _) in declared)
        {
            var result = await h.Connector.RunActionAsync(id, Args(new { }), TestContext.Current.CancellationToken);
            if (parameters is { } p && p.TryGetProperty("required", out var required))
            {
                required.EnumerateArray().Select(n => "/" + n.GetString()).ShouldContain(result.Error.FieldErrors.Single().Path, id);
            }
            else
            {
                result.IsSuccess.ShouldBeTrue(id);
            }
        }
    }

    /// <summary>The connector's <c>diagnosticActions</c> in the package's manifest.</summary>
    private static List<(string Id, JsonElement? Parameters, bool Writes)> DeclaredActions()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "global.json")))
        {
            root = root.Parent!;
        }

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "src", "integrations", "Watchpoint.Integration.Snmp", "manifest.json")));
        return [.. manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray()
            .Select(a => (a.GetProperty("id").GetString()!, a.TryGetProperty("parameters", out var p) ? p.Clone() : (JsonElement?)null, a.TryGetProperty("writesToDevice", out var w) && w.GetBoolean()))];
    }
}
