using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Text;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>
/// The database's history policy jobs (HLT §5), the same on every node: one item each for retention, compression and the
/// aggregates, with the figures of its worst job. <c>history.jobMissedRuns</c> is how long the job is behind
/// (<see cref="HistoryJobSample.Late"/>) in units of its own schedule.
/// </summary>
internal sealed class HistoryJobsCollector(IHistoryJobsHealthSource? source) : IHealthCollector
{
    public string Name => "HistoryJobs";

    public string Category => HealthCategories.Database;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var sample = await source.SampleAsync(ct).ConfigureAwait(false);
        var readings = new List<HealthReading>(3);
        foreach (var group in Enum.GetValues<HistoryJobGroup>().Where(g => g is not (HistoryJobGroup.Privacy or HistoryJobGroup.Archive)))
        {
            if (Read(group, sample.DatabaseJobs, [.. sample.Jobs.Where(j => j.Group == group)]) is { } reading)
            {
                readings.Add(reading);
            }
        }

        return readings;
    }

    private HealthReading? Read(HistoryJobGroup group, bool? databaseJobs, List<HistoryJobSample> jobs)
    {
        var (id, label) = group switch
        {
            HistoryJobGroup.Retention => ("history.retention", Texts.Item("historyRetention")),
            HistoryJobGroup.Compression => ("history.compression", Texts.Item("historyCompression")),
            _ => ("history.aggregates", Texts.Item("historyAggregates")),
        };

        // Without database jobs the node's passes do the work (their own items); only compression has no substitute.
        if (databaseJobs == false)
        {
            return group == HistoryJobGroup.Compression
                ? new HealthReading(id, Category, label, [], HealthStatus.Ok, Texts.Says("historyNoCompression"), "health.history")
                : null;
        }

        var worst = jobs.OrderByDescending(j => !j.Scheduled).ThenByDescending(j => j.ConsecutiveFailures)
            .ThenByDescending(HistoryMetricsOf.Missed).ThenByDescending(j => j.SinceSuccess).FirstOrDefault();
        var (state, message) = databaseJobs is null ? (HealthStatus.Unknown, Texts.Says("historyJobsUnreadable"))
            : jobs.Count == 0 ? (HealthStatus.Unknown, Texts.Says("historyNoJob"))
            : (HealthStatus.Ok, (Message?)null);
        if (worst is { Scheduled: false })
        {
            (state, message) = (HealthStatus.Warning, Texts.Says("historyJobPaused", ("table", worst.Table)));
        }
        else if (worst is { ConsecutiveFailures: > 0 })
        {
            message = Texts.Says("historyJobFailing", ("table", worst.Table), ("count", worst.ConsecutiveFailures), ("error", worst.Error ?? "?"));
        }

        return new HealthReading(id, Category, label, HistoryMetricsOf.Jobs(jobs, worst), state, message, "health.history");
    }
}

/// <summary>
/// The history passes this node runs itself (HLT §5, HIS §8–§10): all retention and aggregation without TimescaleDB, and the
/// start-up and policy passes with it. Each node runs its own, so the items and their events are the node's.
/// </summary>
internal sealed class HistoryPassCollector(HealthNode node, IHistoryJobsHealthSource? source) : IHealthCollector
{
    public string Name => "HistoryPasses";

    public string Category => HealthCategories.Database;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        IReadOnlyList<HealthReading> readings = source is null ? [] : [.. source.Passes().OrderBy(p => p.Group).Select(Read)];
        return ValueTask.FromResult(readings);
    }

    private HealthReading Read(HistoryJobSample pass)
    {
        var (name, label) = pass.Group switch
        {
            HistoryJobGroup.Retention => ("retention", Texts.Item("historyRetentionNode", ("node", node.Name))),
            HistoryJobGroup.Compression => ("compression", Texts.Item("historyCompressionNode", ("node", node.Name))),
            HistoryJobGroup.Privacy => ("privacy", Texts.Item("historyPrivacyNode", ("node", node.Name))),
            HistoryJobGroup.Archive => ("archive", Texts.Item("historyArchiveNode", ("node", node.Name))),
            _ => ("aggregates", Texts.Item("historyAggregatesNode", ("node", node.Name))),
        };
        if (!pass.Scheduled)
        {
            return new HealthReading(
                $"history.{node.Id:N}.{name}", Category, label, [], HealthStatus.Warning, Texts.Says("historyArchiveNotHere"), "health.history");
        }

        var lateDays = pass.Late is { } late ? (int)late.TotalDays : 0;
        var message = pass is { WaitingDays: > 0 and var waiting } && (pass.ConsecutiveFailures > 0 || lateDays > 0)
            ? pass.ConsecutiveFailures > 0
                ? Texts.Says("historyArchiveFailing", ("days", waiting), ("late", lateDays), ("count", pass.ConsecutiveFailures), ("error", pass.Error ?? "?"))
                : Texts.Says("historyArchiveWaiting", ("days", waiting), ("late", lateDays))
            : pass.ConsecutiveFailures > 0
            ? Texts.Says("historyPassFailing", ("count", pass.ConsecutiveFailures), ("error", pass.Error ?? "?"))
            : null;
        return new HealthReading($"history.{node.Id:N}.{name}", Category, label, HistoryMetricsOf.Jobs([pass], pass), HealthStatus.Ok, message, "health.history");
    }
}

/// <summary>The metrics of a set of history jobs.</summary>
internal static class HistoryMetricsOf
{
    public static decimal Missed(HistoryJobSample job) =>
        job is { Late: { } late, Interval: { Ticks: > 0 } interval } ? Math.Round((decimal)(late / interval), 1) : 0m;

    public static List<MetricReading> Jobs(List<HistoryJobSample> jobs, HistoryJobSample? worst)
    {
        if (jobs.Count == 0)
        {
            return [];
        }

        List<MetricReading> metrics =
        [
            new MetricReading(HistoryJobFailures, jobs.Max(j => j.ConsecutiveFailures), null),
            new MetricReading(HistoryJobMissedRuns, jobs.Max(Missed), null),
        ];
        if (worst?.SinceSuccess is { } since)
        {
            metrics.Add(new MetricReading(HistoryJobHoursSinceSuccess, Math.Round((decimal)since.TotalHours, 1), "h"));
        }

        if (worst?.HistoryBytes is { } bytes)
        {
            metrics.Add(new MetricReading(HistorySize, bytes, "B"));
        }

        return metrics;
    }
}
