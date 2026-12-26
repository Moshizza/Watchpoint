using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>
/// What a person may do with a camera (spec VID §6, RGT §6). A camera they do not see is not there; one they see and may not watch is refused. Rights are asked
/// again as long as a stream runs, on the node that serves it: the rights of every node follow the database.
/// </summary>
internal sealed class VideoRights(IRightsEvaluator evaluator, TimeProvider time)
{
    public static readonly PermissionCode Live = PermissionCode.FromTrusted("video.live");
    public static readonly PermissionCode Playback = PermissionCode.FromTrusted("video.playback");
    public static readonly PermissionCode Ptz = PermissionCode.FromTrusted("video.ptz");
    private static readonly PermissionCode _view = PermissionCode.FromTrusted("operate.devices.view");

    /// <summary>Whether the person may see what was recorded at a time.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="at">The time.</param>
    /// <param name="tolerance">How much older it may be than the grants say.</param>
    /// <returns>The earliest time they may see, or <see langword="null"/> without a limit; or the refusal.</returns>
    public Result<PlaybackLimit> CheckPlayback(DeviceId camera, VideoRequester requester, DateTimeOffset at, TimeSpan tolerance = default)
    {
        if (!Check(camera, requester, Playback).TryGetValue(out var limits, out var error))
        {
            return error;
        }

        DateTimeOffset? earliest = limits.MaxLookback is { } lookback ? time.GetUtcNow() - lookback : null;
        return earliest is { } first && at < first - tolerance ? VideoErrors.LookbackExceededError(first) : new PlaybackLimit(earliest);
    }

    /// <summary>Whether the person may do something with a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="permission">What for.</param>
    /// <returns>What the grants limit, or the refusal.</returns>
    public Result<GrantConstraints> Check(DeviceId camera, VideoRequester requester, PermissionCode permission)
    {
        var (now, target) = (time.GetUtcNow(), new AuthorizationTarget.Device(camera));
        if (!evaluator.Authorize(requester.User, _view, target, now, requester.Client).Allowed)
        {
            return RegistryErrors.DeviceNotFound(camera.Value.ToString("D"));
        }

        var decision = evaluator.Authorize(requester.User, permission, target, now, requester.Client);
        return decision.Allowed ? decision.EffectiveConstraints
            : decision.DenialCode is RightsErrors.OutsideScheduleCode or RightsErrors.ClientKindCode ? Error.Forbidden(decision.DenialCode)
            : CommonErrors.Forbidden(permission);
    }
}

/// <summary>How far back a person may look.</summary>
/// <param name="Earliest">The earliest time, or <see langword="null"/> without a limit.</param>
internal sealed record PlaybackLimit(DateTimeOffset? Earliest);
