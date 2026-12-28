using Npgsql;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>What the configuration database knows about the versions of the program (spec STO §6.3).</summary>
[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class ProgramVersionTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_I_023_The_database_knows_its_version_and_who_runs_on_it()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(STO_I_023_The_database_knows_its_version_and_who_runs_on_it), Ct);
        await using var node = new StorageNode(db.ConnectionString);
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        var store = node.Provider.CreateVersionStore(node.Database);
        var (a, b) = (new StorageProgram(Guid.NewGuid(), "a", new Version(1, 9, 0, 0)), new StorageProgram(Guid.NewGuid(), "b", new Version(1, 10, 0, 0)));

        var empty = await store.ReadAsync(a.Node, Ct);
        (empty.Database, empty.Running.Count).ShouldBe((null, 0));
        (await ScalarAsync(connection, "SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'wp\\_%'")).ShouldBe(0L, "reading writes nothing");

        await store.EnterAsync(a, Ct);
        await store.EnterAsync(b, Ct);
        await store.EnterAsync(a, Ct);
        var seen = await store.ReadAsync(a.Node, Ct);
        (seen.Database, seen.Running.ShouldHaveSingleItem()).ShouldBe((b.Version, b));

        // As after a restore, or a node that lost its power: it does not count.
        await ScalarAsync(connection, "UPDATE wp_config.running_programs SET seen_at = now() - interval '4 minutes'");
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBeEmpty();
        (await store.BeatAsync(b, Ct)).ShouldBe(b.Version);
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBe([b]);
        await store.LeaveAsync(b.Node, Ct);
        (await store.ReadAsync(a.Node, Ct)).Running.ShouldBeEmpty();
    }

    [Fact]
    public async Task STO_I_025_An_older_program_leaves_what_the_newer_version_made()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(STO_I_025_An_older_program_leaves_what_the_newer_version_made), Ct);
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var updating = new NpgsqlConnection(db.ConnectionString);
        await updating.OpenAsync(Ct);
        await using (var before = new StorageNode(db.ConnectionString))
        {
            await StartAsync(before);

            // The newer version comes in while this one waits for its turn.
            await ScalarAsync(updating, "SELECT pg_advisory_lock(hashtext('wp_audit_schema'))");
            var waiting = before.Provider.CreateAuditStore(before.Database).EnsureSchemaAsync(Ct);
            await Eventually.UntilAsync(async () => await ScalarAsync(connection, "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))") is true, ct: Ct);
            await ScalarAsync(connection, """
                UPDATE wp_config.program_version SET version = split_part(version, '.', 1) || '.' || (split_part(version, '.', 2)::int + 1) || '.0.0';
                CREATE OR REPLACE FUNCTION wp_audit.reject_delete() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RETURN NULL; /* newer */ END $f$;
                """);
            await ScalarAsync(updating, "SELECT pg_advisory_unlock(hashtext('wp_audit_schema'))");
            await waiting;
            (await ShapeAsync(connection)).ShouldContain("newer");
        }

        // What an update to the next minor version may do: other functions, other indexes, other settings of a table.
        await ScalarAsync(connection, """
            CREATE OR REPLACE FUNCTION wp_config.raise_module_revision() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RETURN NULL; /* newer */ END $f$;
            DROP INDEX wp_audit.records_action, wp_history.events_kind_time, wp_state.items_kind_partition;
            ALTER TABLE wp_history.policy_overrides RENAME COLUMN policy TO rules;
            """);
        if (await ScalarAsync(connection, "SELECT count(*) FROM pg_extension WHERE extname = 'timescaledb'") is 1L)
        {
            await ScalarAsync(connection, "ALTER TABLE wp_history.events SET (timescaledb.compress, timescaledb.compress_segmentby = 'kind')");
        }

        var made = await ShapeAsync(connection);
        made.ShouldContain("newer");
        await using (var older = new StorageNode(db.ConnectionString))
        {
            await StartAsync(older);
        }

        (await ShapeAsync(connection)).ShouldBe(made);

        // The update stopped before the newer version made everything: this program says so instead of making it itself.
        await ScalarAsync(connection, "DROP TABLE wp_state.checkpoints; DROP TABLE wp_audit.checkpoints");
        await using var early = new StorageNode(db.ConnectionString);
        (await Should.ThrowAsync<StorageStartupException>(() => early.Startup.MigrateAsync(Ct))).Error.Args["missing"].ShouldBe("wp_state.checkpoints");
        (await Should.ThrowAsync<InvalidOperationException>(() => early.Provider.CreateAuditStore(early.Database).EnsureSchemaAsync(Ct))).Message.ShouldContain("wp_audit.checkpoints");
    }

    /// <summary>Everything that makes or changes a table, a function or a setting when a node starts.</summary>
    private static async Task StartAsync(StorageNode node)
    {
        await node.Startup.MigrateAsync(Ct);
        await node.Provider.CreateAuditStore(node.Database).EnsureSchemaAsync(Ct);
        var history = node.Provider.CreateHistoryStore(node.Database);
        await history.EnsureSchemaAsync(DateTimeOffset.UtcNow, Ct);
        await history.ApplyCompressionAsync(Ct);
        await history.EnsureAggregatesSchemaAsync(Ct);
    }

    private static async Task<string> ShapeAsync(NpgsqlConnection connection)
    {
        var shape = (string)(await ScalarAsync(connection, """
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
              SELECT table_schema || '.' || table_name || '.' || column_name || ' ' || data_type AS line FROM information_schema.columns WHERE table_schema LIKE 'wp\_%'
              UNION ALL SELECT indexdef FROM pg_indexes WHERE schemaname LIKE 'wp\_%'
              UNION ALL SELECT p.oid::regprocedure || ' ' || prosrc FROM pg_proc p JOIN pg_namespace n ON n.oid = pronamespace WHERE nspname LIKE 'wp\_%'
              UNION ALL SELECT tgrelid::regclass || ' ' || pg_get_triggerdef(t.oid) FROM pg_trigger t WHERE NOT tgisinternal
              UNION ALL SELECT version FROM wp_config.program_version) shape
            """))!;
        return await ScalarAsync(connection, "SELECT to_regclass('timescaledb_information.hypertable_compression_settings') IS NOT NULL") is true
            ? shape + await ScalarAsync(connection, "SELECT string_agg(to_jsonb(s)::text, E'\\n' ORDER BY to_jsonb(s)::text) FROM timescaledb_information.hypertable_compression_settings s")
            : shape;
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
