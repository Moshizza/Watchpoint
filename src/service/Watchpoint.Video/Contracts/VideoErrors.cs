using Watchpoint.Kernel.Results;

namespace Watchpoint.Video.Contracts;

/// <summary>The error codes of video (spec VID §12). Those of a connector are in <see cref="Integration.Abstractions.Features.Video.VideoProviderErrors"/>.</summary>
public static class VideoErrors
{
    /// <summary>The ticket is unknown, used, or not for this client.</summary>
    public const string TicketInvalid = "video.ticket.invalid";

    /// <summary>The ticket was not used in time.</summary>
    public const string TicketExpired = "video.ticket.expired";

    /// <summary>The person has as many streams as allowed.</summary>
    public const string LimitReached = "video.limit.reached";

    /// <summary>The media gateway of this node does not run.</summary>
    public const string GatewayUnavailable = "video.gateway.unavailable";

    /// <summary>The client cannot show the codec of the stream.</summary>
    public const string CodecUnsupported = "video.codec.unsupported";

    /// <summary>The recording is older than the person may look back.</summary>
    public const string LookbackExceeded = "video.playback.lookback_exceeded";

    /// <summary>The node plays as many recordings as it may.</summary>
    public const string PlaybackLimitReached = "video.playback.limit_reached";

    /// <summary>The person took as many pictures of the camera as they may in a minute.</summary>
    public const string SnapshotLimitReached = "video.snapshot.limit_reached";

    /// <summary>The person has as many exports that did not end as they may.</summary>
    public const string ExportLimitReached = "video.export.limit_reached";

    /// <summary>The person has no such export.</summary>
    public const string ExportNotFound = "video.export.not_found";

    /// <summary>The cameras of an export belong to several systems.</summary>
    public const string ExportSeveralSystems = "video.export.several_systems";

    /// <summary>The range of an export is longer than allowed.</summary>
    public const string ExportTooLong = "video.export.too_long";

    /// <summary>The system made no file, or it could not be fetched.</summary>
    public const string ExportFailed = "video.export.failed";

    /// <summary>The person lost the right while the export was made.</summary>
    public const string ExportRightLost = "video.export.right_lost";

    /// <summary>The node stopped while it asked the system: nobody knows whether it began, and it is not asked twice.</summary>
    public const string ExportInterrupted = "video.export.interrupted";

    /// <summary>The second person refused the export.</summary>
    public const string ExportRejected = "video.export.rejected";

    /// <summary>Nobody decided about the export in time.</summary>
    public const string ExportApprovalExpired = "video.export.approval.expired";

    /// <summary>The export does not wait for a second person.</summary>
    public const string ExportApprovalNotPending = "video.export.approval.not_pending";

    /// <summary>Who asked for an export does not approve it.</summary>
    public const string ExportApprovalSelf = "video.export.approval.self_forbidden";

    /// <summary>The second person lost the right before the export began.</summary>
    public const string ExportApproverRightLost = "video.export.approval.right_lost";

    internal static Error ExportApprovalNotPendingError() => Error.Conflict(ExportApprovalNotPending);

    internal static Error ExportApprovalSelfError() => Error.Forbidden(ExportApprovalSelf);

    internal static Error ExportLimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, ExportLimitReached, ("max", max));

    internal static Error ExportNotFoundError(Guid id) => Error.NotFound(ExportNotFound, ("id", id.ToString("D")));

    internal static Error ExportSeveralSystemsError() => Error.Unprocessable(ExportSeveralSystems);

    internal static Error ExportTooLongError(TimeSpan longest) => Error.Unprocessable(ExportTooLong, ("minutes", (long)longest.TotalMinutes));

    internal static Error SnapshotLimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, SnapshotLimitReached, ("max", max));

    internal static Error LookbackExceededError(DateTimeOffset earliest) => Error.Forbidden(LookbackExceeded, ("earliest", earliest.ToString("o")));

    internal static Error PlaybackLimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, PlaybackLimitReached, ("max", max));

    internal static Error TicketInvalidError() => Error.Forbidden(TicketInvalid);

    internal static Error TicketExpiredError() => Error.Forbidden(TicketExpired);

    internal static Error LimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, LimitReached, ("max", max));

    internal static Error GatewayUnavailableError() => Error.Unavailable(GatewayUnavailable);
}
