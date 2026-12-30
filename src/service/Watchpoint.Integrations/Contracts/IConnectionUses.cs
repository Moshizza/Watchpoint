using Watchpoint.Kernel.Ids;

namespace Watchpoint.Integrations.Contracts;

/// <summary>A configured object that names a server or device of a connection.</summary>
/// <param name="Kind">Its configuration object type.</param>
/// <param name="Id">The object.</param>
/// <param name="Name">Its name.</param>
public sealed record ConnectionUse(string Kind, Guid Id, string Name);

/// <summary>What names the servers and devices of a connection.</summary>
/// <param name="Count">All of them.</param>
/// <param name="Shown">Those the reader may see, at most <see cref="IConnectionUses.MaxShown"/>.</param>
public sealed record ConnectionUses(int Count, IReadOnlyList<ConnectionUse> Shown);

/// <summary>Finds what a deletion of a connection leaves pointing at nothing (spec IRT §7.1). Implemented by the configuration module, which knows the object types.</summary>
public interface IConnectionUses
{
    /// <summary>The most objects that are named.</summary>
    const int MaxShown = 100;

    /// <summary>Finds the published objects outside the registry that name one of the servers or devices.</summary>
    /// <param name="servers">The servers.</param>
    /// <param name="devices">The devices.</param>
    /// <param name="reader">Who asks: an object they may not see is only counted.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The objects.</returns>
    Task<ConnectionUses> FindAsync(IReadOnlyCollection<ServerId> servers, IReadOnlyCollection<DeviceId> devices, UserId reader, CancellationToken ct);
}
