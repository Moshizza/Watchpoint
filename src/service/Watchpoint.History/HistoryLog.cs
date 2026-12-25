using Microsoft.Extensions.Logging;

namespace Watchpoint.History;

/// <summary>Log events of the history module (spec HIS §13, event ids 3200–3249). Bodies are never logged, only ids and kinds.</summary>
internal static partial class HistoryLog
{
    [LoggerMessage(EventId = 3201, Level = LogLevel.Information, Message = "History consumer {Consumer} started at sequence {Sequence}")]
    public static partial void ConsumerStarted(ILogger logger, string consumer, long sequence);

    [LoggerMessage(EventId = 3202, Level = LogLevel.Warning, Message = "History lag {LagSeconds} s for {Consumer}")]
    public static partial void Lag(ILogger logger, long lagSeconds, string consumer);

    [LoggerMessage(EventId = 3203, Level = LogLevel.Error, Message = "History write failed for {Consumer}: {Error}; retrying")]
    public static partial void WriteFailed(ILogger logger, string consumer, string error);

    [LoggerMessage(EventId = 3204, Level = LogLevel.Warning, Message = "History consumer {Consumer} skipped record {RecordId} of kind {Kind}: {Reason}")]
    public static partial void RecordSkipped(ILogger logger, string consumer, Guid recordId, string kind, string reason);

    [LoggerMessage(EventId = 3205, Level = LogLevel.Debug, Message = "History consumer {Consumer} skipped record {RecordId}: kind {Kind} (schema {Schema}) is not known to this node")]
    public static partial void UnknownKind(ILogger logger, string consumer, Guid recordId, string kind, int schema);

    [LoggerMessage(EventId = 3206, Level = LogLevel.Warning, Message = "History consumer {Consumer} stopped unexpectedly ({Error}); restarting")]
    public static partial void ConsumerRestarted(ILogger logger, string consumer, string error);

    [LoggerMessage(EventId = 3207, Level = LogLevel.Warning, Message = "History schema upkeep failed ({Error}); retrying")]
    public static partial void SchemaFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3210, Level = LogLevel.Information, Message = "Retention dropped {Chunks} chunks of {Table} older than {Limit}")]
    public static partial void RetentionDropped(ILogger logger, int chunks, string table, TimeSpan limit);

    [LoggerMessage(EventId = 3211, Level = LogLevel.Warning, Message = "History retention or compression pass failed ({Error}); retrying")]
    public static partial void RetentionFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3212, Level = LogLevel.Debug, Message = "Fallback aggregates refreshed: {Rows} rows across {Count} aggregates")]
    public static partial void AggregatesRefreshed(ILogger logger, long rows, int count);

    [LoggerMessage(EventId = 3213, Level = LogLevel.Warning, Message = "History retention setting {Category} '{Value}' is invalid ({Reason}); using the default")]
    public static partial void RetentionSettingInvalid(ILogger logger, string category, int value, string reason);

    [LoggerMessage(EventId = 3220, Level = LogLevel.Information, Message = "Archived {Rows} rows of {Table} for {Day}")]
    public static partial void Archived(ILogger logger, long rows, string table, DateOnly day);

    [LoggerMessage(EventId = 3221, Level = LogLevel.Warning, Message = "History archive failed ({Error}); the rows stay in the database; retrying")]
    public static partial void ArchiveFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3230, Level = LogLevel.Information, Message = "Privacy purge removed the personal data of {Rows} rows in {Days} days of history")]
    public static partial void PrivacyPurged(ILogger logger, long rows, int days);

    [LoggerMessage(EventId = 3231, Level = LogLevel.Warning, Message = "Privacy purge failed ({Error}); retrying")]
    public static partial void PrivacyFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3232, Level = LogLevel.Warning, Message = "Erasing a person from the history failed ({Error}), attempt {Attempt}; going on with what is left")]
    public static partial void PrivacyEraseRetried(ILogger logger, string error, int attempt);
}
