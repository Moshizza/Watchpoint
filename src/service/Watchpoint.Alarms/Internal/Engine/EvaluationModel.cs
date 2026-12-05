using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>Something the evaluation engine reacts to (spec ALM §5): taken from a log record, or the passing of time.</summary>
/// <param name="At">When it happened (the record's time, or the tick's), never the wall clock.</param>
/// <param name="Replay">The record is a recovery replay: requests are produced, actions must not run.</param>
public abstract record AlarmInput(DateTimeOffset At, bool Replay = false)
{
    /// <summary>An event (device or system).</summary>
    /// <param name="Kind">The kind (<c>doorPosition.forced</c>, <c>sysevent:…</c>).</param>
    /// <param name="Device">The source device; <see langword="null"/> for system events.</param>
    /// <param name="Payload">The payload as the expression variable <c>event</c>.</param>
    /// <param name="At">When it happened.</param>
    /// <param name="Replay">A recovery replay.</param>
    /// <param name="Replayed">The event was buffered by a remote host and is older than the replay cutoff (ALM §5).</param>
    public sealed record EventInput(string Kind, DeviceId? Device, IExprObject? Payload, DateTimeOffset At, bool Replay = false, bool Replayed = false) : AlarmInput(At, Replay);

    /// <summary>Properties of a device changed.</summary>
    /// <param name="Device">The device.</param>
    /// <param name="Changed">The changed properties.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A recovery replay.</param>
    public sealed record StateInput(DeviceId Device, IReadOnlyList<PropertyPath> Changed, DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);

    /// <summary>The health of a device changed.</summary>
    /// <param name="Device">The device.</param>
    /// <param name="Connectivity">The connectivity.</param>
    /// <param name="Faults">The faults.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A recovery replay.</param>
    public sealed record HealthInput(DeviceId Device, Connectivity Connectivity, IReadOnlyList<string> Faults, DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);

    /// <summary>Time passed: delays expire, time-dependent rules are evaluated again, windows close.</summary>
    /// <param name="At">The time.</param>
    /// <param name="Replay">A recovery replay.</param>
    public sealed record TickInput(DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);
}

/// <summary>What the engine asks the lifecycle (ALM §7) to do.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Source">The source device; <see langword="null"/> for a system rule.</param>
/// <param name="At">When.</param>
/// <param name="Replay">The input was a recovery replay.</param>
public abstract record AlarmRequest(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay)
{
    /// <summary>Raise (or repeat) an alarm.</summary>
    /// <param name="Rule">The rule.</param>
    /// <param name="Source">The source.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A replay.</param>
    /// <param name="Priority">The effective priority.</param>
    /// <param name="Cause">What raised it: <c>event</c>, <c>state</c>, <c>health</c>, <c>count</c> or <c>sequence</c>.</param>
    public sealed record Raise(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay, int Priority, string Cause) : AlarmRequest(Rule, Source, At, Replay);

    /// <summary>The condition of the alarm ended.</summary>
    /// <param name="Rule">The rule.</param>
    /// <param name="Source">The source.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A replay.</param>
    public sealed record Resolve(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay) : AlarmRequest(Rule, Source, At, Replay);
}

/// <summary>The device state as expression variable <c>device</c>.</summary>
public interface IAlarmDeviceSource
{
    /// <summary>Gets the state of a device for expressions.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The object, or <see langword="null"/> when unknown.</returns>
    IExprObject? Find(DeviceId id);

    /// <summary>The values of a property on the devices linked to <paramref name="device"/> by a link kind (both directions for <c>memberOf</c>).</summary>
    /// <param name="device">The source device.</param>
    /// <param name="linkKind">The link kind.</param>
    /// <param name="propertyPath">The property, <c>cap.prop</c>.</param>
    /// <returns>The values.</returns>
    IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath);
}

/// <summary>The calendars.</summary>
public interface ICalendarProbe
{
    /// <summary>Whether a calendar is active at a time.</summary>
    /// <param name="calendar">The calendar key.</param>
    /// <param name="at">The time.</param>
    /// <returns>Whether it is active.</returns>
    bool IsActive(string calendar, DateTimeOffset at);
}
