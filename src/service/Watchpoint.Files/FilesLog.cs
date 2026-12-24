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

    [LoggerMessage(EventId = 2331, Level = LogLevel.Error, Message = "Disk free space below minimum")]
    public static partial void DiskFull(ILogger logger);

    [LoggerMessage(EventId = 2332, Level = LogLevel.Error, Message = "The blob of file {FileId} is missing")]
    public static partial void BlobMissing(ILogger logger, Guid fileId);

    [LoggerMessage(EventId = 2333, Level = LogLevel.Information, Message = "Removed {Count} unfinished uploads")]
    public static partial void UnfinishedRemoved(ILogger logger, int count);
}
