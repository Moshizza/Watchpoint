using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;

namespace Watchpoint.Federation;

internal static partial class FederationLog
{
    [LoggerMessage(EventId = 3600, Level = LogLevel.Information, Message = "Federation link {LinkId} to {Peer} connected (session {Session}, version {Version}, protocol {Protocol})")]
    public static partial void Connected(ILogger logger, Guid linkId, string peer, long session, string version, int protocol);

    [LoggerMessage(EventId = 3601, Level = LogLevel.Warning, Message = "Federation link {LinkId} disconnected: {Reason}")]
    public static partial void Disconnected(ILogger logger, Guid linkId, string reason);

    [LoggerMessage(EventId = 3603, Level = LogLevel.Error,
        Message = "Federation link {LinkId}: the log {Log} no longer has {Records} records that the central has not stored (log replaced: {Replaced}); it gets what is open and now, not what happened")]
    public static partial void Gap(ILogger logger, Guid linkId, string log, long records, bool replaced);

    [LoggerMessage(EventId = 3608, Level = LogLevel.Warning, Message = "Federation link {LinkId}: sending {Log} stopped; it goes on from the same place in a few seconds")]
    public static partial void FeedFailed(ILogger logger, Exception exception, Guid linkId, string log);

    [LoggerMessage(EventId = 3609, Level = LogLevel.Error, Message = "Record {RecordId} cannot be read and is not sent over federation link {LinkId}")]
    public static partial void RecordNotSent(ILogger logger, Exception exception, Guid recordId, Guid linkId);

    [LoggerMessage(EventId = 3641, Level = LogLevel.Information, Message = "The central of federation link {LinkId} has confirmed {Count} erases")]
    public static partial void ErasuresConfirmed(ILogger logger, int count, Guid linkId);

    [LoggerMessage(EventId = 3642, Level = LogLevel.Warning, Message = "Erases that no central has to be told any more could not be forgotten; tried again later")]
    public static partial void ErasuresNotSwept(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3643, Level = LogLevel.Warning, Message = "What came over federation link {LinkId} could not be stored; tried again in a few seconds, and the other site waits")]
    public static partial void BatchNotStored(ILogger logger, Exception exception, Guid linkId);

    [LoggerMessage(EventId = 3644, Level = LogLevel.Warning, Message = "Item {ItemId} of federation link {LinkId} cannot be read and is left out")]
    public static partial void ItemNotRead(ILogger logger, string itemId, Guid linkId);

    [LoggerMessage(EventId = 3645, Level = LogLevel.Error, Message = "More than {Limit} of {Kind} came over federation link {LinkId}; what is more is left out")]
    public static partial void TooManyRows(ILogger logger, int limit, string kind, Guid linkId);

    [LoggerMessage(EventId = 3609, EventName = "ItemTooLarge", Level = LogLevel.Error, Message = "Item {ItemId} has {Bytes} bytes, too many for a message, and is not sent over federation link {LinkId}")]
    public static partial void ItemTooLarge(ILogger logger, string itemId, int bytes, Guid linkId);

    [LoggerMessage(EventId = 3604, Level = LogLevel.Warning, Message = "The clock of {Peer} on federation link {LinkId} differs by {Seconds} s from the one of this node")]
    public static partial void ClockDiffers(ILogger logger, string peer, Guid linkId, int seconds);

    [LoggerMessage(EventId = 3605, Level = LogLevel.Debug, Message = "Federation link {LinkId}: {Address} does not answer")]
    public static partial void NoAnswer(ILogger logger, Exception exception, Guid linkId, string address);

    [LoggerMessage(EventId = 3606, Level = LogLevel.Warning, Message = "The state of federation link {LinkId} could not be stored; the link goes on")]
    public static partial void StateNotStored(ILogger logger, Exception exception, Guid linkId);

    [LoggerMessage(EventId = 3607, Level = LogLevel.Error, Message = "Dialling federation link {LinkId} failed; tried again")]
    public static partial void DiallingFailed(ILogger logger, Exception exception, Guid linkId);

    [LoggerMessage(EventId = 3630, Level = LogLevel.Information, Message = "Invitation for federation link {LinkId} created, valid until {ExpiresAt}")]
    public static partial void Invited(ILogger logger, Guid linkId, DateTimeOffset expiresAt);

    [LoggerMessage(EventId = 3631, Level = LogLevel.Information, Message = "Federation link {LinkId} paired with site {Site} (CA {Fingerprint}): {Status}")]
    public static partial void Paired(ILogger logger, Guid linkId, Guid site, string fingerprint, FederationLinkStatus status);

    [LoggerMessage(EventId = 3632, Level = LogLevel.Warning, Message = "Request to pair from {Address} refused: {Reason}")]
    public static partial void PairRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 3633, Level = LogLevel.Information, Message = "Federation link {LinkId} is now {Status}")]
    public static partial void StatusChanged(ILogger logger, Guid linkId, FederationLinkStatus status);

    [LoggerMessage(EventId = 3634, Level = LogLevel.Information, Message = "Listening for other sites on {Address}")]
    public static partial void Listening(ILogger logger, string address);

    [LoggerMessage(EventId = 3635, Level = LogLevel.Information, Message = "No link needs the listener for other sites any more; it is closed")]
    public static partial void Closed(ILogger logger);

    [LoggerMessage(EventId = 3636, Level = LogLevel.Error, Message = "The listener for other sites on {Addresses} could not be opened, closed or renewed; tried again within an hour")]
    public static partial void ListenerFailed(ILogger logger, Exception exception, string addresses);

    [LoggerMessage(EventId = 3637, Level = LogLevel.Warning, Message = "{Address} did not answer the request to pair: {Reason}")]
    public static partial void PairingFailed(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 3638, Level = LogLevel.Warning, Message = "The audit did not take a record about a federation link; it is tried again")]
    public static partial void AuditWaits(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3639, Level = LogLevel.Error, Message = "The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start")]
    public static partial void AuditLost(ILogger logger, string action, long lost);

    [LoggerMessage(EventId = 3640, Level = LogLevel.Warning, Message = "Federation link {LinkId} was changed, but the links could not be read again; the next change does it")]
    public static partial void NotReadAgain(ILogger logger, Exception exception, Guid linkId);
}
