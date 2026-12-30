using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Text;
using static Watchpoint.Health.Internal.Thresholds.HealthMetrics;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>Database (HLT §5): reachability, latency, connections, replication lag, size, longest transaction.</summary>
internal sealed class DatabaseCollector(IDatabaseHealthSource? source) : IHealthCollector
{
    public string Name => "Database";

    public string Category => HealthCategories.Database;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(ct).ConfigureAwait(false);
        if (!s.Reachable)
        {
            return [new("db.reachable", Category, Texts.Item("database"), [], HealthStatus.Error, Texts.Says("databaseUnreachable"), "health.database")];
        }

        var connections = s.ConnectionsMax > 0 ? Math.Round(100m * s.ConnectionsUsed / s.ConnectionsMax, 1) : 0m;
        var readings = new List<HealthReading>
        {
            new("db.reachable", Category, Texts.Item("database"),
            [
                new MetricReading(DbSize, s.SizeBytes, "B"),
                new MetricReading(DbLongestTransaction, Math.Round((decimal)s.LongestTransactionSeconds, 1), "s"),
                .. s is { HistoryBytes: { } history, DiskBytes: > 0 and var disk } ? [new MetricReading(DbHistoryShare, Math.Round(100m * history / disk, 1), "%")] : Array.Empty<MetricReading>(),
            ], HealthStatus.Ok),
            new("db.latency", Category, Texts.Item("databaseLatency"), [new MetricReading(DbLatencyP95, Math.Round((decimal)s.LatencyP95Ms, 1), "ms")]),
            new("db.connections", Category, Texts.Item("databaseConnections"), [new MetricReading(DbConnections, connections, "%")]),
        };
        if (s.ReplicationLagSeconds is { } lag)
        {
            readings.Add(new("db.replication.lag", Category, Texts.Item("databaseReplication"), [new MetricReading(DbReplicationLag, Math.Round((decimal)lag, 1), "s")]));
        }

        return readings;
    }
}

/// <summary>
/// Event log (HLT §5): NATS members, JetStream storage, consumer lag, and the effective retention (HLT-U-031) — the bytes
/// the stream may hold divided by the ingest rate, warned below <c>Log:Retention</c> and an error below twice the state
/// snapshot interval; at the 64 MB floor the item is degraded (readiness reason <c>logRetention</c>).
/// </summary>
internal sealed class EventLogCollector(IEventLogHealthSource? source) : IHealthCollector
{
    public string Name => "EventLog";

    public string Category => HealthCategories.EventLog;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return [];
        }

        var s = await source.SampleAsync(ct).ConfigureAwait(false);

        // Read from memory: it stays also while the log does not answer, until an operator acknowledges it.
        var replaced = source.Replaced.Select(r => new HealthReading($"log.replaced.{r.Stream}", Category, Texts.Item("eventLogReplaced", ("stream", r.Stream)), [],
            HealthStatus.Warning,
            Texts.Says(r.NewestNow is null ? "eventLogReplacedEmpty" : "eventLogReplaced",
                ("stream", r.Stream), ("generation", r.Generation), ("had", r.NewestHad), ("now", r.NewestNow))));
        if (s is null)
        {
            return [NoAnswer("log.cluster", "eventLogCluster"), NoAnswer("log.storage", "eventLogStorage"), NoAnswer("log.retention", "eventLogRetention"), NoAnswer("log.positions", "eventLogPositions"), .. replaced];
        }

        var readings = new List<HealthReading>
        {
            new("log.positions", Category, Texts.Item("eventLogPositions"), [],
                s.SnapshotsOfALostLog ? HealthStatus.Warning : HealthStatus.Ok,
                s.SnapshotsOfALostLog ? Texts.Says("eventLogRecordsLost") : null),
            new("log.cluster", Category, Texts.Item("eventLogCluster"), [new MetricReading(LogMembersUp, s.MembersUp, null)],
                s.MembersUp == 0 ? HealthStatus.Error : s.MembersUp < s.MembersTotal ? HealthStatus.Warning : HealthStatus.Ok,
                s.MembersUp < s.MembersTotal ? Texts.Says("eventLogMembersDown", ("up", s.MembersUp), ("total", s.MembersTotal)) : null),
            s.StorageMaxBytes is > 0 and var max
                ? new("log.storage", Category, Texts.Item("eventLogStorage"), [new MetricReading(LogStorage, Math.Round(100m * s.StorageUsedBytes / max, 1), "%")])
                : NoAnswer("log.storage", "eventLogStorage"),
            EffectiveRetention(s),
        };
        readings.AddRange(s.Consumers.Select(c => new HealthReading($"log.consumer.{c.Consumer}", Category, Texts.Item("eventLogConsumer", ("consumer", c.Consumer)),
            [new MetricReading(LogConsumerLag, c.Lag, "records")])));
        readings.AddRange(replaced);
        return readings;
    }

    private static HealthReading NoAnswer(string id, string label) =>
        new(id, HealthCategories.EventLog, Texts.Item(label), [], HealthStatus.Unknown);

    /// <summary>HLT-U-031: <c>log.effectiveRetention</c> in seconds, with the configuration-dependent thresholds.</summary>
    internal static HealthReading EffectiveRetention(EventLogSample s)
    {
        if (s.IngestBytesPerSecond is not { } rate)
        {
            return NoAnswer("log.retention", "eventLogRetention");
        }

        // No ingest: the stream never fills, the retention is the configured one.
        var seconds = rate > 0 ? Math.Round((decimal)(s.ReservedBytes / rate), 0) : (decimal)s.Retention.TotalSeconds;
        var metric = new MetricReading(LogEffectiveRetention, seconds, "s", Warning: (decimal)s.Retention.TotalSeconds, Error: (decimal)(2 * s.SnapshotInterval.TotalSeconds));
        return new HealthReading("log.retention", HealthCategories.EventLog, Texts.Item("eventLogRetention"), [metric],
            s.AtFloor ? HealthStatus.Warning : null,
            s.AtFloor ? Texts.Says("eventLogAtFloor") : null,
            "health.eventLog.retention");
    }
}

/// <summary>Pipeline (HLT §5): ingest rate, latency, backlog, coalesced and dropped counts, side-effect queues.</summary>
internal sealed class PipelineCollector(HealthNode node, IPipelineHealthSource? source) : IHealthCollector
{
    /// <summary>Records that wait longer than this for the registry are a warning: normally it takes one query.</summary>
    public static readonly TimeSpan AsideTooLong = TimeSpan.FromSeconds(60);

    public string Name => "Pipeline";

    public string Category => HealthCategories.Pipeline;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var s = source.Sample();
        var prefix = $"pipeline.{node.Id:N}";
        IReadOnlyList<HealthReading> readings =
        [
            new($"{prefix}.ingest", Category, Texts.Item("pipelineIngest", ("node", node.Name)),
            [
                new MetricReading(PipelineIngestRate, Math.Round((decimal)s.IngestPerSecond, 1), "/s"),
                new MetricReading(PipelineCoalesced, s.Coalesced, null),
                .. s.QuotaDropped is { } dropped ? [new MetricReading(PipelineQuotaDropped, dropped, null)] : Array.Empty<MetricReading>(),
            ]),
            new($"{prefix}.latency", Category, Texts.Item("pipelineLatency", ("node", node.Name)), [new MetricReading(PipelineLatencyP95, Math.Round((decimal)s.LatencyP95Ms, 1), "ms")]),
            new($"{prefix}.backlog", Category, Texts.Item("pipelineBacklog", ("node", node.Name)), [new MetricReading(PipelineBacklog, s.Backlog, "records")]),
            new($"{prefix}.sideEffects", Category, Texts.Item("pipelineSideEffects", ("node", node.Name)),
                [.. s.SideEffectQueues.OrderBy(q => q.Key, StringComparer.Ordinal).Select(q => new MetricReading($"{PipelineSideEffectQueue}.{q.Key}", q.Value, null))]),
            .. s.Aside is { } aside ? [Aside($"{prefix}.aside", aside, at)] : Array.Empty<HealthReading>(),
        ];
        return ValueTask.FromResult(readings);
    }

    private HealthReading Aside(string key, AsideSample s, DateTimeOffset at)
    {
        var late = s.Since is { } since && at - since > AsideTooLong;
        return new(key, Category, Texts.Item("recordsAside", ("node", node.Name)), [new MetricReading(PipelineAside, s.Waiting, "records")],
            s.ValuesLost ? HealthStatus.Error : late ? HealthStatus.Warning : HealthStatus.Ok,
            s.ValuesLost ? Texts.Says("recordsAsideLost", ("count", s.Waiting)) : late ? Texts.Says("recordsAsideWaiting", ("count", s.Waiting), ("since", s.Since)) : null,
            "health.pipeline.aside", HealthScope.Node);
    }
}

/// <summary>The cluster (HLT §5): two servers without a third to decide, removed nodes that still know the secrets of the site, and pins that do not count.</summary>
internal sealed class ClusterNodesCollector(IClusterHealthSource? source) : IHealthCollector
{
    public string Name => "ClusterNodes";

    public string Category => HealthCategories.Security;

    public HealthScope Scope => HealthScope.Site;

    public async ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source is null || await source.SampleAsync(ct).ConfigureAwait(false) is not { } s)
        {
            return [];
        }

        return
        [
            new("cluster.witness", Category, Texts.Item("clusterWitness"), [], s.Servers == 2 || s.OnlyLog is not null ? HealthStatus.Warning : HealthStatus.Ok,
                s.Servers == 2 ? Texts.Says("clusterNoWitness") : s.OnlyLog is { } node ? Texts.Says("clusterOnlyLog", ("node", node)) : null, "health.cluster.witness"),
            new("cluster.copies", Category, Texts.Item("clusterCopies"), [],
                s.Copies switch { null => HealthStatus.Unknown, <= 1 => HealthStatus.Warning, _ => HealthStatus.Ok }, s.Copies switch { <= 0 => Texts.Says("clusterNoCopy"), 1 => Texts.Says("clusterOneCopy"), _ => null }, "health.cluster.copies"),
            new("cluster.versions", Category, Texts.Item("clusterVersions"), [], s.MixedVersions.Count > 0 ? HealthStatus.Warning : HealthStatus.Ok,
                s.MixedVersions.Count > 0 ? Texts.Says("clusterVersions", ("nodes", string.Join(", ", s.MixedVersions))) : null, "health.cluster.versions"),
            .. s.NotToStop.Select(n => new HealthReading($"cluster.stop.{n.Id:N}", Category, Texts.Item("clusterStop", ("node", n.Name)), [], HealthStatus.Warning,
                NotToStop(n), "health.cluster.stop")),
            .. (s.Standby ?? []).Select(n => new HealthReading($"cluster.standby.{n.Id:N}", Category, Texts.Item("clusterStandby", ("node", n.Name)), [],
                n.Until < at ? HealthStatus.Error : HealthStatus.Warning, Texts.Says(n.Until < at ? "clusterStandbyOver" : "clusterStandby", ("node", n.Name), ("until", n.Until)),
                "health.cluster.standby")),
            .. s.Removed.Select(r => new HealthReading($"cluster.removed.{r.Id:N}", Category, Texts.Item("clusterRemoved", ("node", r.Name)), [],
                HealthStatus.Warning, Texts.Says("clusterRemoved", ("node", r.Name), ("at", r.At)), "health.cluster.removed")),
            .. s.UnmetPins.Select(p => new HealthReading($"cluster.pin.{p.Connection:N}", Category, Texts.Item("clusterPin", ("connection", p.Name)), [],
                HealthStatus.Warning, Texts.Says("clusterPin", ("connection", p.Name), ("node", p.Node)), "health.cluster.pin")),
        ];
    }

    /// <summary>Why a drained node must not be stopped yet, by the reason the API gives (CLU §10).</summary>
    private static Message NotToStop(NotToStopSample node) => node.Reason switch
    {
        "oneServer" => Texts.Says("clusterStopOneServer", ("node", node.Name)),
        "twoServersStops" => Texts.Says("clusterStopTwoServersStops", ("node", node.Name)),
        "twoServersDegraded" => Texts.Says("clusterStopTwoServersDegraded", ("node", node.Name)),
        "noMajority" => Texts.Says("clusterStopNoMajority", ("node", node.Name)),
        "copiesIncomplete" => Texts.Says("clusterStopCopiesIncomplete", ("node", node.Name)),
        _ => Texts.Says("clusterStopUnknown", ("node", node.Name)),
    };
}

/// <summary>
/// Whether the event log takes the records of this node (HLT §5, HST §7.5). From memory and an item of its own: the others ask the log, which may not answer.
/// </summary>
internal sealed class EventLogWritingCollector(HealthNode self, IEventLogHealthSource? source) : IHealthCollector
{
    public string Name => "EventLogWriting";

    public string Category => HealthCategories.EventLog;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source?.Writing is not { } s)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        var (status, message) = s switch
        {
            { Stop: EventLogStop.DiskFull } => (HealthStatus.Error,
                Texts.Says(s.Alone ? "eventLogDiskFull" : "eventLogDiskFullOne", ("since", s.Since), ("free", (s.FreeBytes ?? 0) >> 20), ("count", s.NotRecorded))),
            { Stop: EventLogStop.CannotWrite } => (HealthStatus.Error, Texts.Says("eventLogCannotWrite", ("since", s.Since), ("words", s.Words), ("count", s.NotRecorded))),
            { Stop: EventLogStop.NotTaken } => (HealthStatus.Error, Texts.Says("eventLogNotTaken", ("since", s.Since), ("streams", s.Words), ("count", s.NotRecorded))),
            { Stop: EventLogStop.ForeignServer } => (HealthStatus.Error, Texts.Says("eventLogForeignServer", ("since", s.Since), ("streams", s.Words), ("count", s.NotRecorded))),
            { NotRecorded: > 0 } => (HealthStatus.Warning,
                Texts.Says("eventLogNotRecorded", ("count", s.NotRecorded), ("from", s.NotRecordedFrom), ("to", s.NotRecordedTo))),
            { MarginMissing: true } => (HealthStatus.Warning, Texts.Says("eventLogNoMargin")),
            _ => (HealthStatus.Ok, null),
        };
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(
            [new($"log.disk.{self.Id:N}", Category, Texts.Item("eventLogWriting", ("node", self.Name)), [], status, message, "health.eventLog.writing", HealthScope.Node)]);
    }
}

/// <summary>The event log of the node that founds a cluster (HLT §5): not ready for one, or the log of before still on the disk.</summary>
internal sealed class FirstNodeCollector(HealthNode self, IClusterHealthSource? source) : IHealthCollector
{
    public string Name => "FirstNode";

    public string Category => HealthCategories.EventLog;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct)
    {
        if (source?.FirstNode is not { } s)
        {
            return ValueTask.FromResult<IReadOnlyList<HealthReading>>([]);
        }

        static long Megabytes(long bytes) => (bytes + (1 << 20) - 1) >> 20;
        return ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        [
            new($"cluster.firstNode.{self.Id:N}", Category, Texts.Item("clusterFirstNode", ("node", self.Name)), [], s.NotReady ? HealthStatus.Error : HealthStatus.Ok,
                s is { NeededBytes: { } needed, FreeBytes: { } free } ? Texts.Says("clusterFirstNodeSpace", ("needed", Megabytes(needed)), ("free", Megabytes(free)))
                : s.NotReady ? Texts.Says("clusterFirstNodeFailed")
                : s.OldLogBytes is { } old ? Texts.Says("clusterOldLog", ("size", Megabytes(old))) : null, "health.cluster.firstNode", HealthScope.Node),
        ]);
    }
}

/// <summary>Whether the event log servers have a leader (HLT §5, CLU §4). From memory and an item of its own: the others ask the log, which may not answer.</summary>
internal sealed class LogLeaderCollector(HealthNode self, IClusterHealthSource? source) : IHealthCollector
{
    public string Name => "LogLeader";

    public string Category => HealthCategories.EventLog;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        source?.LogLeader is not { } leader ? []
        : [new($"log.leader.{self.Id:N}", Category, Texts.Item("eventLogLeader", ("node", self.Name)), [], leader.MissingSince is null ? HealthStatus.Ok : HealthStatus.Error,
            leader.MissingSince is { } since ? Texts.Says("eventLogNoLeader", ("since", since)) : null, "health.eventLog.leader", HealthScope.Node)]);
}

/// <summary>A node that somebody drained (HLT §5): it says so, and it is an error when no other node does the work.</summary>
internal sealed class DrainedNodeCollector(HealthNode self, IClusterHealthSource? source) : IHealthCollector
{
    public string Name => "DrainedNode";

    public string Category => HealthCategories.Pipeline;

    public ValueTask<IReadOnlyList<HealthReading>> CollectAsync(DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<HealthReading>>(
        source is not { IsDrained: true } ? []
        : [new($"cluster.drained.{self.Id:N}", Category, Texts.Item("clusterDrained", ("node", self.Name)), [], source.IsDrainedAlone ? HealthStatus.Error : HealthStatus.Ok,
            Texts.Says(source.IsDrainedAlone ? "clusterDrainedAlone" : "clusterDrained", ("node", self.Name)), "health.cluster.drained", HealthScope.Node)]);
}
