namespace Watchpoint.Health.Contracts;

// The sources the collectors read (spec HLT §5). Each module that owns an area implements its source; when none is
// registered the collector reports nothing and the category is absent from the snapshot.

/// <summary>A data volume of the node.</summary>
/// <param name="Path">The mount point or data directory.</param>
/// <param name="FreeBytes">Free bytes.</param>
/// <param name="TotalBytes">Total bytes.</param>
public sealed record VolumeSample(string Path, long FreeBytes, long TotalBytes);

/// <summary>The resources of this node's process.</summary>
/// <param name="CpuPercent">CPU usage of the process, 0–100 over all cores.</param>
/// <param name="WorkingSetBytes">Working set.</param>
/// <param name="MemoryLimitBytes">The memory limit (container limit or physical memory).</param>
/// <param name="GcPauseP99Ms">The 99th percentile GC pause over the last interval, in milliseconds.</param>
/// <param name="ThreadPoolQueue">Work items queued on the thread pool.</param>
/// <param name="Volumes">The data volumes.</param>
/// <param name="Handles">Open handles, or null where the platform does not report them.</param>
public sealed record NodeResourceSample(double CpuPercent, long WorkingSetBytes, long MemoryLimitBytes, double GcPauseP99Ms, long ThreadPoolQueue,
    IReadOnlyList<VolumeSample> Volumes, int? Handles);

/// <summary>The work this node carries (cluster ownership and sessions), for the capacity advisor.</summary>
/// <param name="Devices">Devices of the connections it owns.</param>
/// <param name="Connections">Connections it owns.</param>
/// <param name="Partitions">Pipeline partitions it owns.</param>
/// <param name="WebSessions">Client sessions connected to it, each once.</param>
public sealed record NodeLoadSample(int Devices, int Connections, int Partitions, int WebSessions);

/// <summary>Reads the work this node carries.</summary>
public interface INodeLoadSource
{
    /// <summary>Samples now.</summary>
    /// <returns>The sample.</returns>
    NodeLoadSample Sample();
}

/// <summary>Reads this node's resources.</summary>
public interface INodeResourceSource
{
    /// <summary>Samples now.</summary>
    /// <returns>The sample.</returns>
    NodeResourceSample Sample();
}

/// <summary>The clock offset of this node against a peer.</summary>
/// <param name="Peer">The peer name (cluster node or <c>GET /api/v1/time</c> peer).</param>
/// <param name="OffsetSeconds">The offset in seconds, signed.</param>
public sealed record ClockOffsetSample(string Peer, double OffsetSeconds);

/// <summary>Measures this node's clock against its peers.</summary>
public interface IClockOffsetSource
{
    /// <summary>Gets the offsets known now; empty on a single node without time peers.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The offsets.</returns>
    ValueTask<IReadOnlyList<ClockOffsetSample>> OffsetsAsync(CancellationToken ct);
}

/// <summary>How the system clock of this node stands to the time it should say.</summary>
/// <param name="Clock">What it says.</param>
/// <param name="Expected">What was expected; the same when nothing is wrong.</param>
public sealed record SystemClockSample(DateTimeOffset Clock, DateTimeOffset Expected);

/// <summary>Says whether the system clock of this node was changed, or is behind (LIC §7.6).</summary>
public interface ISystemClockSource
{
    /// <summary>Samples now.</summary>
    /// <returns>The sample, or null when the clock is as expected.</returns>
    SystemClockSample? Sample();
}

/// <summary>Two counts of the licensed device units that do not agree.</summary>
/// <param name="Here">What this node counts.</param>
/// <param name="Stored">What the database has.</param>
public sealed record LicenceCountSample(decimal Here, decimal Stored);

/// <summary>Says whether this node counts other licensed devices than the database has (LIC §6).</summary>
public interface ILicenceCountSource
{
    /// <summary>Samples now.</summary>
    /// <returns>The sample, or null when the two agree.</returns>
    LicenceCountSample? Sample();
}

/// <summary>The database health.</summary>
/// <param name="Reachable">Whether a query succeeded.</param>
/// <param name="LatencyP95Ms">The 95th percentile query latency, in milliseconds.</param>
/// <param name="ConnectionsUsed">Connections in use.</param>
/// <param name="ConnectionsMax">The server connection limit.</param>
/// <param name="ReplicationLagSeconds">The replication lag of the standby (HA), or null without replication.</param>
/// <param name="SizeBytes">The database size.</param>
/// <param name="LongestTransactionSeconds">The age of the oldest open transaction, in seconds.</param>
/// <param name="HistoryBytes">The size of the history tables, or null if unknown.</param>
/// <param name="DiskBytes">The size of the database server's data disk, or null if unknown.</param>
public sealed record DatabaseSample(bool Reachable, double LatencyP95Ms, int ConnectionsUsed, int ConnectionsMax, double? ReplicationLagSeconds,
    long SizeBytes, double LongestTransactionSeconds, long? HistoryBytes = null, long? DiskBytes = null);

/// <summary>Measures the database.</summary>
public interface IDatabaseHealthSource
{
    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<DatabaseSample> SampleAsync(CancellationToken ct);
}

/// <summary>The lag of one durable consumer of the event log.</summary>
/// <param name="Consumer">The consumer name.</param>
/// <param name="Lag">Records not yet acknowledged.</param>
public sealed record ConsumerLagSample(string Consumer, long Lag);

/// <summary>The event log health (spec HLT §5, PIP §5.1).</summary>
/// <param name="MembersUp">NATS cluster members up.</param>
/// <param name="MembersTotal">NATS cluster members configured.</param>
/// <param name="StorageUsedBytes">JetStream storage used.</param>
/// <param name="StorageMaxBytes">JetStream storage available, or null when it is not known.</param>
/// <param name="Consumers">The durable consumers and their lag.</param>
/// <param name="ReservedBytes">The bytes the stream may hold (<c>MaxBytes</c> actually reserved).</param>
/// <param name="IngestBytesPerSecond">The ingest rate in bytes per second, or null before it was measured.</param>
/// <param name="Retention">The configured <c>Log:Retention</c>.</param>
/// <param name="SnapshotInterval">The configured <c>State:SnapshotInterval</c>.</param>
/// <param name="AtFloor">Whether the stream is sized at its 64 MB floor.</param>
/// <param name="SnapshotsOfALostLog">Whether a snapshot still holds positions of a lost or restored event log (spec STA §8.4).</param>
public sealed record EventLogSample(int MembersUp, int MembersTotal, long StorageUsedBytes, long? StorageMaxBytes, IReadOnlyList<ConsumerLagSample> Consumers,
    long ReservedBytes, double? IngestBytesPerSecond, TimeSpan Retention, TimeSpan SnapshotInterval, bool AtFloor, bool SnapshotsOfALostLog = false);

/// <summary>Measures the event log.</summary>
public interface IEventLogHealthSource
{
    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample, or null when the event log does not answer.</returns>
    ValueTask<EventLogSample?> SampleAsync(CancellationToken ct);

    /// <summary>Gets the streams that were found replaced and that nobody has acknowledged (spec PIP §5.6); read from memory.</summary>
    IReadOnlyList<ReplacedStreamSample> Replaced => [];

    /// <summary>Gets how this node gets its records into the event log; read from memory. <see langword="null"/>: not known.</summary>
    EventLogWritingSample? Writing => null;

    /// <summary>Acknowledges a replacement.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="generation">The generation the operator saw.</param>
    /// <param name="by">Who acknowledges.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when there is nothing of that generation to acknowledge.</returns>
    Task<bool> AcknowledgeReplacedAsync(string stream, int generation, string by, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>Why the event log does not take the records of a node.</summary>
public enum EventLogStop
{
    /// <summary>It takes them.</summary>
    None,

    /// <summary>The disk of the server of this node is full; it is restarted by itself when there is room.</summary>
    DiskFull,

    /// <summary>The server of this node cannot write for another reason.</summary>
    CannotWrite,

    /// <summary>The server of this node can write, but the log takes nothing: no majority of the servers, or no answer.</summary>
    NotTaken,

    /// <summary>A server that is not the node's own answers and takes nothing: it must be restarted by hand.</summary>
    ForeignServer,
}

/// <summary>How a node gets its records into the event log (spec HST §7.5).</summary>
/// <param name="Stop">Why it does not.</param>
/// <param name="Since">Since when.</param>
/// <param name="Alone">Whether no other server of the event log goes on.</param>
/// <param name="FreeBytes">What is free on its disk, when that is known.</param>
/// <param name="Words">The words of the server, or the streams that take nothing.</param>
/// <param name="MarginMissing">Whether the space kept for a full disk is missing.</param>
/// <param name="NotRecorded">The reports that were not recorded and of which the log knows nothing yet.</param>
/// <param name="NotRecordedFrom">When the first of them came.</param>
/// <param name="NotRecordedTo">When the last of them came.</param>
public sealed record EventLogWritingSample(
    EventLogStop Stop, DateTimeOffset? Since, bool Alone, long? FreeBytes, string? Words, bool MarginMissing, long NotRecorded, DateTimeOffset? NotRecordedFrom,
    DateTimeOffset? NotRecordedTo);

/// <summary>A stream of the event log that was lost or restored.</summary>
/// <param name="Stream">The stream name.</param>
/// <param name="Generation">The generation it began.</param>
/// <param name="NewestHad">The time of the newest record known before.</param>
/// <param name="NewestNow">The time of the newest record of the new stream, if any.</param>
public sealed record ReplacedStreamSample(string Stream, int Generation, DateTimeOffset? NewestHad, DateTimeOffset? NewestNow);

/// <summary>The ingest pipeline health of this node.</summary>
/// <param name="IngestPerSecond">Records ingested per second.</param>
/// <param name="LatencyP95Ms">The 95th percentile latency from reception to subscribers done, in milliseconds.</param>
/// <param name="Backlog">Records waiting in the most loaded partition.</param>
/// <param name="Coalesced">Observations coalesced since the last sample.</param>
/// <param name="QuotaDropped">Observations dropped by quotas since the last sample, or null where none are dropped.</param>
/// <param name="SideEffectQueues">The depth of each side-effect queue.</param>
/// <param name="Aside">Records that wait until this node knows their device, or null on a node on its own.</param>
public sealed record PipelineSample(double IngestPerSecond, double LatencyP95Ms, long Backlog, long Coalesced, long? QuotaDropped,
    IReadOnlyDictionary<string, long> SideEffectQueues, AsideSample? Aside = null);

/// <summary>Records of devices this node does not know yet (spec PIP §7.6).</summary>
/// <param name="Waiting">How many wait.</param>
/// <param name="Since">Since when the oldest one waits.</param>
/// <param name="ValuesLost">Whether values were given up because too many wait.</param>
public sealed record AsideSample(int Waiting, DateTimeOffset? Since, bool ValuesLost);

/// <summary>Measures the pipeline.</summary>
public interface IPipelineHealthSource
{
    /// <summary>Measures now.</summary>
    /// <returns>The sample.</returns>
    PipelineSample Sample();
}

/// <summary>The nodes of the cluster (spec CLU §4.2).</summary>
/// <param name="Servers">The servers that form the majority of the event log, or null when that is not known.</param>
/// <param name="Removed">The removed nodes nobody has acknowledged: they still know the secrets of the site.</param>
/// <param name="Copies">The fewest complete copies any stream of the event log has, or null when that is not known.</param>
/// <param name="Standby">The nodes the licence does not cover.</param>
public sealed record ClusterSample(int? Servers, IReadOnlyList<RemovedNodeSample> Removed, int? Copies = null, IReadOnlyList<StandbyNodeSample>? Standby = null)
{
    /// <summary>Gets the pinned connections that cannot run on their node now and run elsewhere.</summary>
    public IReadOnlyList<UnmetPinSample> UnmetPins { get; init; } = [];

    /// <summary>Gets the nodes with their versions while these differ; empty when all have the same.</summary>
    public IReadOnlyList<string> MixedVersions { get; init; } = [];

    /// <summary>Gets the name of the node that alone has the event log, while the cluster has other nodes; <see langword="null"/> otherwise.</summary>
    public string? OnlyLog { get; init; }

    /// <summary>Gets the nodes that are drained or being drained and must not be stopped yet.</summary>
    public IReadOnlyList<NotToStopSample> NotToStop { get; init; } = [];
}

/// <summary>Whether the event log servers have a leader (spec CLU §4).</summary>
/// <param name="MissingSince">Since when there is none; <see langword="null"/> while there is one.</param>
public sealed record LogLeaderSample(DateTimeOffset? MissingSince);

/// <summary>A node that is drained or being drained and must not be stopped yet (spec CLU §10).</summary>
/// <param name="Id">The node.</param>
/// <param name="Name">Its name.</param>
/// <param name="Reason">Why, as the API gives it.</param>
public sealed record NotToStopSample(Guid Id, string Name, string Reason);

/// <summary>A node on standby (spec CLU §4.6).</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Until">Until when it has time to get a licence.</param>
public sealed record StandbyNodeSample(Guid Id, string Name, DateTimeOffset Until);

/// <summary>The event log of the node that founds a cluster (spec CLU §4.3).</summary>
/// <param name="NotReady">Whether it could not be made ready for a cluster.</param>
/// <param name="NeededBytes">The free disk space it needs, when that is the reason.</param>
/// <param name="FreeBytes">The free disk space there was.</param>
/// <param name="OldLogBytes">The size of the log of before, while it is kept.</param>
public sealed record FirstNodeSample(bool NotReady, long? NeededBytes, long? FreeBytes, long? OldLogBytes);

/// <summary>A connection that somebody pinned to a node where it cannot run now (spec CLU §9).</summary>
/// <param name="Connection">The connection.</param>
/// <param name="Name">Its name.</param>
/// <param name="Node">The name of the node; its id when the node is no member any more.</param>
public sealed record UnmetPinSample(Guid Connection, string Name, string Node);

/// <summary>A node that was removed.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="At">When.</param>
public sealed record RemovedNodeSample(Guid Id, string Name, DateTimeOffset At);

/// <summary>Looks at the cluster.</summary>
public interface IClusterHealthSource
{
    /// <summary>Looks now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample, or null on a node on its own.</returns>
    ValueTask<ClusterSample?> SampleAsync(CancellationToken ct);

    /// <summary>Gets what there is to say about the event log of this node, or null.</summary>
    FirstNodeSample? FirstNode => null;

    /// <summary>Gets whether the event log servers have a leader, as this node finds them; from memory. <see langword="null"/> outside a cluster.</summary>
    LogLeaderSample? LogLeader => null;

    /// <summary>Gets a value indicating whether this node is drained: it takes no work.</summary>
    bool IsDrained => false;

    /// <summary>Gets a value indicating whether this node is drained and no other one does the work (spec CLU §10).</summary>
    bool IsDrainedAlone => false;
}

/// <summary>The state of a connection or an integration host, as the health dashboard groups them.</summary>
public enum IntegrationState
{
    /// <summary>Running normally.</summary>
    Connected,

    /// <summary>Running with problems.</summary>
    Degraded,

    /// <summary>Trying to connect again.</summary>
    Reconnecting,

    /// <summary>Failed; needs attention.</summary>
    Faulted,

    /// <summary>Stopped on purpose (disabled, maintenance).</summary>
    Stopped,
}

/// <summary>A connection's health.</summary>
/// <param name="Id">The connection id.</param>
/// <param name="Name">The connection name.</param>
/// <param name="State">The state.</param>
/// <param name="Since">Since when it is in that state.</param>
/// <param name="Reason">The reason code of a non-connected state, or null.</param>
/// <param name="Flooding">Whether the connection is being throttled for flooding.</param>
/// <param name="Silent">Whether the connector reported nothing for longer than expected.</param>
/// <param name="LostReports">Reports lost since the node started because they came faster than it takes them.</param>
/// <param name="LastLostAt">When the last one was lost, or null.</param>
public sealed record ConnectionSample(Guid Id, string Name, IntegrationState State, DateTimeOffset Since, string? Reason, bool Flooding, bool Silent,
    long LostReports = 0, DateTimeOffset? LastLostAt = null);

/// <summary>An integration host's health.</summary>
/// <param name="Id">The host id.</param>
/// <param name="Name">The host name.</param>
/// <param name="State">The state.</param>
/// <param name="Since">Since when it is in that state.</param>
/// <param name="Restarts">Restarts over the last hour.</param>
/// <param name="Remote">Whether it is a remote host: every node lists it, and it is connected to one of them.</param>
public sealed record HostSample(Guid Id, string Name, IntegrationState State, DateTimeOffset Since, int Restarts, bool Remote = false);

/// <summary>Lists the connections and integration hosts.</summary>
public interface IIntegrationHealthSource
{
    /// <summary>Gets the connections.</summary>
    /// <returns>The connections.</returns>
    IReadOnlyList<ConnectionSample> Connections();

    /// <summary>Gets the integration hosts.</summary>
    /// <returns>The hosts.</returns>
    IReadOnlyList<HostSample> Hosts();
}

/// <summary>A media gateway's health.</summary>
/// <param name="Id">The gateway id.</param>
/// <param name="Name">The gateway name.</param>
/// <param name="Up">Whether it answers.</param>
/// <param name="Streams">Streams served.</param>
/// <param name="WebRtcFailuresPerHour">WebRTC session failures over the last hour.</param>
/// <param name="CpuPercent">CPU usage of the gateway, 0–100.</param>
/// <param name="ForcedRestarts">How often it was started again because a viewer did not end.</param>
public sealed record GatewaySample(Guid Id, string Name, bool Up, int Streams, double WebRtcFailuresPerHour, double CpuPercent = 0, int ForcedRestarts = 0);

/// <summary>Lists the media gateways (VID).</summary>
public interface IVideoHealthSource
{
    /// <summary>Gets the gateways.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The gateways.</returns>
    ValueTask<IReadOnlyList<GatewaySample>> GatewaysAsync(CancellationToken ct);
}

/// <summary>A link to another site that should be connected.</summary>
/// <param name="Id">The link.</param>
/// <param name="Name">Its name.</param>
/// <param name="Connected">Whether the two sites are connected.</param>
/// <param name="Since">Since when.</param>
/// <param name="Reason">The error code of why they are not, or null.</param>
/// <param name="ClockDifference">How far the clock of the other site is ahead, or null.</param>
public sealed record FederationLinkSample(Guid Id, string Name, bool Connected, DateTimeOffset Since, string? Reason, TimeSpan? ClockDifference);

/// <summary>Lists the links to other sites (FED).</summary>
public interface IFederationHealthSource
{
    /// <summary>Reads them.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The links that should be connected; the same on every node.</returns>
    ValueTask<IReadOnlyList<FederationLinkSample>> LinksAsync(CancellationToken ct);
}

/// <summary>The script host health.</summary>
/// <param name="Up">Whether the script host process runs.</param>
/// <param name="Suspended">Scripts suspended by their limits.</param>
/// <param name="LimitBreachesPerHour">Limit breaches over the last hour.</param>
public sealed record ScriptHostSample(bool Up, int Suspended, double LimitBreachesPerHour);

/// <summary>Measures the script host (SCR).</summary>
public interface IScriptHostHealthSource
{
    /// <summary>Measures now.</summary>
    /// <returns>The sample.</returns>
    ScriptHostSample Sample();
}

/// <summary>Whether this node makes PDF documents (RPT).</summary>
/// <param name="Installed">Whether the browser for them is there. PDF is optional.</param>
/// <param name="Problem"><c>sandbox</c> or <c>not_started</c> when it is there and does not work.</param>
public sealed record PdfSample(bool Installed, string? Problem);

/// <summary>Reads whether this node makes PDF documents.</summary>
public interface IPdfHealthSource
{
    /// <summary>Reads the last result.</summary>
    /// <returns>The sample.</returns>
    PdfSample Sample();
}

/// <summary>A folder reports are written to (RPT).</summary>
/// <param name="Name">Its name in the settings.</param>
/// <param name="Problem"><c>folder_not_allowed</c>, <c>folder_missing</c>, <c>not_writable</c>, <c>full</c>, <c>too_slow</c> or <c>failed</c>.</param>
public sealed record ExportFolderSample(string Name, string? Problem);

/// <summary>Reads the export folders of this node.</summary>
public interface IExportFolderHealthSource
{
    /// <summary>Reads the last result.</summary>
    /// <returns>The folders in the settings of the node and those a schedule names.</returns>
    IReadOnlyList<ExportFolderSample> Sample();
}

/// <summary>The file storage of one category.</summary>
/// <param name="Category">The file category.</param>
/// <param name="UsedBytes">Bytes used.</param>
/// <param name="QuotaBytes">The quota, or null without quota.</param>
public sealed record FileCategorySample(string Category, long UsedBytes, long? QuotaBytes);

/// <summary>The file storage health (FIL).</summary>
/// <param name="Categories">Usage per category.</param>
/// <param name="IntegrityIssues">Files whose content does not match their hash, and blobs not found.</param>
/// <param name="ReplicationBacklog">Files not yet replicated to the other nodes.</param>
/// <param name="Problem">A health message key when the store has stopped collecting, else null.</param>
public sealed record FilesSample(IReadOnlyList<FileCategorySample> Categories, int IntegrityIssues, long ReplicationBacklog, string? Problem = null)
{
    /// <summary>Gets the files that at most one node of the cluster has, though every node is to have them; null on a single node.</summary>
    public long? CopiesAlone { get; init; }

    /// <summary>Gets the files that are on one node only because of their size.</summary>
    public long CopiesLeftOut { get; init; }

    /// <summary>Gets the contents on the disks that belong to no file.</summary>
    public long Unknown { get; init; }

    /// <summary>Gets the time from which the first of them is removed.</summary>
    public DateTimeOffset? UnknownUntil { get; init; }

    /// <summary>Gets the nodes that still have content that was deleted.</summary>
    public IReadOnlyList<OpenPurgesSample> OpenPurges { get; init; } = [];
}

/// <summary>Deleted files that are still on the disk of a node.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Node">Its name.</param>
/// <param name="Files">How many.</param>
/// <param name="Removed">The node was removed from the cluster: it will not remove them any more.</param>
public sealed record OpenPurgesSample(Guid Id, string Node, long Files, bool Removed);

/// <summary>The copies this node keeps of the site's files.</summary>
/// <param name="Problem">A health message key when it takes none now, else null.</param>
public sealed record FileCopiesSample(string? Problem);

/// <summary>Measures the file storage.</summary>
public interface IFilesHealthSource
{
    /// <summary>Gets the copies this node keeps, or null on a single node.</summary>
    FileCopiesSample? Copies { get; }

    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<FilesSample> SampleAsync(CancellationToken ct);
}

/// <summary>A certificate the site depends on.</summary>
/// <param name="Name">What it is: <c>node</c>, <c>ca</c>, <c>smtp</c>, <c>ldap</c>…</param>
/// <param name="Subject">The certificate subject.</param>
/// <param name="NotAfter">Its expiry, or null when the certificate could not be read.</param>
/// <param name="OfNode">Whether it is this node's own certificate; otherwise every node sees the same one.</param>
/// <param name="Title">What the dashboard calls it, when <paramref name="Name"/> is only an id.</param>
public sealed record CertificateSample(string Name, string Subject, DateTimeOffset? NotAfter, bool OfNode = false, string? Title = null);

/// <summary>The security health.</summary>
/// <param name="Certificates">The certificates to watch.</param>
/// <param name="AuditChainValid">Whether the last audit chain verification succeeded, or null if none ran.</param>
/// <param name="FailedSignInsPerHour">Failed sign-ins this node refused over the last hour, or null when not counted.</param>
/// <param name="AuditBacklog">What this node has not written to the audit yet, or null when not measured.</param>
public sealed record SecuritySample(IReadOnlyList<CertificateSample> Certificates, bool? AuditChainValid, double? FailedSignInsPerHour,
    AuditBacklogSample? AuditBacklog = null);

/// <summary>The audit records of a node that are not in the audit trail yet.</summary>
/// <param name="Waiting">In memory.</param>
/// <param name="Since">Since when they wait, if any does.</param>
/// <param name="InFiles">In a file that is read in at the next start of the service.</param>
/// <param name="Lost">Given up since the start of the service.</param>
public sealed record AuditBacklogSample(int Waiting, DateTimeOffset? Since, int InFiles, long Lost);

/// <summary>Measures security-related health.</summary>
public interface ISecurityHealthSource
{
    /// <summary>Measures now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<SecuritySample> SampleAsync(CancellationToken ct);
}

/// <summary>The licence state, as the dashboard shows it.</summary>
public enum LicenceHealthState
{
    /// <summary>Licensed.</summary>
    Valid,

    /// <summary>In grace period.</summary>
    Grace,

    /// <summary>Restricted: features or capacity limited.</summary>
    Restricted,

    /// <summary>The licence or its records were found tampered with and the grace period runs.</summary>
    Tampered,

    /// <summary>The automatic trial ends within seven days.</summary>
    TrialEnding,

    /// <summary>This version cannot verify the stored licence and the grace period runs.</summary>
    Unverifiable,

    /// <summary>The licence cannot be evaluated and the grace period runs.</summary>
    Unknown,

    /// <summary>The term of the licence ends within days: everybody is told.</summary>
    TermEnding,

    /// <summary>The term of the licence ends within weeks: who manages it is told, and nothing is wrong yet.</summary>
    TermAnnounced,
}

/// <summary>Usage of one licensed quota.</summary>
/// <param name="Quota">The quota key (devices, workstations…).</param>
/// <param name="Used">Units used.</param>
/// <param name="Limit">Units licensed.</param>
public sealed record QuotaUsageSample(string Quota, long Used, long Limit);

/// <summary>The licence health (LIC).</summary>
/// <param name="State">The state.</param>
/// <param name="GraceUntil">The end of the grace period, or null.</param>
/// <param name="Quotas">Usage per quota.</param>
public sealed record LicenceSample(LicenceHealthState State, DateTimeOffset? GraceUntil, IReadOnlyList<QuotaUsageSample> Quotas);

/// <summary>Reads the licence.</summary>
public interface ILicenceHealthSource
{
    /// <summary>Reads now.</summary>
    /// <returns>The sample.</returns>
    LicenceSample Sample();
}

/// <summary>The last successful backup.</summary>
/// <param name="LastSuccess">When the last backup succeeded, or null if none ever did.</param>
/// <param name="SizeBytes">Its size, or null.</param>
public sealed record BackupSample(DateTimeOffset? LastSuccess, long? SizeBytes);

/// <summary>Reads the backup state.</summary>
public interface IBackupHealthSource
{
    /// <summary>Reads now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<BackupSample> SampleAsync(CancellationToken ct);
}

/// <summary>The messages about alarms that reached nobody (NOT §7).</summary>
/// <param name="Unreached">How many in the period asked for.</param>
/// <param name="Latest">When the latest was, or null.</param>
/// <param name="RostersWithoutFallback">The names of the on-call rosters whose fallback reaches nobody any more.</param>
/// <param name="Quotas">How the quotas are used, or null when it is not known.</param>
/// <param name="Modems">The GSM modems, or null when it is not known.</param>
public sealed record NotificationSample(int Unreached, DateTimeOffset? Latest, IReadOnlyList<string> RostersWithoutFallback, NotificationQuotaSample? Quotas = null,
    IReadOnlyList<NotificationModemSample>? Modems = null);

/// <summary>A GSM modem that sends SMS (NOT §9.2).</summary>
/// <param name="Channel">Its channel.</param>
/// <param name="Status"><c>ready</c>, or what is wrong.</param>
/// <param name="Signal">The signal in percent, when it is known.</param>
public sealed record NotificationModemSample(string Channel, string Status, int? Signal);

/// <summary>How the quotas of the notification channels are used (NOT §11).</summary>
/// <param name="Waiting">Messages that wait for room.</param>
/// <param name="Refused">Critical messages that a quota stopped, in the period asked for.</param>
/// <param name="Exceeded">The channels that sent more than their quota of the day, because the site lets Critical messages through.</param>
public sealed record NotificationQuotaSample(int Waiting, int Refused, IReadOnlyList<string> Exceeded);

/// <summary>Reads the state of the notifications.</summary>
public interface INotificationHealthSource
{
    /// <summary>Reads now.</summary>
    /// <param name="since">The oldest message counted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<NotificationSample> SampleAsync(DateTimeOffset since, CancellationToken ct);
}

/// <summary>How far the reader that turns alarm records into messages is behind (ALM §14.1).</summary>
public interface IAlarmNotifierHealthSource
{
    /// <summary>Gets the age of the oldest alarm record whose messages are not stored yet, or null on a node that does not read.</summary>
    TimeSpan? Behind { get; }
}

/// <summary>The objects whose calendar does not exist (SCH §8): they are not in force.</summary>
/// <param name="Calendars">The missing calendar keys, sorted.</param>
/// <param name="AlarmRules">Alarm rules that name one.</param>
/// <param name="Grants">Users with grants scheduled by one.</param>
public sealed record CalendarFaultsSample(IReadOnlyList<string> Calendars, int AlarmRules, int Grants);

/// <summary>Finds objects that use a calendar that does not exist.</summary>
public interface ICalendarHealthSource
{
    /// <summary>Checks now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sample.</returns>
    ValueTask<CalendarFaultsSample> SampleAsync(CancellationToken ct);
}

/// <summary>A node that is set up for another site than its database belongs to (REG §4 R1).</summary>
/// <param name="OfDatabase">The site of the database.</param>
/// <param name="OfNode">The <c>Site:Id</c> of the node.</param>
public sealed record OtherSiteSample(Guid OfDatabase, Guid OfNode);

/// <summary>Compares the site of the node with that of its database.</summary>
public interface ISiteHealthSource
{
    /// <summary>Compares now, from memory.</summary>
    /// <returns>Both ids when they differ, else <see langword="null"/>.</returns>
    OtherSiteSample? Sample();
}

/// <summary>The published automations that do not do what they should (AUT §11).</summary>
/// <param name="CannotRun">Those that are on and cannot run.</param>
/// <param name="NotFirst">Those for safety whose commands no longer go before all others.</param>
public sealed record AutomationFaultsSample(int CannotRun, int NotFirst);

/// <summary>Finds automations that do not do what they should.</summary>
public interface IAutomationHealthSource
{
    /// <summary>Checks now.</summary>
    /// <returns>The sample.</returns>
    AutomationFaultsSample Sample();
}

/// <summary>This node, as the health snapshots name it.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">The node name.</param>
/// <param name="Roles">The node roles (camelCase).</param>
public sealed record HealthNode(Guid Id, string Name, IReadOnlyList<string> Roles);

/// <summary>What a history job does.</summary>
public enum HistoryJobGroup
{
    /// <summary>Retention.</summary>
    Retention,

    /// <summary>Compression.</summary>
    Compression,

    /// <summary>Aggregate refresh.</summary>
    Aggregates,

    /// <summary>Removal of personal data; always a pass of the node.</summary>
    Privacy,

    /// <summary>Moving old rows to the archive; always a pass of the node.</summary>
    Archive,
}

/// <summary>One history job.</summary>
/// <param name="Group">What it does.</param>
/// <param name="Table">The table of a database policy job; null for a pass of the node.</param>
/// <param name="Scheduled">False when the job was switched off, or when this node has no archive while another node has one.</param>
/// <param name="Interval">The job's schedule, or null.</param>
/// <param name="SinceSuccess">The time since the last success (or since the first failure without one), or null.</param>
/// <param name="ConsecutiveFailures">The failures since the last success.</param>
/// <param name="Error">The code of the last failure, never a message, or null.</param>
/// <param name="Late">How long the job has been behind its schedule, or null when it has not been due yet.</param>
/// <param name="WaitingDays">The days of history that wait for the archive; null for other jobs.</param>
/// <param name="HistoryBytes">The size of the whole history in the database, with the archive; null for other jobs.</param>
public sealed record HistoryJobSample(
    HistoryJobGroup Group,
    string? Table,
    bool Scheduled,
    TimeSpan? Interval,
    TimeSpan? SinceSuccess,
    int ConsecutiveFailures,
    string? Error,
    TimeSpan? Late,
    int? WaitingDays = null,
    long? HistoryBytes = null);

/// <summary>The history jobs now.</summary>
/// <param name="DatabaseJobs">True when the database runs policy jobs, false without them, null when they cannot be read.</param>
/// <param name="Jobs">The jobs.</param>
public sealed record HistoryJobsSample(bool? DatabaseJobs, IReadOnlyList<HistoryJobSample> Jobs);

/// <summary>The history jobs (spec HLT §5), registered by the host over the history module.</summary>
public interface IHistoryJobsHealthSource
{
    /// <summary>The passes this node runs itself, without a query.</summary>
    /// <returns>The passes that have run.</returns>
    IReadOnlyList<HistoryJobSample> Passes();

    /// <summary>Reads the database policy jobs, the same on every node.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The jobs.</returns>
    ValueTask<HistoryJobsSample> SampleAsync(CancellationToken ct);
}
