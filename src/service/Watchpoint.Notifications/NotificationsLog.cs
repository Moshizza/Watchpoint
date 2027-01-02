using Microsoft.Extensions.Logging;

namespace Watchpoint.Notifications;

/// <summary>Log events of the module (spec NOT §14, range 3100–3199).</summary>
internal static partial class NotificationsLog
{
    [LoggerMessage(EventId = 3100, Level = LogLevel.Debug, Message = "Notification request {RequestId} kind {Kind}: {Messages} messages")]
    public static partial void Routed(ILogger logger, Guid requestId, string kind, int messages);

    [LoggerMessage(EventId = 3101, Level = LogLevel.Debug, Message = "Notification request {RequestId}: recipient {Recipient} skipped on {Channel} ({Reason})")]
    public static partial void RecipientSkipped(ILogger logger, Guid requestId, string recipient, Watchpoint.Notifications.Contracts.ChannelKind? channel, string reason);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Information, Message = "Notification request {RequestId} kind {Kind} suppressed by maintenance ({Mode})")]
    public static partial void SuppressedByMaintenance(ILogger logger, Guid requestId, string kind, Watchpoint.Maintenance.Contracts.MaintenanceNotificationMode mode);

    [LoggerMessage(EventId = 3110, Level = LogLevel.Information, Message = "Message {MessageId} sent via {Channel}")]
    public static partial void Sent(ILogger logger, Guid messageId, string channel);

    [LoggerMessage(EventId = 3111, Level = LogLevel.Warning, Message = "Message {MessageId} via {Channel} failed ({Outcome}): {Error}; attempt {Attempt}")]
    public static partial void Failed(ILogger logger, Guid messageId, string channel, string outcome, string? error, int attempt);

    [LoggerMessage(EventId = 3112, Level = LogLevel.Error, Message = "Message {MessageId} dead-lettered")]
    public static partial void DeadLettered(ILogger logger, Guid messageId);

    [LoggerMessage(EventId = 3113, Level = LogLevel.Information, Message = "Message {MessageId} falls back from {From} to {To}")]
    public static partial void FellBack(ILogger logger, Guid messageId, Watchpoint.Notifications.Contracts.ChannelKind from, Watchpoint.Notifications.Contracts.ChannelKind to);

    [LoggerMessage(EventId = 3114, Level = LogLevel.Warning, Message = "Alarm timeline record of alarm {AlarmId} could not be written")]
    public static partial void TimelineFailed(ILogger logger, Exception exception, Guid alarmId);

    [LoggerMessage(EventId = 3115, Level = LogLevel.Warning, Message = "Delivery worker {Channel} failed; retrying")]
    public static partial void WorkerFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(EventId = 3116, Level = LogLevel.Information, Message = "Purged {Count} notification messages older than {Before}")]
    public static partial void Purged(ILogger logger, int count, DateTimeOffset before);

    [LoggerMessage(EventId = 3117, Level = LogLevel.Warning, Message = "Delivery callback of {Provider} refused: invalid signature")]
    public static partial void CallbackRefused(ILogger logger, string provider);

    [LoggerMessage(EventId = 3118, Level = LogLevel.Warning, Message = "Notification hook of {Source} failed")]
    public static partial void HookFailed(ILogger logger, Exception exception, string source);

    [LoggerMessage(EventId = 3119, Level = LogLevel.Warning, Message = "A message about alarm {AlarmId} reached nobody ({Reason})")]
    public static partial void NobodyReached(ILogger logger, Guid alarmId, string reason);

    [LoggerMessage(EventId = 3122, Level = LogLevel.Warning, Message = "On-call roster {RosterId} of a message does not exist")]
    public static partial void RosterUnknown(ILogger logger, Guid rosterId);

    [LoggerMessage(EventId = 3120, Level = LogLevel.Warning, Message = "Quota of {Channel} reached ({Limit}; critical: {Critical})")]
    public static partial void QuotaReached(ILogger logger, string channel, string limit, bool critical);

    [LoggerMessage(EventId = 3121, Level = LogLevel.Error, Message = "A summary of {Channel} could not be made; it is tried again")]
    public static partial void SummaryFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(EventId = 3123, Level = LogLevel.Warning, Message = "The next call of a roster for alarm {AlarmId} failed; it is tried again")]
    public static partial void RosterCallFailed(ILogger logger, Exception exception, Guid alarmId);

    [LoggerMessage(EventId = 3124, Level = LogLevel.Warning, Message = "Template {Key} for SMS or push uses personal data; the shipped text is sent instead")]
    public static partial void TemplateNotForSms(ILogger logger, string key);

    [LoggerMessage(EventId = 3140, Level = LogLevel.Warning, Message = "Push relay: {Problem}")]
    public static partial void PushProblem(ILogger logger, string problem);

    [LoggerMessage(EventId = 3141, Level = LogLevel.Information, Message = "Push relay: answers the site again")]
    public static partial void PushWell(ILogger logger);

    [LoggerMessage(EventId = 3142, Level = LogLevel.Error, Message = "Push relay: the registration of the site by user {UserId} could not be written in the audit")]
    public static partial void PushNotAudited(ILogger logger, Exception exception, Guid userId);

    [LoggerMessage(EventId = 3130, Level = LogLevel.Warning, Message = "GSM modem {Instance}: {Status} (signal {Signal})")]
    public static partial void ModemFault(ILogger logger, string instance, string status, int? signal);
}
