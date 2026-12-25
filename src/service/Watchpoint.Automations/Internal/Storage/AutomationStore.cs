using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Storage;

/// <summary>What a publish writes (spec CFG §7.1).</summary>
/// <param name="Written">The automations created or replaced, with their new versions.</param>
/// <param name="Replaced">The automations that go or are replaced, with the versions they must still have.</param>
internal sealed record AutomationWrite(IReadOnlyList<AutomationRecord> Written, IReadOnlyList<(Guid Id, long Version)> Replaced);

/// <summary>The published automations.</summary>
internal interface IAutomationStore
{
    /// <summary>Reads every automation.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The automations, by id.</returns>
    Task<IReadOnlyList<AutomationRecord>> ListAsync(CancellationToken ct);

    /// <summary>Reads one automation.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The automation, or <see langword="null"/>.</returns>
    Task<AutomationRecord?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Writes changes within the publish transaction.</summary>
    /// <param name="write">The changes.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="transaction">The transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="StorageException"><c>storage.concurrency.conflict</c>: an automation changed meanwhile.</exception>
    Task WriteAsync(AutomationWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>The published automations in the database.</summary>
/// <param name="factory">The context factory.</param>
internal sealed class AutomationStore(IDbContextFactory<AutomationsDbContext> factory) : IAutomationStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<AutomationRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Definitions.OrderBy(d => d.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AutomationRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Definitions.FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task WriteAsync(AutomationWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);

        // Replaced rows leave first, so that automations may exchange their keys.
        foreach (var (id, version) in write.Replaced)
        {
            if (await db.Definitions.Where(d => d.Id == id && d.Version == version).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 0)
            {
                throw new StorageException(StorageErrors.ConcurrencyConflict(nameof(AutomationRecord)));
            }
        }

        db.Definitions.AddRange(write.Written);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
