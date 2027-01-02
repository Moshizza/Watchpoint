using Watchpoint.Kernel.Ids;

namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// Gets the node ready for the first device of a type (spec IRT §7.4): what the devices report is let through only afterwards, so that nothing they say
/// comes before the standard alarm rules of their type exist. Implemented by the host.
/// </summary>
public interface INewDeviceTypes
{
    /// <summary>Gets ready for device types that a connection did not have until now. A type that is ready costs nothing.</summary>
    /// <param name="types">The types.</param>
    /// <param name="ct">Cancellation: the connection stops.</param>
    /// <returns>A task. The connection waits a limited time for it, and goes on without it when it fails.</returns>
    Task PrepareAsync(IReadOnlyCollection<TypeId> types, CancellationToken ct);
}
