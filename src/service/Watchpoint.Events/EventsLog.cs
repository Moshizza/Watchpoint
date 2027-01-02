using Microsoft.Extensions.Logging;

namespace Watchpoint.Events;

/// <summary>Log events of the events module (spec EVT §10, event ids 2500–2549).</summary>
internal static partial class EventsLog
{
    [LoggerMessage(EventId = 2501, Level = LogLevel.Information, Message = "System event catalogue: {Count} definitions")]
    public static partial void Catalogue(ILogger logger, int count);

    [LoggerMessage(EventId = 2510, Level = LogLevel.Debug, Message = "Derived {Kind} for {EntityId}")]
    public static partial void Derived(ILogger logger, string kind, Guid entityId);

    [LoggerMessage(EventId = 2520, Level = LogLevel.Information, Message = "Export {JobId} completed: {Rows} rows")]
    public static partial void ExportCompleted(ILogger logger, Guid jobId, int rows);

    [LoggerMessage(EventId = 2534, Level = LogLevel.Information, Message = "Privacy request {Action} finished: {Outcome}, {Rows} rows")]
    public static partial void SubjectRequestFinished(ILogger logger, string action, Watchpoint.Audit.Contracts.AuditOutcome outcome, long rows);

    [LoggerMessage(EventId = 2530, Level = LogLevel.Debug, Message = "Event record {RecordId} of kind {Kind} could not be projected")]
    public static partial void ProjectionFailed(ILogger logger, Exception exception, Guid recordId, string kind);

    [LoggerMessage(EventId = 2535, Level = LogLevel.Warning, Message = "The events that the history has not written yet could not be read from the log: a live list may miss some of them")]
    public static partial void UnstoredNotRead(ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 2531, Level = LogLevel.Warning, Message = "Live system event feed stopped; restarting")]
    public static partial void FeedStopped(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2536, Level = LogLevel.Warning, Message = "The audit did not take a record about personal data that was looked at; it is tried again")]
    public static partial void ViewNotAudited(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2537, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void ViewsLost(ILogger logger, string action, long lost);
}
