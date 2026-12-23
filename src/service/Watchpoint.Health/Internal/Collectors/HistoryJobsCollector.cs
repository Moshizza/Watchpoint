using Watchpoint.Health.Contracts;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>
/// History jobs (HLT §5): one item each for retention, compression and the aggregates, with the figures of its worst job.
/// <c>history.jobMissedRuns</c> is how long the job is behind (<see cref="HistoryJobSample.Late"/>) in units of its own schedule.
/// </summary>
internal sealed class HistoryJobsCollector(IHistoryJobsHealthSource? source) : IHealthCollector
{
    public string Name => "HistoryJobs";

    public string Category => HealthCategories.Database;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var sample = await source.SampleAsync(ct).ConfigureAwait(false);
        var readings = new List<HealthReading>(3);
        foreach (var group in Enum.GetValues<HistoryJobGroup>())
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

        // Nothing measured yet (the node is starting, history runs elsewhere): no item rather than a green one.
        if (jobs.Count == 0 && databaseJobs == false)
        {
            return null;
        }

        var failures = jobs.Count == 0 ? 0 : jobs.Max(j => j.ConsecutiveFailures);
        var missed = jobs.Count == 0 ? 0m : jobs.Max(Missed);
        var worst = jobs.OrderByDescending(j => !j.Scheduled).ThenByDescending(j => j.ConsecutiveFailures).ThenByDescending(Missed).ThenByDescending(j => j.SinceSuccess).FirstOrDefault();
        var (state, message) = (HealthStatus.Ok, (Kernel.Text.Message?)null);
        if (databaseJobs is null)
        {
            (state, message) = (HealthStatus.Unknown, Texts.Says("historyJobsUnreadable"));
        }
        else if (databaseJobs == true && jobs.All(j => j.Table is null))
        {
            (state, message) = (HealthStatus.Unknown, Texts.Says("historyNoJob"));
        }

        if (worst is { Scheduled: false })
        {
            (state, message) = (HealthStatus.Warning, Texts.Says("historyJobPaused", ("table", worst.Table)));
        }
        else if (worst is { ConsecutiveFailures: > 0, Table: { } table })
        {
            message = Texts.Says("historyJobFailing", ("table", table), ("count", worst.ConsecutiveFailures), ("error", worst.Error ?? "?"));
        }
        else if (worst is { ConsecutiveFailures: > 0 })
        {
            message = Texts.Says("historyPassFailing", ("count", worst.ConsecutiveFailures), ("error", worst.Error ?? "?"));
        }
        else if (message is null && group == HistoryJobGroup.Compression && databaseJobs == false)
        {
            message = Texts.Says("historyNoCompression");
        }

        List<MetricReading> metrics = jobs.Count == 0 ? [] :
        [
            new MetricReading(HistoryJobFailures, failures, null),
            new MetricReading(HistoryJobMissedRuns, missed, null),
        ];
        if (worst?.SinceSuccess is { } since)
        {
            metrics.Add(new MetricReading(HistoryJobHoursSinceSuccess, Math.Round((decimal)since.TotalHours, 1), "h"));
        }

        return new HealthReading(id, Category, label, metrics, state, message, "health.history");
    }

    private static decimal Missed(HistoryJobSample job) =>
        job is { Late: { } late, Interval: { Ticks: > 0 } interval } ? Math.Round((decimal)(late / interval), 1) : 0m;
}
