namespace Watchpoint.Health.Internal.Thresholds;

/// <summary>The metric keys of the collectors (spec HLT §5); each key is also the key of its threshold rule.</summary>
internal static class HealthMetrics
{
    public const string NodeCpu = "node.cpu";
    public const string NodeMemory = "node.memory";
    public const string NodeMemoryBytes = "node.memoryBytes";
    public const string NodeGcPauseP99 = "node.gcPauseP99";
    public const string NodeThreadPoolQueue = "node.threadPoolQueue";
    public const string NodeDiskFree = "node.diskFree";
    public const string NodeDiskFreeGb = "node.diskFreeGb";
    public const string NodeHandles = "node.handles";
    public const string NodeDevices = "node.devices";
    public const string NodeConnections = "node.connections";
    public const string NodePartitions = "node.partitions";
    public const string NodeWebSessions = "node.webSessions";
    public const string ClockOffset = "clock.offset";
    public const string DbLatencyP95 = "db.latencyP95";
    public const string DbConnections = "db.connections";
    public const string DbReplicationLag = "db.replicationLag";
    public const string DbSize = "db.sizeBytes";
    public const string DbLongestTransaction = "db.longestTransaction";
    public const string DbHistoryShare = "db.historyShare";
    public const string HistoryJobFailures = "history.jobFailures";
    public const string HistoryJobMissedRuns = "history.jobMissedRuns";
    public const string HistoryJobHoursSinceSuccess = "history.jobHoursSinceSuccess";
    public const string HistorySize = "history.sizeBytes";
    public const string LogStorage = "log.storage";
    public const string LogMembersUp = "log.membersUp";
    public const string LogConsumerLag = "log.consumerLag";
    public const string LogEffectiveRetention = "log.effectiveRetention";
    public const string PipelineIngestRate = "pipeline.ingestRate";
    public const string PipelineLatencyP95 = "pipeline.latencyP95";
    public const string PipelineAside = "pipeline.aside";
    public const string PipelineBacklog = "pipeline.backlog";
    public const string PipelineCoalesced = "pipeline.coalesced";
    public const string PipelineQuotaDropped = "pipeline.quotaDropped";
    public const string PipelineSideEffectQueue = "pipeline.sideEffectQueue";
    public const string HostRestarts = "integrations.hostRestarts";
    public const string VideoStreams = "video.streams";
    public const string VideoWebRtcFailures = "video.webRtcFailuresPerHour";
    public const string VideoCpu = "video.cpu";
    public const string VideoForcedRestarts = "video.forcedRestarts";
    public const string ScriptsSuspended = "scripts.suspended";
    public const string ScriptsLimitBreaches = "scripts.limitBreachesPerHour";
    public const string FilesUsageBytes = "files.usageBytes";
    public const string FilesQuota = "files.quota";
    public const string FilesIntegrityIssues = "files.integrityIssues";
    public const string FilesReplicationBacklog = "files.replicationBacklog";
    public const string CertificateDaysLeft = "security.certificateDaysLeft";
    public const string FailedSignIns = "security.failedSignInsPerHour";
    public const string LicenceUsage = "licence.usage";
    public const string BackupAge = "backups.ageHours";
    public const string BackupSizeBytes = "backups.sizeBytes";
}
