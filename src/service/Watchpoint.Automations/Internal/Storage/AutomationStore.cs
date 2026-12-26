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

    /// <summary>Finds several automations with one query.</summary>
    /// <param name="ids">The automations.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Those that exist.</returns>
    Task<IReadOnlyList<AutomationRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Reads a version, also one that was replaced or whose automation is gone.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Its document, or <see langword="null"/>.</returns>
    Task<string?> FindVersionAsync(Guid id, long version, CancellationToken ct);

    /// <summary>Forgets versions that were replaced a while ago and that no run is on.</summary>
    /// <param name="before">Those replaced later stay: a start can still be on its way.</param>
    /// <param name="used">The versions of the runs.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task PruneVersionsAsync(DateTimeOffset before, IReadOnlyCollection<(Guid Id, long Version)> used, CancellationToken ct);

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
/// <param name="time">The clock.</param>
internal sealed class AutomationStore(IDbContextFactory<AutomationsDbContext> factory, TimeProvider time) : IAutomationStore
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
    public async Task<IReadOnlyList<AutomationRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Definitions.Where(d => ids.Contains(d.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FindVersionAsync(Guid id, long version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Versions.Where(v => v.Id == id && v.Version == version).Select(v => v.Document).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task PruneVersionsAsync(DateTimeOffset before, IReadOnlyCollection<(Guid Id, long Version)> used, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var old = await db.Versions.Where(v => v.ReplacedAt < before).Select(v => new { v.Id, v.Version }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in old.Where(v => !used.Contains((v.Id, v.Version))))
        {
            await db.Versions.Where(v => v.Id == row.Id && v.Version == row.Version).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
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

            var now = time.GetUtcNow();
            await db.Versions.Where(v => v.Id == id && v.ReplacedAt == null).ExecuteUpdateAsync(s => s.SetProperty(v => v.ReplacedAt, now), ct).ConfigureAwait(false);
        }

        foreach (var row in write.Written)
        {
            // An id that was deleted and comes back counts its versions from 1 again.
            await db.Versions.Where(v => v.Id == row.Id && v.Version == row.Version).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            db.Versions.Add(new AutomationVersion { Id = row.Id, Version = row.Version, Document = row.Document });
        }

        db.Definitions.AddRange(write.Written);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
