using System.Data.Common;
using Npgsql;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary>The revisions of the configuration (spec STO §7.4): one row per part, raised by a trigger before every statement that writes a table of the part.</summary>
internal sealed class PostgresRevisionStore(NpgsqlDataSource source) : IRevisionStore
{
    /// <summary>The name of the trigger on every table.</summary>
    public const string TriggerName = "wp_module_revision";

    public async Task InstallAsync(IReadOnlyCollection<RevisionedTable> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, PostgresProvider.EmbeddedSql("module-revisions.sql"), ct).ConfigureAwait(false);
        await using (var parts = new NpgsqlCommand(
            "INSERT INTO wp_config.module_revisions (module, revision, revision_before) SELECT unnest(@parts), 1, 1 ON CONFLICT (module) DO NOTHING", connection, transaction))
        {
            parts.Parameters.AddWithValue("parts", tables.Select(t => t.Part).Distinct(StringComparer.Ordinal).ToArray());
            await parts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var table in tables)
        {
            await InstallAsync(connection, transaction, table, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, long>> ReadAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT module, revision FROM wp_config.module_revisions", connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            revisions[reader.GetString(0)] = reader.GetInt64(1);
        }

        return revisions;
    }

    public async Task<IReadOnlyDictionary<string, PartRevision>> ReadAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT module, CASE WHEN written_by = pg_current_xact_id() THEN revision_before ELSE revision END, revision FROM wp_config.module_revisions";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var revisions = new Dictionary<string, PartRevision>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            revisions[reader.GetString(0)] = new PartRevision(reader.GetInt64(1), reader.GetInt64(2));
        }

        return revisions;
    }

    /// <summary>Creates the trigger of a table unless it is there as it should be: creating one waits for everybody who writes the table.</summary>
    private static async Task InstallAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RevisionedTable table, CancellationToken ct)
    {
        var schema = StorageNaming.Schemas.SchemaFor(table.Module);
        var columns = new List<string>();
        string? installed = null;
        await using (var command = new NpgsqlCommand(
            """
            SELECT a.attname, obj_description(t.oid, 'pg_trigger')
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
              JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
              LEFT JOIN pg_trigger t ON t.tgrelid = c.oid AND t.tgname = @trigger
             WHERE n.nspname = @schema AND c.relname = @table
             ORDER BY a.attnum
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("trigger", TriggerName);
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", table.Table);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                columns.Add(reader.GetString(0));
                installed = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        if (columns.Count == 0)
        {
            return; // The module does not run on this node (or in this test).
        }

        // The columns that count are named, never those that do not: a column a later migration adds counts by itself.
        var counted = table.IgnoredColumns.Count == 0 ? [] : columns.Where(c => !table.IgnoredColumns.Contains(c, StringComparer.Ordinal)).ToList();
        var description = $"Raises the revision of {table.Part}: {(counted.Count == 0 ? "every column" : string.Join(", ", counted))}";
        if (installed == description)
        {
            return;
        }

        var name = $"{Identifier(schema)}.{Identifier(table.Table)}";
        var update = counted.Count == 0 ? "UPDATE" : "UPDATE OF " + string.Join(", ", counted.Select(Identifier));
        await ExecuteAsync(connection, transaction,
            $"""
            DROP TRIGGER IF EXISTS {TriggerName} ON {name};
            CREATE TRIGGER {TriggerName} BEFORE INSERT OR DELETE OR TRUNCATE OR {update} ON {name}
                FOR EACH STATEMENT EXECUTE FUNCTION wp_config.raise_module_revision({Literal(table.Part)});
            COMMENT ON TRIGGER {TriggerName} ON {name} IS {Literal(description)};
            UPDATE wp_config.module_revisions SET revision = revision + 1 WHERE module = {Literal(table.Part)};
            """, ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
