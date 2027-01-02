using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>Who sees an alarm (spec ALM §13), for an identity that reads records instead of asking: the other site of a link.</summary>
public interface IAlarmVisibility
{
    /// <summary>What an identity sees now.</summary>
    /// <param name="reader">The identity.</param>
    /// <returns>Its view, which stays as it is: take a new one for what is read later.</returns>
    IAlarmView ViewOf(UserId reader);
}

/// <summary>What an identity saw at one moment.</summary>
public interface IAlarmView
{
    /// <summary>Whether the identity sees an alarm, open or over. The audience of one that is over is that of its rule today; one of a deleted rule is for who sees every device.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="rule">Its rule.</param>
    /// <param name="device">Its device; <see langword="null"/> for an alarm of the system.</param>
    /// <param name="priority">Its priority.</param>
    /// <returns><see langword="true"/> when its place, its priority and its audience allow it.</returns>
    bool Sees(AlarmId alarm, AlarmRuleId rule, DeviceId? device, int priority);

    /// <summary>Whether another view shows the same: places, priorities, and rules whose audience has the identity in it.</summary>
    /// <param name="other">The other view.</param>
    /// <returns><see langword="true"/> when they show the same.</returns>
    bool IsSame(IAlarmView other);
}
