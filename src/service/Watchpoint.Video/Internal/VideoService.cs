using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Pictures;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Ptz;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal;

/// <summary><see cref="IVideoService"/> and <see cref="IVideoGateways"/>: rights first, then the limit, then the connector.</summary>
internal sealed class VideoService(
    VideoRights rights, ICameras cameras, StreamBroker broker, Tickets tickets, Viewers viewers, PtzSessions ptz, GatewayMonitor monitor, Frames frames, ISessionRegistry sessions,
    RefreshTokenOptions signIn, VideoSettings settings, VideoMetrics metrics, TimeProvider time, string node)
    : IVideoService, IVideoGateways
{
    /// <summary>Where a client opens a stream.</summary>
    public const string SocketPath = "/video/v1/ws";

    /// <summary>The longest range of a timeline.</summary>
    public static readonly TimeSpan LongestTimeline = TimeSpan.FromDays(31);

    /// <summary>Where a client moves a camera.</summary>
    public const string PtzPath = "/video/v1/ptz";

    public async Task<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceId camera, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Live).TryGetValue(out _, out var error))
        {
            return error;
        }

        return cameras.Find(camera).TryGetValue(out var found, out error)
            && (await found.Provider.GetCapabilitiesAsync(found.Handle, ct).ConfigureAwait(false)).TryGetValue(out var capabilities, out error)
            ? capabilities with { Snapshot = capabilities.Snapshot || (capabilities.Live && frames.Available) }
            : cameras.Shown(camera, error);
    }

    public async Task<Result<StreamTicket>> RequestLiveAsync(DeviceId camera, StreamProfile profile, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Live).TryGetValue(out _, out var error))
        {
            return error;
        }

        return await TicketAsync(camera, profile, requester, () => broker.GetAsync(camera, profile, ct), ct).ConfigureAwait(false);
    }

    public async Task<Result<StreamTicket>> RequestPlaybackAsync(DeviceId camera, DateTimeOffset start, double speed, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.CheckPlayback(camera, requester, start).TryGetValue(out _, out var error))
        {
            return error;
        }

        if (!cameras.Find(camera).TryGetValue(out var found, out error)
            || !(await found.Provider.GetCapabilitiesAsync(found.Handle, ct).ConfigureAwait(false)).TryGetValue(out var can, out error))
        {
            return cameras.Shown(camera, error);
        }

        if (!can.Playback || (speed != 1 && !can.PlaybackSpeeds.Contains(speed)))
        {
            return VideoProviderErrors.UnsupportedError(can.Playback ? "speed" : "playback");
        }

        return start >= time.GetUtcNow() ? VideoProviderErrors.NoRecordingError()
            : await TicketAsync(camera, StreamProfile.Main, requester, () => broker.PlayAsync(camera, new Playback(start, speed), ct), ct).ConfigureAwait(false);
    }

    public async Task<Result<RecordingTimeline>> GetTimelineAsync(DeviceId camera, DateTimeOffset from, DateTimeOffset until, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);

        // Refused only when nothing of the range may be seen: otherwise what is too old is not in the answer.
        if (!rights.CheckPlayback(camera, requester, until).TryGetValue(out var limit, out var error))
        {
            return error;
        }

        if (until <= from || until - from > LongestTimeline)
        {
            return CommonErrors.ValidationFailed([FieldError.Create("/to", CommonErrorCodes.ValueOutOfRange)]);
        }

        from = limit.Earliest is { } earliest && from < earliest ? earliest : from;
        return cameras.Find(camera).TryGetValue(out var found, out error)
            && (await found.Provider.GetTimelineAsync(found.Handle, from, until, ct).ConfigureAwait(false)).TryGetValue(out var timeline, out error)
            ? new RecordingTimeline(Within(timeline.Recordings, from, until), Within(timeline.Motion, from, until), [.. timeline.Bookmarks.Where(b => b.At >= from && b.At < until)])
            : cameras.Shown(camera, error);
    }

    /// <summary>Whatever the connector gives, nobody gets more than they asked for and may see.</summary>
    private static List<VideoRange> Within(IReadOnlyList<VideoRange> ranges, DateTimeOffset from, DateTimeOffset to) =>
        [.. ranges.Where(r => r.To > from && r.From < to).Select(r => new VideoRange(r.From < from ? from : r.From, r.To > to ? to : r.To))];

    private async Task<Result<StreamTicket>> TicketAsync(DeviceId camera, StreamProfile profile, VideoRequester requester, Func<Task<Result<LiveStream>>> prepare, CancellationToken ct)
    {
        if (viewers.CountOf(requester.User) + tickets.OpenFor(requester.User) >= settings.MaxStreamsPerUser)
        {
            metrics.Ticket(VideoErrors.LimitReached);
            return VideoErrors.LimitReachedError(settings.MaxStreamsPerUser);
        }

        if (!(await prepare().ConfigureAwait(false)).TryGetValue(out var stream, out var error) || !(await UntilAsync(requester, ct).ConfigureAwait(false)).TryGetValue(out var until, out error))
        {
            return error;
        }

        var (ticket, expires) = tickets.Issue(new TicketGrant(stream, camera, requester, until));
        metrics.Ticket("issued");
        return new StreamTicket(ticket, expires, SocketPath + "?ticket=" + ticket, new StreamInfo(profile, stream.Source?.Codec, stream.Source?.Audio ?? false));
    }

    public async Task<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceId camera, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Ptz).TryGetValue(out _, out var error))
        {
            return error;
        }

        return cameras.Find(camera).TryGetValue(out var found, out error)
            && (await found.Provider.GetPresetsAsync(found.Handle, ct).ConfigureAwait(false)).TryGetValue(out var presets, out error)
            ? Result.Success(presets)
            : cameras.Shown(camera, error);
    }

    public async Task<Result> MoveAsync(DeviceId camera, PtzRequest request, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requester);
        PtzOperation? operation = null;
        return request.Action == PtzAction.Release || request.ToOperation().TryGetValue(out operation, out var wrong)
            ? await ptz.RunAsync(camera, requester, operation, Guid.NewGuid(), 1, ct).ConfigureAwait(false)
            : wrong;
    }

    public async Task<Result<PtzTicket>> RequestPtzAsync(DeviceId camera, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Ptz).TryGetValue(out _, out var error))
        {
            return error;
        }

        if (ptz.CountOf(requester.User) + tickets.OpenFor(requester.User, forStream: false) >= settings.MaxStreamsPerUser)
        {
            return VideoErrors.LimitReachedError(settings.MaxStreamsPerUser);
        }

        if (!cameras.Find(camera).TryGetValue(out _, out error))
        {
            return cameras.Shown(camera, error);
        }

        if (!(await UntilAsync(requester, ct).ConfigureAwait(false)).TryGetValue(out var until, out error))
        {
            return error;
        }

        var (ticket, expires) = tickets.Issue(new TicketGrant(null, camera, requester, until));
        return new PtzTicket(ticket, expires, PtzPath + "?ticket=" + ticket);
    }

    /// <summary>
    /// When the session is over at the latest. One that nobody uses is over after a while, although nobody revokes it. Whoever asks now uses it; a client that is
    /// still signed in then asks again.
    /// </summary>
    private async Task<Result<DateTimeOffset>> UntilAsync(VideoRequester requester, CancellationToken ct)
    {
        if (!(await sessions.GetAsync(requester.Session, ct).ConfigureAwait(false)).TryGetValue(out var session, out var error))
        {
            return error;
        }

        var idle = time.GetUtcNow() + signIn.IdleLifetime;
        return session.ExpiresAt < idle ? session.ExpiresAt : idle;
    }

    public IReadOnlyList<GatewayStatus> List() => monitor.Installed
        ? [new GatewayStatus(node, monitor.IsUp, monitor.IsStarting, monitor.Version, broker.Count, viewers.Count, viewers.FailuresLastHour, monitor.ForcedRestarts)]
        : [];
}
