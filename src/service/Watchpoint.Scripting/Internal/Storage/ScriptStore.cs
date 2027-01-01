using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>What a publish writes (spec CFG §7.1).</summary>
/// <param name="Written">The scripts created or replaced, with their new versions.</param>
/// <param name="Replaced">The scripts that go or are replaced, with the versions they must still have.</param>
internal sealed record ScriptWrite(IReadOnlyList<ScriptRecord> Written, IReadOnlyList<(Guid Id, long Version)> Replaced);

/// <summary>The published scripts.</summary>
internal interface IScriptStore
{
    /// <summary>Reads every script, by id.</summary>
    Task<IReadOnlyList<ScriptRecord>> ListAsync(CancellationToken ct);

    /// <summary>Reads one script, or <see langword="null"/>.</summary>
    Task<ScriptRecord?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Whether a script other than those given has a key.</summary>
    Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct);

    /// <summary>Writes changes within the publish transaction.</summary>
    /// <exception cref="StorageException"><c>storage.concurrency.conflict</c>: a script changed meanwhile.</exception>
    Task WriteAsync(ScriptWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>The published scripts in the database.</summary>
internal sealed class ScriptStore(IDbContextFactory<ScriptingDbContext> factory) : IScriptStore
{
    public async Task<IReadOnlyList<ScriptRecord>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Scripts.OrderBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<ScriptRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Scripts.FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false);
    }

    public async Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Scripts.AnyAsync(s => s.Key == key && !except.Contains(s.Id), ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(ScriptWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);

        // Replaced rows leave first, so that scripts may exchange their keys.
        foreach (var (id, version) in write.Replaced)
        {
            if (await db.Scripts.Where(s => s.Id == id && s.Version == version).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 0)
            {
                throw new StorageException(StorageErrors.ConcurrencyConflict(nameof(ScriptRecord)));
            }
        }

        db.Scripts.AddRange(write.Written);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
