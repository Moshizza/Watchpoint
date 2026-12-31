using Microsoft.Extensions.Logging;

namespace Watchpoint.Registry;

internal static partial class RegistryLog
{
    [LoggerMessage(EventId = 1501, Level = LogLevel.Information, Message = "Registry initialized with {DeviceCount} devices across {ServerCount} servers")]
    public static partial void Initialized(ILogger logger, int deviceCount, int serverCount);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Information, Message = "Registry batch applied by {Origin}: {ChangeCount} changes in {DurationMs} ms, revision {Revision}")]
    public static partial void BatchApplied(ILogger logger, string origin, int changeCount, double durationMs, long revision);

    [LoggerMessage(EventId = 1503, Level = LogLevel.Warning, Message = "Registry optimistic concurrency conflict: {ErrorMessage}")]
    public static partial void ConcurrencyConflict(ILogger logger, string errorMessage);

    [LoggerMessage(EventId = 1505, Level = LogLevel.Warning, Message = "Registry invariant violation: {Rule} - {ErrorMessage}")]
    public static partial void InvariantViolation(ILogger logger, string rule, string errorMessage);

    [LoggerMessage(EventId = 1504, Level = LogLevel.Warning, Message = "The database belongs to site {StoredSiteId}, but this node is set up for site {ConfiguredSiteId} (Site:Id): it does not become ready. Set Site:Id in its settings to the site of the database and start it again; for a new site use an empty database")]
    public static partial void SiteIdMismatch(ILogger logger, Guid storedSiteId, Guid configuredSiteId);

    [LoggerMessage(EventId = 1506, Level = LogLevel.Information, Message = "Registry changed by another node: revision {From} to {To}, {ChangeCount} changes, everything read: {Everything}, in {DurationMs} ms")]
    public static partial void CaughtUp(ILogger logger, long from, long to, int changeCount, bool everything, double durationMs);

    [LoggerMessage(EventId = 1507, Level = LogLevel.Warning, Message = "The registry changes of the other nodes cannot be read: this node goes on with what it has and tries again every 2 s")]
    public static partial void CatchUpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1508, Level = LogLevel.Information, Message = "The registry changes of the other nodes are read again")]
    public static partial void CatchUpWorksAgain(ILogger logger);

    [LoggerMessage(EventId = 1510, Level = LogLevel.Information, Message = "Reconciled connection {ConnectionId}: {Updated} updated, {Orphaned} orphaned, {Restored} restored, {New} new, {Imported} imported")]
    public static partial void ConnectionReconciled(ILogger logger, Guid connectionId, int updated, int orphaned, int restored, int @new, int imported);

    [LoggerMessage(EventId = 1511, Level = LogLevel.Warning, Message = "Reconcile warning {Code} for {NativeId}")]
    public static partial void ReconcileWarning(ILogger logger, string code, string nativeId);

    [LoggerMessage(EventId = 1512, Level = LogLevel.Warning, Message = "Connection {ConnectionId}: {NativeId} ({Name}) is left out of the inventory, the registry refuses it: {Code} {Args}")]
    public static partial void InventoryItemLeftOut(ILogger logger, Guid connectionId, string nativeId, string name, string code, string args);

    [LoggerMessage(EventId = 1513, Level = LogLevel.Information, Message = "The import of connection {ConnectionId} ends: the connection was deleted meanwhile")]
    public static partial void ImportOfDeletedConnection(ILogger logger, Guid connectionId);
}
