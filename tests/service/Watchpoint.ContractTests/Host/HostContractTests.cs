using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Shouldly;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Hosting;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Host;

/// <summary>
/// Host start-up orchestration with every M1 module (integration matrix §2.1): the real host process, on an empty
/// PostgreSQL database and its own NATS server, with the development seed.
/// </summary>
[Trait("layer", "C")]
[Trait("spec", "HST")]
public sealed class HostContractTests(PostgresContainerFixture postgres)
{
    private const int StartupTaskStarting = 1110;
    private const int StartupTaskCompleted = 1111;
    private const int StartupTaskFailed = 1112;
    private const int NodeReady = 1120;
    private const int ShutdownTaskCompleted = 1130;

    /// <summary>The stores' schemas (STO §4.1), and that of the views for BI tools, which a background task makes (RPT §7.1): no module migrates them.</summary>
    private static readonly string[] _storeSchemas = ["wp_state", "wp_history", "wp_audit", "wp_bi"];

    /// <summary>How long a whole host may take to start (or to stop because it cannot).</summary>
    private static readonly TimeSpan _startLimit = TimeSpan.FromSeconds(90);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_HST_ALL_C_001_Full_host_starts_in_phase_order_on_empty_infrastructure()
    {
        await using var db = await postgres.CreateDatabaseAsync("Contract." + nameof(X_HST_ALL_C_001_Full_host_starts_in_phase_order_on_empty_infrastructure), Ct);
        await using var run = await HostRun.StartAsync("c001", db.ConnectionString, Ct);
        await run.ReadyAsync();

        // The tasks of the last phase start only after the node said it is ready: wait until they are done too.
        List<LogEvent> log = [];
        await Eventually.UntilAsync(
            () =>
            {
                log = run.Log();
                return log.Any(e => e.EventId == StartupTaskStarting && e.Property("Phase") == nameof(StartupPhase.Connections))
                    && log.Count(e => e.EventId == StartupTaskStarting) == log.Count(e => e.EventId is StartupTaskCompleted or StartupTaskFailed);
            },
            TestTimeouts.Container, "every start-up task has ended", ct: Ct);

        // Every start-up task ran, phase by phase.
        var tasks = log.Where(e => e.EventId == StartupTaskStarting).Select(e => Enum.Parse<StartupPhase>(e.Property("Phase"))).ToList();
        tasks.Count.ShouldBeGreaterThan(10);
        tasks.ShouldBe([.. tasks.Order()], "start-up tasks run in phase order");
        tasks.Distinct().ShouldBe(
            [StartupPhase.Infrastructure, StartupPhase.Schema, StartupPhase.Catalogue, StartupPhase.Configuration, StartupPhase.Recovery,
                StartupPhase.Runtime, StartupPhase.Edge, StartupPhase.Connections],
            "the M1 phases (Edge now also runs Licensing's initial validation, spec LIC §7)");
        // Ready fires once Edge passes (HST §6.1), not after every phase: Connections' own tasks (external
        // connections) still start after that, while the node is already serving traffic.
        log.FindIndex(e => e.EventId == NodeReady).ShouldBeGreaterThan(
            log.FindLastIndex(e => e.EventId == StartupTaskStarting && Enum.Parse<StartupPhase>(e.Property("Phase")) <= StartupPhase.Edge));
        log.ShouldNotContain(e => e.EventId == StartupTaskFailed);

        // Migrations applied for each module schema.
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        var schemas = await StringsAsync(connection, "SELECT table_schema FROM information_schema.tables WHERE table_name = '__ef_migrations'");
        var modules = (await StringsAsync(connection, "SELECT schema_name FROM information_schema.schemata WHERE schema_name LIKE 'wp\\_%'"))
            .Except(_storeSchemas).ToList();
        modules.Count.ShouldBeGreaterThanOrEqualTo(10);
        modules.ShouldBe(schemas, ignoreOrder: true, "every module schema has its migration history");
        foreach (var schema in schemas)
        {
            (await ScalarAsync<long>(connection, $"SELECT count(*) FROM \"{schema}\".__ef_migrations")).ShouldBeGreaterThan(0, schema);
        }

        // Streams provisioned on NATS, standard library loaded, registry site created by the seed.
        var streams = await run.StreamsAsync();
        streams.ShouldContain("WP_LOG");
        streams.ShouldContain("WP_CFG");
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM wp_registry.sites")).ShouldBe(1);
        log.ShouldContain(e => e.Template.Contains("Standard library loaded", StringComparison.OrdinalIgnoreCase));
        (await run.GetAsync("health/ready")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task X_HST_ALL_C_002_A_failing_start_up_task_stops_the_host_with_exit_code_70_and_names_it()
    {
        await using var db = await postgres.CreateDatabaseAsync("Contract." + nameof(X_HST_ALL_C_002_A_failing_start_up_task_stops_the_host_with_exit_code_70_and_names_it), Ct);

        // The injected fault: a master key file of the wrong size, which the Secrets module's start-up task refuses.
        await using var run = await HostRun.StartAsync("c002", db.ConnectionString, Ct, prepare: data =>
        {
            Directory.CreateDirectory(Path.Combine(data, "secrets"));
            File.WriteAllBytes(Path.Combine(data, "secrets", "master.key"), [1, 2, 3]);
        });

        // A whole host starts and stops: the same limit as for one that becomes ready.
        await run.Host.WaitForExitAsync(Ct).WaitAsync(_startLimit, Ct);

        run.Host.ExitCode.ShouldBe(70, run.Host.StoppedDescription());
        var failed = run.Log().Where(e => e.EventId == StartupTaskFailed).ShouldHaveSingleItem();
        failed.Level.ShouldBe("Fatal");
        failed.Property("Task").ShouldContain("Secrets");
        run.Log().ShouldNotContain(e => e.EventId == NodeReady);
    }

    [Fact]
    public async Task X_HST_ALL_C_003_Graceful_shutdown_runs_the_shutdown_tasks_and_exits_0_in_time()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("SIGTERM: the Windows service stop is covered by the Windows-only host tests.");
        }

        await using var db = await postgres.CreateDatabaseAsync("Contract." + nameof(X_HST_ALL_C_003_Graceful_shutdown_runs_the_shutdown_tasks_and_exits_0_in_time), Ct);
        var timeout = TimeSpan.FromSeconds(20);
        await using var run = await HostRun.StartAsync("c003", db.ConnectionString, Ct,
            sections: new() { ["Shutdown"] = new JsonObject { ["Timeout"] = "PT20S" } });
        await run.ReadyAsync();
        await run.DevicesImportedAsync(db.ConnectionString);

        var stopping = Stopwatch.StartNew();
        run.Host.RequestStop();
        await run.Host.WaitForExitAsync(Ct).WaitAsync(timeout + TimeSpan.FromSeconds(10), Ct);
        stopping.Stop();

        run.Host.ExitCode.ShouldBe(0, run.Host.StoppedDescription());
        stopping.Elapsed.ShouldBeLessThan(timeout + TimeSpan.FromSeconds(5), "the host exits within Shutdown:Timeout (plus process exit)");
        var completed = run.Log().Where(e => e.EventId == ShutdownTaskCompleted).Select(e => e.Property("Task")).ToList();
        // IRT stops its connections, then PIP drains and flushes, then STA writes its final snapshot (HST §7).
        string[] expected = ["ConnectionsStop", "PipelineDrain", "StateSnapshot"];
        var positions = expected.Select(t => completed.IndexOf(t)).ToList();
        positions.ShouldAllBe(p => p >= 0, "shutdown tasks completed: " + string.Join(", ", completed));
        positions.ShouldBeInOrder(SortDirection.Ascending, "connections, then pipeline, then the final snapshot");
        run.Log().ShouldNotContain(e => e.EventId == 1131 || e.EventId == 1132, "no shutdown task abandoned or failed");

        // The final snapshot is persisted: the checkpoints were written at shutdown.
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM wp_state.checkpoints WHERE consumer = 'state'")).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task X_HST_ALL_C_004_Second_start_on_the_same_database_is_idempotent()
    {
        await using var db = await postgres.CreateDatabaseAsync("Contract." + nameof(X_HST_ALL_C_004_Second_start_on_the_same_database_is_idempotent), Ct);
        var data = HostProcess.NewDataDirectory("c004");
        await using var nats = NatsContainerFixture.WithOptions(new ContainerFixtureOptions());
        await nats.StartAsync(Ct);
        try
        {
            Dictionary<string, long> before;
            List<(string Schema, string Migration)> migrations;
            await using (var first = await HostRun.StartAsync("c004", db.ConnectionString, Ct, data: data, nats: nats))
            {
                await first.ReadyAsync();
                await first.DevicesImportedAsync(db.ConnectionString);
                before = await CountsAsync(db.ConnectionString);
                migrations = await MigrationsAsync(db.ConnectionString);
                first.Host.RequestStop();
                await first.Host.WaitForExitAsync(Ct).WaitAsync(TestTimeouts.Container, Ct);
            }

            await using var second = await HostRun.StartAsync("c004", db.ConnectionString, Ct, data: data, nats: nats);
            await second.ReadyAsync();

            // The log file is shared by both starts: the second start's events follow its last "node starting" (1102).
            var all = second.Log();
            var log = all.Skip(all.FindLastIndex(e => e.EventId == 1102)).ToList();

            // No migration applied again, no duplicate seed.
            (await MigrationsAsync(db.ConnectionString)).ShouldBe(migrations);
            all.Take(all.Count - log.Count).ShouldContain(e => e.EventId == 1210, "the first start applied the migrations");
            log.ShouldNotContain(e => e.EventId == 1210, "no migration rerun");
            var after = await CountsAsync(db.ConnectionString);
            foreach (var (table, count) in before)
            {
                after[table].ShouldBe(count, $"{table} after the second start");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(data, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>The rows the seed creates, by table.</summary>
    private static async Task<Dictionary<string, long>> CountsAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync(Ct);
        var result = new Dictionary<string, long>();
        foreach (var table in new[] { "wp_registry.sites", "wp_registry.locations", "wp_registry.servers", "wp_registry.devices", "wp_identity.users", "wp_integrations.connections" })
        {
            result[table] = await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}");
        }

        return result;
    }

    private static async Task<List<(string, string)>> MigrationsAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync(Ct);
        var result = new List<(string, string)>();
        foreach (var schema in await StringsAsync(connection, "SELECT table_schema FROM information_schema.tables WHERE table_name = '__ef_migrations' ORDER BY 1"))
        {
            foreach (var id in await StringsAsync(connection, $"SELECT migration_id FROM \"{schema}\".__ef_migrations ORDER BY 1"))
            {
                result.Add((schema, id));
            }
        }

        return result;
    }

    private static async Task<List<string>> StringsAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var result = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>One event of the host's JSON log file.</summary>
    private sealed record LogEvent(string Level, string Template, int? EventId, JsonObject Properties)
    {
        public string Property(string name) => Properties[name]?.ToString() ?? string.Empty;
    }

    /// <summary>A host process with the development seed and the simulator, on its own data folder and NATS server.</summary>
    private sealed class HostRun : IAsyncDisposable
    {
        private readonly bool _ownsData;

        private readonly string? _natsUrl;

        private HostRun(HostProcess host, string data, bool ownsData, string? natsUrl)
        {
            Host = host;
            Data = data;
            _ownsData = ownsData;
            _natsUrl = natsUrl;
        }

        public HostProcess Host { get; }

        public string Data { get; }

        /// <summary>
        /// Starts a host. With <paramref name="nats"/> the host uses that NATS server (kept across hosts, for a second
        /// start); without, it gets a server of its own. With <paramref name="data"/> the folder is kept (and staged once).
        /// </summary>
        public static async Task<HostRun> StartAsync(string name, string db, CancellationToken ct, Action<string>? prepare = null,
            Dictionary<string, JsonNode>? sections = null, string? data = null, NatsContainerFixture? nats = null)
        {
            var folder = data ?? HostProcess.NewDataDirectory(name);
            if (!Directory.Exists(Path.Combine(folder, "builtin", "simulator")))
            {
                using var key = new TestKey("dev-" + name);
                key.WriteDevelopmentKey(Path.Combine(folder, "integrations", "dev-keys"));
                SimulatorPackage.Stage(Simulators.ContentSource, AppContext.BaseDirectory, Path.Combine(folder, "builtin", "simulator"), key);
            }

            prepare?.Invoke(folder);
            var all = new Dictionary<string, JsonNode>
            {
                ["Database"] = HostProcess.DatabaseSection(db),
                ["Dev"] = new JsonObject { ["SeedFile"] = Path.Combine(ContractNode.RepositoryRoot(), "deploy", "dev", "seed", "sample-site.json") },
                ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(folder, "builtin") },
            };
            foreach (var (section, value) in sections ?? [])
            {
                all[section] = value;
            }

            if (nats is null)
            {
                return new HostRun(await HostProcess.StartWithNatsAsync(name, all, ct, dataDirectory: folder), folder, data is null, null);
            }

            all["Nats"] = new JsonObject { ["Mode"] = "External", ["Url"] = nats.Url };
            all["Log"] = new JsonObject { ["MaxBytes"] = "1GB", ["AllowInsecureRemote"] = "true" };
            return new HostRun(HostProcess.Start(name, all, dataDirectory: folder), folder, data is null, nats.Url);
        }

        public async Task ReadyAsync()
        {
            using var http = new HttpClient();
            var answer = "no answer";
            try
            {
                await Eventually.UntilAsync(
                    async () =>
                    {
                        Host.HasExited.ShouldBeFalse(Host.StoppedDescription());
                        try
                        {
                            using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{Host.MainPort}/health/ready"), Ct);
                            answer = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}";
                            return response.StatusCode == HttpStatusCode.OK;
                        }
                        catch (HttpRequestException ex)
                        {
                            answer = ex.Message;
                            return false;
                        }
                    },
                    _startLimit,
                    "the node is ready",
                    TimeSpan.FromMilliseconds(200),
                    Ct);
            }
            catch (TestAssertionException ex)
            {
                throw new TestAssertionException($"{ex.Message} Last answer of /health/ready: {answer}. Host output:{Environment.NewLine}{Host.Output}");
            }
        }

        public async Task DevicesImportedAsync(string db) =>
            await Eventually.UntilAsync(
                () =>
                {
                    Host.HasExited.ShouldBeFalse(Host.StoppedDescription());
                    using var connection = new NpgsqlConnection(db);
                    connection.Open();
                    using var command = new NpgsqlCommand("SELECT count(*) FROM wp_registry.devices", connection);
                    return (long)command.ExecuteScalar()! > 0;
                },
                _startLimit,
                "the simulator's devices are imported",
                TimeSpan.FromMilliseconds(250),
                Ct);

        public async Task<HttpStatusCode> GetAsync(string path)
        {
            using var http = new HttpClient();
            using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{Host.MainPort}/{path}"), Ct);
            return response.StatusCode;
        }

        public async Task<List<string>> StreamsAsync()
        {
            await using var client = new NATS.Client.Core.NatsConnection(new NATS.Client.Core.NatsOpts { Url = _natsUrl ?? Host.NatsUrl });
            var js = new NATS.Client.JetStream.NatsJSContext(client);
            var names = new List<string>();
            await foreach (var stream in js.ListStreamNamesAsync(cancellationToken: Ct))
            {
                names.Add(stream);
            }

            return names;
        }

        /// <summary>The host's file log (JSON lines), oldest first.</summary>
        public List<LogEvent> Log()
        {
            var logs = Path.Combine(Data, "logs");
            var files = Directory.Exists(logs) ? Directory.GetFiles(logs, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();
            var events = new List<LogEvent>();
            foreach (var file in files)
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                // The host may be writing the last line now: it counts once it is complete.
                var text = reader.ReadToEnd();
                foreach (var line in text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.StartsWith('{') || JsonNode.Parse(line) is not JsonObject json)
                    {
                        continue;
                    }

                    var properties = json["Properties"] as JsonObject ?? [];
                    var id = properties["EventId"] is JsonObject eventId && eventId["Id"] is JsonValue value ? value.GetValue<int>() : (int?)null;
                    events.Add(new LogEvent(json["Level"]?.ToString() ?? string.Empty, json["MessageTemplate"]?.ToString() ?? string.Empty, id, properties));
                }
            }

            return events;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            if (_ownsData)
            {
                try
                {
                    Directory.Delete(Data, recursive: true);
                }
                catch (IOException)
                {
                    // Best effort.
                }
            }
        }
    }
}
