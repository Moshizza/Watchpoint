using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Contracts;

/// <summary>The standard alarm rules of the device types (spec ALM §4.4).</summary>
public interface IDefaultAlarmRules
{
    /// <summary>
    /// Makes the standard rules of these device types, and returns when they are in force: on this node, and in a cluster after the time in which the other
    /// nodes read them. The types have a device in the registry already.
    /// </summary>
    /// <param name="types">The device types.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task EnsureAsync(IReadOnlyCollection<TypeId> types, CancellationToken ct);
}
