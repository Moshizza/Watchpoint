using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>
/// A node-side observation sink that also records events a remote host replays from its buffer later than
/// <see cref="HostingOptions.ReplayAlarmCutoff"/> after they happened (IHO §10): they are journaled with the <c>replayed</c> flag and
/// raise no event-type alarm (ALM §5). The connector contract (<c>IObservationSink</c>) does not change: only the node's remote
/// connector proxy calls this.
/// </summary>
public interface IReplayedEventSink
{
    /// <summary>Reports an event replayed late from a remote host's buffer.</summary>
    /// <param name="device">The device.</param>
    /// <param name="eventPath">The event path.</param>
    /// <param name="payload">The event fields.</param>
    /// <param name="sourceTime">When it happened (kept from the host's buffer).</param>
    /// <param name="key">What the integrated system calls the event (INT S7), if the connector said it.</param>
    void ReportReplayedEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset sourceTime, string? key);
}
