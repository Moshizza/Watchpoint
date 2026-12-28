using Microsoft.Extensions.Logging;

namespace Watchpoint.Files;

internal static partial class FilesLog
{
    [LoggerMessage(EventId = 2300, Level = LogLevel.Debug, Message = "File {FileId} stored ({Category}, {Size} bytes)")]
    public static partial void Stored(ILogger logger, Guid fileId, string category, long size);

    [LoggerMessage(EventId = 2301, Level = LogLevel.Warning, Message = "Upload rejected: {Reason}")]
    public static partial void Rejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 2310, Level = LogLevel.Warning, Message = "File {FileId} quarantined: {Threat}")]
    public static partial void Quarantined(ILogger logger, Guid fileId, string threat);

    [LoggerMessage(EventId = 2311, Level = LogLevel.Warning, Message = "The scanner failed: {Reason}")]
    public static partial void ScanFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 2320, Level = LogLevel.Information, Message = "GC: {Deleted} files soft-deleted, {Purged} purged, {Freed} bytes freed")]
    public static partial void Collected(ILogger logger, int deleted, int purged, long freed);

    [LoggerMessage(EventId = 2321, Level = LogLevel.Information, Message = "File {FileId} deleted: {Reason}")]
    public static partial void Deleted(ILogger logger, Guid fileId, string reason);

    [LoggerMessage(EventId = 2330, Level = LogLevel.Error, Message = "Blob integrity mismatch for {Sha256}")]
    public static partial void IntegrityMismatch(ILogger logger, string sha256);

    [LoggerMessage(EventId = 2334, Level = LogLevel.Error, Message = "File collection or integrity check failed")]
    public static partial void LifecycleFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2335, Level = LogLevel.Error, Message = "The file directory {Directory} does not belong to this database: nothing is collected or checked. Check the database connection and that the disk is mounted. If it is meant, set Files:AdoptStore to {Value} and restart")]
    public static partial void NotThisDatabase(ILogger logger, string directory, string value);

    [LoggerMessage(EventId = 2336, Level = LogLevel.Error, Message = "{Orphans} of {Total} blobs have no file in the database: they are kept. Check the database; to remove them, set Files:AllowLargeSweep to true")]
    public static partial void SweepHeld(ILogger logger, int orphans, int total);

    [LoggerMessage(EventId = 2342, Level = LogLevel.Warning, Message = "{Count} contents in the file directory belong to no file in the database: they are removed after {Until}. After a restored backup, put back what is missing in the database before")]
    public static partial void UnknownFound(ILogger logger, int count, DateTimeOffset until);

    [LoggerMessage(EventId = 2343, Level = LogLevel.Warning, Message = "Content {Sha256} could not be removed, tried again: {Reason}")]
    public static partial void NotRemoved(ILogger logger, string sha256, string reason);

    [LoggerMessage(EventId = 2331, Level = LogLevel.Error, Message = "Disk free space below minimum")]
    public static partial void DiskFull(ILogger logger);

    [LoggerMessage(EventId = 2332, Level = LogLevel.Error, Message = "The blob of file {FileId} is missing")]
    public static partial void BlobMissing(ILogger logger, Guid fileId);

    [LoggerMessage(EventId = 2333, Level = LogLevel.Information, Message = "Removed {Count} unfinished uploads")]
    public static partial void UnfinishedRemoved(ILogger logger, int count);

    [LoggerMessage(EventId = 2337, Level = LogLevel.Warning, Message = "Content {Sha256} could not be {What} for a copy, tried again: {Reason}")]
    public static partial void CopyFailed(ILogger logger, string sha256, string what, string reason);

    [LoggerMessage(EventId = 2338, Level = LogLevel.Warning, Message = "Content {Sha256} is not on this disk any more, or is damaged: it is fetched from another node")]
    public static partial void CopyLost(ILogger logger, string sha256);

    [LoggerMessage(EventId = 2339, Level = LogLevel.Debug, Message = "The other nodes cannot be reached for file copies: {Reason}")]
    public static partial void CopiesUnreachable(ILogger logger, string reason);

    [LoggerMessage(EventId = 2340, Level = LogLevel.Error, Message = "This node takes no more copies of files: the free disk space is at the reserve")]
    public static partial void CopiesHeld(ILogger logger);

    [LoggerMessage(EventId = 2341, Level = LogLevel.Error, Message = "Copying files failed, tried again")]
    public static partial void CopyStepFailed(ILogger logger, Exception exception);
}
