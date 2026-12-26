using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Proxy;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>Whether a client with an open connection may still have it (spec VID §4, §6): it is asked every second, so it does not matter on which node something was taken away.</summary>
internal sealed class AccessWatch(VideoRights rights, ISessionRegistry sessions, ICameras cameras, TimeProvider time)
{
    private static readonly TimeSpan _every = TimeSpan.FromSeconds(1);

    /// <summary>Asks again for a ticket that is used: the session and the right may have gone since it was given.</summary>
    /// <param name="grant">What the ticket is for.</param>
    /// <returns>The grant, or why not.</returns>
    public Result<TicketGrant> Admit(TicketGrant grant) =>
        sessions.IsRevoked(grant.Requester.Session) ? VideoErrors.TicketInvalidError()
        : MayStill(grant).TryGetValue(out _, out var error) ? grant
        : error;

    /// <summary>Ends when the client may not have the connection any more.</summary>
    /// <param name="grant">What it has.</param>
    /// <param name="ct">The connection ended in another way.</param>
    /// <returns>Why, one of <see cref="EndReasons"/>.</returns>
    public async Task<string> UntilLostAsync(TicketGrant grant, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_every, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (Lost(grant) is { } reason)
                {
                    return reason;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ended in another way.
        }

        return EndReasons.Shutdown;
    }

    private string? Lost(TicketGrant grant) =>
        sessions.IsRevoked(grant.Requester.Session) ? EndReasons.SessionRevoked
        : time.GetUtcNow() >= grant.Until ? EndReasons.SessionEnded
        : !cameras.IsInUse(grant.Camera) ? EndReasons.CameraGone
        : sessions.MayMissRevocations && !(time.GetUtcNow() < grant.Requester.SignedUntil) ? EndReasons.Unconfirmed
        : !MayStill(grant).IsSuccess ? EndReasons.RightLost
        : null;

    /// <summary>The right for what the connection does: to watch, to move the camera, or to see the recording where it is now, which a slow one leaves behind.</summary>
    private Result<bool> MayStill(TicketGrant grant)
    {
        if (grant.Stream?.Playback is { } playback)
        {
            return rights.CheckPlayback(grant.Camera, grant.Requester, playback.PositionAt(time.GetUtcNow()), Playback.Connecting).TryGetValue(out _, out var refused) ? true : refused;
        }

        return rights.Check(grant.Camera, grant.Requester, grant.Stream is null ? VideoRights.Ptz : VideoRights.Live).TryGetValue(out _, out var error) ? true : error;
    }
}
