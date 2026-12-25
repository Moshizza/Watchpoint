using System.Data.Common;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Registry.Contracts;

/// <summary>What names a discovered device: the connection that reports it and its native id there.</summary>
/// <param name="Connection">The connection.</param>
/// <param name="NativeId">The native id.</param>
public readonly record struct DiscoveredKey(ConnectionId Connection, string NativeId);

/// <summary>
/// The discovered devices for whoever creates devices from them in a transaction of their own (CFG §4, publish of a draft): the direct
/// import is <see cref="IInventoryReconciler.ImportAsync"/>.
/// </summary>
public interface IDiscoveredDevices
{
    /// <summary>Finds discovered devices, whatever their status.</summary>
    /// <param name="keys">The devices looked for.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Those that are there.</returns>
    Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> FindAsync(IReadOnlyCollection<DiscoveredKey> keys, CancellationToken ct);

    /// <summary>
    /// Takes discovered devices for an import: locks them until the caller's transaction ends and sets their status to
    /// <see cref="DiscoveredStatus.Imported"/> in it, so that a rollback leaves them as they were.
    /// </summary>
    /// <param name="keys">The devices to take.</param>
    /// <param name="connection">The open connection of the configuration database.</param>
    /// <param name="transaction">The caller's transaction on it.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Those that are there, as they were before (with the status they had).</returns>
    Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> TakeAsync(IReadOnlyCollection<DiscoveredKey> keys, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}
