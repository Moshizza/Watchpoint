using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Video.Contracts;

/// <summary>Who asks for video.</summary>
/// <param name="User">The person.</param>
/// <param name="Session">Their session; a stream ends with it.</param>
/// <param name="Client">The kind of client.</param>
/// <param name="Address">The address of the client, as the node sees it.</param>
/// <param name="Workstation">The workstation, if known.</param>
/// <param name="Run">The run of an automation that asks for its script user: its pictures are counted and audited, also those of an alarm.</param>
/// <param name="SignedUntil">When the access token of the request ends. It limits a stream only while the node cannot read who was signed out (spec IDN §6.2).</param>
public sealed record VideoRequester(UserId User, SessionId Session, ClientKind? Client, string Address, string? Workstation = null, DateTimeOffset? SignedUntil = null,
    AutomationRunId? Run = null);

/// <summary>What a stream is.</summary>
/// <param name="Profile">The profile asked for.</param>
/// <param name="Codec"><c>h264</c>, <c>h265</c> or <c>mjpeg</c>, if known.</param>
/// <param name="Audio">Whether it has sound.</param>
public sealed record StreamInfo(StreamProfile Profile, string? Codec, bool Audio);

/// <summary>The right to open one stream once (spec VID §6).</summary>
/// <param name="Ticket">256 random bits.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="WsUrl">Where to connect, with the ticket. It is on the node that answered.</param>
/// <param name="Info">What the stream is.</param>
public sealed record StreamTicket(string Ticket, DateTimeOffset ExpiresAt, string WsUrl, StreamInfo Info)
{
    /// <summary>Returns a text without the ticket.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(StreamTicket)} {{ {ExpiresAt:O}, {Info} }}";
}

/// <summary>The right to open one connection that moves a camera, once (spec VID §7).</summary>
/// <param name="Ticket">256 random bits.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="WsUrl">Where to connect, with the ticket. It is on the node that answered.</param>
public sealed record PtzTicket(string Ticket, DateTimeOffset ExpiresAt, string WsUrl)
{
    /// <summary>Returns a text without the ticket.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{nameof(PtzTicket)} {{ {ExpiresAt:O} }}";
}

/// <summary>Streams and movements of cameras (spec VID §6, §7).</summary>
public interface IVideoService
{
    /// <summary>Says what a camera can do, to somebody who may see its live video.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The capabilities.</returns>
    Task<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceId camera, VideoRequester requester, CancellationToken ct);

    /// <summary>Gives a ticket for the live video of a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The ticket.</returns>
    Task<Result<StreamTicket>> RequestLiveAsync(DeviceId camera, StreamProfile profile, VideoRequester requester, CancellationToken ct);

    /// <summary>Gives a ticket for a recording. Another time or speed is another ticket.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="start">Where to start; not further back than the person may look.</param>
    /// <param name="speed">1, or one of <see cref="VideoCapabilities.PlaybackSpeeds"/>.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The ticket.</returns>
    Task<Result<StreamTicket>> RequestPlaybackAsync(DeviceId camera, DateTimeOffset start, double speed, VideoRequester requester, CancellationToken ct);

    /// <summary>Says when a camera was recorded, 31 days at most. What is older than the person may look back is left out.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="from">From.</param>
    /// <param name="until">Until.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The recordings, what moved, and the bookmarks.</returns>
    Task<Result<RecordingTimeline>> GetTimelineAsync(DeviceId camera, DateTimeOffset from, DateTimeOffset until, VideoRequester requester, CancellationToken ct);

    /// <summary>Lists the saved positions of a camera, for somebody who may move it.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The positions.</returns>
    Task<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceId camera, VideoRequester requester, CancellationToken ct);

    /// <summary>Runs one operation on a camera (spec VID §7). A move ends after 1 s; to go on moving there is <see cref="RequestPtzAsync"/>.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="request">The operation.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or <c>video.ptz.locked</c> when somebody else has the camera.</returns>
    Task<Result> MoveAsync(DeviceId camera, PtzRequest request, VideoRequester requester, CancellationToken ct);

    /// <summary>Gives a ticket for a connection that moves a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The ticket.</returns>
    Task<Result<PtzTicket>> RequestPtzAsync(DeviceId camera, VideoRequester requester, CancellationToken ct);
}

/// <summary>A media gateway.</summary>
/// <param name="Node">The node it belongs to.</param>
/// <param name="Up">Whether it answers.</param>
/// <param name="Starting">Whether it was started a moment ago and did not answer yet: not a fault.</param>
/// <param name="Version">The version of go2rtc, once it answered.</param>
/// <param name="Streams">The registered streams.</param>
/// <param name="Viewers">The open viewers.</param>
/// <param name="FailuresLastHour">Viewers of the last hour that got no picture.</param>
/// <param name="ForcedRestarts">How often it was started again since the node started, because a viewer did not end.</param>
public sealed record GatewayStatus(string Node, bool Up, bool Starting, string? Version, int Streams, int Viewers, int FailuresLastHour, int ForcedRestarts);

/// <summary>The media gateways (spec VID §4): the one of this node; edge gateways come with M9.</summary>
public interface IVideoGateways
{
    /// <summary>Lists them; none when go2rtc is not installed.</summary>
    /// <returns>The gateways.</returns>
    IReadOnlyList<GatewayStatus> List();
}
