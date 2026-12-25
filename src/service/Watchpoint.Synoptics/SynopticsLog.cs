using Microsoft.Extensions.Logging;

namespace Watchpoint.Synoptics;

/// <summary>The log messages of synoptics (spec SYN §13, events 3360–3399).</summary>
internal static partial class SynopticsLog
{
    [LoggerMessage(EventId = 3360, Level = LogLevel.Information, Message = "Background {FileId} processed ({Kind}, {Tiles} tiles) in {ElapsedMs} ms")]
    public static partial void BackgroundProcessed(ILogger logger, Guid fileId, string kind, int tiles, long elapsedMs);

    [LoggerMessage(EventId = 3361, Level = LogLevel.Warning, Message = "Background processing failed: {Error}")]
    public static partial void BackgroundFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3362, Level = LogLevel.Warning, Message = "No thumbnail of background {FileId}")]
    public static partial void ThumbnailFailed(ILogger logger, Exception exception, Guid fileId);

    [LoggerMessage(EventId = 3370, Level = LogLevel.Debug, Message = "Synoptic {Id} migrated v{From} → v{To} on read")]
    public static partial void MigratedOnRead(ILogger logger, Guid id, int from, int to);
}
