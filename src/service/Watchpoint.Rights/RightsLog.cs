using Microsoft.Extensions.Logging;

namespace Watchpoint.Rights;

internal static partial class RightsLog
{
    [LoggerMessage(EventId = 2801, Level = LogLevel.Information, Message = "Rights changed for {Count} users (version {Version})")]
    public static partial void RightsChanged(ILogger logger, int count, long version);

    [LoggerMessage(EventId = 2820, Level = LogLevel.Warning, Message = "Escalation denied for {Actor}: {Permission} ({Reason})")]
    public static partial void EscalationDenied(ILogger logger, Guid actor, string permission, string reason);

    [LoggerMessage(EventId = 2802, Level = LogLevel.Warning, Message = "Could not publish rights.changed")]
    public static partial void PublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2803, Level = LogLevel.Warning, Message = "Could not apply the grant schedules; tried again")]
    public static partial void ScheduleWatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2804, Level = LogLevel.Warning, Message = "{Count} users who are not administrators can publish configuration (config.publish)")]
    public static partial void ConfigurationPublishers(ILogger logger, int count);

    [LoggerMessage(EventId = 2805, Level = LogLevel.Warning, Message = "Could not read the rights that other nodes changed; tried again")]
    public static partial void RightsReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2806, Level = LogLevel.Error, Message = "Rights not read for {Seconds} s: only the operation side stays open")]
    public static partial void RightsUnconfirmed(ILogger logger, double seconds);

    [LoggerMessage(EventId = 2807, Level = LogLevel.Information, Message = "Rights read again: everything is open again")]
    public static partial void RightsConfirmed(ILogger logger);

    [LoggerMessage(EventId = 2810, Level = LogLevel.Information, Message = "Rights copy {OperationId} by {Actor}: {Targets} targets, +{Added} −{Removed} ~{Changed}")]
    public static partial void CopyApplied(ILogger logger, Guid operationId, Guid actor, int targets, int added, int removed, int changed);

    [LoggerMessage(EventId = 2811, Level = LogLevel.Information, Message = "Rights copy {OperationId} undone by {Actor}")]
    public static partial void CopyUndone(ILogger logger, Guid operationId, Guid actor);

    [LoggerMessage(EventId = 2812, Level = LogLevel.Warning, Message = "Rights copy {OperationId}: fields of {Target} not written ({Code})")]
    public static partial void CopyFieldsFailed(ILogger logger, Guid operationId, Guid target, string code);

    [LoggerMessage(EventId = 2821, Level = LogLevel.Warning, Message = "The audit did not take a record about rights or a group; it is tried again")]
    public static partial void AuditWaits(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2822, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void AuditLost(ILogger logger, string action, long lost);
}
