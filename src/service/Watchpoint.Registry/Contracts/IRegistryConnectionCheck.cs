using System.Data.Common;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// Whether the connections of new servers and devices are stored (spec REG §6 step 1a). Implemented by the integration runtime, which owns the
/// connections. The registry writer asks inside its transaction, once nobody else writes the registry, so that nothing is created for a connection
/// that another node has just deleted. Without an implementation (no integration runtime) nothing is asked. Scripting implements it for the servers of
/// scripts, whose connection is the script (<see cref="ScriptServers"/>).
/// </summary>
public interface IRegistryConnectionCheck
{
    /// <summary>Whether it answers for what this origin creates.</summary>
    /// <param name="origin">The origin of the batch (<see cref="ChangeContext.Origin"/>).</param>
    /// <returns><see langword="false"/> for a script, unless an implementation says otherwise.</returns>
    bool Answers(string origin) => ScriptServers.OwnerOf(origin) is null;

    /// <summary>Finds a connection that is not stored (any more).</summary>
    /// <param name="ids">The connections that the batch creates servers or devices for.</param>
    /// <param name="connection">The open connection of the configuration database.</param>
    /// <param name="transaction">The writer's transaction on it.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The first of them that is not stored, or <see langword="null"/>.</returns>
    Task<ConnectionId?> FindMissingAsync(IReadOnlyCollection<ConnectionId> ids, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}
