using System.Data.Common;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Integrations.Contracts;

/// <summary>One change of a connection batch (spec CFG §7.1, publish of a change set).</summary>
public abstract record ConnectionChange
{
    /// <summary>Updates a connection (secrets are not part of a configuration update: they keep their value).</summary>
    /// <param name="Id">The connection.</param>
    /// <param name="Update">The new values.</param>
    /// <param name="ExpectedVersion">The version the editor read.</param>
    public sealed record UpdateConnection(ConnectionId Id, ConnectionUpdate Update, long ExpectedVersion) : ConnectionChange;

    /// <summary>Deletes a connection with its secrets. Refused with <c>irt.connection.not_empty</c> while it has servers that the transaction does not delete (§7.1).</summary>
    /// <param name="Id">The connection.</param>
    /// <param name="ExpectedVersion">The version the editor read.</param>
    public sealed record DeleteConnection(ConnectionId Id, long ExpectedVersion) : ConnectionChange;
}

/// <summary>A connection batch written in a caller's transaction, not visible yet.</summary>
public interface IPreparedConnectionBatch
{
    /// <summary>Gets the connections as they are once the batch is completed (deleted ones are absent).</summary>
    IReadOnlyDictionary<ConnectionId, Connection> After { get; }

    /// <summary>After the commit: reconfigures or removes the connections in memory (restarting connectors whose settings changed) and lets other writes go.</summary>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task.</returns>
    Task CompleteAsync(CancellationToken ct);

    /// <summary>The transaction was rolled back: forgets the batch and lets other writes go.</summary>
    void Abort();
}

/// <summary>Writes connection changes inside a transaction of the configuration database that the caller owns (CFG §7.1). Implemented by the connection manager.</summary>
public interface IConnectionTransactionalWriter
{
    /// <summary>
    /// Checks the changes as <see cref="IConnectionManager.UpdateAsync"/> and <see cref="IConnectionManager.DeleteAsync"/> do and writes them
    /// through <paramref name="connection"/> in <paramref name="transaction"/>, without committing. The affected connections are locked until
    /// the batch is completed or aborted.
    /// </summary>
    /// <param name="changes">The changes.</param>
    /// <param name="context">Who and why (origin <c>publish:&lt;changeSetId&gt;</c>).</param>
    /// <param name="connection">The open connection of the configuration database.</param>
    /// <param name="transaction">The caller's transaction on it.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The prepared batch, or the reason it is refused (nothing written).</returns>
    Task<Result<IPreparedConnectionBatch>> PrepareAsync(IReadOnlyList<ConnectionChange> changes, ChangeContext context, DbConnection connection,
        DbTransaction transaction, CancellationToken ct);
}
