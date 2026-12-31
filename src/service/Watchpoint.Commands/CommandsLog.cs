using Microsoft.Extensions.Logging;

namespace Watchpoint.Commands;

/// <summary>Log messages of the commands module, event ids 2400–2499 (spec CMD §14).</summary>
internal static partial class CommandsLog
{
    [LoggerMessage(EventId = 2401, Level = LogLevel.Information, Message = "Command {CommandId} {Path} on {DeviceId} by {Issuer}: {State}")]
    public static partial void Transition(ILogger logger, Guid commandId, string path, Guid deviceId, Internal.IssuerText issuer, Contracts.CommandState state);

    [LoggerMessage(EventId = 2410, Level = LogLevel.Warning, Message = "Command {CommandId} failed: {Category} {MessageKey} {VendorCode}")]
    public static partial void Failed(ILogger logger, Guid commandId, string category, string messageKey, string? vendorCode);

    [LoggerMessage(EventId = 2411, Level = LogLevel.Warning, Message = "Command {CommandId} timed out after {TimeoutMs} ms")]
    public static partial void TimedOut(ILogger logger, Guid commandId, long timeoutMs);

    [LoggerMessage(EventId = 2412, Level = LogLevel.Warning, Message = "Command {CommandId} not verified")]
    public static partial void NotVerified(ILogger logger, Guid commandId);

    [LoggerMessage(EventId = 2413, Level = LogLevel.Warning, Message = "Command {CommandId}: the connector threw instead of returning a result")]
    public static partial void ConnectorThrew(ILogger logger, Exception exception, Guid commandId);

    [LoggerMessage(EventId = 2430, Level = LogLevel.Information, Message = "Group {GroupId} completed: {Counters}")]
    public static partial void GroupCompleted(ILogger logger, Guid groupId, Contracts.CommandGroupCounters counters);

    [LoggerMessage(EventId = 2441, Level = LogLevel.Warning, Message = "Group {GroupId}: a group record could not be appended")]
    public static partial void GroupRecordFailed(ILogger logger, Exception exception, Guid groupId);

    [LoggerMessage(EventId = 2445, Level = LogLevel.Warning, Message = "The group records could not be read; they are read again in 5 s")]
    public static partial void GroupsNotFollowed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2446, Level = LogLevel.Warning, Message = "The record {Kind} with number {Sequence} cannot be read; it is left out")]
    public static partial void GroupRecordUnreadable(ILogger logger, Exception exception, string kind, long sequence);

    [LoggerMessage(EventId = 2447, Level = LogLevel.Warning,
        Message = "Group {GroupId}: {Count} commands were never requested, the node that took the request was gone; their time is over, they are recorded and not sent")]
    public static partial void ChildrenMissing(ILogger logger, Guid groupId, int count);

    [LoggerMessage(EventId = 2448, Level = LogLevel.Warning, Message = "The commands missing in a group could not be recorded; tried again in 30 s")]
    public static partial void MissingNotRequested(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2449, Level = LogLevel.Information, Message = "The client keys of {Count} commands were read from the event log, {ElapsedMs} ms after it was needed")]
    public static partial void KeysRead(ILogger logger, int count, long elapsedMs);

    [LoggerMessage(EventId = 2450, Level = LogLevel.Warning,
        Message = "The client keys of earlier commands could not be read from the event log for {Seconds} s: requests with a key this node does not know are refused; it goes on trying")]
    public static partial void KeysNotRead(ILogger logger, Exception exception, long seconds);

    [LoggerMessage(EventId = 2440, Level = LogLevel.Error, Message = "Command dispatch of connection {ConnectionId} failed")]
    public static partial void DispatchFailed(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(EventId = 2442, Level = LogLevel.Debug, Message = "Command {CommandId} waits for an owner of partition {Partition}")]
    public static partial void HandedOver(ILogger logger, Guid commandId, int partition);

    [LoggerMessage(EventId = 2443, Level = LogLevel.Warning, Message = "A record about a command could not be written to the audit; it is tried again unless it could not be made")]
    public static partial void AuditFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2444, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void AuditLost(ILogger logger, string action, long lost);

    [LoggerMessage(EventId = 2420, Level = LogLevel.Debug, Message = "Ignored late transition {Kind} for command {CommandId} in state {State}")]
    public static partial void IgnoredTransition(ILogger logger, string kind, Guid commandId, string state);
}
