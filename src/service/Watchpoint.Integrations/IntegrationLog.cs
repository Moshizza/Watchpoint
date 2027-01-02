using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations;

/// <summary>Log events of the integration runtime (event ids 1800–1999, spec IRT §13).</summary>
internal static partial class IntegrationLog
{
    [LoggerMessage(EventId = 1801, Level = LogLevel.Information, Message = "Package {Package}@{Version} found ({Source})")]
    public static partial void PackageFound(ILogger logger, PackageId package, SemVersion version, string source);

    [LoggerMessage(EventId = 1802, Level = LogLevel.Warning, Message = "Package {Package}@{Version} invalid: {Problems}")]
    public static partial void PackageInvalid(ILogger logger, PackageId package, SemVersion version, string problems);

    [LoggerMessage(EventId = 1803, Level = LogLevel.Information, Message = "Package {Package}@{Version} active")]
    public static partial void PackageActive(ILogger logger, PackageId package, SemVersion version);

    [LoggerMessage(EventId = 1804, Level = LogLevel.Warning, Message = "Package {Package}@{Version} signed with a development key")]
    public static partial void PackageDevelopmentKey(ILogger logger, PackageId package, SemVersion version);

    [LoggerMessage(EventId = 1805, Level = LogLevel.Information, Message = "Package {Package}@{Version} {State} by {Actor}")]
    public static partial void PackageStateSet(ILogger logger, PackageId package, SemVersion version, Contracts.PackageState state, UserId actor);

    [LoggerMessage(EventId = 1806, Level = LogLevel.Information, Message = "Package {Package}@{Version} removed")]
    public static partial void PackageRemoved(ILogger logger, PackageId package, SemVersion version);

    [LoggerMessage(EventId = 1807, Level = LogLevel.Warning, Message = "Package {Package}@{Version}: file {Path} is missing but connections still use it")]
    public static partial void PackageFileMissing(ILogger logger, PackageId package, SemVersion version, string path);

    [LoggerMessage(EventId = 1808, Level = LogLevel.Warning, Message = "Package folder watcher lost events for {Folder}; rescanning")]
    public static partial void WatcherOverflow(ILogger logger, Exception? exception, string folder);

    [LoggerMessage(EventId = 1809, Level = LogLevel.Debug, Message = "Package source {Path} is still being written; retrying")]
    public static partial void PackageSourceBusy(ILogger logger, string path);

    [LoggerMessage(EventId = 1810, Level = LogLevel.Error, Message = "Package scan failed")]
    public static partial void ScanFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1811, Level = LogLevel.Warning, Message = "Package state of {Package}@{Version} could not be saved")]
    public static partial void PackageStoreFailed(ILogger logger, Exception exception, PackageId package, SemVersion version);

    [LoggerMessage(EventId = 1812, Level = LogLevel.Error, Message = "A handler of the package catalogue Changed event failed")]
    public static partial void ChangedHandlerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1813, Level = LogLevel.Warning, Message = "Development key {File} ignored: {Reason}")]
    public static partial void DevelopmentKeyIgnored(ILogger logger, string file, string reason);

    [LoggerMessage(EventId = 1814, Level = LogLevel.Warning, Message = "Package {Package}@{Version} ships its own copy of shared assembly {Assembly}; the host's copy is used")]
    public static partial void SharedAssemblyShadowed(ILogger logger, PackageId package, SemVersion version, string assembly);

    [LoggerMessage(EventId = 1815, Level = LogLevel.Information, Message = "Package {FileName} installed by {Actor}")]
    public static partial void PackageInstalled(ILogger logger, string fileName, UserId actor);

    [LoggerMessage(EventId = 1816, Level = LogLevel.Debug, Message = "Load context {Context} unloaded")]
    public static partial void LoadContextUnloaded(ILogger logger, string context);

    [LoggerMessage(EventId = 1820, Level = LogLevel.Information, Message = "Connection {ConnectionId} ({Name}) state {From} → {To}: {Reason}")]
    public static partial void ConnectionStateChanged(ILogger logger, Guid connectionId, string name, Contracts.ConnectionState from, Contracts.ConnectionState to, string reason);

    [LoggerMessage(EventId = 1821, Level = LogLevel.Error, Message = "A handler of the connection StatusChanged event failed")]
    public static partial void StatusHandlerFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1822, Level = LogLevel.Warning, Message = "State {State} of connection {ConnectionId} could not be recorded")]
    public static partial void StateRecordFailed(ILogger logger, Exception exception, Guid connectionId, Contracts.ConnectionState state);

    [LoggerMessage(EventId = 1823, Level = LogLevel.Error, Message = "Runtime of connection {ConnectionId} failed to process {Operation}")]
    public static partial void RuntimeOperationFailed(ILogger logger, Exception exception, Guid connectionId, string operation);

    [LoggerMessage(EventId = 1824, Level = LogLevel.Information, Message = "Connection {ConnectionId} ({Name}) {Action} by {Actor}")]
    public static partial void ConnectionChanged(ILogger logger, Guid connectionId, string name, string action, string actor);

    [LoggerMessage(EventId = 1825, Level = LogLevel.Warning, Message = "Connection {ConnectionId} could not be loaded: {Reason}")]
    public static partial void ConnectionLoadFailed(ILogger logger, Guid connectionId, string reason);

    [LoggerMessage(EventId = 1826, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: plain HTTP to vendors is allowed by its settings")]
    public static partial void InsecureHttpAllowed(ILogger logger, Guid connectionId);

    [LoggerMessage(EventId = 1830, Level = LogLevel.Information, Message = "Connection {ConnectionId} reconciled: {Summary}")]
    public static partial void Reconciled(ILogger logger, Guid connectionId, string summary);

    [LoggerMessage(EventId = 1831, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: reconciliation failed: {Code}")]
    public static partial void ReconcileFailed(ILogger logger, Guid connectionId, string code);

    [LoggerMessage(EventId = 1832, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: inventory item {NativeId} skipped, type {TypeId}@{TypeVersion} unknown")]
    public static partial void InventoryTypeUnknown(ILogger logger, Guid connectionId, string nativeId, string typeId, string typeVersion);

    [LoggerMessage(EventId = 1833, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the device map could not be rebuilt")]
    public static partial void DeviceMapFailed(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(EventId = 1840, Level = LogLevel.Warning, Message = "Connection {ConnectionId} dropped {Count} reports for unknown devices in the last minute")]
    public static partial void UnknownDevices(ILogger logger, Guid connectionId, long count);

    [LoggerMessage(EventId = 1899, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the source time of {Count} property values went back, last {Property} from {Previous} to {SourceTime}; the value that arrives last is kept")]
    public static partial void SourceTimeWentBack(ILogger logger, Guid connectionId, long count, string property, DateTimeOffset previous, DateTimeOffset sourceTime);

    [LoggerMessage(EventId = 1841, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the ingest failed for a batch of {Count} observations; retrying")]
    public static partial void SinkIngestFailed(ILogger logger, Exception exception, Guid connectionId, int count);

    [LoggerMessage(EventId = 1842, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: observation rejected: {Code} ({Target})")]
    public static partial void ObservationRejected(ILogger logger, Guid connectionId, string code, string target);

    [LoggerMessage(EventId = 1849, Level = LogLevel.Warning, Message = "Connection {ConnectionId} stopped with {Count} held reports of devices not imported; counted unknown")]
    public static partial void HeldReportsDropped(ILogger logger, Guid connectionId, int count);

    [LoggerMessage(EventId = 1843, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: {Count} buffered observations dropped at stop")]
    public static partial void SinkDropped(ILogger logger, Guid connectionId, int count);

    [LoggerMessage(EventId = 1844, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the store of the connection could not be read or written")]
    public static partial void StoreFailed(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(EventId = 1845, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: secret field {Field} could not be read: {Code}")]
    public static partial void SecretUnavailable(ILogger logger, Guid connectionId, string field, string code);

    [LoggerMessage(EventId = 1846, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: inbound request to {Path} refused ({Reason})")]
    public static partial void InboundRefused(ILogger logger, Guid connectionId, string path, string reason);

    [LoggerMessage(EventId = 1847, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the inbound handler for {Path} failed")]
    public static partial void InboundHandlerFailed(ILogger logger, Exception exception, Guid connectionId, string path);


    [LoggerMessage(EventId = 1850, Level = LogLevel.Error, Message = "Connector {ConnectionId} faulted: {Exception}")]
    public static partial void ConnectorFaulted(ILogger logger, Guid connectionId, string exception);

    [LoggerMessage(EventId = 1851, Level = LogLevel.Error, Message = "Connector {ConnectionId} did not stop within timeout; instance abandoned")]
    public static partial void ConnectorAbandoned(ILogger logger, Guid connectionId);

    [LoggerMessage(EventId = 1852, Level = LogLevel.Warning, Message = "Connector {ConnectionId}: initialisation refused: {Code}")]
    public static partial void ConnectorInitializeRefused(ILogger logger, Guid connectionId, string code);

    [LoggerMessage(EventId = 1853, Level = LogLevel.Warning, Message = "Connection {ConnectionId} restarts in {Delay} (attempt {Attempt})")]
    public static partial void RestartScheduled(ILogger logger, Guid connectionId, TimeSpan delay, int attempt);

    [LoggerMessage(EventId = 1854, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: inbound TCP connections over the limit of {Limit} are closed (logged once a minute)")]
    public static partial void InboundTcpRefused(ILogger logger, Guid connectionId, int limit);

    [LoggerMessage(EventId = 1860, Level = LogLevel.Error, Message = "Watchdog: command {CommandId} on connection {ConnectionId} hung past its deadline; restarting the connection")]
    public static partial void HungCommand(ILogger logger, Guid connectionId, Guid commandId);

    [LoggerMessage(EventId = 1861, Level = LogLevel.Error, Message = "Watchdog: StartAsync of connection {ConnectionId} did not return within {Timeout}")]
    public static partial void HungStart(ILogger logger, Guid connectionId, TimeSpan timeout);

    [LoggerMessage(EventId = 1862, Level = LogLevel.Warning, Message = "Watchdog: connection {ConnectionId} has been silent for {Silence}")]
    public static partial void SilentConnector(ILogger logger, Guid connectionId, TimeSpan silence);

    [LoggerMessage(EventId = 1863, Level = LogLevel.Warning, Message = "Connection {ConnectionId} flooding {Flooding} ({Pending} pending)")]
    public static partial void Flooding(ILogger logger, Guid connectionId, bool flooding, int pending);

    [LoggerMessage(EventId = 1864, Level = LogLevel.Error, Message = "Watchdog check failed")]
    public static partial void WatchdogFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1870, Level = LogLevel.Warning, Message = "Command for connection {ConnectionId} refused: fencing token {Token} is not the connection's lease token {Current}")]
    public static partial void StaleFence(ILogger logger, Guid connectionId, ulong token, ulong current);

    [LoggerMessage(EventId = 1871, Level = LogLevel.Warning, Message = "What other nodes changed on {What} could not be read; trying again")]
    public static partial void OtherNodesNotRead(ILogger logger, Exception exception, string what);

    [LoggerMessage(EventId = 1872, Level = LogLevel.Warning, Message = "Connection {ConnectionId} taken over as this node knows it: its stored settings could not be read")]
    public static partial void TakenOverUnread(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(EventId = 1873, Level = LogLevel.Information, Message = "Connection {ConnectionId} {Action} on another node")]
    public static partial void ConnectionChangedElsewhere(ILogger logger, Guid connectionId, string action);

    [LoggerMessage(EventId = 1880, Level = LogLevel.Warning, Message = "Upgrade of {ConnectionId} to {Version} rolled back: {Reason}")]
    public static partial void UpgradeRolledBack(ILogger logger, Guid connectionId, string version, string reason);

    [LoggerMessage(EventId = 1881, Level = LogLevel.Information, Message = "Upgrade of {ConnectionId} from {From} to {To} started by {Actor}")]
    public static partial void UpgradeStarted(ILogger logger, Guid connectionId, string from, string to, string actor);

    [LoggerMessage(EventId = 1882, Level = LogLevel.Information, Message = "Upgrade of {ConnectionId} to {Version} kept")]
    public static partial void Upgraded(ILogger logger, Guid connectionId, string version);

    [LoggerMessage(EventId = 1883, Level = LogLevel.Warning, Message = "Upgrade of {ConnectionId} to {Version} refused before anything changed: {Reason}")]
    public static partial void UpgradeRefused(ILogger logger, Guid connectionId, string version, string reason);

    [LoggerMessage(EventId = 1884, Level = LogLevel.Error, Message = "Upgrade of {ConnectionId} could not go on; trying again")]
    public static partial void UpgradeStalled(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(EventId = 1885, Level = LogLevel.Warning, Message = "Connection {ConnectionId} cannot read its event cursor after a rollback: events since {Since} may be missing")]
    public static partial void CursorGap(ILogger logger, Guid connectionId, string since);

    [LoggerMessage(EventId = 1886, Level = LogLevel.Warning, Message = "Bulk upgrade {BatchId} stopped at connection {ConnectionId}: {Reason}")]
    public static partial void UpgradeBatchStopped(ILogger logger, Guid batchId, string connectionId, string reason);

    [LoggerMessage(EventId = 1887, Level = LogLevel.Error, Message = "Bulk upgrade {BatchId} could not be moved on; trying again")]
    public static partial void UpgradeBatchStalled(ILogger logger, Exception exception, Guid batchId);

    [LoggerMessage(EventId = 1890, Level = LogLevel.Information, Message = "Host {HostId} restarted by {Actor}")]
    public static partial void HostRestartedByUser(ILogger logger, Guid hostId, UserId actor);

    [LoggerMessage(EventId = 1891, Level = LogLevel.Information, Message = "Host {HostId} {Change} by {Actor}")]
    public static partial void HostChangedByUser(ILogger logger, Guid hostId, string change, UserId actor);

    [LoggerMessage(EventId = 1892, Level = LogLevel.Warning, Message = "Host registry: storing what host {HostId} reported failed")]
    public static partial void HostStoreFailed(ILogger logger, Exception exception, Guid hostId);

    [LoggerMessage(EventId = 1893, Level = LogLevel.Information, Message = "Remote host {HostId} paired from {Machine} ({Address})")]
    public static partial void HostPaired(ILogger logger, Guid hostId, string machine, string address);

    [LoggerMessage(EventId = 1914, Level = LogLevel.Information, Message = "Remote host {Before} is switched off: {HostId} was paired in its place, and the licence has no room for both")]
    public static partial void HostReplaced(ILogger logger, Guid before, Guid hostId);

    [LoggerMessage(EventId = 1894, Level = LogLevel.Warning, Message = "Remote host pair request from {Address} refused: {Reason}")]
    public static partial void PairRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 1895, Level = LogLevel.Information, Message = "Pairing code for host {HostId} created by {Actor}, valid until {ExpiresAt}")]
    public static partial void PairingCodeCreated(ILogger logger, Guid hostId, DateTimeOffset expiresAt, Guid actor);

    [LoggerMessage(EventId = 1896, Level = LogLevel.Information, Message = "Remote host {HostId} deleted by {Actor}; {Count} certificate(s) revoked")]
    public static partial void RemoteHostDeleted(ILogger logger, Guid hostId, UserId actor, int count);

    [LoggerMessage(EventId = 1897, Level = LogLevel.Information, Message = "Remote host {HostId} certificate renewed, valid until {NotAfter}")]
    public static partial void RemoteHostCertificateRenewed(ILogger logger, Guid hostId, DateTimeOffset notAfter);

    [LoggerMessage(EventId = 1898, Level = LogLevel.Information, Message = "Connection {ConnectionId} failed over to backup host {HostId}: its host {PrimaryHostId} is unavailable since {UnavailableSince}")]
    public static partial void ConnectionFailedOver(ILogger logger, Guid connectionId, Guid hostId, Guid primaryHostId, DateTimeOffset unavailableSince);

    [LoggerMessage(EventId = 1817, Level = LogLevel.Warning, Message = "Connector {ConnectionId} still reports after its instance ended; refused and counted")]
    public static partial void EndedInstanceRefused(ILogger logger, Guid connectionId);

    [LoggerMessage(EventId = 1818, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the old instance has not ended after {Patience}; no new one starts until it has")]
    public static partial void InstanceStillEnding(ILogger logger, Guid connectionId, TimeSpan patience);

    [LoggerMessage(EventId = 1900, Level = LogLevel.Warning, Message = "The packages of the other nodes could not be read; this node keeps what it has")]
    public static partial void PackageSyncFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1901, Level = LogLevel.Warning, Message = "Package {PackageId} {Version} could not be fetched; trying again")]
    public static partial void PackageFetchFailed(ILogger logger, Exception exception, string packageId, string version);

    [LoggerMessage(EventId = 1902, Level = LogLevel.Information, Message = "Package {PackageId} {Version} fetched from the store")]
    public static partial void PackageFetched(ILogger logger, string packageId, string version);

    [LoggerMessage(EventId = 1903, Level = LogLevel.Information, Message = "Package {PackageId} {Version} removed by {Actor}")]
    public static partial void PackageRemovedByUser(ILogger logger, PackageId packageId, SemVersion version, UserId actor);

    [LoggerMessage(EventId = 1904, Level = LogLevel.Warning, Message = "Package {PackageId} {Version} was removed: {Path} is set aside and not loaded")]
    public static partial void PackageRemovedFileSetAside(ILogger logger, PackageId packageId, SemVersion version, string path);

    [LoggerMessage(EventId = 1905, Level = LogLevel.Warning, Message = "The file of package {PackageId} {Version} was missing and is put back: {Path}")]
    public static partial void PackageRestored(ILogger logger, string packageId, string version, string path);

    [LoggerMessage(EventId = 1906, Level = LogLevel.Warning, Message = "A video message about connection {ConnectionId} between nodes was refused: it is old, or not from a node of this cluster")]
    public static partial void VideoMessageRefused(ILogger logger, Guid connectionId);

    [LoggerMessage(EventId = 1907, Level = LogLevel.Warning, Message = "This node cannot take the video questions of the other nodes; trying again: {Error}")]
    public static partial void VideoNotListening(ILogger logger, string error);

    [LoggerMessage(EventId = 1908, Level = LogLevel.Information, Message = "Camera {Camera} of connection {ConnectionId} is moved by {Actor} (priority {Priority})")]
    public static partial void CameraTaken(ILogger logger, Guid connectionId, string camera, Guid actor, int priority);

    [LoggerMessage(EventId = 1909, Level = LogLevel.Warning, Message = "Camera {Camera} of connection {ConnectionId} did not take the stop of a move nobody continued; the limit of the move holds in the connector: {Error}")]
    public static partial void CameraNotStopped(ILogger logger, Guid connectionId, string camera, string error);

    [LoggerMessage(EventId = 1910, Level = LogLevel.Error, Message = "{Action} of camera {Camera} of connection {ConnectionId} by {Actor} is not in the audit trail: {Error}")]
    public static partial void CameraNotAudited(ILogger logger, string action, Guid connectionId, string camera, Guid actor, string error);

    [LoggerMessage(EventId = 1911, Level = LogLevel.Information, Message = "Connection {ConnectionId}: the first states of its devices are taken ({Count} in {Seconds} s)")]
    public static partial void FirstStatesTaken(ILogger logger, Guid connectionId, long count, long seconds);

    [LoggerMessage(EventId = 1912, Level = LogLevel.Warning, Message = "Connection {ConnectionId} was not deleted ({Reason}); it is as before with its servers and devices, and can be deleted again")]
    public static partial void ConnectionNotDeleted(ILogger logger, Guid connectionId, string reason);

    [LoggerMessage(EventId = 1913, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: {Count} reports of its connector were lost because they came faster than this node takes them; further losses are logged once an hour")]
    public static partial void ReportsLost(ILogger logger, Guid connectionId, long count);

    [LoggerMessage(EventId = 1915, Level = LogLevel.Warning, Message = "The audit did not take a record about a package or a connection; it is tried again")]
    public static partial void ActNotAudited(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1916, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void ActsLost(ILogger logger, string action, long lost);

    [LoggerMessage(EventId = 1917, Level = LogLevel.Information, Message = "Connection {ConnectionId}: {Count} events read again after a restart were in the event log already and are not recorded a second time")]
    public static partial void EventsRecordedBefore(ILogger logger, Guid connectionId, int count);

    [LoggerMessage(EventId = 1918, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: the event log since {From} holds too much to compare all of it with the events read again after the restart; {Count} events were compared, and one after them may be recorded twice")]
    public static partial void EventsNotAllChecked(ILogger logger, Guid connectionId, int count, DateTimeOffset from);
}
