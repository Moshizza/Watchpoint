using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Placement by constraints and load (spec CLU §9).</summary>
public sealed class PlacementTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);
    private static readonly LeaseKey _connection = LeaseKey.Connection(ConnectionId.From(Id(100)));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static NodeId Node(int n) => NodeId.From(Id(n));

    private static NodeInfo Info(int n, NodeState state = NodeState.Active, NodeRole[]? roles = null, NodeLoad? load = null, string runtime = "linux-x64", params Guid[] hosts) =>
        new(Node(n), "n" + n, (roles ?? Enum.GetValues<NodeRole>()).ToHashSet(), state, "1.0.0", [], "linux", default, load ?? NodeLoad.Empty) { Runtime = runtime, Hosts = hosts };

    private static int? Choose(PlacementConstraint constraint, params NodeInfo[] nodes) =>
        PlacementEngine.Instance.ChooseOwner(constraint, new PlacementContext(nodes)) is { } node ? Array.FindIndex(nodes, x => x.Id == node) + 1 : null;

    private static PlacementConstraint Constraint(IReadOnlySet<NodeId>? pinned = null, IReadOnlyList<string>? platforms = null, Guid? host = null, NodeId? avoid = null) =>
        new(_connection, NodeRole.Integration, pinned, platforms, host, avoid);

    [Fact]
    public void CLU_U_061_Only_a_node_with_the_role_takes_the_work_and_a_wish_nobody_meets_does_not_count()
    {
        var front = Info(1, roles: [NodeRole.Front, NodeRole.Pipeline]);
        var windows = Info(2, runtime: "win-x64");
        var linux = Info(3);
        Choose(Constraint(), front, windows, linux).ShouldBe(2);
        Choose(new PlacementConstraint(LeaseKey.Partition(0), NodeRole.Pipeline), front, windows, linux).ShouldBe(1);
        Choose(Constraint(), front).ShouldBeNull();

        Choose(Constraint(platforms: ["linux-x64", "linux-arm64"]), front, windows, linux).ShouldBe(3);
        Choose(Constraint(platforms: ["osx-arm64"]), front, windows, linux).ShouldBe(2, "it runs nowhere: the node that takes it says so");
        Choose(Constraint(platforms: ["linux-x64"]), front, Info(2, runtime: "")).ShouldBe(2, "a node that does not say what it is may be one");
        Choose(Constraint(avoid: Node(2)), front, windows, linux).ShouldBe(3);
        Choose(Constraint(avoid: Node(2)), front, windows).ShouldBe(2);
    }

    [Fact]
    public void CLU_U_062_A_pin_counts_while_its_node_can_do_the_work()
    {
        var pinned = new HashSet<NodeId> { Node(3) };
        Choose(Constraint(pinned), Info(1), Info(2), Info(3, load: new NodeLoad(1, 0, 0, 0, 0, 9_000))).ShouldBe(3, "whatever its load");
        Choose(Constraint(pinned), Info(1), Info(2)).ShouldBe(1, "the node is gone");
        Choose(Constraint(pinned), Info(1), Info(2), Info(3, roles: [NodeRole.Front])).ShouldBe(1);
        Choose(Constraint(pinned, ["linux-x64"]), Info(1), Info(2), Info(3, runtime: "win-x64")).ShouldBe(1, "the package does not run there");

        // The connector of a remote host can only run through the node the host is linked to.
        var host = Id(50);
        Choose(Constraint(host: host), Info(1), Info(2, hosts: host), Info(3)).ShouldBe(2);
        Choose(Constraint(pinned, host: host), Info(1), Info(2, hosts: host), Info(3)).ShouldBe(2);
        Choose(Constraint(pinned, host: host), Info(1), Info(2), Info(3)).ShouldBe(3, "the host is linked nowhere yet");
    }

    [Fact]
    public void CLU_U_063_The_least_loaded_node_is_chosen_the_same_on_every_node()
    {
        var idle = new NodeLoad(0.4, 0, 0, 0, 0, 100);
        var busy = new NodeLoad(0.9, 0, 0, 0, 0, 100);
        var fast = new NodeLoad(0.4, 0, 0, 0, 0, 5_000);
        Choose(Constraint(), Info(1, load: busy), Info(2, load: fast), Info(3, load: idle)).ShouldBe(3);
        Choose(Constraint(), Info(1, load: busy), Info(2, load: fast)).ShouldBe(2);
        Choose(Constraint(), Info(2), Info(1)).ShouldBe(2, "the lowest id among equals, not the first of the list");
        Choose(Constraint(), Info(1, load: new NodeLoad(double.NaN, 0, 0, 0, 0, double.PositiveInfinity)), Info(2, load: idle)).ShouldBe(1, "a value that is none counts as none");

        // The shares: half of the partitions weigh as much as half of the devices.
        var context = new PlacementContext([Info(1), Info(2)]);
        context.Add(Node(1), 0.5);
        context.Add(Node(2), 0.25);
        context.Add(Node(9), 1);
        PlacementEngine.Instance.ChooseOwner(Constraint(), context).ShouldBe(Node(2));
        context.Add(Node(2), 0.5);
        (context.LoadOf(Node(1)), context.LoadOf(Node(2)), context.LoadOf(Node(9))).ShouldBe((0.5, 0.75, 0));
        PlacementEngine.Instance.ChooseOwner(Constraint(), context).ShouldBe(Node(1));
    }

    [Fact]
    public void CLU_U_064_Free_work_is_given_out_by_weight_on_top_of_what_the_nodes_hold()
    {
        var source = new Source();
        var connections = Enumerable.Range(1, 4).Select(n => ConnectionId.From(Id(100 + n))).ToList();
        source.Known[connections[0]] = new ConnectionPlacement(900);
        source.Known[connections[1]] = new ConnectionPlacement(300);
        source.Known[connections[2]] = new ConnectionPlacement(300);
        source.Known[connections[3]] = new ConnectionPlacement(290);
        var placement = new LeasePlacement(PlacementEngine.Instance, source);
        NodeInfo[] nodes = [Info(1), Info(2, NodeState.Joining), Info(3, NodeState.Draining), Info(4, NodeState.Unreachable)];

        var proposed = placement.Propose(nodes, connections, _ => null);
        proposed.Count.ShouldBe(68);
        proposed.Values.Distinct().ShouldBe([Node(1), Node(2)], ignoreOrder: true);
        Enumerable.Range(0, 64).Count(p => proposed[LeaseKey.Partition(p)] == Node(1)).ShouldBe(32);
        var big = proposed[LeaseKey.Connection(connections[0])];
        connections.Skip(1).ShouldAllBe(c => proposed[LeaseKey.Connection(c)] != big, "900 devices against 890");
        placement.Propose(nodes.Reverse(), [.. connections.AsEnumerable().Reverse()], _ => null).ShouldBe(proposed, ignoreOrder: true);

        // Node 1 holds 48 partitions: of the 16 that are free it gets none, and what is held is not proposed.
        proposed = placement.Propose(nodes, [], key => key.TryGetPartition(out var p) && p < 48 ? Node(1) : null);
        proposed.Keys.Select(k => k.TryGetPartition(out var p) ? p : -1).Order().ShouldBe(Enumerable.Range(48, 16));
        proposed.Values.Distinct().ShouldBe([Node(2)]);
        placement.Propose([Info(1, roles: [NodeRole.Front])], connections, _ => null).ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_064_Connections_settle_where_their_package_runs_and_their_host_is_linked()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        ConnectionId heavy = ConnectionId.From(Id(101)), light = ConnectionId.From(Id(102)), remote = ConnectionId.From(Id(103));
        Source Known(params Guid[] linked)
        {
            var source = new Source { LinkedHosts = linked };
            source.Known[heavy] = new ConnectionPlacement(1_000);
            source.Known[light] = new ConnectionPlacement(10);
            source.Known[remote] = new ConnectionPlacement(500, RemoteHost: Id(50));
            return source;
        }

        var a = new TestNode(cluster, clock, source: Known());
        var b = new TestNode(cluster, clock, source: Known(Id(50)));
        foreach (var node in new[] { a, b })
        {
            node.Ownership.DeclareConnections([heavy, light, remote]);
        }

        await TestNodes.RunAsync(clock, [a, b], rounds: 6, _step, Ct);

        b.Ownership.OwnsConnection(remote).ShouldBeTrue("its host is linked to B");
        (a.Ownership.OwnedPartitions.Count, b.Ownership.OwnedPartitions.Count).ShouldBe((32, 32));
        a.Ownership.OwnsConnection(heavy).ShouldNotBe(b.Ownership.OwnsConnection(heavy));
        a.Ownership.OwnsConnection(light).ShouldNotBe(b.Ownership.OwnsConnection(light));
        a.Membership.Members.Single(m => m.Id == b.Id).Hosts.ShouldBe([Id(50)]);
    }

    [Fact]
    public async Task CLU_U_065_The_heartbeat_carries_the_measured_load()
    {
        var clock = new TestClock();
        var node = new TestNode(new TestCluster(), clock);
        var connection = ConnectionId.From(Id(101));
        var source = new Source();
        source.Known[connection] = new ConnectionPlacement(250);
        var pipeline = new Pipeline();
        var cpu = TimeSpan.Zero;
        var asked = 0;
        var reporter = new LoadReporter(node.Renewer, source, () =>
        {
            asked++;
            return pipeline;
        }, clock, () => cpu, processors: 4);

        // Nothing held: the pipeline is not asked, it may not even be there yet.
        clock.Advance(_step);
        (reporter.Read() with { MemoryBytes = 0 }).ShouldBe(NodeLoad.Empty);
        asked.ShouldBe(0);

        (await node.Renewer.AcquireAsync(LeaseKey.Partition(3), Ct)).IsSuccess.ShouldBeTrue();
        (await node.Renewer.AcquireAsync(LeaseKey.Connection(connection), Ct)).IsSuccess.ShouldBeTrue();
        await node.Renewer.RenewAllAsync(Ct);
        pipeline.Value = pipeline.Value with { Observations = 1_000_000, Backlog = 7 };
        reporter.Read();
        NodeLoad load = NodeLoad.Empty;
        for (var i = 0; i < 5; i++)
        {
            // Half of the four processors, 300 observations a second.
            clock.Advance(_step);
            cpu += _step * 2;
            pipeline.Value = pipeline.Value with { Observations = pipeline.Value.Observations + 600 };
            load = reporter.Read();
        }

        (load.Partitions, load.Connections, load.Devices, load.Backlog).ShouldBe((1, 1, 250, 7));
        load.Cpu.ShouldBeInRange(0.05, 0.3, "ten seconds of half a load do not make an average yet");
        load.EventRate.ShouldBeInRange(30, 200, "the million before the first look is no rate");

        var info = new NodeInfo(node.Id, "n", new HashSet<NodeRole> { NodeRole.Front }, NodeState.Active, "1", [], "linux", clock.GetUtcNow(), load) { Runtime = "win-x64", Hosts = [Id(50)] };
        var read = MembershipService.Decode(new Internal.Kv.KvEntry("k", MembershipService.Encode(info), 1, false))!;
        (read.Load, read.Runtime, read.Hosts.Single()).ShouldBe((load, "win-x64", Id(50)));
    }

    private sealed class Source : IPlacementSource
    {
        public Dictionary<ConnectionId, ConnectionPlacement> Known { get; } = [];

        public IReadOnlyList<Guid> LinkedHosts { get; init; } = [];

        public ConnectionPlacement? Find(ConnectionId connection) => Known.GetValueOrDefault(connection);
    }

    private sealed class Pipeline : IPipelineStatistics
    {
        public PipelineStatistics Value { get; set; } = new(0, 0, 0, 0, new Dictionary<string, long>());

        public PipelineStatistics Read() => Value;
    }
}
