using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.History;
using Watchpoint.Health.Internal.Thresholds;
using Xunit;

namespace Watchpoint.Health.Tests;

public sealed class CapacityTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
    private static readonly HealthNode _pipeline = new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), "node-p", ["pipeline", "history"]);
    private static readonly HealthNode _integration = new(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), "node-i", ["integration"]);
    private static readonly HealthNode _front = new(Guid.Parse("cccccccc-0000-0000-0000-000000000003"), "node-f", ["front"]);
    private static readonly HealthNode[] _nodes = [_pipeline, _integration, _front];

    /// <summary>One row per five minutes over the last seven days, valued by the bucket.</summary>
    private static IEnumerable<MetricAggregate> Week(HealthNode node, string item, string metric, Func<DateTimeOffset, decimal> value)
    {
        for (var bucket = _now - CapacityAdvisor.Window; bucket < _now; bucket += HealthHistory.Bucket)
        {
            var v = value(bucket);
            yield return new MetricAggregate(node.Id, item, metric, bucket, v, v, v, 30);
        }
    }

    private static bool BusinessHours(DateTimeOffset t) => t.Hour is >= 8 and < 18;

    private static IReadOnlyList<Recommendation> Evaluate(params IEnumerable<MetricAggregate>[] series) =>
        CapacityAdvisor.Evaluate([.. series.SelectMany(s => s)], _nodes, CapacityTable.Default, _now);

    [Fact]
    public void HLT_U_018_Pipeline_latency_in_busy_hours_with_high_cpu_recommends_a_pipeline_node()
    {
        var ingest = Week(_pipeline, "pipeline.p.ingest", HealthMetrics.PipelineIngestRate, t => BusinessHours(t) ? 4000 : 300);

        // Slow in two of ten busy hours every day (20 %), CPU 80 % in busy hours.
        var slow = Week(_pipeline, "pipeline.p.latency", HealthMetrics.PipelineLatencyP95, t => t.Hour is 9 or 10 ? 450 : 120);
        var busyCpu = Week(_pipeline, "node.p.cpu", HealthMetrics.NodeCpu, t => BusinessHours(t) ? 80 : 20);
        var r = Evaluate(ingest, slow, busyCpu).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.AddPipelineNode);
        r.Severity.ShouldBe(HealthStatus.Warning);
        r.Evidence.Select(e => (e.Name, e.Value)).ShouldBe([("pipeline.slowBusyHours", 20m), (HealthMetrics.NodeCpu, 80m)]);
        r.Action.Key.ShouldBe("health.recommendations.pipeline.addNode");
        r.HelpKey.ShouldBe("health.capacity.pipeline.addNode");

        Evaluate(ingest, slow, Week(_pipeline, "node.p.cpu", HealthMetrics.NodeCpu, _ => 50)).ShouldBeEmpty("latency without CPU pressure");
        Evaluate(ingest, Week(_pipeline, "pipeline.p.latency", HealthMetrics.PipelineLatencyP95, t => t.Hour == 9 ? 450 : 120), busyCpu)
            .ShouldBeEmpty("one slow busy hour in ten is not more than 10 %");
        Evaluate(Week(_integration, "pipeline.i.ingest", HealthMetrics.PipelineIngestRate, _ => 4000), slow, busyCpu).ShouldBeEmpty("only pipeline nodes count");
    }

    [Fact]
    public void HLT_U_019_Devices_per_integration_node_above_80_percent_of_capacity()
    {
        var r = Evaluate(Week(_integration, "node.i.load", HealthMetrics.NodeDevices, t => t < _now.AddHours(-2) ? 15_000 : 21_000)).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.AddIntegrationNode);
        r.Evidence.Select(e => (e.Name, e.Value)).ShouldBe([(HealthMetrics.NodeDevices, 21_000m), ("node.capacityShare", 84m)], "the latest value counts");
        Evaluate(Week(_integration, "node.i.load", HealthMetrics.NodeDevices, _ => 26_000)).Single().Severity.ShouldBe(HealthStatus.Error, "above capacity");
        Evaluate(Week(_integration, "node.i.load", HealthMetrics.NodeDevices, _ => 19_000)).ShouldBeEmpty("76 %");
        Evaluate(Week(_front, "node.f.load", HealthMetrics.NodeDevices, _ => 24_000)).ShouldBeEmpty("a front node's devices do not count");
    }

    [Fact]
    public void HLT_U_020_Rising_database_latency_with_large_history_tables_recommends_a_dedicated_server()
    {
        decimal Rising(DateTimeOffset t) => 20 + (decimal)(t - (_now - CapacityAdvisor.Window)).TotalDays * 5; // 20 → 55 ms over the week
        var share = Week(_pipeline, "db.reachable", HealthMetrics.DbHistoryShare, _ => 75);
        var r = Evaluate(share, Week(_pipeline, "db.latency", HealthMetrics.DbLatencyP95, Rising)).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.DedicatedHistoryServer);
        r.Evidence[0].ShouldBe(new HealthMetric(HealthMetrics.DbHistoryShare, 75, "%", 70, null));

        Evaluate(share, Week(_pipeline, "db.latency", HealthMetrics.DbLatencyP95, _ => 40)).ShouldBeEmpty("flat latency");
        Evaluate(Week(_pipeline, "db.reachable", HealthMetrics.DbHistoryShare, _ => 50), Week(_pipeline, "db.latency", HealthMetrics.DbLatencyP95, Rising))
            .ShouldBeEmpty("history tables at 50 % of the disk");
    }

    [Fact]
    public void HLT_U_021_Client_sessions_near_front_node_capacity()
    {
        var r = Evaluate(Week(_front, "node.f.load", HealthMetrics.NodeWebSessions, t => BusinessHours(t) ? 42 : 3)).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.AddFrontNode);
        r.Evidence.Select(e => (e.Name, e.Value)).ShouldBe([(HealthMetrics.NodeWebSessions, 42m), ("node.capacityShare", 84m)]);
        Evaluate(Week(_front, "node.f.load", HealthMetrics.NodeWebSessions, t => t < _now.AddDays(-2) && BusinessHours(t) ? 48 : 20))
            .ShouldBeEmpty("the peak of the last day counts, not older peaks");
    }

    [Fact]
    public void HLT_U_022_Media_gateway_cpu_above_70_percent()
    {
        var gateway = Guid.NewGuid();
        var r = Evaluate(Week(_pipeline, $"gateway.{gateway:N}", HealthMetrics.VideoCpu, _ => 76)).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.VideoSubStreams);
        r.Action.Args["item"].ShouldBe($"gateway.{gateway:N}");
        Evaluate(Week(_pipeline, $"gateway.{gateway:N}", HealthMetrics.VideoCpu, t => BusinessHours(t) ? 90 : 40)).ShouldBeEmpty("a daily average of 60 %");
    }

    [Fact]
    public void HLT_U_023_Disk_free_trend_reaching_10_percent_within_30_days()
    {
        decimal Falling(DateTimeOffset t, decimal perDay, decimal today) => today + (decimal)(_now - t).TotalDays * perDay;

        // 30 % free today, losing 1 %/day: 10 % in 20 days.
        var r = Evaluate(Week(_pipeline, "node.p.disk./data", HealthMetrics.NodeDiskFree, t => Falling(t, 1, 30))).ShouldHaveSingleItem();
        r.Rule.ShouldBe(CapacityRules.ExtendStorage);
        r.Severity.ShouldBe(HealthStatus.Warning);
        r.Evidence[1].Name.ShouldBe("node.diskDaysToTenPercent");
        r.Evidence[1].Value.ShouldBe(20m, 0.2m);

        Evaluate(Week(_pipeline, "node.p.disk./data", HealthMetrics.NodeDiskFree, t => Falling(t, 1, 14))).Single().Severity.ShouldBe(HealthStatus.Error, "10 % in 4 days");
        Evaluate(Week(_pipeline, "node.p.disk./data", HealthMetrics.NodeDiskFree, t => Falling(t, 0.5m, 40))).ShouldBeEmpty("10 % in 60 days");
        Evaluate(Week(_pipeline, "node.p.disk./data", HealthMetrics.NodeDiskFree, _ => 50)).ShouldBeEmpty("stable");
        Evaluate(Week(_pipeline, "node.p.disk./data", HealthMetrics.NodeDiskFree, _ => 8)).Single().Severity.ShouldBe(HealthStatus.Error, "already below 10 %");
    }
}
