using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>What a publish writes (spec CFG §7.1).</summary>
/// <param name="Written">The scripts and HTTP entries created or replaced, with their new versions.</param>
/// <param name="Replaced">Those that go or are replaced, with the versions they must still have.</param>
internal sealed record ScriptWrite(IReadOnlyList<PublishedRecord> Written, IReadOnlyList<PublishedRecord> Replaced);

/// <summary>The published scripts.</summary>
internal interface IScriptStore
{
    /// <summary>Reads every script, by id.</summary>
    Task<IReadOnlyList<ScriptRecord>> ListAsync(CancellationToken ct);

    /// <summary>Reads one script, or <see langword="null"/>.</summary>
    Task<ScriptRecord?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>The script with a key.</summary>
    Task<ScriptRecord?> FindByKeyAsync(string key, CancellationToken ct);

    /// <summary>Whether a script other than those given has a key.</summary>
    Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct);

    /// <summary>Reads every HTTP entry (SCR §9), by id.</summary>
    Task<IReadOnlyList<EndpointRecord>> ListEndpointsAsync(CancellationToken ct);

    /// <summary>Writes changes within the publish transaction.</summary>
    /// <exception cref="StorageException"><c>storage.concurrency.conflict</c>: one of them changed meanwhile.</exception>
    Task WriteAsync(ScriptWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}

/// <summary>The published scripts in the database.</summary>
internal sealed class ScriptStore(IDbContextFactory<ScriptingDbContext> factory, TimeProvider time) : IScriptStore
{
    /// <summary>How long what a deleted script kept stays at least, for a publish that brings the script back (SCR §8).</summary>
    public static readonly TimeSpan KeepsAfterDelete = TimeSpan.FromDays(30);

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

    public async Task<ScriptRecord?> FindByKeyAsync(string key, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Scripts.FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
    }

    public async Task<bool> HasKeyAsync(string key, IReadOnlyCollection<Guid> except, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Scripts.AnyAsync(s => s.Key == key && !except.Contains(s.Id), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EndpointRecord>> ListEndpointsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Endpoints.OrderBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(ScriptWrite write, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);

        // Replaced rows leave first, so that scripts may exchange their keys.
        foreach (var old in write.Replaced)
        {
            var rows = old is ScriptRecord ? db.Scripts.Where(s => s.Id == old.Id && s.Version == old.Version).ExecuteDeleteAsync(ct)
                : db.Endpoints.Where(s => s.Id == old.Id && s.Version == old.Version).ExecuteDeleteAsync(ct);
            if (await rows.ConfigureAwait(false) == 0)
            {
                throw new StorageException(StorageErrors.ConcurrencyConflict(old.GetType().Name));
            }
        }

        db.AddRange(write.Written);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var now = time.GetUtcNow();
        var there = write.Written.Select(s => s.Id).ToList();
        await db.Uses.Where(u => there.Contains(u.ScriptId) && u.DeletedAt != null).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
        await db.Uses.Where(u => u.DeletedAt == null && !db.Scripts.Any(s => s.Id == u.ScriptId)).ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, now), ct).ConfigureAwait(false);
        var before = now - KeepsAfterDelete;
        await db.Uses.Where(u => u.DeletedAt < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}
