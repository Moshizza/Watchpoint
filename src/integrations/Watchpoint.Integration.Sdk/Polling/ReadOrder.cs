using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Sdk.Polling;

/// <summary>
/// Keeps an older value from replacing a newer one when reads overlap (INT §6.1): a refresh and the regular poll, or a poll and
/// the read-back of a command. Take a number with <see cref="Begin"/> right before asking the system, and report what it
/// answered with <see cref="Report"/>: a value is left out when a read that began later has reported the same property already.
/// </summary>
public sealed class ReadOrder
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(DeviceKey Device, string Property), long> _reported = [];
    private long _last;

    /// <summary>Starts a read.</summary>
    /// <returns>The number of the read, for <see cref="Report"/>.</returns>
    public long Begin() => Interlocked.Increment(ref _last);

    /// <summary>Reports a value to <paramref name="sink"/> unless a later read has reported the property already.</summary>
    /// <param name="sink">The sink.</param>
    /// <param name="read">The number of the read that returned the value.</param>
    /// <param name="device">The device.</param>
    /// <param name="property">The property path.</param>
    /// <param name="value">The value.</param>
    /// <param name="sourceTime">The source time, if known.</param>
    /// <param name="causedByCommand">The command the read-back belongs to, if any.</param>
    /// <returns>Whether the value was reported.</returns>
    public bool Report(IObservationSink sink, long read, DeviceKey device, string property, WpValue value,
        DateTimeOffset? sourceTime = null, Guid? causedByCommand = null)
    {
        ArgumentNullException.ThrowIfNull(sink);

        // Reported under the lock: between the check and the report no later read may get ahead.
        lock (_lock)
        {
            if (_reported.TryGetValue((device, property), out var latest) && latest > read)
            {
                return false;
            }

            _reported[(device, property)] = read;
            sink.ReportProperty(device, property, value, Quality.Good, sourceTime, null, causedByCommand);
            return true;
        }
    }
}
