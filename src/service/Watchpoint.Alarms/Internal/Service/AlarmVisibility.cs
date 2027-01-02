using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>The rule of <see cref="AlarmActionRights.Sees"/> for a record: what an open alarm has in memory comes from its rule once it is over, as in the history.</summary>
internal sealed class AlarmVisibility(IAlarmQuery alarms, AlarmRuleService rules, IAlarmAuthorizer authorizer, AlarmActionRights rights) : IAlarmVisibility
{
    public bool Sees(UserId reader, AlarmId alarm, AlarmRuleId rule, DeviceId? device, int priority)
    {
        var sight = authorizer.SightOf(reader);
        return sight.Any(s => priority >= s.MinPriority && priority <= s.MaxPriority && (device is { } d ? s.Devices?.Contains(d) != false : s.WithoutDevice))
            && ((alarms.Get(alarm).TryGetValue(out var open, out _) ? open.Audience : rules.List().FirstOrDefault(r => r.Id == rule)?.Audience) is { } audience
                ? rights.Admits(reader, null, audience)
                : sight.Any(s => s.Devices is null));
    }

    public IReadOnlySet<AlarmRuleId> RulesFor(UserId reader) => rules.List().Where(r => rights.Admits(reader, null, r.Audience)).Select(r => r.Id).ToHashSet();
}
