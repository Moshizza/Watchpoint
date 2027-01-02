using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Xunit;

namespace Watchpoint.IntegrationTests.Reports;

/// <summary>The views beside what else happens in the database: readers, backups, updates, a second administrator (spec RPT §7.1).</summary>
public sealed partial class BiAccessTests
{
    private const string MarkSql = "SELECT obj_description('wp_bi'::regnamespace, 'pg_namespace')";

    [Fact]
    public async Task RPT_I_022_A_round_and_a_new_password_wait_for_no_reader_and_hold_up_nobody()
    {
        await ResetAsync(mayManage: true);
        await using var storage = new StorageNode(node.NodeConnectionString());
        var access = storage.Provider.CreateBiAccess(storage.Database, _stores);
        (await access.InstallAsync(Ct)).ShouldBeTrue();
        var mark = await BiNodeFixture.ScalarAsync<string>(node.ConnectionString, MarkSql, Ct);

        // A query that goes on, or a backup: both hold the views until their transaction ends.
        await using (var reader = new NpgsqlConnection(node.ConnectionString))
        {
            await reader.OpenAsync(Ct);
            await using var transaction = await reader.BeginTransactionAsync(Ct);
            await using (var read = new NpgsqlCommand(string.Join(';', _views.Select(v => $"SELECT * FROM wp_bi.{v} LIMIT 1")), reader, transaction))
            {
                await read.ExecuteNonQueryAsync(Ct);
            }

            await RefusedLockAsync(); // The reader is in the way of whoever wants to make them anew, else this proves nothing.
            var before = await ViewsAsync();
            (await access.InstallAsync(Ct)).ShouldBeTrue();
            (await access.EnableAsync("while-read", null, "1", Ct)).ShouldBe(BiAccessOutcome.Done);
            await BiNodeFixture.RowsAsync(As("while-read"), "SELECT id FROM wp_bi.v1_events LIMIT 1", Ct);
            (await ViewsAsync()).ShouldBe(before, "nothing was made anew");

            // Those of another version: left for later, without a failure, and who comes after the reader does not wait.
            await BiNodeFixture.ExecuteAsync(node.NodeConnectionString(), "COMMENT ON SCHEMA wp_bi IS 'of another version'", Ct);
            (await access.InstallAsync(Ct)).ShouldBeFalse();
            (await access.EnableAsync("while-read-2", "1", "2", Ct)).ShouldBe(BiAccessOutcome.Done);
            await BiNodeFixture.RowsAsync(As("while-read-2"), "SELECT id FROM wp_bi.v1_events LIMIT 1", Ct);
            (await ViewsAsync()).ShouldBe(before);
        }

        (await access.InstallAsync(Ct)).ShouldBeTrue();
        (await BiNodeFixture.ScalarAsync<string>(node.ConnectionString, MarkSql, Ct)).ShouldBe(mark);
        await BiNodeFixture.RowsAsync(As("while-read-2"), "SELECT id FROM wp_bi.v1_events LIMIT 1", Ct);
    }

    [Fact]
    public async Task RPT_I_022_An_older_program_leaves_the_views_as_the_newer_one_made_them()
    {
        await ResetAsync(mayManage: true);
        await using var db = await node.Postgres.CreateDatabaseAsync("BiOlder", Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        await storage.Startup.MigrateAsync(Ct);
        await storage.Provider.CreateHistoryStore(storage.Database).EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
        var access = storage.Provider.CreateBiAccess(storage.Database, [StoreKind.History]);
        (await access.InstallAsync(Ct)).ShouldBeTrue();
        await BiNodeFixture.ExecuteAsync(db.ConnectionString, """
            ALTER VIEW wp_bi.v1_alarms SET (security_barrier = false);
            COMMENT ON SCHEMA wp_bi IS 'of the newer version';
            UPDATE wp_config.program_version SET version = split_part(version, '.', 1) || '.' || (split_part(version, '.', 2)::int + 1) || '.0.0';
            """, Ct);

        (await access.InstallAsync(Ct)).ShouldBeTrue();
        (await access.EnableAsync("by-the-older", null, "1", Ct)).ShouldBe(BiAccessOutcome.Done);
        const string Shape = "SELECT obj_description('wp_bi'::regnamespace, 'pg_namespace') || ' ' || reloptions::text FROM pg_class WHERE oid = 'wp_bi.v1_alarms'::regclass";
        (await BiNodeFixture.ScalarAsync<string>(db.ConnectionString, Shape, Ct)).ShouldBe("of the newer version {security_barrier=false}");

        // The same program once it is the newest again: then it makes them as it knows them.
        await BiNodeFixture.ExecuteAsync(db.ConnectionString, "UPDATE wp_config.program_version SET version = '0.0.0.0'", Ct);
        (await access.InstallAsync(Ct)).ShouldBeTrue();
        (await BiNodeFixture.ScalarAsync<string>(db.ConnectionString, Shape, Ct)).ShouldEndWith("{security_barrier=true}");
    }

    [Theory]
    [InlineData(StoreKind.Configuration, "v1_devices", "ALTER TABLE wp_registry.devices ALTER COLUMN vendor_name TYPE varchar(1000)", "ALTER TABLE wp_registry.devices ALTER COLUMN vendor_name TYPE text")]
    [InlineData(StoreKind.History, "v1_commands", "ALTER TABLE wp_history.commands DROP COLUMN device_name", "ALTER TABLE wp_history.commands ADD COLUMN device_name text NULL")]
    [InlineData(StoreKind.Audit, "v1_audit", "ALTER TABLE wp_audit.records ALTER COLUMN action TYPE varchar(1000)", "ALTER TABLE wp_audit.records ALTER COLUMN action TYPE text")]
    public async Task RPT_I_023_An_update_that_changes_a_column_the_views_read_succeeds_and_they_come_back(StoreKind store, string view, string migration, string back)
    {
        await ResetAsync(mayManage: true);
        await using var db = await node.Postgres.CreateDatabaseAsync("BiUpdate", Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var access = storage.Provider.CreateBiAccess(storage.Database, [store]);
        switch (store)
        {
            case StoreKind.Configuration:
                await BiNodeFixture.ExecuteAsync(db.ConnectionString, await RegistryAsync(), Ct);
                break;
            case StoreKind.History:
                await storage.Provider.CreateHistoryStore(storage.Database).EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
                break;
            default:
                await storage.Provider.CreateAuditStore(storage.Database).EnsureSchemaAsync(Ct);
                break;
        }

        (await access.EnableAsync("over-an-update", null, "1", Ct)).ShouldBe(BiAccessOutcome.Done);
        var bi = new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = Role, Password = "over-an-update", Pooling = false }.ConnectionString;
        await BiNodeFixture.ExecuteAsync(db.ConnectionString, $"CREATE VIEW public.of_the_site AS SELECT * FROM wp_bi.{view}", Ct); // Somebody has built on it.

        // PostgreSQL refuses it while the views are there: that is what would have stopped the node.
        var refused = await Should.ThrowAsync<PostgresException>(() => BiNodeFixture.ExecuteAsync(db.ConnectionString, migration, Ct));
        await using var source = NpgsqlDataSource.Create(db.ConnectionString);
        if (store == StoreKind.Configuration)
        {
            (await storage.Provider.MakeWayAsync(storage.Database, new InvalidOperationException("A syntax error is nothing that the views are the reason of."), Ct)).ShouldBeFalse();
            (await storage.Provider.MakeWayAsync(storage.Database, new InvalidOperationException("The migration failed.", refused), Ct)).ShouldBeTrue();
            await BiNodeFixture.ExecuteAsync(db.ConnectionString, migration, Ct);
        }
        else
        {
            await PostgresBiViews.RunAsync(new PostgresSource(source), () => BiNodeFixture.ExecuteAsync(db.ConnectionString, migration, Ct), Ct);
        }

        await BiNodeFixture.ExecuteAsync(db.ConnectionString, back, Ct); // The views of this program read the column as it was.
        (await access.InstallAsync(Ct)).ShouldBeTrue();
        await BiNodeFixture.RowsAsync(bi, $"SELECT * FROM wp_bi.{view} LIMIT 1", Ct);
        (await access.DisableAsync("2", Ct)).ShouldBe(BiAccessOutcome.Done);
    }

    [Fact]
    public async Task RPT_I_024_Of_two_administrators_at_once_one_gets_a_password()
    {
        await ResetAsync(mayManage: true);
        using var admin = node.Client(node.AdminToken);
        foreach (var renewal in new[] { false, true })
        {
            var (first, second) = (await SeenAsync(admin), await SeenAsync(admin));
            var answers = await Task.WhenAll(admin.PostAsync(Path + "/password", first, Ct), admin.PostAsync(Path + "/password", second, Ct));
            answers.Select(a => a.StatusCode).ShouldBe([HttpStatusCode.OK, HttpStatusCode.Conflict], ignoreOrder: true, $"renewal: {renewal}");
            JsonNode.Parse(await answers.Single(a => a.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe("reports.bi.changed");
            var password = JsonNode.Parse(await answers.Single(a => a.StatusCode == HttpStatusCode.OK).Content.ReadAsStringAsync(Ct))!["password"]!.GetValue<string>();
            await BiNodeFixture.RowsAsync(As(password), "SELECT id FROM wp_bi.v1_events LIMIT 1", Ct);
        }

        // On two nodes, which do not wait for each other: the database decides.
        await using var other = new StorageNode(node.NodeConnectionString());
        var access = other.Provider.CreateBiAccess(other.Database, _stores);
        var seen = (await access.StateAsync(Ct)).Version;
        var outcomes = await Task.WhenAll(access.EnableAsync("of-one", seen, "one", Ct), access.EnableAsync("of-two", seen, "two", Ct));
        outcomes.ShouldBe([BiAccessOutcome.Done, BiAccessOutcome.Changed], ignoreOrder: true);
        await BiNodeFixture.RowsAsync(As(outcomes[0] == BiAccessOutcome.Done ? "of-one" : "of-two"), "SELECT 1", Ct);
        await RefusedAsync(outcomes[0] == BiAccessOutcome.Done ? "of-two" : "of-one");
    }

    [Fact]
    public async Task RPT_I_024_A_change_that_fails_is_in_the_audit_trail_and_what_everybody_may_do_on_the_page()
    {
        await ResetAsync(mayManage: true);
        using var admin = node.Client(node.AdminToken);
        (await StateAsync(admin))["databases"]![0]!["close"].ShouldBeNull("without the role nobody can sign in");
        var before = (await AuditedAsync()).Count;
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, "ALTER VIEW wp_bi.v1_audit OWNER TO CURRENT_USER", Ct); // The node cannot give a right on it any more.
        try
        {
            using var failed = await admin.PostAsync(Path + "/password", await SeenAsync(admin), Ct);
            (failed.StatusCode, JsonNode.Parse(await failed.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>()).ShouldBe((HttpStatusCode.ServiceUnavailable, "reports.bi.failed"));
        }
        finally
        {
            await BiNodeFixture.ExecuteAsync(node.ConnectionString, $"ALTER VIEW wp_bi.v1_audit OWNER TO {BiNodeFixture.NodeUser}", Ct);
        }

        (await RoleExistsAsync()).ShouldBeFalse();
        await BiNodeFixture.PollAsync(async () => (await AuditedAsync()).Count >= before + 2, Watchpoint.Testing.Async.TestTimeouts.Container, "both records are written", Ct);
        (await AuditedAsync()).Skip(before).ShouldBe(["reports.biPasswordSet | 0", "reports.biPasswordSet | 1"]);

        // The node is no superuser: large objects and jobs stay open to everybody, and the command for an administrator closes them.
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, "GRANT EXECUTE ON FUNCTION lo_creat(integer), lo_create(oid), lo_from_bytea(oid, bytea) TO PUBLIC", Ct);
        var password = await SetPasswordAsync();
        var close = (await StateAsync(admin))["databases"]![0]!["close"]!.GetValue<string>();
        close.ShouldContain("lo_creat");
        close.ShouldNotContain("TEMPORARY"); // The node owns the database and has done this itself.
        await BiNodeFixture.ExecuteAsync(As(password, writing: true), "SELECT lo_create(0)", Ct);
        await node.Postgres.PsqlAsync(new NpgsqlConnectionStringBuilder(node.ConnectionString).Database!, close, string.Empty, Ct);
        (await StateAsync(admin))["databases"]![0]!["close"].ShouldBeNull();
        foreach (var refused in _forSuperusers)
        {
            (await RefusalAsync(As(password, writing: true), refused)).ShouldBe(PostgresErrorCodes.InsufficientPrivilege, refused);
        }
    }

    [Fact]
    public async Task RPT_I_025_The_node_TimescaleDB_and_a_backup_work_when_everything_is_taken_from_everybody()
    {
        await ResetAsync(mayManage: true);
        await using var db = await node.Postgres.CreateDatabaseAsync("BiClosed", Ct);

        // An ordinary user that owns the database, as in production, and the commands of the page run by an administrator.
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, $"ALTER DATABASE \"{db.Name}\" OWNER TO {BiNodeFixture.NodeUser}", Ct);
        await using var storage = new StorageNode(node.NodeConnectionString(db.ConnectionString));
        var (history, audit, now) = (storage.Provider.CreateHistoryStore(storage.Database), storage.Provider.CreateAuditStore(storage.Database), TimeProvider.System.GetUtcNow());
        var access = storage.Provider.CreateBiAccess(storage.Database, [StoreKind.History, StoreKind.Audit]);
        await StartAsync();
        (await access.EnableAsync("closed", null, "1", Ct)).ShouldBe(BiAccessOutcome.Done);
        await node.Postgres.PsqlAsync(db.Name, (await access.StateAsync(Ct)).Close!, string.Empty, Ct);
        (await access.StateAsync(Ct)).Close.ShouldBeNull();

        // All that a start and the work of a node do with the database, and every job of TimescaleDB, as their owner.
        await StartAsync();
        await history.WriteEventsAsync(
            [new(now, Guid.CreateVersion7(), 1, "door.opened", 0, 1, now, null, null, null, null, null, null, null, 0, null, "{}", null, [], "events.x.title", "{}", null, null, null)], Ct);
        (await BiNodeFixture.ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_bi.v1_events", Ct)).ShouldBe(1);
        var jobs = await BiNodeFixture.RowsAsync(db.ConnectionString, $"SELECT job_id FROM timescaledb_information.jobs WHERE owner::text = '{BiNodeFixture.NodeUser}'", Ct);
        jobs.ShouldNotBeEmpty();
        foreach (var job in jobs)
        {
            await BiNodeFixture.ExecuteAsync(node.NodeConnectionString(db.ConnectionString), $"CALL run_job({job})", Ct);
        }

        // Backup and restore (DEP §9).
        await using var restored = await node.Postgres.CreateDatabaseAsync("BiRestored", Ct);
        await node.Postgres.CopyWithDumpAsync(db.Name, restored.Name, Ct);
        (await BiNodeFixture.ScalarAsync<long>(restored.ConnectionString, "SELECT count(*) FROM wp_bi.v1_events", Ct)).ShouldBe(1);
        await BiNodeFixture.RowsAsync(new NpgsqlConnectionStringBuilder(restored.ConnectionString) { Username = Role, Password = "closed", Pooling = false }.ConnectionString, "SELECT id FROM wp_bi.v1_events", Ct);
        (await access.DisableAsync("2", Ct)).ShouldBe(BiAccessOutcome.Done);

        async Task StartAsync()
        {
            await audit.EnsureSchemaAsync(Ct);
            await history.EnsureSchemaAsync(now, Ct);
            await history.ApplyRetentionAsync(new Dictionary<string, TimeSpan> { ["events"] = TimeSpan.FromDays(7) }, now, new HistoryArchiveUse(Guid.CreateVersion7(), false, null), Ct);
            await history.ApplyCompressionAsync(Ct);
            await history.EnsureAggregatesSchemaAsync(Ct);
        }
    }

    /// <summary>The tables of the registry that the views read, as the migrations have made them.</summary>
    private async Task<string> RegistryAsync()
    {
        var columns = await BiNodeFixture.RowsAsync(node.ConnectionString, """
            SELECT format('CREATE TABLE wp_registry.%I (%s);', c.relname, string_agg(format('%I %s', a.attname, format_type(a.atttypid, a.atttypmod)), ', ' ORDER BY a.attnum))
            FROM pg_class c JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE c.relnamespace = 'wp_registry'::regnamespace AND c.relkind = 'r' GROUP BY c.relname
            """, Ct);
        return "CREATE SCHEMA wp_registry;" + string.Concat(columns);
    }

    private Task<List<string>> ViewsAsync() => BiNodeFixture.RowsAsync(node.ConnectionString, "SELECT c.relname, r.xmin FROM pg_class c JOIN pg_rewrite r ON r.ev_class = c.oid WHERE c.relnamespace = 'wp_bi'::regnamespace ORDER BY c.relname", Ct);

    private async Task RefusedLockAsync() => (await Should.ThrowAsync<PostgresException>(() =>
        BiNodeFixture.ExecuteAsync(node.ConnectionString, "BEGIN; LOCK TABLE wp_bi.v1_events IN ACCESS EXCLUSIVE MODE NOWAIT", Ct))).SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
}
