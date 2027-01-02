using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Publish;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Configuration.Internal.Storage;

/// <summary>
/// The versions in <c>wp_config</c> and the publish transaction on the configuration database (spec CFG §7.1): the
/// publish lock is an advisory lock of the connection, held until everything after the commit is done and gone with the node;
/// modules write in the same transaction.
/// </summary>
internal sealed class PostgresPublishStore(IStoreConnectionFactory connections, IDbContextFactory<ConfigDbContext> factory, IConfigObjectTypeRegistry types) : IPublishStore
{
    /// <summary>The advisory lock key of the publish lock ("wp_config.publish").</summary>
    public const long PublishLockKey = 0x77705F636F6E6667;

    private (string Versions, string Entries)? _tables;

    public async Task<IPublishTransaction> BeginAsync(CancellationToken ct) => (await BeginAsync("SELECT pg_advisory_lock(@key)", ct).ConfigureAwait(false))!;

    public Task<IPublishTransaction?> TryBeginAsync(CancellationToken ct) => BeginAsync("SELECT pg_try_advisory_lock(@key)", ct);

    public async Task<VersionRecord?> OfDraftAsync(DraftId draft, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Versions.AsNoTracking().FirstOrDefaultAsync(v => v.DraftId == draft.Value, ct).ConfigureAwait(false) is { } row
            ? await RecordAsync(db, row, ct).ConfigureAwait(false)
            : null;
    }

    public async Task<bool> HasVersionAsync(DraftId draft, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Versions.AnyAsync(v => v.DraftId == draft.Value, ct).ConfigureAwait(false);
    }

    public async Task<VersionRecord?> GetAsync(long version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Versions.AsNoTracking().FirstOrDefaultAsync(v => v.Version == version, ct).ConfigureAwait(false) is { } row
            ? await RecordAsync(db, row, ct).ConfigureAwait(false)
            : null;
    }

    public async Task<IReadOnlyList<ConfigVersion>> ListAsync(VersionQuery query, int skip, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var versions = db.Versions.AsNoTracking();
        if (query.Type is not null || query.ObjectId is not null)
        {
            var touched = db.VersionEntries.Where(e => (query.Type == null || e.Type == query.Type) && (query.ObjectId == null || e.ObjectId == query.ObjectId))
                .Select(e => e.Version);
            versions = versions.Where(v => touched.Contains(v.Version));
        }

        if (query.From is { } from)
        {
            versions = versions.Where(v => v.PublishedAt >= from);
        }

        if (query.To is { } to)
        {
            versions = versions.Where(v => v.PublishedAt < to);
        }

        var rows = await versions.OrderByDescending(v => v.Version).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(Version)];
    }

    public async Task<IReadOnlyList<VersionRecord>> AfterAsync(long version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Versions.AsNoTracking().Where(v => v.Version > version).OrderByDescending(v => v.Version).ToListAsync(ct).ConfigureAwait(false);
        var records = new List<VersionRecord>(rows.Count);
        foreach (var row in rows)
        {
            records.Add(await RecordAsync(db, row, ct).ConfigureAwait(false));
        }

        return records;
    }

    public async Task<AppliedEntry?> ObjectAtAsync(ConfigObjectRef obj, long version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.VersionEntries.AsNoTracking()
            .Where(e => e.Type == obj.Type && e.ObjectId == obj.Id && e.Version <= version)
            .OrderByDescending(e => e.Version).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? Applied(row) : null;
    }

    public async Task<IReadOnlyList<AppliedEntry>> LastAsync(IReadOnlyCollection<ConfigObjectRef> objects, CancellationToken ct)
    {
        var wanted = objects.ToHashSet();
        var ids = wanted.Select(o => o.Id).Distinct().ToList();
        var kinds = wanted.Select(o => o.Type).Distinct().ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.VersionEntries.AsNoTracking()
            .Where(e => kinds.Contains(e.Type) && ids.Contains(e.ObjectId)
                && !db.VersionEntries.Any(later => later.Type == e.Type && later.ObjectId == e.ObjectId && later.Version > e.Version))
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(Applied).Where(e => wanted.Contains(e.Ref))];
    }

    public async Task<AppliedEntry?> RevisionAsync(ConfigObjectRef obj, long objectVersion, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.VersionEntries.AsNoTracking()
            .Where(e => e.Type == obj.Type && e.ObjectId == obj.Id && e.NewVersion == objectVersion && e.After != null)
            .OrderByDescending(e => e.Version).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? Applied(row) : null;
    }

    private async Task<VersionRecord> RecordAsync(ConfigDbContext db, VersionRow row, CancellationToken ct)
    {
        var entries = await db.VersionEntries.AsNoTracking().Where(e => e.Version == row.Version).OrderBy(e => e.Position).ToListAsync(ct).ConfigureAwait(false);
        return new VersionRecord(Version(row), ChangeSetId.From(row.ChangeSetId), [.. entries.Select(Applied)],
            ConfigJson.Read<List<DraftEntry>>(row.Inverse), ConfigJson.Read<List<DiffEntry>>(row.Diff));
    }

    private static ConfigVersion Version(VersionRow row) =>
        new(row.Version, row.PublishedAt, UserId.From(row.Author), row.Comment, DraftId.From(row.DraftId), ConfigJson.Read<Dictionary<string, int>>(row.Summary));

    private AppliedEntry Applied(VersionEntryRow row) =>
        new(new ConfigObjectRef(row.Type, row.ObjectId), Enum.Parse<EntryOperation>(row.Operation), row.NewVersion,
            types.Respell(row.Type, ConfigJson.Document(row.Before)), types.Respell(row.Type, ConfigJson.Document(row.After)));

    private async Task<IPublishTransaction?> BeginAsync(string takeLock, CancellationToken ct)
    {
        var tables = await TablesAsync(ct).ConfigureAwait(false);
        var connection = await connections.OpenConnectionAsync(StoreKind.Configuration, ct).ConfigureAwait(false);
        try
        {
            await using (var command = Command(connection, null, takeLock, ("key", PublishLockKey)))
            {
                if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is false)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        try
        {
            // The version of a commit that nobody answered may be on one server only: what is read under this lock counts as written.
            await UnconfirmedWrite.ConfirmEarlierAsync(connection, ct).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            return new PublishTransaction(connection, transaction, tables.Versions, tables.Entries);
        }
        catch
        {
            await ReleaseAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Gives the lock back before the connection goes to the pool, where it would live on.</summary>
    private static async Task ReleaseAsync(DbConnection connection)
    {
        try
        {
            await using var command = Command(connection, null, "SELECT pg_advisory_unlock(@key)", ("key", PublishLockKey));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The connection is broken, and its lock gone with it.
        }

        await connection.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<(string Versions, string Entries)> TablesAsync(CancellationToken ct)
    {
        if (_tables is { } known)
        {
            return known;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        string Name(Type type)
        {
            var entity = db.Model.FindEntityType(type)!;
            return entity.GetSchema() is { } schema ? $"\"{schema}\".\"{entity.GetTableName()}\"" : $"\"{entity.GetTableName()}\"";
        }

        var tables = (Name(typeof(VersionRow)), Name(typeof(VersionEntryRow)));
        _tables = tables;
        return tables;
    }

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Only schema-derived table names (from the EF model) are interpolated into the SQL; every value is a parameter.
        command.CommandText = sql; // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private sealed class PublishTransaction(DbConnection connection, DbTransaction first, string versions, string entries) : IPublishTransaction
    {
        private DbTransaction _transaction = first;

        public DbConnection Connection => connection;

        public DbTransaction Transaction => _transaction;

        public async Task<long> NextVersionAsync(CancellationToken ct)
        {
            // {versions} is the EF model's table name, not request input.
            await using var command = Command(connection, _transaction, $"SELECT COALESCE(MAX(version), 0) + 1 FROM {versions}"); // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }

        public async Task WriteAsync(VersionRecord record, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(record);
            var v = record.Version;
            // {versions} / {entries}: the EF model's table names, not request input.
            await using (var command = Command(connection, _transaction, // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
                $"INSERT INTO {versions} (version, published_at, author, comment, draft_id, change_set_id, summary, inverse, diff) " +
                "VALUES (@version, @at, @author, @comment, @draft, @changeSet, CAST(@summary AS jsonb), CAST(@inverse AS jsonb), CAST(@diff AS jsonb))",
                ("version", v.Version), ("at", v.PublishedAt), ("author", v.Author.Value), ("comment", v.Comment), ("draft", v.Draft.Value),
                ("changeSet", record.ChangeSet.Value), ("summary", ConfigJson.Write(v.Summary)), ("inverse", ConfigJson.Write(record.Inverse)),
                ("diff", ConfigJson.Write(record.Diff))))
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // All in one statement: the modules hold what they wrote until the commit, and 10,000 statements take 3 s (#901).
            var e = record.Entries;
            await using (var command = Command(connection, _transaction, // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
                $"INSERT INTO {entries} (version, position, type, object_id, operation, new_version, before, after) " +
                "SELECT @version, t.position - 1, t.type, t.id, t.operation, t.new_version, CAST(t.before AS jsonb), CAST(t.after AS jsonb) " +
                "FROM unnest(@types, @ids, @operations, @newVersions, @before, @after) WITH ORDINALITY AS t(type, id, operation, new_version, before, after, position)",
                ("version", v.Version), ("types", e.Select(x => x.Ref.Type).ToArray()), ("ids", e.Select(x => x.Ref.Id).ToArray()),
                ("operations", e.Select(x => x.Operation.ToString()).ToArray()), ("newVersions", e.Select(x => x.NewVersion).ToArray()),
                ("before", e.Select(x => ConfigJson.Document(x.Before)).ToArray()), ("after", e.Select(x => ConfigJson.Document(x.After)).ToArray())))
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        public Task CommitAsync(CancellationToken ct) => _transaction.CommitConfirmedAsync(ct);

        public async Task RollbackAsync() => await _transaction.DisposeAsync().ConfigureAwait(false);

        public async Task BeginAgainAsync(CancellationToken ct)
        {
            await RollbackAsync().ConfigureAwait(false);
            _transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            await ReleaseAsync(connection).ConfigureAwait(false);
        }
    }
}
