using Microsoft.Extensions.Logging;
using Watchpoint.Maintenance.Contracts;

namespace Watchpoint.Maintenance;

internal static partial class MaintenanceLog
{
    [LoggerMessage(EventId = 3750, Level = LogLevel.Warning, Message = "Maintenance {Id} started by {User} scope {Scope} until {ExpectedEnd}: {Reason}")]
    public static partial void Started(ILogger logger, Guid id, Guid user, string scope, DateTimeOffset expectedEnd, string reason);

    [LoggerMessage(EventId = 3751, Level = LogLevel.Information, Message = "Maintenance {Id} extended to {ExpectedEnd}")]
    public static partial void Extended(ILogger logger, Guid id, DateTimeOffset expectedEnd);

    [LoggerMessage(EventId = 3752, Level = LogLevel.Information, Message = "Maintenance {Id} ended ({EndReason})")]
    public static partial void Ended(ILogger logger, Guid id, MaintenanceEndReason endReason);

    [LoggerMessage(EventId = 3753, Level = LogLevel.Information, Message = "Closed {Count} operation sessions for maintenance {Id}")]
    public static partial void SessionsClosed(ILogger logger, int count, Guid id);

    [LoggerMessage(EventId = 3754, Level = LogLevel.Information, Message = "Maintenance {Id}, changed on another node, is in force here (active: {Active}, until {ExpectedEnd})")]
    public static partial void Followed(ILogger logger, Guid id, bool active, DateTimeOffset expectedEnd);

    [LoggerMessage(EventId = 3760, Level = LogLevel.Warning, Message = "Maintenance {Id} overdue since {ExpectedEnd}")]
    public static partial void Overdue(ILogger logger, Guid id, DateTimeOffset expectedEnd);

    [LoggerMessage(EventId = 3761, Level = LogLevel.Error, Message = "The reminders or the end of maintenance {Id} failed; tried again in 30 s")]
    public static partial void TimerFailed(ILogger logger, Exception exception, Guid? id);

    [LoggerMessage(EventId = 3762, Level = LogLevel.Warning, Message = "The audit did not take a record about the end of a maintenance; it is tried again")]
    public static partial void AuditWaits(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3763, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void AuditLost(ILogger logger, string action, long lost);
}
