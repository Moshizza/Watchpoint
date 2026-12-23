using Microsoft.Extensions.Logging;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.Collectors;
using Watchpoint.Health.Internal.History;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Capacity;

/// <summary>
/// The measured capacity of one node (performance-and-capacity §2 targets until the load-test capacity sheet of the release
/// replaces them).
/// </summary>
/// <param name="DevicesPerIntegrationNode">Devices one integration node supervises.</param>
/// <param name="SessionsPerFrontNode">Client sessions one front node serves.</param>
internal sealed record CapacityTable(int DevicesPerIntegrationNode, int SessionsPerFrontNode)
{
    public static CapacityTable Default { get; } = new(25_000, 50);
}

/// <summary>The keys of the advisor rules (spec HLT §7).</summary>
internal static class CapacityRules
{
    public const string AddPipelineNode = "pipeline.addNode";
    public const string AddIntegrationNode = "integrations.addNode";
    public const string DedicatedHistoryServer = "history.dedicatedServer";
    public const string AddFrontNode = "front.addNode";
    public const string VideoSubStreams = "video.subStreams";
    public const string ExtendStorage = "storage.extend";
}

/// <summary>
/// The capacity advisor (spec HLT §7, HLT-U-018…023): rules over seven days of five-minute history, evaluated hourly.
/// </summary>
internal sealed class CapacityAdvisor(IHealthHistoryStore store, Func<IReadOnlyList<HealthNode>> members, CapacityTable table, ILogger<CapacityAdvisor> logger)
{
    /// <summary>The history the rules read.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>How often the rules run.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private static readonly string[] _metrics =
        [PipelineIngestRate, PipelineLatencyP95, NodeCpu, NodeDevices, NodeWebSessions, DbHistoryShare, DbLatencyP95, VideoCpu, NodeDiskFree];

    private IReadOnlyList<Recommendation> _current = [];

    /// <summary>Gets the recommendations of the last evaluation.</summary>
    public IReadOnlyList<Recommendation> Current => Volatile.Read(ref _current);

    /// <summary>Reads the history and evaluates the rules.</summary>
    /// <param name="at">Now.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The recommendations.</returns>
    public async Task<IReadOnlyList<Recommendation>> EvaluateAsync(DateTimeOffset at, CancellationToken ct)
    {
        var rows = await store.ReadMetricsAsync(_metrics, at - Window, at, ct).ConfigureAwait(false);
        var previous = Current.Select(r => r.Rule).ToHashSet(StringComparer.Ordinal);
        var result = Evaluate(rows, members(), table, at);
        foreach (var r in result.Where(r => !previous.Contains(r.Rule)))
        {
            HealthLog.Recommended(logger, r.Rule);
        }

        Volatile.Write(ref _current, result);
        return result;
    }

    /// <summary>Evaluates every rule over the rows.</summary>
    /// <param name="rows">The history of the advisor metrics.</param>
    /// <param name="nodes">The cluster members with their roles.</param>
    /// <param name="table">The measured capacities.</param>
    /// <param name="at">Now.</param>
    /// <returns>The recommendations, in rule order.</returns>
    internal static IReadOnlyList<Recommendation> Evaluate(IReadOnlyList<MetricAggregate> rows, IReadOnlyList<HealthNode> nodes, CapacityTable table, DateTimeOffset at)
    {
        var byMetric = rows.ToLookup(r => r.Metric, StringComparer.Ordinal);
        return
        [
            .. PipelineNodes(byMetric, Role(nodes, "pipeline"), at),
            .. IntegrationNodes(byMetric, Role(nodes, "integration"), table, at),
            .. HistoryServer(byMetric, at),
            .. FrontNodes(byMetric, Role(nodes, "front"), table, at),
            .. VideoGateways(byMetric, at),
            .. Storage(byMetric, at),
        ];
    }

    /// <summary>HLT-U-018: pipeline p95 above 200 ms for more than 10 % of busy hours, with CPU above 70 % on that pipeline node.</summary>
    private static IEnumerable<Recommendation> PipelineNodes(ILookup<string, MetricAggregate> m, HashSet<Guid> pipeline, DateTimeOffset at)
    {
        foreach (var node in pipeline.Order())
        {
            var ingest = Hourly(m[PipelineIngestRate].Where(r => r.NodeId == node));
            var peak = ingest.Values.DefaultIfEmpty(0).Max();
            if (peak <= 0)
            {
                continue;
            }

            // A busy hour carries at least half of the week's peak hourly ingest.
            var busy = ingest.Where(p => p.Value >= peak / 2).Select(p => p.Key).ToHashSet();
            var latency = Hourly(m[PipelineLatencyP95].Where(r => r.NodeId == node));
            var cpu = Hourly(m[NodeCpu].Where(r => r.NodeId == node));
            var slow = busy.Count(h => latency.GetValueOrDefault(h) > 200);
            var busyCpu = busy.Where(cpu.ContainsKey).Select(h => cpu[h]).DefaultIfEmpty(0).Average();
            var slowShare = Math.Round(100m * slow / busy.Count, 1);
            if (slowShare > 10 && busyCpu > 70)
            {
                yield return Make(CapacityRules.AddPipelineNode, HealthStatus.Warning, at,
                    [Evidence("pipeline.slowBusyHours", slowShare, "%", 10), Evidence(NodeCpu, Math.Round(busyCpu, 1), "%", 70)], ("node", node));
                yield break;
            }
        }
    }

    /// <summary>HLT-U-019: devices per integration node above 80 % of its measured capacity.</summary>
    private static IEnumerable<Recommendation> IntegrationNodes(ILookup<string, MetricAggregate> m, HashSet<Guid> integration, CapacityTable table, DateTimeOffset at)
    {
        var latest = Latest(m[NodeDevices].Where(r => integration.Contains(r.NodeId)), at);
        if (latest.Count == 0)
        {
            return [];
        }

        var (node, devices) = latest.MaxBy(p => p.Value);
        var share = Math.Round(100m * devices / table.DevicesPerIntegrationNode, 1);
        return share > 80
            ? [Make(CapacityRules.AddIntegrationNode, share >= 100 ? HealthStatus.Error : HealthStatus.Warning, at,
                [Evidence(NodeDevices, devices, null, table.DevicesPerIntegrationNode), Evidence("node.capacityShare", share, "%", 80)], ("node", node))]
            : [];
    }

    /// <summary>HLT-U-020: database latency rising over the week and the history tables above 70 % of the disk.</summary>
    private static IEnumerable<Recommendation> HistoryServer(ILookup<string, MetricAggregate> m, DateTimeOffset at)
    {
        var share = Latest(m[DbHistoryShare], at).Values.DefaultIfEmpty(0).Max();
        var daily = Daily(m[DbLatencyP95]);
        if (share <= 70 || daily.Count < 3)
        {
            return [];
        }

        var first = daily.First().Value;
        var last = daily.Last().Value;
        var rising = Slope(daily.Select(p => ((double)p.Key.ToUnixTimeSeconds() / 86_400, (double)p.Value)).ToList()) > 0 && last >= first * 1.2m;
        return rising
            ? [Make(CapacityRules.DedicatedHistoryServer, HealthStatus.Warning, at,
                [Evidence(DbHistoryShare, share, "%", 70), Evidence("db.latencyFirstDay", Math.Round(first, 1), "ms", null), Evidence("db.latencyLastDay", Math.Round(last, 1), "ms", null)])]
            : [];
    }

    /// <summary>HLT-U-021: client sessions of a front node near (80 %) its capacity over the last day.</summary>
    private static IEnumerable<Recommendation> FrontNodes(ILookup<string, MetricAggregate> m, HashSet<Guid> front, CapacityTable table, DateTimeOffset at)
    {
        var peaks = m[NodeWebSessions].Where(r => front.Contains(r.NodeId) && r.Bucket >= at.AddDays(-1)).GroupBy(r => r.NodeId)
            .Select(g => (Node: g.Key, Peak: g.Max(r => r.Max))).ToList();
        if (peaks.Count == 0)
        {
            return [];
        }

        var (node, peak) = peaks.MaxBy(p => p.Peak);
        var share = Math.Round(100m * peak / table.SessionsPerFrontNode, 1);
        return share >= 80
            ? [Make(CapacityRules.AddFrontNode, share >= 100 ? HealthStatus.Error : HealthStatus.Warning, at,
                [Evidence(NodeWebSessions, peak, null, table.SessionsPerFrontNode), Evidence("node.capacityShare", share, "%", 80)], ("node", node))]
            : [];
    }

    /// <summary>HLT-U-022: a media gateway above 70 % CPU on average over the last day.</summary>
    private static IEnumerable<Recommendation> VideoGateways(ILookup<string, MetricAggregate> m, DateTimeOffset at)
    {
        var busiest = m[VideoCpu].Where(r => r.Bucket >= at.AddDays(-1)).GroupBy(r => r.ItemId, StringComparer.Ordinal)
            .Select(g => (Item: g.Key, Cpu: g.Average(r => r.Avg))).OrderByDescending(g => g.Cpu).FirstOrDefault();
        return busiest.Item is not null && busiest.Cpu > 70
            ? [Make(CapacityRules.VideoSubStreams, HealthStatus.Warning, at, [Evidence(VideoCpu, Math.Round(busiest.Cpu, 1), "%", 70)], ("item", busiest.Item))]
            : [];
    }

    /// <summary>HLT-U-023: the disk free trend of a volume reaches 10 % within 30 days (an error within 7 days).</summary>
    private static IEnumerable<Recommendation> Storage(ILookup<string, MetricAggregate> m, DateTimeOffset at)
    {
        foreach (var volume in m[NodeDiskFree].GroupBy(r => r.ItemId, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var points = volume.Select(r => ((r.Bucket - at).TotalDays, (double)r.Avg)).ToList();
            if (points.Count < 2 || points.Max(p => p.TotalDays) - points.Min(p => p.TotalDays) < 1)
            {
                continue; // less than a day of history: no trend yet
            }

            var slope = Slope(points);
            var now = Intercept(points, slope);
            if (slope >= 0 && now > 10)
            {
                continue;
            }

            var days = now <= 10 ? 0 : (now - 10) / -slope;
            if (days <= 30)
            {
                yield return Make(CapacityRules.ExtendStorage, days <= 7 ? HealthStatus.Error : HealthStatus.Warning, at,
                    [Evidence(NodeDiskFree, Math.Round((decimal)now, 1), "%", 10), Evidence("node.diskDaysToTenPercent", Math.Round((decimal)days, 1), "days", 30)],
                    ("item", volume.Key));
            }
        }
    }

    private static HashSet<Guid> Role(IReadOnlyList<HealthNode> nodes, string role) =>
        [.. nodes.Where(n => n.Roles.Contains(role, StringComparer.OrdinalIgnoreCase)).Select(n => n.Id)];

    private static Dictionary<DateTimeOffset, decimal> Hourly(IEnumerable<MetricAggregate> rows) =>
        rows.GroupBy(r => new DateTimeOffset(r.Bucket.UtcTicks - (r.Bucket.UtcTicks % TimeSpan.TicksPerHour), TimeSpan.Zero)).ToDictionary(g => g.Key, g => g.Average(r => r.Avg));

    private static SortedDictionary<DateTimeOffset, decimal> Daily(IEnumerable<MetricAggregate> rows) =>
        new(rows.GroupBy(r => new DateTimeOffset(r.Bucket.UtcDateTime.Date, TimeSpan.Zero)).ToDictionary(g => g.Key, g => g.Average(r => r.Avg)));

    /// <summary>The latest value (bucket average) of each node over the last day.</summary>
    private static Dictionary<Guid, decimal> Latest(IEnumerable<MetricAggregate> rows, DateTimeOffset at) =>
        rows.Where(r => r.Bucket >= at.AddDays(-1)).GroupBy(r => r.NodeId).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Bucket)!.Avg);

    /// <summary>The least-squares slope of y over x.</summary>
    private static double Slope(IReadOnlyList<(double X, double Y)> points)
    {
        var mx = points.Average(p => p.X);
        var my = points.Average(p => p.Y);
        var den = points.Sum(p => (p.X - mx) * (p.X - mx));
        return den == 0 ? 0 : points.Sum(p => (p.X - mx) * (p.Y - my)) / den;
    }

    /// <summary>The least-squares value at x = 0 (now, for points measured in days relative to now).</summary>
    private static double Intercept(IReadOnlyList<(double X, double Y)> points, double slope) => points.Average(p => p.Y) - (slope * points.Average(p => p.X));

    private static HealthMetric Evidence(string name, decimal value, string? unit, decimal? limit) => new(name, value, unit, limit, null);

    private static Recommendation Make(string rule, HealthStatus severity, DateTimeOffset at, IReadOnlyList<HealthMetric> evidence, params (string Name, object? Value)[] args) =>
        new(rule, severity, Texts.Recommend(rule, args), evidence, $"health.capacity.{rule}", at);
}
