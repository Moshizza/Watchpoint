using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>Where scripts never send a request to, although it is in the network of the site (spec SCR §9, test SCR-U-113).</summary>
public sealed class ScriptHttpTargetsTests
{
    private readonly Dictionary<string, string> _names = new() { ["node-b"] = "10.0.0.2", ["front.example"] = "10.0.0.3", ["db.example"] = "10.0.0.4", ["standby.example"] = "10.0.0.5", ["route.example"] = "10.0.0.6", ["otlp.example"] = "10.0.0.7" };
    private readonly FakeTimeProvider _time = new();
    private int _lookups;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(DisplayName = "SCR_U_113: every port of the nodes, and the ports of the database, event log and telemetry servers")]
    public async Task SCR_U_113_refused()
    {
        var refused = await Targets().RefusedAsync(Ct);
        bool Is(string address, int port = 443) => refused(new IPEndPoint(IPAddress.Parse(address), port));

        foreach (var own in NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address))
        {
            refused(new IPEndPoint(own, 1)).ShouldBeTrue(own.ToString());
        }

        // A node by its name, its address, and the route to it.
        Is("10.0.0.2").ShouldBeTrue();
        Is("::ffff:10.0.0.2").ShouldBeTrue();
        Is("10.0.0.3").ShouldBeTrue();
        Is("10.0.0.6").ShouldBeTrue();
        Is("192.168.7.7").ShouldBeTrue();

        // On the machine of the database there may be another system that scripts use.
        Is("10.0.0.4", 5433).ShouldBeTrue();
        Is("10.0.0.5", 5433).ShouldBeTrue();
        Is("10.0.0.5", 6000).ShouldBeTrue();
        Is("10.0.0.4").ShouldBeFalse();
        Is("10.0.0.7", 4317).ShouldBeTrue();
        Is("10.0.0.7").ShouldBeFalse();
        Is("10.0.0.8", 4223).ShouldBeTrue();
        Is("10.0.0.9").ShouldBeFalse();
    }

    [Fact(DisplayName = "SCR_U_113: a name is looked up again after a while, and keeps its addresses while it cannot be")]
    public async Task SCR_U_113_names()
    {
        var targets = Targets();
        var node = new IPEndPoint(IPAddress.Parse("10.0.0.2"), 443);
        var moved = new IPEndPoint(IPAddress.Parse("10.0.0.22"), 443);
        (await targets.RefusedAsync(Ct))(node).ShouldBeTrue();
        var before = _lookups;
        _names["node-b"] = "10.0.0.22";
        (await targets.RefusedAsync(Ct))(moved).ShouldBeFalse();
        _lookups.ShouldBe(before);

        _time.Advance(TimeSpan.FromMinutes(1));
        (await targets.RefusedAsync(Ct))(moved).ShouldBeTrue();
        _names.Clear();
        _time.Advance(TimeSpan.FromMinutes(1));
        (await targets.RefusedAsync(Ct))(moved).ShouldBeTrue();
    }

    private ScriptHttpTargets Targets()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = "db.example",
            ["Database:Databases:default:Port"] = "5433",
            ["Database:Databases:default:AdditionalHosts:0"] = "standby.example",
            ["Database:Databases:history:Host"] = "standby.example:6000, /var/run/postgresql",
        }).Build();
        var node = new NodeSettings();
        node.Nats.Url = "nats://10.0.0.8:4223";
        node.Nats.Routes.Add("nats-route://route.example:6222");
        node.Telemetry.Otlp.Endpoint = "http://otlp.example:4317";
        NodeInfo Node(string name, params string[] endpoints) =>
            new(NodeId.New(), name, new HashSet<NodeRole>(), NodeState.Active, "1", [.. endpoints.Select(e => new Uri(e))], "linux", DateTimeOffset.UnixEpoch, new NodeLoad(0, 0, 0, 0, 0, 0));
        return new ScriptHttpTargets(configuration, node, _time, new Members([Node("node-b", "https://0.0.0.0:8443", "nats://127.0.0.1:4222"), Node("unknown", "https://front.example:8443", "https://192.168.7.7:8443")]), (name, _) =>
        {
            Interlocked.Increment(ref _lookups);
            return _names.TryGetValue(name, out var address) ? Task.FromResult(new[] { IPAddress.Parse(address) }) : throw new SocketException((int)SocketError.HostNotFound);
        });
    }

    private sealed class Members(IReadOnlyList<NodeInfo> all) : IClusterMembership
    {
        public event Action<MembershipChange>? Changed
        {
            add { }
            remove { }
        }

        public event Action<bool>? QuorumChanged
        {
            add { }
            remove { }
        }

        public NodeId Self => all[0].Id;

        public bool HasQuorum => true;

        IReadOnlyList<NodeInfo> IClusterMembership.Members => all;
    }
}
