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

    internal static Error SnapshotLimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, SnapshotLimitReached, ("max", max));

    internal static Error LookbackExceededError(DateTimeOffset earliest) => Error.Forbidden(LookbackExceeded, ("earliest", earliest.ToString("o")));

    internal static Error PlaybackLimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, PlaybackLimitReached, ("max", max));

    internal static Error TicketInvalidError() => Error.Forbidden(TicketInvalid);

    internal static Error TicketExpiredError() => Error.Forbidden(TicketExpired);

    internal static Error LimitReachedError(int max) => Error.Create(ErrorKind.TooManyRequests, LimitReached, ("max", max));

    internal static Error GatewayUnavailableError() => Error.Unavailable(GatewayUnavailable);
}
