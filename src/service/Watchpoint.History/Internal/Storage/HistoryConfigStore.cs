using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Storage;

/// <summary>The history configuration a publish writes (spec CFG §7.1).</summary>
/// <param name="Overrides">The policy overrides created or replaced, with their new versions.</param>
/// <param name="Replaced">The overrides that go or are replaced, with the versions they must still have.</param>
/// <param name="Retention">The retention days by category and the new version of the settings, or <see langword="null"/>.</param>
internal sealed record HistoryConfigWrite(
    IReadOnlyList<PolicyOverrideRecord> Overrides,
    IReadOnlyList<(Guid Id, long Version)> Replaced,
    (IReadOnlyDictionary<string, int> Days, long Version)? Retention);

/// <summary>Reads and writes the history configuration (<c>wp_history.policy_overrides</c>, <c>wp_history.settings</c>).</summary>
/// <param name="factory">The context factory.</param>
internal sealed class HistoryConfigStore(IDbContextFactory<HistoryConfigDbContext> factory)
{
    /// <summary>Reads every policy override.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The overrides, by id.</returns>
    public async Task<IReadOnlyList<PolicyOverrideRecord>> GetOverridesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.PolicyOverrides.OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads the stored retention.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The days by category, and the version of the settings (0 before the first publish).</returns>
    public async Task<(IReadOnlyDictionary<string, int> Days, long Version)> GetRetentionAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Settings.ToListAsync(ct).ConfigureAwait(false);
        return (rows.ToDictionary(r => r.Category, r => r.RetentionDays, StringComparer.Ordinal), rows.Count == 0 ? 0 : rows.Max(r => r.Version));
    }

    /// <summary>Writes the changes within the publish transaction.</summary>
    /// <param name="write">The changes.</param>
    /// <param name="connection">The configuration database connection.</param>
    /// <param name="transaction">The publish transaction.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="StorageException"><c>storage.concurrency.conflict</c>: an override changed meanwhile.</exception>
    public async Task WriteAsync(HistoryConfigWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);

        // Replaced rows leave first, so that overrides may exchange their device or property.
        foreach (var (id, version) in write.Replaced)
        {
            if (await db.PolicyOverrides.Where(p => p.Id == id && p.Version == version).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 0)
            {
                throw new StorageException(StorageErrors.ConcurrencyConflict(nameof(PolicyOverrideRecord)));
            }
        }

        db.PolicyOverrides.AddRange(write.Overrides);
        if (write.Retention is { } retention)
        {
            await db.Settings.ExecuteDeleteAsync(ct).ConfigureAwait(false);
            db.Settings.AddRange(retention.Days.Select(d => new RetentionRecord { Category = d.Key, RetentionDays = d.Value, Version = retention.Version }));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
