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
    public Error? Unconfirmed => commands.MayMissChanges ? RightsErrors.Unconfirmed() : null;

    public AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        AuthorizationTarget place = alarm.Source.Device is { } device ? new AuthorizationTarget.Device(device) : new AuthorizationTarget.System();
        var decision = rights.Authorize(identity, PermissionCode.FromTrusted(permission), place, time.GetUtcNow(), client);
        return decision.Allowed && (decision.EffectiveConstraints.Priorities is not { } range || (alarm.Priority >= range.Min && alarm.Priority <= range.Max))
            ? new AlarmRight(true, decision.EffectiveConstraints.MaxDuration)
            : default;
    }

    public IReadOnlyCollection<UserId> MembersOf(UserGroupId group) => groups.Get(group).TryGetValue(out var found, out _) ? found.Members : [];
}
