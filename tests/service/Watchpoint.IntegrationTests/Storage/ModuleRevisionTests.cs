using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Storage;

/// <summary>The revisions the configuration database raises by itself (spec STO §7.4).</summary>
[Trait("layer", "I")]
[Trait("spec", "STO")]
public sealed class ModuleRevisionTests(PostgresContainerFixture postgres)
{
    /// <summary>The tables of the configuration database that no node keeps in memory, or that have a way of their own (the reasons: spec STO §7.4).</summary>
    private static readonly string[] _notIn =
    [
        "wp_api.*", "wp_audit.*", "wp_commands.*", "wp_config.*", "wp_files.*", "wp_history.*", "wp_licensing.*", "wp_maintenance.impact_tokens", "wp_model.*",
        "wp_registry.*", "wp_reports.runs", "wp_reports.schedules", "wp_rights.*", "wp_secrets.*", "wp_integrations.*", "wp_state.*", "wp_health.metrics_5m",
        "wp_notifications.requests", "wp_notifications.messages", "wp_notifications.verifications", "wp_notifications.roster_calls", "wp_notifications.quota_counters", "wp_notifications.modems",
        "wp_scheduling.trigger_state", "wp_video.exports", "wp_scripting.kv", "wp_scripting.storage",
        "wp_automations.versions", "wp_automations.engine", "wp_automations.runs", "wp_automations.run_steps", "wp_automations.history",
        "wp_identity.sessions", "wp_identity.refresh_tokens", "wp_identity.identity_providers", "wp_identity.lockouts", "wp_identity.password_history", "wp_identity.mfa_totp", "wp_identity.mfa_recovery_codes",
        "wp_federation.link_states", "wp_federation.erasures", "wp_federation.open_erasures", "wp_federation.link_cursors", "wp_federation.fed_sites",
        "wp_federation.fed_alarms", "wp_federation.fed_events", "wp_federation.fed_states", "wp_federation.fed_devices", "wp_federation.fed_locations",
        "wp_identity.webauthn_credentials", "wp_identity.workstations", "wp_identity.workstation_enrolment_codes", "wp_identity.external_identities",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task STO_I_019_Every_write_raises_the_revision_of_its_part_and_a_sign_in_raises_none()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(STO_I_019_Every_write_raises_the_revision_of_its_part_and_a_sign_in_raises_none), Ct);
        await using var node = new StorageNode(db.ConnectionString);
        await using var connection = await TablesAsync(db);
        var store = node.Provider.CreateRevisionStore(node.Database);
        await store.InstallAsync(ConfigurationParts.Tables, Ct);
        var installed = await store.ReadAsync(Ct);
        async Task<IReadOnlyList<string>> RaisedByAsync(string sql)
        {
            var before = await store.ReadAsync(Ct);
            await ExecuteAsync(connection, sql);
            return [.. (await store.ReadAsync(Ct)).Where(r => r.Value != before[r.Key]).Select(r => r.Key)];
        }

        // Every node installs at its start: that is no change.
        await store.InstallAsync(ConfigurationParts.Tables, Ct);
        (await store.ReadAsync(Ct)).ShouldBe(installed, ignoreOrder: true);

        (await RaisedByAsync("INSERT INTO wp_scheduling.calendars VALUES (1, 'office')")).ShouldBe([ConfigurationParts.Scheduling]);
        (await RaisedByAsync("UPDATE wp_scheduling.calendars SET key = 'night'")).ShouldBe([ConfigurationParts.Scheduling]);
        (await RaisedByAsync("DELETE FROM wp_scheduling.calendars")).ShouldBe([ConfigurationParts.Scheduling]);
        (await RaisedByAsync("TRUNCATE wp_scheduling.calendars")).ShouldBe([ConfigurationParts.Scheduling]);
        (await RaisedByAsync("INSERT INTO wp_identity.users (id, login) VALUES (1, 'guard')")).ShouldBe([ConfigurationParts.Identity]);
        (await RaisedByAsync("UPDATE wp_identity.users SET last_sign_in_at = now(), row_version = 2, updated_at = now()")).ShouldBeEmpty("a sign-in");
        (await RaisedByAsync("UPDATE wp_identity.users SET enabled = false, row_version = 3")).ShouldBe([ConfigurationParts.Identity]);
        (await RaisedByAsync("BEGIN; UPDATE wp_identity.users SET enabled = true; ROLLBACK")).ShouldBeEmpty("nothing was written");

        // A column that a migration adds counts by itself once the next node has started, and that is a change.
        await ExecuteAsync(connection, "ALTER TABLE wp_identity.users ADD COLUMN badge text");
        await store.InstallAsync(ConfigurationParts.Tables, Ct);
        (await RaisedByAsync("UPDATE wp_identity.users SET badge = '12'")).ShouldBe([ConfigurationParts.Identity]);

        // What a publish compares: the revision before its own writes.
        var known = (await store.ReadAsync(Ct))[ConfigurationParts.Scheduling];
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, "INSERT INTO wp_scheduling.calendars VALUES (2, 'a'); INSERT INTO wp_scheduling.calendars VALUES (3, 'b')");
        (await store.ReadAsync(connection, transaction, Ct))[ConfigurationParts.Scheduling].ShouldBe(new PartRevision(known, known + 2));
        (await store.ReadAsync(Ct))[ConfigurationParts.Scheduling].ShouldBe(known, "not committed");
        await transaction.CommitAsync(Ct);
        (await store.ReadAsync(Ct))[ConfigurationParts.Scheduling].ShouldBe(known + 2);
    }

    [Fact]
    public async Task STO_I_020_Every_table_of_the_configuration_is_in_the_list_or_is_known_not_to_be()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "sto-i020", new NodeOptions(
            [new StateModule(), new HistoryModule(), new SchedulingModule(), new EventsModule(), new IdentityModule(), new RightsModule(), new AlarmsModule(), new NotificationsModule(),
                new CommandsModule(), new AuditModule(), new FilesModule(), new LicensingModule(), new MaintenanceModule(), new ConfigurationModule(), new HealthModule(),
                new AutomationsModule(), new SynopticsModule(), new ReportsModule(), new VideoModule(), new ScriptingModule(), new FederationModule()],
            new Dictionary<string, string?>(), null), Ct);
        await using var connection = new NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        async Task<List<string>> NamesAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var names = new List<string>();
            while (await reader.ReadAsync(Ct))
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }

        var tables = await NamesAsync("SELECT schemaname || '.' || tablename FROM pg_tables WHERE schemaname LIKE 'wp\\_%' AND tablename <> '__ef_migrations'");
        var triggers = await NamesAsync("""
            SELECT n.nspname || '.' || c.relname FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE t.tgname = 'wp_module_revision'
            """);
        var listed = ConfigurationParts.Tables.Select(t => StorageNaming.Schemas.SchemaFor(t.Module) + "." + t.Table).ToList();

        triggers.ShouldBe(listed, ignoreOrder: true);
        tables.Except(listed).Where(t => !_notIn.Contains(t) && !_notIn.Contains(t[..t.IndexOf('.', StringComparison.Ordinal)] + ".*")).ShouldBeEmpty(
            "a table that a node keeps in memory belongs in ConfigurationParts.Tables; any other one in this list and in STO §7.4, with the reason");
        foreach (var table in ConfigurationParts.Tables.Where(t => t.IgnoredColumns.Count > 0))
        {
            var columns = await NamesAsync($"SELECT column_name::text FROM information_schema.columns WHERE table_schema = '{StorageNaming.Schemas.SchemaFor(table.Module)}' AND table_name = '{table.Table}'");
            table.IgnoredColumns.Except(columns).ShouldBeEmpty();
        }

        // Every part has a module that reads it again.
        node.Services.GetServices<IConfigurationPart>().Select(p => p.Part).ShouldBe(ConfigurationParts.Tables.Select(t => t.Part).Distinct(), ignoreOrder: true);
    }

    [Fact]
    public async Task STO_I_021_Two_nodes_that_write_two_modules_at_once_wait_for_each_other_and_never_for_ever()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(STO_I_021_Two_nodes_that_write_two_modules_at_once_wait_for_each_other_and_never_for_ever), Ct);
        await using var node = new StorageNode(db.ConnectionString);
        await using (await TablesAsync(db))
        {
            var store = node.Provider.CreateRevisionStore(node.Database);
            await store.InstallAsync(ConfigurationParts.Tables, Ct);
            var before = await store.ReadAsync(Ct);
            const int Rounds = 50;

            // Two publishes in the order of the modules (CFG §7.1), and a direct write of each module.
            await Task.WhenAll(
                WriteAsync(1, "INSERT INTO wp_identity.users (id, login) VALUES (@id, 'u')", "INSERT INTO wp_scheduling.calendars VALUES (@id, 'c')"),
                WriteAsync(2, "INSERT INTO wp_identity.users (id, login) VALUES (@id, 'u')", "INSERT INTO wp_scheduling.calendars VALUES (@id, 'c')"),
                WriteAsync(3, "INSERT INTO wp_identity.users (id, login) VALUES (@id, 'u')"),
                WriteAsync(4, "INSERT INTO wp_scheduling.calendars VALUES (@id, 'c')"));

            var after = await store.ReadAsync(Ct);
            (after[ConfigurationParts.Identity] - before[ConfigurationParts.Identity]).ShouldBe(3 * Rounds, "no write is lost in the count");
            (after[ConfigurationParts.Scheduling] - before[ConfigurationParts.Scheduling]).ShouldBe(3 * Rounds);

            async Task WriteAsync(int writer, params string[] statements)
            {
                await using var connection = new NpgsqlConnection(db.ConnectionString);
                await connection.OpenAsync(Ct);
                for (var round = 0; round < Rounds; round++)
                {
                    await using var transaction = await connection.BeginTransactionAsync(Ct);
                    foreach (var statement in statements)
                    {
                        await using var command = new NpgsqlCommand(statement, connection, transaction);
                        command.Parameters.AddWithValue("id", (writer * 1000) + round);
                        await command.ExecuteNonQueryAsync(Ct);
                    }

                    await transaction.CommitAsync(Ct);
                }
            }
        }
    }

    /// <summary>Two tables of the list, as far as these tests need them.</summary>
    private static async Task<NpgsqlConnection> TablesAsync(PostgresDatabase db)
    {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(connection, """
            CREATE SCHEMA wp_scheduling; CREATE SCHEMA wp_identity;
            CREATE TABLE wp_scheduling.calendars (id int PRIMARY KEY, key text NOT NULL);
            CREATE TABLE wp_identity.users (id int PRIMARY KEY, login text NOT NULL, enabled boolean NOT NULL DEFAULT true, last_sign_in_at timestamptz, row_version bigint NOT NULL DEFAULT 1, updated_at timestamptz);
            """);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
