using System.Globalization;
using System.Runtime.CompilerServices;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Simulator;

/// <summary>Reports the events of a site with their number as the key (INT S7), so that one read again after a crash is recorded once.</summary>
internal static class NumberedEvents
{
    // The contract comes from the host, and one of before 1.1 has no keys (INT §11): a remote host is updated later than its node.
    private static readonly bool _hasKeys = typeof(IObservationSink).GetMethod(nameof(IObservationSink.ReportKeyedEvent)) is not null;

    /// <summary>Reports an event.</summary>
    /// <param name="sink">The sink.</param>
    /// <param name="device">The device.</param>
    /// <param name="eventPath">The event path.</param>
    /// <param name="seq">Its number in the event log of the site; 0: none.</param>
    /// <param name="at">When it happened, if the site said so.</param>
    /// <param name="payload">The payload fields.</param>
    public static void Report(IObservationSink sink, DeviceKey device, string eventPath, ulong seq, DateTimeOffset? at, IReadOnlyDictionary<string, WpValue> payload)
    {
        if (_hasKeys && seq != 0 && at is { } time)
        {
            Keyed(sink, device, eventPath, seq, time, payload);
        }
        else
        {
            sink.ReportEvent(device, eventPath, payload, at);
        }
    }

    // Apart: a method that calls one the contract does not have cannot be compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keyed(IObservationSink sink, DeviceKey device, string eventPath, ulong seq, DateTimeOffset time, IReadOnlyDictionary<string, WpValue> payload) =>
        sink.ReportKeyedEvent(device, eventPath, seq.ToString(CultureInfo.InvariantCulture), time, payload);
}
