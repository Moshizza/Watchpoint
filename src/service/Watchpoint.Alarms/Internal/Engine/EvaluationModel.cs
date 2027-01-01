using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>Something the evaluation engine reacts to (spec ALM §5): taken from a log record, or the passing of time.</summary>
/// <param name="At">When it happened (the record's time, or the tick's), never the wall clock.</param>
/// <param name="Replay">The record is a recovery replay: requests are produced, actions must not run.</param>
internal abstract record AlarmInput(DateTimeOffset At, bool Replay = false)
{
    /// <summary>Gets the script that caused the record, if one did: an alarm that comes of it carries it on (spec SCR §8).</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>An event (device or system).</summary>
    /// <param name="Kind">The kind (<c>doorPosition.forced</c>, <c>sysevent:…</c>).</param>
    /// <param name="Device">The source device; <see langword="null"/> for system events.</param>
    /// <param name="Payload">The payload as the expression variable <c>event</c>.</param>
    /// <param name="At">When it happened.</param>
    /// <param name="Replay">A recovery replay.</param>
    /// <param name="Replayed">The event was buffered by a remote host and is older than the replay cutoff (ALM §5).</param>
    internal sealed record EventInput(string Kind, DeviceId? Device, IExprObject? Payload, DateTimeOffset At, bool Replay = false, bool Replayed = false) : AlarmInput(At, Replay);

    /// <summary>Properties of a device changed.</summary>
    /// <param name="Device">The device.</param>
    /// <param name="Changed">The changed properties.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A recovery replay.</param>
    internal sealed record StateInput(DeviceId Device, IReadOnlyList<PropertyPath> Changed, DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);

    /// <summary>The health of a device changed.</summary>
    /// <param name="Device">The device.</param>
    /// <param name="Connectivity">The connectivity.</param>
    /// <param name="Faults">The faults.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A recovery replay.</param>
    internal sealed record HealthInput(DeviceId Device, Connectivity Connectivity, IReadOnlyList<string> Faults, DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);

    /// <summary>Time passed: delays expire, time-dependent rules are evaluated again, windows close.</summary>
    /// <param name="At">The time.</param>
    /// <param name="Replay">A recovery replay.</param>
    internal sealed record TickInput(DateTimeOffset At, bool Replay = false) : AlarmInput(At, Replay);
}

/// <summary>What the engine asks the lifecycle (ALM §7) to do.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Source">The source device; <see langword="null"/> for a system rule.</param>
/// <param name="At">When.</param>
/// <param name="Replay">The input was a recovery replay.</param>
internal abstract record AlarmRequest(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay)
{
    /// <summary>Gets the script that caused what the rule reacts to, if one did.</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>Raise (or repeat) an alarm.</summary>
    /// <param name="Rule">The rule.</param>
    /// <param name="Source">The source.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A replay.</param>
    /// <param name="Priority">The effective priority.</param>
    /// <param name="Cause">What raised it: <c>event</c>, <c>state</c>, <c>health</c>, <c>count</c> or <c>sequence</c>.</param>
    internal sealed record Raise(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay, int Priority, string Cause) : AlarmRequest(Rule, Source, At, Replay)
    {
        /// <summary>Gets the procedure in force for the source (rule or override), when it differs from none.</summary>
        public ProcedureId? Procedure { get; init; }

        /// <summary>Gets the title arguments taken from the triggering event (<c>AlarmDisplay.TitleArgs</c>).</summary>
        public IReadOnlyDictionary<string, string>? TitleArgs { get; init; }
    }

    /// <summary>The condition of the alarm ended.</summary>
    /// <param name="Rule">The rule.</param>
    /// <param name="Source">The source.</param>
    /// <param name="At">When.</param>
    /// <param name="Replay">A replay.</param>
    internal sealed record Resolve(AlarmRuleId Rule, DeviceId? Source, DateTimeOffset At, bool Replay) : AlarmRequest(Rule, Source, At, Replay);
}

/// <summary>The device state as expression variable <c>device</c>.</summary>
internal interface IAlarmDeviceSource
{
    /// <summary>Gets the state of a device for expressions.</summary>
    /// <param name="id">The device.</param>
    /// <param name="at">The time of the evaluation, which <c>changedAgo</c> counts back from.</param>
    /// <returns>The object, or <see langword="null"/> when unknown.</returns>
    IExprObject? Find(DeviceId id, DateTimeOffset at);

    /// <summary>The values of a property on the devices linked to <paramref name="device"/> by a link kind (both directions for <c>memberOf</c>).</summary>
    /// <param name="device">The source device.</param>
    /// <param name="linkKind">The link kind.</param>
    /// <param name="propertyPath">The property, <c>cap.prop</c>.</param>
    /// <returns>The values.</returns>
    IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath);

    /// <summary>Whether the server hosting a device (or one of its ancestor servers) is unavailable (STA).</summary>
    /// <param name="device">The device.</param>
    /// <returns><see langword="true"/> when its server is unavailable.</returns>
    bool IsServerUnavailable(DeviceId device) => false;

    /// <summary>The same devices for somebody who is shown the result: personal data is not known but on the devices they may see it of (MOD §4.6).</summary>
    /// <param name="visible">The devices they may see; others give no value.</param>
    /// <param name="personalDataOf">The devices whose personal data they may see.</param>
    /// <returns>The source to read from.</returns>
    IAlarmDeviceSource SeenBy(Api.Contracts.IVisibleScope visible, Api.Contracts.IVisibleScope personalDataOf);
}
