using Watchpoint.Alarms.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Host.Modules;

/// <summary>The rights on alarms from the grants (spec ALM §7.3, RGT §6.1): people and the identities of automations alike.</summary>
/// <param name="rights">The evaluator.</param>
/// <param name="groups">The user groups.</param>
/// <param name="commands">The rights of commands, which know whether the rights were read lately.</param>
/// <param name="time">The clock.</param>
internal sealed class RightsAlarmAuthorizer(IRightsEvaluator rights, IUserGroupService groups, ICommandAuthorizer commands, TimeProvider time) : IAlarmAuthorizer
{
    private static readonly PermissionCode _view = PermissionCode.FromTrusted(AlarmPermissions.View);

    public Error? Unconfirmed => commands.MayMissChanges ? RightsErrors.Unconfirmed() : null;

    public AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        AuthorizationTarget place = alarm.Source.Device is { } device ? new AuthorizationTarget.Device(device) : new AuthorizationTarget.System();
        var decision = rights.Authorize(identity, PermissionCode.FromTrusted(permission), place, time.GetUtcNow(), client);
        return decision.Allows(alarm.Priority) ? new AlarmRight(true, decision.EffectiveConstraints.MaxDuration) : default;
    }

    public IReadOnlyList<AlarmSight> SightOf(UserId identity) =>
        [.. rights.GetPriorityScopes(identity, _view, time.GetUtcNow()).Select(p => new AlarmSight(p.Devices, p.WithoutDevice, p.Priorities?.Min ?? 1, p.Priorities?.Max ?? 1000))];

    public string? GroupName(UserGroupId group, string language) => groups.Get(group).TryGetValue(out var found, out _) ? found.Name.Resolve(language) : null;

    public IReadOnlyCollection<UserId> MembersOf(UserGroupId group) => groups.Get(group).TryGetValue(out var found, out _) ? found.Members : [];
}
