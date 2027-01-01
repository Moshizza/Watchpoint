using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Model.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Reports;

/// <summary>
/// A host whose database user is an ordinary one that owns the database and may not make roles: so it starts. The PostgreSQL server is one of its own,
/// because the role of the BI tools is one of the whole server.
/// </summary>
public sealed class BiNodeFixture : ApiNodeFixture, IAsyncLifetime
{
    internal const string NodeUser = "wp_node";
    private const string NodePassword = "node-of-the-test";
    private readonly PostgresContainerFixture _postgres;

    public BiNodeFixture()
        : this(PostgresContainerFixture.WithOptions(new ContainerFixtureOptions()))
    {
    }

    private BiNodeFixture(PostgresContainerFixture postgres)
        : base(postgres) => _postgres = postgres;

    internal PostgresContainerFixture Postgres => _postgres;

    /// <summary>May run every report and manage users, but not the access of BI tools.</summary>
    internal string Other { get; private set; } = string.Empty;

    /// <summary>The database as the node reaches it.</summary>
    internal string NodeConnectionString(string? connectionString = null) =>
        new NpgsqlConnectionStringBuilder(connectionString ?? ConnectionString) { Username = NodeUser, Password = NodePassword }.ConnectionString;

    protected override void Configure(Dictionary<string, JsonNode> sections) => sections["Database"] = HostProcess.DatabaseSection(NodeConnectionString());

    private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
    {
        await ExecuteAsync(ConnectionString, $"""
            CREATE ROLE {NodeUser} LOGIN PASSWORD '{NodePassword}';
            DO $$ BEGIN EXECUTE format('ALTER DATABASE %I OWNER TO {NodeUser}', current_database()); END $$;
            """, ct);
        return await base.StartHostAsync(sections, data, ct);
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        Other = await ReportsNodeFixture.UserAsync(this, admin, "bi-other",
            [new { permission = "reports.run", scope = new { everything = true } }, new { permission = "admin.audit.view", scope = new { everything = true } }], ct);
        await PollAsync(async () => await ScalarAsync<long>(ConnectionString, "SELECT count(*) FROM pg_views WHERE schemaname = 'wp_bi'", ct) == 7,
            Watchpoint.Testing.Async.TestTimeouts.Container, "the views are made", ct);
    }

    public new async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    internal static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<T> ScalarAsync<T>(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    internal static async Task<List<string>> RowsAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<string> rows = [];
        while (await reader.ReadAsync(ct))
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}

/// <summary>The views for BI tools and the role that reads them (spec RPT §7.1), one test after the other: the role is one of the whole server.</summary>
[Trait("layer", "I")]
[Trait("spec", "RPT")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Constants of the test")]
public sealed partial class BiAccessTests(BiNodeFixture node) : IClassFixture<BiNodeFixture>
{
    private const string Role = "watchpoint_bi";
    private const string Path = "api/v1/reports/bi";

    /// <summary>What PostgreSQL and TimescaleDB show everybody: names and sizes of tables, never a row of ours.</summary>
    private const string Ours = "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_%' AND n.nspname NOT LIKE '%timescaledb%'";

    private static readonly string[] _views = ["v1_alarm_timeline", "v1_alarms", "v1_audit", "v1_commands", "v1_devices", "v1_events", "v1_locations"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RPT_I_003_The_role_reads_the_views_and_nothing_else_also_after_a_later_migration()
    {
        await ResetAsync(mayManage: true);
        var password = await SetPasswordAsync();
        var bi = As(password);
        foreach (var view in _views)
        {
            await BiNodeFixture.RowsAsync(bi, $"SELECT * FROM wp_bi.{view} LIMIT 5", Ct);
        }

        (await BiNodeFixture.ScalarAsync<long>(bi, "SELECT count(*) FROM wp_bi.v1_devices", Ct)).ShouldBeGreaterThan(0);

        // A later migration: a table in a schema of ours, in a new one and in public, a function, and something new in the schema of the views itself.
        await BiNodeFixture.ExecuteAsync(node.NodeConnectionString(), """
            CREATE TABLE wp_registry.later (secret text); INSERT INTO wp_registry.later VALUES ('x');
            CREATE SCHEMA wp_later; CREATE TABLE wp_later.later (secret text);
            CREATE TABLE public.later (secret text);
            CREATE TABLE wp_bi.later (secret text);
            CREATE VIEW wp_bi.v1_later AS SELECT * FROM wp_registry.later;
            """, Ct);
        try
        {
            await OnlyTheViewsAsync(bi);
            await OnlyTheViewsAsync(As(await SetPasswordAsync())); // Setting it again gives the rights again.
        }
        finally
        {
            await BiNodeFixture.ExecuteAsync(node.ConnectionString, "DROP VIEW wp_bi.v1_later; DROP TABLE wp_bi.later, public.later, wp_registry.later; DROP SCHEMA wp_later CASCADE", Ct);
        }
    }

    [Fact]
    public async Task RPT_I_014_The_password_is_shown_once_and_stands_nowhere_else()
    {
        await ResetAsync(mayManage: true);
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, "ALTER SYSTEM SET log_statement = 'all'; ", Ct);
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, "SELECT pg_reload_conf()", Ct);
        var before = await AuditedAsync();
        using var admin = node.Client(node.AdminToken);
        var state = await StateAsync(admin);
        (state["enabled"]!.GetValue<bool>(), state["databases"]![0]!["roleExists"]!.GetValue<bool>()).ShouldBe((false, false));

        using var response = await admin.PostAsync(Path + "/password", await SeenAsync(admin), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var first = JsonNode.Parse(body)!["password"]!.GetValue<string>();
        first.ShouldMatch("^[A-Za-z0-9]{43}$");
        (await BiNodeFixture.ScalarAsync<string>(As(first), "SELECT current_user::text", Ct)).ShouldBe(Role);
        state = await StateAsync(admin);
        state["enabled"]!.GetValue<bool>().ShouldBeTrue();
        state.ToJsonString().ShouldNotContain(first);

        // A connection that is open does not outlive its password.
        await using var open = new NpgsqlConnection(As(first));
        await open.OpenAsync(Ct);
        var second = await SetPasswordAsync();
        second.ShouldNotBe(first);
        await EndedAsync(open);
        await RefusedAsync(first);
        await using var later = new NpgsqlConnection(As(second));
        await later.OpenAsync(Ct);

        using var off = await admin.DeleteAsync(Path + "/password", Ct);
        off.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await EndedAsync(later);
        await RefusedAsync(second);
        await RefusedAsync(string.Empty);
        (await BiNodeFixture.ScalarAsync<bool>(node.ConnectionString, $"SELECT rolpassword IS NULL AND NOT rolcanlogin FROM pg_authid WHERE rolname = '{Role}'", Ct)).ShouldBeTrue();

        // Who did it is in the audit trail; the passwords are neither there nor in a table, a log of the node or the log of PostgreSQL.
        (await AuditedAsync()).Skip(before.Count).ShouldBe(["reports.biPasswordSet | 0", "reports.biPasswordRenewed | 0", "reports.biDisabled | 0"]);
        var server = await node.Postgres.LogsAsync(Ct);
        server.ShouldContain("ALTER ROLE watchpoint_bi WITH LOGIN"); // The log has the statements, else this proves nothing.
        var logs = string.Concat(Directory.EnumerateFiles(System.IO.Path.Combine(node.DataDirectory, "logs"), "*", SearchOption.AllDirectories).Select(ReadShared));
        logs.Length.ShouldBeGreaterThan(0);
        var audit = string.Join('\n', await BiNodeFixture.RowsAsync(node.ConnectionString, "SELECT r::text FROM wp_audit.records r", Ct));
        foreach (var password in new[] { first, second })
        {
            server.ShouldNotContain(password);
            logs.ShouldNotContain(password);
            node.Host.Output.ShouldNotContain(password);
            audit.ShouldNotContain(password);
        }
    }

    [Fact]
    public async Task RPT_I_015_Only_who_may_manage_the_access_sees_and_changes_it()
    {
        await ResetAsync(mayManage: true);
        using var other = node.Client(node.Other);
        using var anonymous = node.Client();
        foreach (var (client, status) in new[] { (other, HttpStatusCode.Forbidden), (anonymous, HttpStatusCode.Unauthorized) })
        {
            using var get = await client.GetAsync(Path, Ct);
            using var post = await client.PostAsync(Path + "/password", null, Ct);
            using var delete = await client.DeleteAsync(Path + "/password", Ct);
            (get.StatusCode, post.StatusCode, delete.StatusCode).ShouldBe((status, status, status));
        }

        (await RoleExistsAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_I_016_Where_the_node_may_not_make_roles_an_administrator_runs_what_the_page_says()
    {
        await ResetAsync(mayManage: false);
        using var admin = node.Client(node.AdminToken);
        var database = (await StateAsync(admin))["databases"]![0]!;
        (database["canManage"]!.GetValue<bool>(), database["viewsReady"]!.GetValue<bool>()).ShouldBe((false, true));
        using (var refused = await admin.PostAsync(Path + "/password", await SeenAsync(admin), Ct))
        {
            (refused.StatusCode, JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Conflict, "reports.bi.not_allowed"));
        }

        (await RoleExistsAsync()).ShouldBeFalse();

        // psql itself runs them; it asks for the password twice.
        var commands = database["commands"]!;
        await node.Postgres.PsqlAsync(new NpgsqlConnectionStringBuilder(node.ConnectionString).Database!, commands["enable"]!.GetValue<string>(), "by-hand-1", Ct);
        await using (var storage = new StorageNode(node.NodeConnectionString()))
        {
            (await storage.Provider.CreateBiAccess(storage.Database, _stores).InstallAsync(Ct)).ShouldBeTrue(); // What the node does every ten minutes.
        }

        await OnlyTheViewsAsync(As("by-hand-1"));
        foreach (var refused in _forSuperusers)
        {
            (await RefusalAsync(As("by-hand-1", writing: true), refused)).ShouldBe(PostgresErrorCodes.InsufficientPrivilege, refused);
        }

        (await StateAsync(admin))["enabled"]!.GetValue<bool>().ShouldBeTrue();
        await node.Postgres.PsqlAsync(new NpgsqlConnectionStringBuilder(node.ConnectionString).Database!, commands["renew"]!.GetValue<string>(), "by-hand-2", Ct);
        await RefusedAsync("by-hand-1");
        await BiNodeFixture.RowsAsync(As("by-hand-2"), "SELECT id FROM wp_bi.v1_alarms", Ct);
        await node.Postgres.PsqlAsync(new NpgsqlConnectionStringBuilder(node.ConnectionString).Database!, commands["disable"]!.GetValue<string>(), string.Empty, Ct);
        await RefusedAsync("by-hand-2");
    }

    [Theory]
    [InlineData("ALTER ROLE watchpoint_bi CREATEDB")]
    [InlineData("GRANT pg_read_all_data TO watchpoint_bi")]
    [InlineData("GRANT SELECT ON wp_registry.devices TO watchpoint_bi")]
    [InlineData("CREATE SCHEMA of_bi AUTHORIZATION watchpoint_bi")]
    [InlineData("GRANT SELECT (vendor_name) ON wp_registry.devices TO watchpoint_bi")]
    [InlineData("GRANT UPDATE (name) ON wp_bi.v1_locations TO watchpoint_bi")]
    [InlineData("GRANT USAGE ON SCHEMA wp_registry TO watchpoint_bi")]
    [InlineData("GRANT CREATE ON SCHEMA wp_bi TO watchpoint_bi")]
    [InlineData("GRANT TEMPORARY ON DATABASE :database TO watchpoint_bi")]
    [InlineData("GRANT EXECUTE ON FUNCTION pg_read_file(text) TO watchpoint_bi")]
    [InlineData("ALTER DEFAULT PRIVILEGES GRANT SELECT ON TABLES TO watchpoint_bi")]
    public async Task RPT_I_017_A_role_that_can_do_more_gets_neither_the_views_nor_a_password(string more)
    {
        await ResetAsync(mayManage: true);
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, $"CREATE ROLE {Role} NOLOGIN; GRANT {Role} TO {BiNodeFixture.NodeUser} WITH ADMIN OPTION; {more.Replace(":database", $"\"{new NpgsqlConnectionStringBuilder(node.ConnectionString).Database}\"", StringComparison.Ordinal)}", Ct);
        using var admin = node.Client(node.AdminToken);
        (await StateAsync(admin))["databases"]![0]!["roleUnsafe"]!.GetValue<bool>().ShouldBeTrue();
        using var refused = await admin.PostAsync(Path + "/password", await SeenAsync(admin), Ct);
        (refused.StatusCode, JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Conflict, "reports.bi.role_unsafe"));
        await using var storage = new StorageNode(node.NodeConnectionString());
        await storage.Provider.CreateBiAccess(storage.Database, _stores).InstallAsync(Ct);
        (await BiNodeFixture.ScalarAsync<bool>(node.ConnectionString, $"SELECT has_schema_privilege('{Role}', 'wp_bi', 'USAGE')", Ct)).ShouldBe(more.Contains("pg_read_all_data", StringComparison.Ordinal));
        (await BiNodeFixture.ScalarAsync<bool>(node.ConnectionString, $"SELECT rolcanlogin FROM pg_authid WHERE rolname = '{Role}'", Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task RPT_I_018_The_views_have_no_personal_data()
    {
        await using var storage = new StorageNode(node.ConnectionString);
        var store = storage.Provider.CreateHistoryStore(storage.Database);
        var (now, person) = (TimeProvider.System.GetUtcNow(), Guid.CreateVersion7());
        HistoryEventRow Event(string kind, short category, string payload, string? personal, string title) => new(now, Guid.CreateVersion7(), 1, kind, category, 1, now, null, null, null, null, null, null, null, 0,
            person, payload, personal, ["holder-4711", "card-0815"], "events.x.title", title, null, null, null);
        const string References = """{"holderRef":{"k":"str","v":"holder-4711"},"credentialRef":{"k":"str","v":"card-0815"},"direction":{"k":"enum","v":"in-of-the-test"}""";
        await store.WriteEventsAsync(
            [
                Event("accessEvents.granted", 0, References + "}", """{"holderName":{"k":"str","v":"Ann Example"}}""", References + "}"),
                Event("bi.old", 0, References + ""","holderName":{"k":"str","v":"Ann Example"}}""", null, References + ""","holderName":{"k":"str","v":"Ann Example"}}"""),
                Event("operator.note", 3, """{"text":{"k":"str","v":"Ann Example was here"}}""", null, """{"text":{"k":"str","v":"Ann Example was here"}}"""),
            ], Ct);
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, $$"""
            INSERT INTO wp_history.personal_fields (kind, field) VALUES ('bi.old', 'holderName') ON CONFLICT DO NOTHING;
            INSERT INTO wp_history.alarms (time, id, rule_id, rule_key, rule_version, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level, acknowledged_by, closed_by, report, "owner")
            VALUES (now(), gen_random_uuid(), gen_random_uuid(), 'bi.rule', 1, 5, 50, 50, 1, now(), 0, '{{person}}', '{{person}}', 'Ann Example was here', '{"id": "{{person}}" }');
            INSERT INTO wp_history.alarm_timeline (time, record_id, alarm_id, kind, body)
            VALUES (now(), gen_random_uuid(), gen_random_uuid(), 'alarm.closed', '{"detail":{"titleArg.holderName":"Ann Example","titleArg.holderRef":"holder-4711"} }');
            """, Ct);
        var text = new System.Text.StringBuilder();
        foreach (var view in _views)
        {
            text.AppendJoin('\n', await BiNodeFixture.RowsAsync(node.ConnectionString, $"SELECT t::text FROM wp_bi.{view} t", Ct)).Append('\n');
        }

        var all = text.ToString();
        all.ShouldContain("in-of-the-test");
        all.ShouldContain("bi.rule");
        foreach (var personal in new[] { "Ann Example", "holder-4711", "card-0815", person.ToString("D") })
        {
            all.ShouldNotContain(personal);
        }
    }

    [Fact]
    public async Task RPT_I_019_The_columns_of_the_views_are_those_of_the_table_in_the_spec()
    {
        // A failure here means that reports people made stop working: add columns at the end only, or make v2_ views beside these (spec RPT §7.1).
        var spec = await File.ReadAllTextAsync(System.IO.Path.Combine(ApiNodeFixture.RepositoryRoot(), "Architecture", "specs", "RPT-reports.md"), Ct);
        var documented = Column().Matches(spec).Select(m => $"{m.Groups["view"].Value} | {m.Groups["name"].Value} | {m.Groups["type"].Value}").ToList();
        var built = await BiNodeFixture.RowsAsync(node.ConnectionString, """
            SELECT c.relname, a.attname, format_type(a.atttypid, a.atttypmod) FROM pg_class c JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
            WHERE c.relnamespace = 'wp_bi'::regnamespace AND c.relkind = 'v' ORDER BY c.relname COLLATE "C", a.attnum
            """, Ct);
        documented.OrderBy(d => d.Split(' ')[0], StringComparer.Ordinal).ShouldBe(built);

        // The words in the place of the numbers are those of the enumerations.
        foreach (var (view, column, words) in new[]
                 {
                     ("v1_alarms", "state", Words<AlarmHistoryState>()), ("v1_events", "category", Words<EventCategory>()), ("v1_events", "severity", Words<Severity>()),
                     ("v1_commands", "state", Words<CommandHistoryState>()), ("v1_commands", "risk", Words<Risk>()), ("v1_commands", "priority", Words<CommandPriority>()),
                     ("v1_audit", "outcome", Words<AuditOutcome>()), ("v1_audit", "severity", Words<AuditSeverity>()),
                 })
        {
            var definition = await BiNodeFixture.ScalarAsync<string>(node.ConnectionString, $"SELECT pg_get_viewdef('wp_bi.{view}'::regclass)", Ct);
            definition.ShouldContain($"ARRAY[{string.Join(", ", words.Select(w => $"'{w}'::text"))}]", customMessage: $"{view}.{column}");
        }
    }

    [Fact]
    public async Task RPT_I_020_A_node_that_is_a_superuser_closes_large_objects_and_jobs_too_and_waits_for_the_tables()
    {
        await ResetAsync(mayManage: true);
        await using var db = await node.Postgres.CreateDatabaseAsync(nameof(BiAccessTests), Ct);
        await using var storage = new StorageNode(db.ConnectionString);
        var access = storage.Provider.CreateBiAccess(storage.Database, [StoreKind.History]);
        (await access.InstallAsync(Ct)).ShouldBeFalse(); // The history has not made its tables yet: no error, and nothing half done.
        (await access.EnableAsync("not-yet", null, "1", Ct)).ShouldBe(BiAccessOutcome.NotReady);
        (await RoleExistsAsync()).ShouldBeFalse();
        await storage.Provider.CreateHistoryStore(storage.Database).EnsureSchemaAsync(TimeProvider.System.GetUtcNow(), Ct);
        (await access.EnableAsync("by-a-superuser", null, "1", Ct)).ShouldBe(BiAccessOutcome.Done);
        var bi = new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = Role, Password = "by-a-superuser", Pooling = false, Options = "-c default_transaction_read_only=off" }.ConnectionString;
        await BiNodeFixture.RowsAsync(bi, "SELECT id FROM wp_bi.v1_events", Ct);
        foreach (var refused in _forSuperusers)
        {
            (await RefusalAsync(bi, refused)).ShouldBe(PostgresErrorCodes.InsufficientPrivilege, refused);
        }

        (await access.DisableAsync("2", Ct)).ShouldBe(BiAccessOutcome.Done);
    }

    /// <summary>What only a superuser can take from everybody: a node that is one, or the administrator with the commands of the page.</summary>
    private static readonly string[] _forSuperusers =
        ["SELECT lo_creat(-1)", "SELECT lo_create(0)", "SELECT lo_from_bytea(0, 'x')", "SELECT add_job('pg_catalog.pg_sleep', INTERVAL '1 hour')"];

    private static readonly StoreKind[] _stores = [StoreKind.Configuration, StoreKind.History, StoreKind.Audit];

    private static string[] Words<T>()
        where T : struct, Enum => [.. Enum.GetValues<T>().OrderBy(v => Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture)).Select(v => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(v.ToString()))];

    [GeneratedRegex("""^\| `(?<view>v1_\w+)` \| `(?<name>\w+)` \| (?<type>[a-z ]+) \|""", RegexOptions.Multiline | RegexOptions.ExplicitCapture)]
    private static partial Regex Column();

    private static string ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<JsonNode> StateAsync(HttpClient client) => JsonNode.Parse(await client.GetStringAsync(Path, Ct))!;

    /// <summary>The body of a request by somebody who has just seen the page.</summary>
    private static async Task<HttpContent> SeenAsync(HttpClient client) => JsonContent.Create(new { version = (await StateAsync(client))["version"]!.GetValue<string>() });

    private static async Task EndedAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        await Should.ThrowAsync<NpgsqlException>(() => command.ExecuteScalarAsync(Ct));
    }

    private static async Task<string?> RefusalAsync(string connectionString, string sql) =>
        (await Should.ThrowAsync<PostgresException>(() => BiNodeFixture.ExecuteAsync(connectionString, sql, Ct), sql)).SqlState;

    /// <summary>Everything the role could do with what is in the database, asked of PostgreSQL and tried.</summary>
    private static async Task OnlyTheViewsAsync(string bi)
    {
        (await BiNodeFixture.RowsAsync(bi, $"""
            SELECT n.nspname || '.' || c.relname || ':' || p.p FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace,
                 unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']) p(p)
            WHERE c.relkind IN ('r', 'v', 'm', 'p', 'f') AND {Ours}
              AND (has_table_privilege(c.oid, p.p) OR (p.p IN ('SELECT', 'INSERT', 'UPDATE', 'REFERENCES') AND has_any_column_privilege(c.oid, p.p))) ORDER BY 1
            """, Ct)).ShouldBe(_views.Select(v => $"wp_bi.{v}:SELECT"));
        (await BiNodeFixture.RowsAsync(bi, $"SELECT c.oid::regclass::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {Ours} AND CASE WHEN c.relkind = 'S' THEN has_sequence_privilege(c.oid, 'USAGE, SELECT, UPDATE') ELSE false END", Ct)).ShouldBeEmpty();
        (await BiNodeFixture.RowsAsync(bi, $"SELECT n.nspname FROM pg_namespace n WHERE {Ours} AND has_schema_privilege(n.oid, 'USAGE')", Ct)).ShouldBe(["public", "wp_bi"], ignoreOrder: true);
        (await BiNodeFixture.RowsAsync(bi, "SELECT n.nspname FROM pg_namespace n WHERE has_schema_privilege(n.oid, 'CREATE')", Ct)).ShouldBeEmpty();
        (await BiNodeFixture.RowsAsync(bi, "SELECT p FROM unnest(ARRAY['CREATE', 'TEMPORARY']) p WHERE has_database_privilege(current_database(), p)", Ct)).ShouldBeEmpty();

        // No function that runs with the rights of somebody else, except those of PostgreSQL itself.
        (await BiNodeFixture.RowsAsync(bi, """
            SELECT p.oid::regprocedure::text FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prosecdef AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND has_schema_privilege(n.oid, 'USAGE') AND has_function_privilege(p.oid, 'EXECUTE')
            """, Ct)).ShouldBeEmpty();
        (await BiNodeFixture.RowsAsync(bi, $"SELECT r.rolname FROM pg_roles r WHERE r.rolname <> '{Role}' AND pg_has_role(r.oid, 'MEMBER')", Ct)).ShouldBeEmpty();
        (await BiNodeFixture.RowsAsync(bi, "SELECT rolsuper::int + rolcreaterole::int + rolcreatedb::int + rolreplication::int + rolbypassrls::int, rolconnlimit FROM pg_roles WHERE rolname = current_user", Ct)).ShouldBe(["0 | 10"]);

        // And tried, by somebody who has first switched off that the session only reads.
        var writing = new NpgsqlConnectionStringBuilder(bi) { Options = "-c default_transaction_read_only=off" }.ConnectionString;
        (await BiNodeFixture.ScalarAsync<string>(writing, "SELECT current_setting('transaction_read_only')", Ct)).ShouldBe("off");
        foreach (var refused in new[]
                 {
                     "SELECT * FROM wp_registry.devices", "SELECT * FROM wp_history.events", "SELECT * FROM wp_audit.records", "SELECT * FROM wp_identity.users",
                     "SELECT rolpassword FROM pg_authid", "DELETE FROM wp_bi.v1_locations", "UPDATE wp_bi.v1_audit SET action = 'x'", "INSERT INTO wp_bi.v1_locations (name) VALUES ('x')",
                     "CREATE TABLE wp_bi.t (x int)", "CREATE TABLE public.t (x int)", "CREATE TEMPORARY TABLE t (x int)", "CREATE SCHEMA s", "COPY (SELECT 1) TO PROGRAM 'true'", "SELECT pg_read_file('PG_VERSION')",
                     $"SET ROLE {BiNodeFixture.NodeUser}", "ALTER ROLE watchpoint_bi CONNECTION LIMIT 100", "CREATE ROLE other",
                 })
        {
            (await RefusalAsync(writing, refused)).ShouldBe(PostgresErrorCodes.InsufficientPrivilege, refused);
        }

        (await BiNodeFixture.RowsAsync(bi, "SELECT current_setting('statement_timeout'), current_setting('default_transaction_read_only')", Ct)).ShouldBe(["1min | on"]);
    }

    private async Task RefusedAsync(string password) =>
        (await Should.ThrowAsync<PostgresException>(() => BiNodeFixture.ExecuteAsync(As(password.Length == 0 ? "nothing" : password), "SELECT 1", Ct))).SqlState
            .ShouldBeOneOf(PostgresErrorCodes.InvalidPassword, PostgresErrorCodes.InvalidAuthorizationSpecification);

    private string As(string password, bool writing = false) => new NpgsqlConnectionStringBuilder(node.ConnectionString)
    {
        Username = Role,
        Password = password,
        Pooling = false,
        Options = writing ? "-c default_transaction_read_only=off" : null,
    }.ConnectionString;

    private Task<bool> RoleExistsAsync() => BiNodeFixture.ScalarAsync<bool>(node.ConnectionString, $"SELECT to_regrole('{Role}') IS NOT NULL", Ct);

    private async Task<string> SetPasswordAsync()
    {
        using var admin = node.Client(node.AdminToken);
        using var response = await admin.PostAsync(Path + "/password", await SeenAsync(admin), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["password"]!.GetValue<string>();
    }

    private Task<List<string>> AuditedAsync() =>
        BiNodeFixture.RowsAsync(node.ConnectionString, "SELECT action, outcome FROM wp_audit.records WHERE action LIKE 'reports.bi%' ORDER BY id", Ct);

    /// <summary>No role, as on a new site, and a node that may make one or not.</summary>
    private async Task ResetAsync(bool mayManage)
    {
        await BiNodeFixture.ExecuteAsync(node.ConnectionString, $"""
            DROP SCHEMA IF EXISTS of_bi;
            DO $$ BEGIN IF to_regrole('{Role}') IS NOT NULL THEN DROP OWNED BY {Role}; DROP ROLE {Role}; END IF; END $$;
            ALTER ROLE {BiNodeFixture.NodeUser} {(mayManage ? "CREATEROLE" : "NOCREATEROLE")};
            """, Ct);
    }
}
