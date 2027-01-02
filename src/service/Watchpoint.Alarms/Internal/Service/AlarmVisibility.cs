using System.Collections.Frozen;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Service;

/// <summary>The rule of <see cref="AlarmActionRights.Sees"/> for records: what an open alarm has in memory comes from its rule once it is over, as in the history.</summary>
internal sealed class AlarmVisibility(IAlarmQuery alarms, AlarmRuleService rules, IAlarmAuthorizer authorizer, AlarmActionRights rights) : IAlarmVisibility
{
    public IAlarmView ViewOf(UserId reader) =>
        new View(alarms, rights, reader, authorizer.SightOf(reader), rules.List().ToFrozenDictionary(r => r.Id, r => rights.Admits(reader, null, r.Audience)));

    private sealed class View(IAlarmQuery alarms, AlarmActionRights rights, UserId reader, IReadOnlyList<AlarmSight> sight, FrozenDictionary<AlarmRuleId, bool> admits) : IAlarmView
    {
        private IReadOnlyList<AlarmSight> Sight => sight;

        private FrozenDictionary<AlarmRuleId, bool> Admits => admits;

        public bool Sees(AlarmId alarm, AlarmRuleId rule, DeviceId? device, int priority) =>
            sight.Any(s => priority >= s.MinPriority && priority <= s.MaxPriority && (device is { } d ? s.Devices?.Contains(d) != false : s.WithoutDevice))
            && (alarms.Get(alarm).TryGetValue(out var open, out _) ? rights.Admits(reader, null, open.Audience)
                : admits.TryGetValue(rule, out var admitted) ? admitted
                : sight.Any(s => s.Devices is null));

        public bool IsSame(IAlarmView other) => other is View view
            && sight.Count == view.Sight.Count
            && sight.Zip(view.Sight).All(p => p.First with { Devices = null } == p.Second with { Devices = null }
                && (ReferenceEquals(p.First.Devices, p.Second.Devices) || (p.First.Devices is { } a && p.Second.Devices is { } b && a.SetEquals(b))))
            && admits.Count == view.Admits.Count
            && admits.All(r => view.Admits.TryGetValue(r.Key, out var admitted) && admitted == r.Value);
    }
}
