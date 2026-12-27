using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Features.Video;

namespace Watchpoint.Video;

/// <summary>The log messages of video (spec VID §12, events 3300–3359). An address of a stream is never one of their values.</summary>
internal static partial class VideoLog
{
    [LoggerMessage(EventId = 3300, Level = LogLevel.Information, Message = "Media gateway {Version} answers (WebRTC port {Port})")]
    public static partial void GatewayUp(ILogger logger, string version, int port);

    [LoggerMessage(EventId = 3301, Level = LogLevel.Error, Message = "Media gateway does not answer: {Reason}")]
    public static partial void GatewayDown(ILogger logger, string reason);

    [LoggerMessage(EventId = 3302, Level = LogLevel.Information, Message = "No media gateway: {Path} is not there; this node shows no video")]
    public static partial void GatewayMissing(ILogger logger, string path);

    [LoggerMessage(EventId = 3303, Level = LogLevel.Error, Message = "Media gateway is started again: {Viewers} viewers did not end within {Seconds} s")]
    public static partial void GatewayForcedRestart(ILogger logger, int viewers, int seconds);

    [LoggerMessage(EventId = 3310, Level = LogLevel.Debug, Message = "Stream of camera {Camera} registered ({Profile})")]
    public static partial void StreamRegistered(ILogger logger, Guid camera, StreamProfile profile);

    [LoggerMessage(EventId = 3311, Level = LogLevel.Warning, Message = "Stream source for {Camera} failed: {Error}")]
    public static partial void SourceFailed(ILogger logger, Guid camera, string error);

    [LoggerMessage(EventId = 3314, Level = LogLevel.Warning, Message = "The media gateway did not confirm the end of a stream of camera {Camera}; it is watched")]
    public static partial void EndNotConfirmed(ILogger logger, Guid camera);

    [LoggerMessage(EventId = 3313, Level = LogLevel.Warning, Message = "Streams could not be tidied: {Error}")]
    public static partial void TidyFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3315, Level = LogLevel.Error, Message = "The watch over the media gateway failed and goes on: {Error}")]
    public static partial void WatchFailed(ILogger logger, string error);

    [LoggerMessage(EventId = 3316, Level = LogLevel.Error, Message = "What {User} saw of the recording of camera {Camera}, {From} to {To}, is not in the audit trail: {Error}")]
    public static partial void PlaybackNotAudited(ILogger logger, Guid camera, Guid user, DateTimeOffset from, DateTimeOffset to, string error);

    [LoggerMessage(EventId = 3312, Level = LogLevel.Information, Message = "Stream of camera {Camera} for {User} ended: {Reason}")]
    public static partial void ViewerEnded(ILogger logger, Guid camera, Guid user, string reason);

    [LoggerMessage(EventId = 3330, Level = LogLevel.Information, Message = "Export {ExportId} of {Cameras} cameras ready ({Bytes} bytes)")]
    public static partial void ExportReady(ILogger logger, Guid exportId, int cameras, long bytes);

    [LoggerMessage(EventId = 3331, Level = LogLevel.Warning, Message = "Export {ExportId} ended without a file: {Error}")]
    public static partial void ExportEnded(ILogger logger, Guid exportId, string error);

    [LoggerMessage(EventId = 3332, Level = LogLevel.Error, Message = "The exports could not be worked on; trying again")]
    public static partial void ExportsFailed(ILogger logger, Exception exception);
}
