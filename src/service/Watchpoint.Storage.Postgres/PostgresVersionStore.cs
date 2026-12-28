using Npgsql;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary>The version of the configuration database and of the programs that run on it (spec STO §6.3). Times are the database's: the clocks of the nodes differ.</summary>
internal sealed class PostgresVersionStore(NpgsqlDataSource source) : IVersionStore
{
    /// <summary>A program that has not said for so long that it runs does not count: three beats.</summary>
    internal const int SilentAfterSeconds = 180;

    private const string Say = """
        INSERT INTO wp_config.running_programs (node_id, name, version, seen_at) VALUES (@node, @name, @version, now())
        ON CONFLICT (node_id) DO UPDATE SET name = excluded.name, version = excluded.version, seen_at = excluded.seen_at
        """;

    public async Task<DatabaseVersions> ReadAsync(Guid node, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (var exists = new NpgsqlCommand("SELECT to_regclass('wp_config.program_version') IS NOT NULL AND to_regclass('wp_config.running_programs') IS NOT NULL", connection))
        {
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            {
                return new DatabaseVersions(null, []);
            }
        }

        var database = await VersionAsync(connection, ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT node_id, name, version FROM wp_config.running_programs WHERE node_id <> @node AND seen_at > now() - make_interval(secs => @silent) ORDER BY name", connection);
        command.Parameters.AddWithValue("node", node);
        command.Parameters.AddWithValue("silent", (double)SilentAfterSeconds);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var running = new List<StorageProgram>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            running.Add(new StorageProgram(reader.GetGuid(0), reader.GetString(1), Version.Parse(reader.GetString(2))));
        }

        return new DatabaseVersions(database, running);
    }

    public async Task EnterAsync(StorageProgram program, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var tables = new NpgsqlCommand(PostgresProvider.EmbeddedSql("program-versions.sql"), connection, transaction))
        {
            await tables.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SayAsync(connection, program, ct).ConfigureAwait(false);

        // Never back: an older program next to a newer one does not undo what that one did. The lock of the migrations keeps the others out.
        if (await VersionAsync(connection, ct).ConfigureAwait(false) is not { } database || database < program.Version)
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO wp_config.program_version (version, migrated_at) VALUES (@version, now()) ON CONFLICT (id) DO UPDATE SET version = excluded.version, migrated_at = excluded.migrated_at",
                connection, transaction);
            command.Parameters.AddWithValue("version", program.Version.ToString());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<Version?> BeatAsync(StorageProgram program, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await SayAsync(connection, program, ct).ConfigureAwait(false);
        return await VersionAsync(connection, ct).ConfigureAwait(false);
    }

    public async Task LeaveAsync(Guid node, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("DELETE FROM wp_config.running_programs WHERE node_id = @node", connection);
        command.Parameters.AddWithValue("node", node);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task SayAsync(NpgsqlConnection connection, StorageProgram program, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(Say, connection);
        command.Parameters.AddWithValue("node", program.Node);
        command.Parameters.AddWithValue("name", program.Name);
        command.Parameters.AddWithValue("version", program.Version.ToString());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<Version?> VersionAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT version FROM wp_config.program_version", connection);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string version ? Version.Parse(version) : null;
    }
}
