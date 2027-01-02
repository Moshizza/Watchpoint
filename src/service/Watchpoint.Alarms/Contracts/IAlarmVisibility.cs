using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Who sees an alarm (spec ALM §13), for an identity that reads records instead of asking: the other site of a link.</summary>
public interface IAlarmVisibility
{
    /// <summary>Whether an identity sees an alarm, open or over. The audience of one that is over is that of its rule today; one of a deleted rule is for who sees every device.</summary>
    /// <param name="reader">The identity.</param>
    /// <param name="alarm">The alarm.</param>
    /// <param name="rule">Its rule.</param>
    /// <param name="device">Its device; <see langword="null"/> for an alarm of the system.</param>
    /// <param name="priority">Its priority.</param>
    /// <returns><see langword="true"/> when its place, its priority and its audience allow it.</returns>
    bool Sees(UserId reader, AlarmId alarm, AlarmRuleId rule, DeviceId? device, int priority);

    /// <summary>The rules whose audience has an identity in it now.</summary>
    /// <param name="reader">The identity.</param>
    /// <returns>The rules.</returns>
    IReadOnlySet<AlarmRuleId> RulesFor(UserId reader);
}
