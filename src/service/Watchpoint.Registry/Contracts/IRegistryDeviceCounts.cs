using Watchpoint.Model.Contracts;

namespace Watchpoint.Registry.Contracts;

/// <summary>Counts the devices as they are stored, without the memory that <see cref="IRegistryReader"/> answers from.</summary>
public interface IRegistryDeviceCounts
{
    /// <summary>How many devices of each type are enabled and still there at their server.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of each type that has one.</returns>
    Task<IReadOnlyDictionary<TypeRef, int>> CountEnabledAsync(CancellationToken ct);
}
