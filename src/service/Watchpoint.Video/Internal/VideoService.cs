using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Watchpoint.Video.Internal.Proxy;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal;

/// <summary><see cref="IVideoService"/> and <see cref="IVideoGateways"/>: rights first, then the limit, then the connector.</summary>
internal sealed class VideoService(
    VideoRights rights, ICameras cameras, StreamBroker broker, Tickets tickets, Viewers viewers, GatewayMonitor monitor, ISessionRegistry sessions,
    RefreshTokenOptions signIn, VideoSettings settings, VideoMetrics metrics, TimeProvider time, string node)
    : IVideoService, IVideoGateways
{
    /// <summary>Where a client opens a stream.</summary>
    public const string SocketPath = "/video/v1/ws";

    public async Task<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceId camera, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Live).TryGetValue(out _, out var error))
        {
            return error;
        }

        return cameras.Find(camera).TryGetValue(out var found, out error)
            && (await found.Provider.GetCapabilitiesAsync(found.Handle, ct).ConfigureAwait(false)).TryGetValue(out var capabilities, out error)
            ? capabilities
            : cameras.Shown(camera, error);
    }

    public async Task<Result<StreamTicket>> RequestLiveAsync(DeviceId camera, StreamProfile profile, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requester);
        if (!rights.Check(camera, requester, VideoRights.Live).TryGetValue(out _, out var error))
        {
            return error;
        }

        if (viewers.CountOf(requester.User) + tickets.OpenFor(requester.User) >= settings.MaxStreamsPerUser)
        {
            metrics.Ticket(VideoErrors.LimitReached);
            return VideoErrors.LimitReachedError(settings.MaxStreamsPerUser);
        }

        if (!(await broker.GetAsync(camera, profile, ct).ConfigureAwait(false)).TryGetValue(out var stream, out error))
        {
            return error;
        }

        if (!(await sessions.GetAsync(requester.Session, ct).ConfigureAwait(false)).TryGetValue(out var session, out error))
        {
            return error;
        }

        // A session that nobody uses is over after a while, although nobody revokes it. Whoever asks now uses it; a client that is still signed in then asks again.
        var idle = time.GetUtcNow() + signIn.IdleLifetime;
        var (ticket, expires) = tickets.Issue(new TicketGrant(stream, camera, requester, session.ExpiresAt < idle ? session.ExpiresAt : idle));
        metrics.Ticket("issued");
        return new StreamTicket(ticket, expires, SocketPath + "?ticket=" + ticket, new StreamInfo(profile, stream.Source?.Codec, stream.Source?.Audio ?? false));
    }

    public IReadOnlyList<GatewayStatus> List() => monitor.Installed
        ? [new GatewayStatus(node, monitor.IsUp, monitor.IsStarting, monitor.Version, broker.Count, viewers.Count, viewers.FailuresLastHour, monitor.ForcedRestarts)]
        : [];
}
