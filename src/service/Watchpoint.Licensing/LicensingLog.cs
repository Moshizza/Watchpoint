using Microsoft.Extensions.Logging;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing;

/// <summary>Log messages of the licensing module (event ids 3400-3499, spec LIC §12, README §8).</summary>
internal static partial class LicensingLog
{
    [LoggerMessage(EventId = 3400, Level = LogLevel.Information, Message = "Licence {LicenceId} v{Version} valid: {Edition}, {Units} units, state {State}")]
    public static partial void LicenceValid(ILogger logger, string licenceId, int version, string edition, decimal units, LicenceState state);

    [LoggerMessage(EventId = 3401, Level = LogLevel.Warning, Message = "Licence issue {Kind}: grace until {GraceUntil}")]
    public static partial void IssueGrace(ILogger logger, LicenceIssueKind kind, DateTimeOffset? graceUntil);

    [LoggerMessage(EventId = 3411, Level = LogLevel.Information, Message = "Licence {LicenceId} v{Version} imported by {User}")]
    public static partial void LicenceImported(ILogger logger, string licenceId, int version, Guid user);

    [LoggerMessage(EventId = 3420, Level = LogLevel.Warning, Message = "Clock rollback detected: now {Now}, max seen {MaxSeen}")]
    public static partial void ClockRollback(ILogger logger, DateTimeOffset now, DateTimeOffset maxSeen);

    [LoggerMessage(EventId = 3421, Level = LogLevel.Error, Message = "Licence validation failed")]
    public static partial void ValidationFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3422, Level = LogLevel.Error, Message = "Licence usage recompute failed")]
    public static partial void UsageRecomputeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3423, Level = LogLevel.Warning, Message = "The licence state could not be stored")]
    public static partial void StateNotStored(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3424, Level = LogLevel.Warning, Message = "A notice about the licence ({Kind}) could not be sent; it is tried again")]
    public static partial void NoticeNotSent(ILogger logger, Contracts.LicenceNoticeKind kind, Exception? exception);

    [LoggerMessage(EventId = 3425, Level = LogLevel.Error, Message = "The notices about the licence could not be looked at")]
    public static partial void NoticesFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3426, Level = LogLevel.Warning, Message = "The system clock changed from {Before} to {After} (found at the start: {AtStart}; further changes: {More})")]
    public static partial void ClockChanged(ILogger logger, DateTimeOffset before, DateTimeOffset after, bool atStart, int more);

    [LoggerMessage(EventId = 3427, Level = LogLevel.Warning, Message = "A change of the system clock could not be told; it is tried again")]
    public static partial void ClockChangeNotTold(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3428, Level = LogLevel.Warning, Message = "The licence records of node {Node} start anew: {Reason}")]
    public static partial void RecordsStarted(ILogger logger, string node, string reason);

    [LoggerMessage(EventId = 3429, Level = LogLevel.Warning, Message = "The device units of the licence do not agree: {First} in the registry, {Second} in the database")]
    public static partial void CountsDiffer(ILogger logger, decimal first, decimal second);

    [LoggerMessage(EventId = 3430, Level = LogLevel.Warning, Message = "The limits of the licence do not agree: {First} evaluated, {Second} read from the licence")]
    public static partial void LimitsDiffer(ILogger logger, string first, string second);

    [LoggerMessage(EventId = 3431, Level = LogLevel.Warning, Message = "Another machine writes the licence records as node {Node}")]
    public static partial void OtherMachine(ILogger logger, string node);

    [LoggerMessage(EventId = 3434, Level = LogLevel.Warning, Message = "A copy of the licence record does not verify on node {Node} and was made good from another one: {Copy}")]
    public static partial void RecordRepaired(ILogger logger, string node, string copy);

    [LoggerMessage(EventId = 3435, Level = LogLevel.Warning, Message = "The mobile users could not be counted; the sign-in is allowed")]
    public static partial void MobileUsersNotCounted(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3436, Level = LogLevel.Information, Message = "Parts of the hardware that node {Node} cannot name for the licence: {Parts}")]
    public static partial void PartsAbsent(ILogger logger, string node, string parts);

    [LoggerMessage(EventId = 3437, Level = LogLevel.Warning, Message = "The check-in of licence {LicenceId} with the portal failed: {Reason}; it is tried again")]
    public static partial void CheckInFailed(ILogger logger, string licenceId, CheckInFailure reason);

    [LoggerMessage(EventId = 3438, Level = LogLevel.Warning, Message = "Whether {Option} is used could not be looked at; the licence goes on without it")]
    public static partial void OptionNotLookedAt(ILogger logger, string option, Exception exception);

    [LoggerMessage(EventId = 3433, Level = LogLevel.Warning, Message = "A warning about the licence could not be handed over; it is tried again")]
    public static partial void WarningNotSent(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3432, Level = LogLevel.Warning, Message = "The security chip of this server cannot be used; it is asked again at every evaluation of the licence")]
    public static partial void ChipUnusable(ILogger logger, Exception exception);
}
