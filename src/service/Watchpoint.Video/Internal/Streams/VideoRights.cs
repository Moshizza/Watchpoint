using Watchpoint.Identity.Contracts;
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
    public static readonly PermissionCode Export = PermissionCode.FromTrusted("video.export");
    public static readonly PermissionCode Approve = PermissionCode.FromTrusted("commands.approve");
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

    /// <summary>Whether the person may export the recordings of cameras: the right to export and the one to look back that far, for each of them.</summary>
    /// <param name="cameras">The cameras.</param>
    /// <param name="requester">Who asks.</param>
    /// <param name="from">Where the export starts.</param>
    /// <param name="asked">When it was asked for: what the person could look back at then does not grow too old while it is made. <see langword="null"/> for now.</param>
    /// <returns>What the grants ask for, taken together; or the first refusal.</returns>
    public Result<GrantConstraints> CheckExport(IEnumerable<DeviceId> cameras, VideoRequester requester, DateTimeOffset from, DateTimeOffset? asked)
    {
        var since = asked ?? time.GetUtcNow();
        var all = new GrantConstraints();
        foreach (var camera in cameras)
        {
            if (!Check(camera, requester, Export).TryGetValue(out var asks, out var error) || !Check(camera, requester, Playback).TryGetValue(out var limits, out error))
            {
                return error;
            }

            if (limits.MaxLookback is { } lookback && from < since - lookback)
            {
                return VideoErrors.LookbackExceededError(since - lookback);
            }

            all = all with { RequireReason = all.RequireReason || asks.RequireReason, RequireStepUp = all.RequireStepUp || asks.RequireStepUp, RequireFourEyes = all.RequireFourEyes || asks.RequireFourEyes };
        }

        return all;
    }

    /// <summary>Whether somebody may decide about the export of somebody else: they need the right to approve, and could make the export themselves.</summary>
    /// <param name="cameras">The cameras.</param>
    /// <param name="approver">Who decides.</param>
    /// <param name="from">Where the export starts.</param>
    /// <param name="asked">When it was asked for.</param>
    /// <returns>Whether they may.</returns>
    public bool MayApprove(IReadOnlyList<DeviceId> cameras, VideoRequester approver, DateTimeOffset from, DateTimeOffset asked) =>
        CheckExport(cameras, approver, from, asked).IsSuccess && cameras.All(c => Check(c, approver, Approve).IsSuccess);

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

        // A phone shows live video, nothing else (spec VID §6).
        if (requester.Client == ClientKind.Mobile && permission != Live)
        {
            return Error.Forbidden(RightsErrors.ClientKindCode);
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
