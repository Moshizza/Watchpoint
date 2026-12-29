using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>The cameras of a step (spec AUT §7.8).</summary>
/// <param name="Allowed">Those the identity may use.</param>
/// <param name="Refused">Those it may not use, or that are not there.</param>
internal sealed record FoundCameras(IReadOnlyList<Device> Allowed, IReadOnlyList<DeviceId> Refused);

/// <summary>Finds the cameras a step means.</summary>
/// <param name="site">The devices.</param>
/// <param name="rights">The rights.</param>
/// <param name="time">The clock.</param>
internal sealed class CameraFinder(SiteTypes site, IRightsEvaluator rights, TimeProvider time)
{
    /// <summary>The permission to see a camera live.</summary>
    public static readonly PermissionCode Live = PermissionCode.FromTrusted("video.live");

    /// <summary>The permission to look back, which a bookmark needs.</summary>
    public static readonly PermissionCode Playback = PermissionCode.FromTrusted("video.playback");

    /// <summary>The permission to show cameras on the screens of others.</summary>
    public static readonly PermissionCode Show = PermissionCode.FromTrusted(AutomationPermissions.ShowOnScreens);

    /// <summary>The cameras of a request, as the identity may use them now. Of the linked ones the first by name.</summary>
    /// <param name="request">The request.</param>
    /// <param name="identity">Who the automation acts as.</param>
    /// <returns>The cameras.</returns>
    public FoundCameras Find(EffectRequest.OnCameras request, UserId identity)
    {
        ArgumentNullException.ThrowIfNull(request);
        var permission = request is EffectRequest.Mark ? Playback : Live;
        var ids = request.LinkedTo is { } device ? [.. site.CamerasOf(device).Take(Step.OnCameras.MaxCameras).Select(d => d.Id)] : request.Cameras;
        List<Device> allowed = [];
        List<DeviceId> refused = [];
        foreach (var id in ids)
        {
            if (site.Find(id) is { } camera && May(identity, permission, id))
            {
                allowed.Add(camera);
            }
            else
            {
                refused.Add(id);
            }
        }

        return new FoundCameras(allowed, refused);
    }

    /// <summary>Whether somebody has a permission on a camera now.</summary>
    /// <param name="user">Who.</param>
    /// <param name="permission">The permission.</param>
    /// <param name="camera">The camera.</param>
    /// <returns>Whether they do.</returns>
    public bool May(UserId user, PermissionCode permission, DeviceId camera) => rights.Authorize(user, permission, new AuthorizationTarget.Device(camera), time.GetUtcNow()).Allowed;

    /// <summary>Whether an identity may show cameras on the screens of others.</summary>
    /// <param name="identity">The identity.</param>
    /// <returns>Whether it may.</returns>
    public bool MayShow(UserId identity) => rights.HasPermission(identity, Show, time.GetUtcNow());
}

/// <summary>Who is signed in now. Apart from the cameras: a dry run gets only its numbers, because the sessions can also be ended by it.</summary>
/// <param name="sessions">Who is signed in.</param>
/// <param name="groups">The members of the groups.</param>
internal sealed class SignedIn(ISessionRegistry sessions, IUserGroupService groups)
{
    /// <summary>The sessions of the operation that belong to an audience now: who is signed in, not who looks.</summary>
    /// <param name="audience">The audience.</param>
    /// <returns>How many.</returns>
    public int Reached(QuestionAudience audience) =>
        sessions.ListActive(new SessionQuery()).Count(s => s.Side == SessionSide.Operation && groups.Includes(audience, s.UserId, s.WorkstationVerified ? s.WorkstationId : null));
}

/// <summary>Who belongs to an audience.</summary>
internal static class Audiences
{
    /// <summary>Whether somebody is in one of the lists of an audience.</summary>
    /// <param name="groups">The members of the groups.</param>
    /// <param name="audience">The audience.</param>
    /// <param name="user">Who.</param>
    /// <param name="workstation">Where they sit, when it is known for certain.</param>
    /// <returns>Whether they are.</returns>
    public static bool Includes(this IUserGroupService groups, QuestionAudience audience, UserId user, string? workstation) => audience.Users.Contains(user.Value)
        || (Guid.TryParse(workstation, out var seat) && audience.Workstations.Contains(seat))
        || audience.Groups.Any(g => groups.Get(UserGroupId.From(g)).TryGetValue(out var group, out _) && group.Members.Contains(user));
}
