using Watchpoint.Health.Contracts;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Thresholds;

/// <summary>The default thresholds of spec HLT §5 (sustained two minutes unless noted).</summary>
internal static class DefaultThresholds
{
    private static readonly TimeSpan _sustain = ThresholdRule.DefaultSustain;

    /// <summary>The default rules by metric. Rules without values (e.g. <c>log.effectiveRetention</c>) take the thresholds the reading carries.</summary>
    public static IReadOnlyDictionary<string, ThresholdRule> Rules { get; } = new ThresholdRule[]
    {
        new(NodeCpu, ThresholdDirection.Above, 80, 95, _sustain),
        new(NodeMemory, ThresholdDirection.Above, 80, 90, _sustain),

        // Disk free: immediate, and either measure breaching is enough (15/5 % or 20/5 GB).
        new(NodeDiskFree, ThresholdDirection.Below, 15, 5, TimeSpan.Zero),
        new(NodeDiskFreeGb, ThresholdDirection.Below, 20, 5, TimeSpan.Zero),
        new(ClockOffset, ThresholdDirection.Above, 1, 2, _sustain),
        new(DbLatencyP95, ThresholdDirection.Above, 50, 200, _sustain),
        new(DbConnections, ThresholdDirection.Above, 80, 95, _sustain),
        new(DbReplicationLag, ThresholdDirection.Above, 5, 30, _sustain),
        // A single failure (a busy table, a restart) is nothing; a run is missed only in units of the job's own schedule.
        new(HistoryJobFailures, ThresholdDirection.Above, 3, 20, _sustain),
        new(HistoryJobMissedRuns, ThresholdDirection.Above, 2, 4, _sustain),
        new(LogStorage, ThresholdDirection.Above, 80, 90, _sustain),
        new(LogConsumerLag, ThresholdDirection.Above, 10_000, 100_000, _sustain),

        // Warning below Log:Retention, error below 2 × State:SnapshotInterval: values from the reading (HLT-U-031).
        new(LogEffectiveRetention, ThresholdDirection.Below, null, null, TimeSpan.Zero),
        new(PipelineLatencyP95, ThresholdDirection.Above, 300, 1000, _sustain),
        new(PipelineBacklog, ThresholdDirection.Above, 5_000, 50_000, _sustain),
        new(ScriptsSuspended, ThresholdDirection.Above, 1, null, TimeSpan.Zero),
        new(FilesQuota, ThresholdDirection.Above, 80, 95, _sustain),
        new(FilesIntegrityIssues, ThresholdDirection.Above, null, 1, TimeSpan.Zero),
        new(CertificateDaysLeft, ThresholdDirection.Below, 30, 7, TimeSpan.Zero),
        new(BackupAge, ThresholdDirection.Above, 26, 72, TimeSpan.Zero),
    }.ToDictionary(r => r.Metric, StringComparer.Ordinal);

    /// <summary>The unit of the thresholds of each metric that has one, as its collector reads it; the others count.</summary>
    public static IReadOnlyDictionary<string, string> Units { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [NodeCpu] = "%",
        [NodeMemory] = "%",
        [NodeDiskFree] = "%",
        [NodeDiskFreeGb] = "GB",
        [ClockOffset] = "s",
        [DbLatencyP95] = "ms",
        [DbConnections] = "%",
        [DbReplicationLag] = "s",
        [LogStorage] = "%",
        [LogConsumerLag] = "records",
        [LogEffectiveRetention] = "s",
        [PipelineLatencyP95] = "ms",
        [PipelineBacklog] = "records",
        [FilesQuota] = "%",
        [CertificateDaysLeft] = "days",
        [BackupAge] = "h",
    };
}
