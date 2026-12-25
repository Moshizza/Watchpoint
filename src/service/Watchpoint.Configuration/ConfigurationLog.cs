using Microsoft.Extensions.Logging;

namespace Watchpoint.Configuration;

/// <summary>Log messages of the configuration module, event ids 1300–1399 (spec CFG §12).</summary>
internal static partial class ConfigurationLog
{
    [LoggerMessage(EventId = 1301, Level = LogLevel.Information, Message = "Draft {DraftId} published as version {Version} by {UserId}: {Summary}")]
    public static partial void Published(ILogger logger, Guid draftId, long version, Guid userId, string summary);

    [LoggerMessage(EventId = 1302, Level = LogLevel.Warning, Message = "Publish of draft {DraftId} rejected: {Code}")]
    public static partial void Rejected(ILogger logger, Guid draftId, string code);

    [LoggerMessage(EventId = 1303, Level = LogLevel.Error, Message = "Publish of draft {DraftId} failed and was rolled back: {Error}")]
    public static partial void Failed(ILogger logger, Exception? exception, Guid draftId, string error);

    [LoggerMessage(EventId = 1304, Level = LogLevel.Error, Message = "CompleteApply failed in module {Module} for version {Version} (in-memory state will be reloaded)")]
    public static partial void CompleteFailed(ILogger logger, Exception exception, string module, long version);

    [LoggerMessage(EventId = 1305, Level = LogLevel.Error, Message = "Reload of module {Module} failed for version {Version}")]
    public static partial void ReloadFailed(ILogger logger, Exception exception, string module, long version);

    [LoggerMessage(EventId = 1306, Level = LogLevel.Error, Message = "Version {Version} committed but its config.published record or audit failed")]
    public static partial void AnnounceFailed(ILogger logger, Exception exception, long version);

    [LoggerMessage(EventId = 1307, Level = LogLevel.Warning, Message = "Scheduled publish of draft {DraftId} failed: {Code}")]
    public static partial void ScheduledFailed(ILogger logger, Guid draftId, string code);

    [LoggerMessage(EventId = 1308, Level = LogLevel.Warning, Message = "The secrets of draft {DraftId}, published as version {Version}, could not be deleted from the vault")]
    public static partial void DraftSecretsKept(ILogger logger, Exception exception, Guid draftId, long version);

    [LoggerMessage(EventId = 1309, Level = LogLevel.Error, Message = "Could not audit {Action} of {Id}")]
    public static partial void AuditFailed(ILogger logger, Exception exception, string action, Guid id);

    [LoggerMessage(EventId = 1310, Level = LogLevel.Information, Message = "Rollback draft {DraftId} created from version {Version}")]
    public static partial void RollbackCreated(ILogger logger, Guid draftId, long version);

    [LoggerMessage(EventId = 1320, Level = LogLevel.Warning, Message = "Soft lock of {Type} {ObjectId} held by {Holder} broken by {UserId}: {Reason}")]
    public static partial void LockBroken(ILogger logger, string type, Guid objectId, Guid holder, Guid userId, string reason);

    [LoggerMessage(EventId = 1321, Level = LogLevel.Information, Message = "Import into draft {DraftId} by {UserId}: {Creates} creates, {Updates} updates")]
    public static partial void Imported(ILogger logger, Guid draftId, Guid userId, int creates, int updates);

    [LoggerMessage(EventId = 1331, Level = LogLevel.Warning, Message = "The publish of draft {DraftId} as version {Version} was interrupted by the stop of its node, and is finished now")]
    public static partial void InterruptedFinished(ILogger logger, Guid draftId, long version);

    [LoggerMessage(EventId = 1332, Level = LogLevel.Warning, Message = "The publish of draft {DraftId} was interrupted by the stop of its node before anything was applied; the draft is {Status} again")]
    public static partial void InterruptedReopened(ILogger logger, Guid draftId, Contracts.DraftStatus status);

    [LoggerMessage(EventId = 1333, Level = LogLevel.Error, Message = "Could not settle interrupted publishes; tried again in a minute")]
    public static partial void RecoveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1337, Level = LogLevel.Error, Message = "Could not settle the interrupted publish of draft {DraftId}; tried again in a minute")]
    public static partial void RecoveryOfDraftFailed(ILogger logger, Exception exception, Guid draftId);

    [LoggerMessage(EventId = 1334, Level = LogLevel.Warning, Message = "Publish of draft {DraftId} not started: the configuration of {Module} changed on another node and could not be read")]
    public static partial void NotCurrent(ILogger logger, Exception exception, Guid draftId, string module);

    [LoggerMessage(EventId = 1335, Level = LogLevel.Information, Message = "Publish of draft {DraftId}, attempt {Attempt}: the same modules were written elsewhere since the check")]
    public static partial void PublishAgain(ILogger logger, Guid draftId, int attempt);

    [LoggerMessage(EventId = 1336, Level = LogLevel.Warning, Message = "Could not find out whether another node caused the refusal of a publish")]
    public static partial void RevisionsUnread(ILogger logger, Exception exception);
}
