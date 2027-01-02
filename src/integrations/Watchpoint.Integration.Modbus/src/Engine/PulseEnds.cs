using System.Collections.Concurrent;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Mapping;

namespace Watchpoint.Integration.Modbus.Engine;

/// <summary>The end of a pulse: the writes that put an output back.</summary>
/// <param name="Device">The device.</param>
/// <param name="UnitId">The unit.</param>
/// <param name="Command">The command definition.</param>
/// <param name="Request">The command.</param>
/// <param name="Due">When it is due.</param>
internal sealed record PulseEnd(DeviceKey Device, byte UnitId, CommandDefinition Command, ConnectorCommand Request, DateTimeOffset Due)
{
    private int _said;

    /// <summary>Says once that it is late.</summary>
    /// <returns>Whether nobody said it before.</returns>
    public bool SayLate() => Interlocked.Exchange(ref _said, 1) == 0;

    /// <summary>Gets whether it was said to be late.</summary>
    public bool WasLate => Volatile.Read(ref _said) != 0;
}

/// <summary>
/// The outputs that have to go back after a pulse (C-MODBUS §7.4). An entry is there before the output is switched on and stays until the device
/// confirmed the end, whatever becomes of the command or the link; a newer command for the device replaces it.
/// </summary>
internal sealed class PulseEnds
{
    private readonly ConcurrentDictionary<DeviceKey, PulseEnd> _ends = new();

    // One writer of a device at a time, so that an end that is overtaken by a newer command is not written after it.
    private readonly ConcurrentDictionary<DeviceKey, SemaphoreSlim> _writing = new();

    /// <summary>Gets what is open.</summary>
    public IReadOnlyCollection<PulseEnd> Open => [.. _ends.Values];

    /// <summary>Runs the writes of a command; what an earlier pulse of the device left open is no longer due once the first one is done.</summary>
    /// <param name="device">The device.</param>
    /// <param name="end">The end of the pulse, or null for a command without one.</param>
    /// <param name="execute">The command; it says when its first write is done.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task BeginAsync(DeviceKey device, PulseEnd? end, Func<Action, Task> execute, CancellationToken ct)
    {
        var writing = _writing.GetOrAdd(device, _ => new SemaphoreSlim(1, 1));
        await writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ends.TryGetValue(device, out var before);
            if (end is not null)
            {
                _ends[device] = end;
            }

            var written = false;
            try
            {
                await execute(() =>
                {
                    written = true;
                    if (end is null)
                    {
                        _ends.TryRemove(device, out _);
                    }
                }).ConfigureAwait(false);
            }
            catch (Protocol.ModbusException) when (end is not null && !written)
            {
                // The first write is refused, so the output is as it was. Refused later (another write, the check), it may be on; any other
                // failure leaves open whether the device did it.
                Restore(device, before);
                throw;
            }
        }
        finally
        {
            writing.Release();
        }
    }

    /// <summary>Puts an output back, unless that is done or a newer command came.</summary>
    /// <param name="end">The end.</param>
    /// <param name="write">The write.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether it was written now.</returns>
    public async Task<bool> EndAsync(PulseEnd end, Func<Task> write, CancellationToken ct)
    {
        var writing = _writing.GetOrAdd(end.Device, _ => new SemaphoreSlim(1, 1));
        await writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ends.TryGetValue(end.Device, out var open) || !ReferenceEquals(open, end))
            {
                return false;
            }

            await write().ConfigureAwait(false);
            return _ends.TryRemove(end.Device, out _);
        }
        finally
        {
            writing.Release();
        }
    }

    private void Restore(DeviceKey device, PulseEnd? before)
    {
        if (before is null)
        {
            _ends.TryRemove(device, out _);
        }
        else
        {
            _ends[device] = before;
        }
    }
}
