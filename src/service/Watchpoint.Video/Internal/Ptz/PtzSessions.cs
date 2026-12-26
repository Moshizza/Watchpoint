using System.Collections.Concurrent;
using System.Net.WebSockets;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Ptz;

/// <summary>
/// Moving cameras for the clients of this node (spec VID §7): the right first, at every operation, then the lock of the camera, which is on the node that runs
/// its connection.
/// </summary>
internal sealed class PtzSessions(VideoRights rights, ICameras cameras, IPtzChannel channel, Tickets tickets, AccessWatch watch, IUserNames names, VideoMetrics metrics, TimeProvider time)
{
    private readonly ConcurrentDictionary<PtzSession, UserId> _open = new();

    public int CountOf(UserId user) => _open.Values.Count(u => u == user);

    /// <summary>Runs one operation of a person.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="operation">The operation, or <see langword="null"/> to let go.</param>
    /// <param name="source">Where it comes from.</param>
    /// <param name="number">Its number there.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success, or the refusal the person may see.</returns>
    public async Task<Result> RunAsync(DeviceId camera, VideoRequester requester, PtzOperation? operation, Guid source, long number, CancellationToken ct)
    {
        if (!rights.Check(camera, requester, VideoRights.Ptz).TryGetValue(out var limits, out var error))
        {
            return error;
        }

        if (!cameras.Find(camera).TryGetValue(out var found, out error))
        {
            return cameras.Shown(camera, error);
        }

        var caller = CallerOf(requester, limits.EffectivePtzPriority, source, number);
        var done = operation is null ? await channel.LetGoAsync(found.Connection, found.Handle.Key, caller, ct).ConfigureAwait(false)
            : await channel.MoveAsync(found.Connection, found.Handle.Key, operation, caller, ct).ConfigureAwait(false);
        metrics.Ptz(done.IsSuccess ? "done" : done.Error.Code.Value == PtzErrors.Locked ? "locked" : "failed");
        return done.IsSuccess ? done : cameras.Shown(camera, done.Error);
    }

    /// <summary>
    /// A client is gone: what it moves stops at once, not only after the silence. The right is not asked: whoever lost it must not leave a camera moving. Without an
    /// answer the camera stops after the silence.
    /// </summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who moved it.</param>
    /// <param name="source">The client.</param>
    /// <param name="letGo">Whether they give the camera up too.</param>
    /// <returns>A task that ends when it was asked.</returns>
    public async Task EndAsync(DeviceId camera, VideoRequester requester, Guid source, bool letGo)
    {
        if (!cameras.Find(camera).TryGetValue(out var found, out _))
        {
            return;
        }

        var caller = CallerOf(requester, 1, source, 0);
        await channel.EndAsync(found.Connection, found.Handle.Key, source, CancellationToken.None).ConfigureAwait(false);
        if (letGo)
        {
            await channel.LetGoAsync(found.Connection, found.Handle.Key, caller, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<PtzState?> StateAsync(DeviceId camera, CancellationToken ct) =>
        cameras.Find(camera).TryGetValue(out var found, out _) && (await channel.GetStateAsync(found.Connection, found.Handle.Key, ct).ConfigureAwait(false)).TryGetValue(out var state, out _) ? state : null;

    /// <summary>Uses a ticket up. The session and the right are asked again: they may have gone since the ticket was given.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <param name="address">The address of the client.</param>
    /// <returns>What it is for.</returns>
    public Result<TicketGrant> Admit(string? ticket, string address)
    {
        var redeemed = tickets.Redeem(ticket, address, forStream: false);
        return redeemed.TryGetValue(out var grant, out _) ? watch.Admit(grant, VideoRights.Ptz) : redeemed;
    }

    /// <summary>Serves a PTZ connection until it ends.</summary>
    /// <param name="grant">What it may move.</param>
    /// <param name="client">The connection.</param>
    /// <param name="ct">The client is gone, or the node stops.</param>
    /// <returns>A task that ends with the connection.</returns>
    public async Task ServeAsync(TicketGrant grant, WebSocket client, CancellationToken ct)
    {
        using var session = new PtzSession(this, grant, client, watch, time);
        _open[session] = grant.Requester.User;
        try
        {
            await session.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _open.TryRemove(session, out _);
        }
    }

    private PtzCaller CallerOf(VideoRequester requester, int priority, Guid source, long number)
    {
        AuditClientKind? client = Enum.TryParse<AuditClientKind>(requester.Client?.ToString(), out var kind) ? kind : null;
        var name = names.NameOf(requester.User) ?? requester.User.Value.ToString("D");
        return new PtzCaller(AuditActor.User(requester.User.Value, name, client, requester.Workstation, requester.Address), name, priority, source, number);
    }
}
