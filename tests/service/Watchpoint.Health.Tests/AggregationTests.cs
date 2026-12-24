using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class AggregationTests
{
    private static readonly HealthNode _a = new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), "node-a", ["front"]);
    private static readonly HealthNode _b = new(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), "node-b", ["pipeline"]);
    private static readonly HealthNode _c = new(Guid.Parse("cccccccc-0000-0000-0000-000000000003"), "node-c", ["integrations"]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NodeHealthMonitor Monitor(HealthNode node, IHealthSnapshotChannel channel, params IHealthCollector[] collectors) =>
        new(node, collectors, new ThresholdEvaluator(() => ThresholdSet.Defaults), channel, [], [], NullLogger<NodeHealthMonitor>.Instance);

    [Fact]
    public async Task HLT_U_016_Node_snapshots_are_published_and_aggregated_and_stale_nodes_are_unknown()
    {
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_a, _b, _c]);
        var cpuA = new Collector("cpu", HealthCategories.Node, () => [One($"node.{_a.Id:N}.cpu", HealthMetrics.NodeCpu, 10)]);
        var cpuB = new Collector("cpu", HealthCategories.Node, () => [One($"node.{_b.Id:N}.cpu", HealthMetrics.NodeCpu, 20)]);
        using var a = Monitor(_a, channel, cpuA);
        using var b = Monitor(_b, channel, cpuB);

        (await a.RunOnceAsync(At(0), Ct)).Items.ShouldHaveSingleItem().Id.ShouldBe($"node.{_a.Id:N}.cpu");
        await b.RunOnceAsync(At(0), Ct);

        var snapshot = aggregator.Snapshot(At(5), []);
        snapshot.Nodes.Select(n => (n.Name, n.Status)).ShouldBe([("node-a", HealthStatus.Ok), ("node-b", HealthStatus.Ok), ("node-c", HealthStatus.Unknown)],
            "node-c is a member that never published");
        snapshot.Nodes[2].At.ShouldBeNull();
        snapshot.Items.Select(i => i.Id).ShouldBe([$"node.{_a.Id:N}.cpu", $"node.{_b.Id:N}.cpu"]);
        snapshot.Overall.ShouldBe(HealthStatus.Unknown);

        // node-b stops publishing: 30 s later it is stale, and so are its items.
        await a.RunOnceAsync(At(10), Ct);
        await a.RunOnceAsync(At(31), Ct);
        aggregator.Snapshot(At(30), []).Nodes.Single(n => n.Name == "node-b").Status.ShouldBe(HealthStatus.Ok, "30 s is not yet stale");
        var later = aggregator.Snapshot(At(31), []);
        later.Nodes.Single(n => n.Name == "node-b").Status.ShouldBe(HealthStatus.Unknown);
        later.Nodes.Single(n => n.Name == "node-b").At.ShouldBe(At(0));
        later.Items.Single(i => i.Id == $"node.{_b.Id:N}.cpu").Status.ShouldBe(HealthStatus.Unknown);
        later.Items.Single(i => i.Id == $"node.{_a.Id:N}.cpu").At.ShouldBe(At(31));

        // An older snapshot arriving late does not replace a newer one.
        await channel.PublishAsync(new NodeHealthSnapshot(_a, At(1), []), Ct);
        aggregator.Snapshot(At(32), []).Items.ShouldContain(i => i.Id == $"node.{_a.Id:N}.cpu");

        // A site-wide item measured by two nodes appears once: the fresh measurement over the stale one.
        await channel.PublishAsync(new NodeHealthSnapshot(_b, At(2), [Item("db.latency", HealthStatus.Ok, 2)]), Ct);
        await channel.PublishAsync(new NodeHealthSnapshot(_a, At(40), [Item("db.latency", HealthStatus.Warning, 40)]), Ct);
        aggregator.Snapshot(At(41), []).Items.Where(i => i.Id == "db.latency").ShouldHaveSingleItem().Status
            .ShouldBe(HealthStatus.Warning, "node-a's fresh measurement wins over node-b's stale one");

        aggregator.Forget(_b.Id);
        aggregator.Snapshot(At(32), []).Nodes.Single(n => n.Name == "node-b").At.ShouldBeNull("still a member, but its snapshot was dropped");
    }

    [Fact]
    public async Task HLT_U_016_A_failing_collector_keeps_its_last_items_as_unknown()
    {
        var channel = new LocalHealthSnapshotChannel();
        var fail = false;
        var db = new Collector("Database", HealthCategories.Database, () => fail ? throw new InvalidOperationException("down") : [One("db.latency", HealthMetrics.DbLatencyP95, 5, HealthCategories.Database)]);
        var cpu = new Collector("cpu", HealthCategories.Node, () => [One($"node.{_a.Id:N}.cpu", HealthMetrics.NodeCpu, 10)]);
        using var monitor = Monitor(_a, channel, db, cpu);

        (await monitor.RunOnceAsync(At(0), Ct)).Items.ShouldAllBe(i => i.Status == HealthStatus.Ok);
        fail = true;
        var snapshot = await monitor.RunOnceAsync(At(10), Ct);
        snapshot.Items.Single(i => i.Id == "db.latency").Status.ShouldBe(HealthStatus.Unknown);
        snapshot.Items.Single(i => i.Id == "db.latency").At.ShouldBe(At(10));
        snapshot.Items.Single(i => i.Id == $"node.{_a.Id:N}.cpu").Status.ShouldBe(HealthStatus.Ok, "the other collectors still run");
        monitor.Latest.ShouldBe(snapshot);
    }

    [Fact]
    public async Task HLT_U_053_A_node_is_not_in_error_for_a_remote_host_that_another_node_has()
    {
        const string Host = "host.1";
        var channel = new LocalHealthSnapshotChannel();
        using var aggregator = new ClusterHealthAggregator(channel, () => [_a, _b]);
        ValueTask Publish(HealthNode node, HealthStatus status, double at) => channel.PublishAsync(
            new NodeHealthSnapshot(node, At(at), [Item(Host, status, at)], null, [new RoamingHealthLevel(Host, "state", status, 0, null, null)]), Ct);

        await Publish(_a, HealthStatus.Ok, 0);
        await Publish(_b, HealthStatus.Error, 1);
        var connected = aggregator.Snapshot(At(5), []);
        connected.Nodes.Select(n => n.Status).ShouldBe([HealthStatus.Ok, HealthStatus.Ok]);
        connected.Items.ShouldHaveSingleItem().Status.ShouldBe(HealthStatus.Ok, "the later measurement does not have the session");
        connected.Overall.ShouldBe(HealthStatus.Ok);

        // The node with the session is not heard any more.
        await Publish(_b, HealthStatus.Error, 31);
        aggregator.Snapshot(At(35), []).Items.ShouldHaveSingleItem().Status.ShouldBe(HealthStatus.Error);
    }

    private static HealthItem Item(string id, HealthStatus status, double at) =>
        new(id, HealthCategories.Database, new("health.items.test", new Dictionary<string, object?>()), status, [], null, null, At(at));
}
