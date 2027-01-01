using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>What scripts keep (spec SCR §8). Each sees only its own.</summary>
internal interface IScriptStorage
{
    /// <summary>Reads a value.</summary>
    /// <returns>Its JSON, or <see langword="null"/> when there is none.</returns>
    Task<string?> GetAsync(Guid script, string key, CancellationToken ct);

    /// <summary>Writes a value; it is in the database when this returns.</summary>
    /// <returns>Whether there was room for it. If not, nothing was written.</returns>
    Task<bool> SetAsync(Guid script, string key, string value, CancellationToken ct);

    /// <summary>Removes a value, if it is there.</summary>
    Task DeleteAsync(Guid script, string key, CancellationToken ct);

    /// <summary>The keys that start with a prefix, in the order of their bytes.</summary>
    Task<IReadOnlyList<string>> ListAsync(Guid script, string prefix, string? after, int max, CancellationToken ct);
}

/// <summary>What scripts keep, in the database.</summary>
internal sealed class ScriptStorage(IDbContextFactory<ScriptingDbContext> factory) : IScriptStorage
{
    /// <summary>The most bytes a script keeps.</summary>
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>What each value counts besides its key and its JSON: otherwise very many tiny ones would take far more than they count.</summary>
    public const int BytesOfRow = 100;

    public async Task<string?> GetAsync(Guid script, string key, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Values.Where(v => v.ScriptId == script && v.Key == key).Select(v => v.Value).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public Task<bool> SetAsync(Guid script, string key, string value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return ChangeAsync(script, key, value, Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value) + BytesOfRow, ct);
    }

    public Task DeleteAsync(Guid script, string key, CancellationToken ct) => ChangeAsync(script, key, null, 0, ct);

    public async Task<IReadOnlyList<string>> ListAsync(Guid script, string prefix, string? after, int max, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Database.SqlQuery<string>($"""
            SELECT key AS "Value" FROM wp_scripting.kv
            WHERE script_id = {script} AND key >= {prefix} AND starts_with(key, {prefix}) AND key > {after ?? string.Empty}
            ORDER BY key LIMIT {max}
            """).ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> ChangeAsync(Guid script, string key, string? value, int bytes, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The row of the script is locked until the end: what is counted is what is there.
        await db.Database.ExecuteSqlAsync($"INSERT INTO wp_scripting.storage (script_id, bytes) VALUES ({script}, 0) ON CONFLICT (script_id) DO NOTHING", ct).ConfigureAwait(false);
        var used = (await db.Database.SqlQuery<long>($"SELECT bytes AS \"Value\" FROM wp_scripting.storage WHERE script_id = {script} FOR UPDATE").ToListAsync(ct).ConfigureAwait(false)).Single();
        var before = await db.Values.Where(v => v.ScriptId == script && v.Key == key).Select(v => v.Bytes).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var after = used - before + bytes;

        // What makes less of it is always possible.
        if (after > MaxBytes && bytes > before)
        {
            return false;
        }

        if (value is null)
        {
            await db.Values.Where(v => v.ScriptId == script && v.Key == key).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wp_scripting.kv (script_id, key, value, bytes) VALUES ({script}, {key}, {value}, {bytes})
                ON CONFLICT (script_id, key) DO UPDATE SET value = excluded.value, bytes = excluded.bytes
                """, ct).ConfigureAwait(false);
        }

        await db.Uses.Where(u => u.ScriptId == script).ExecuteUpdateAsync(u => u.SetProperty(x => x.Bytes, after), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }
}
