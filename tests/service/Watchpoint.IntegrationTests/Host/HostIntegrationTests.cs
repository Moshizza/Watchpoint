using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using NATS.Net;
using Npgsql;
using Shouldly;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialHostProcesses.Name)]
public sealed class HostIntegrationTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_001_Host_starts_with_compose_infrastructure()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        await using var host = await HostProcess.StartWithNatsAsync(
            "i001", new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) }, Ct);

        using var http = new HttpClient();
        var ready = await PollAsync(TimeSpan.FromSeconds(30), host, async () =>
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{host.MainPort}/health/ready", Ct);
            return resp.StatusCode == HttpStatusCode.OK && (await resp.Content.ReadAsStringAsync(Ct)).Contains("\"ready\"", StringComparison.Ordinal);
        });

        ready.ShouldBeTrue(host.StoppedDescription());
    }

    /// <summary>
    /// Without connection pooling every database access opens a connection, which the password provider allows only
    /// asynchronously (STO): a synchronous access anywhere on the start-up path fails here every time, instead of only when
    /// the pool happens to have no free connection (#369).
    /// </summary>
    [Fact]
    public async Task HST_I_011_Host_starts_without_a_synchronous_database_connection()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        var database = HostProcess.DatabaseSection(db.ConnectionString);
        database["Databases"]!["default"]!["ExtraOptions"] = "Pooling=false";
        var data = HostProcess.NewDataDirectory("i011");
        await using var cleanup = new DeleteOnDispose(data);
        var seed = Path.Combine(data, "seed.json");
        await File.WriteAllTextAsync(seed, """
            { "site": { "name": "Site", "timeZone": "Europe/Paris" }, "locations": [ { "key": "hq", "name": "HQ", "kind": "site" } ], "users": [ { "login": "admin", "password": "Dev-Watchpoint-1!", "administrator": true } ] }
            """, Ct);
        await using var host = await HostProcess.StartWithNatsAsync("i011", new Dictionary<string, JsonNode>
        {
            ["Database"] = database,
            ["Dev"] = new JsonObject { ["SeedFile"] = seed },
            ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
        }, Ct, dataDirectory: data);

        using var http = new HttpClient();
        var ready = await PollAsync(TimeSpan.FromSeconds(30), host, async () =>
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{host.MainPort}/health/ready", Ct);
            return resp.StatusCode == HttpStatusCode.OK;
        });

        ready.ShouldBeTrue(host.StoppedDescription());

        // The seed looks its users up synchronously: refused, it created none and the first sign-in answered invalid_credentials.
        using var signIn = await http.PostAsJsonAsync(
            $"http://127.0.0.1:{host.MainPort}/api/v1/auth/sign-in",
            new { login = "admin", password = "Dev-Watchpoint-1!", clientKind = "desktop", clientInstanceId = "desktop-i011" }, Ct);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK, host.StoppedDescription());

        // Nor was one refused and only logged (the whole log file: the captured output keeps its last lines only).
        var log = new System.Text.StringBuilder();
        foreach (var file in Directory.GetFiles(Path.Combine(host.DataDirectory, "logs")))
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            log.Append(await reader.ReadToEndAsync(Ct));
        }

        log.ToString().ShouldContain("Registry: load");
        log.ToString().ShouldNotContain("opens database connections asynchronously only");
        log.ToString().ShouldNotContain("InvalidOperationException: The registry is not loaded yet");
    }

    /// <summary>Until the users and sessions are in memory every request is refused, whatever its token (#369).</summary>
    [Fact]
    public async Task HST_I_012_Requests_are_refused_until_the_sessions_are_loaded()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        var data = HostProcess.NewDataDirectory("i012");
        try
        {
            var sections = new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) };
            using var http = new HttpClient();
            async Task<HttpStatusCode> StatusAsync(HostProcess host, string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{host.MainPort}{path}");
                if (path.StartsWith("/api/", StringComparison.Ordinal))
                {
                    request.Headers.Authorization = new("Bearer", "any");
                }

                using var response = await http.SendAsync(request, Ct);
                return response.StatusCode;
            }

            // The first start creates the schema.
            await using (var first = await HostProcess.StartWithNatsAsync("i012", sections, Ct, dataDirectory: data))
            {
                (await PollAsync(TimeSpan.FromSeconds(30), first, async () => await StatusAsync(first, "/health/ready") == HttpStatusCode.OK)).ShouldBeTrue(first.StoppedDescription());
                (await StatusAsync(first, "/api/v1/auth/me")).ShouldBe(HttpStatusCode.Unauthorized);
            }

            // The second one waits for the sessions' table.
            await using var connection = new NpgsqlConnection(db.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using (var command = new NpgsqlCommand("LOCK TABLE wp_identity.sessions IN ACCESS EXCLUSIVE MODE", connection, transaction))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }

            await using var host = await HostProcess.StartWithNatsAsync("i012", sections, Ct, dataDirectory: data);
            (await PollAsync(TimeSpan.FromSeconds(30), host, () => Task.FromResult(
                host.Output.Contains("Identity: load users and sessions (phase Configuration) starting", StringComparison.Ordinal)))).ShouldBeTrue(host.StoppedDescription());
            using (var plain = new HttpClient())
            using (var refused = await plain.GetAsync(new Uri($"http://127.0.0.1:{host.MainPort}/api/v1/auth/me"), Ct))
            {
                refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                refused.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
                refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(5));
                JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe("api.node.not_ready");

                using var opening = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://127.0.0.1:{host.MainPort}/"));
                opening.Headers.Accept.ParseAdd("text/html,*/*;q=0.8");
                using var page = await plain.SendAsync(opening, Ct);
                page.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                (await page.Content.ReadAsStringAsync(Ct)).ShouldBeEmpty("a window shows a body, and takes only an empty one for a failed load");
            }

            (await StatusAsync(host, "/health/ready")).ShouldBe(HttpStatusCode.ServiceUnavailable);

            await transaction.RollbackAsync(Ct);
            (await PollAsync(TimeSpan.FromSeconds(30), host, async () => await StatusAsync(host, "/health/ready") == HttpStatusCode.OK)).ShouldBeTrue(host.StoppedDescription());
            (await StatusAsync(host, "/api/v1/auth/me")).ShouldBe(HttpStatusCode.Unauthorized);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task HST_I_002_Host_reports_not_ready_without_database()
    {
        // Same settings format as a real database, but on a port nothing listens on.
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        var database = HostProcess.DatabaseSection(db.ConnectionString, startupWait: "PT3S");
        var closedPort = TestPorts.Free();
        database["Databases"]!["default"]!["Host"] = "127.0.0.1";
        database["Databases"]!["default"]!["Port"] = closedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using var host = await HostProcess.StartWithNatsAsync("i002", new Dictionary<string, JsonNode> { ["Database"] = database }, Ct);

        using var http = new HttpClient();
        var reportedDatabase = await PollAsync(TimeSpan.FromSeconds(10), host, async () =>
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{host.MainPort}/health/ready", Ct);
            if (resp.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                return false;
            }

            var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(Ct))!;
            return body["status"]!.GetValue<string>() == "notReady"
                && body["reasons"]!.AsArray().Any(r => r!.GetValue<string>() == "database");
        });

        await host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        reportedDatabase.ShouldBeTrue(host.StoppedDescription());
        host.ExitCode.ShouldBe(75);
    }

    /// <summary>As the program and the nodes see it when somebody starts the wrong version: it says what to do and changes nothing.</summary>
    [Fact]
    public async Task STO_I_024_A_version_that_does_not_fit_stops_with_a_message_and_leaves_the_database_as_it_is()
    {
        await using var db = await postgres.CreateDatabaseAsync("sto_i024", Ct);
        await using var source = Npgsql.NpgsqlDataSource.Create(db.ConnectionString);
        await using (var made = source.CreateCommand("""
            CREATE SCHEMA wp_config;
            CREATE TABLE wp_config.program_version (id boolean PRIMARY KEY DEFAULT true CHECK (id), version text NOT NULL, migrated_at timestamptz NOT NULL);
            CREATE TABLE wp_config.running_programs (node_id uuid PRIMARY KEY, name text NOT NULL, version text NOT NULL, seen_at timestamptz NOT NULL);
            INSERT INTO wp_config.program_version (version, migrated_at) VALUES ('99.0.0.0', now());
            """))
        {
            await made.ExecuteNonQueryAsync(Ct);
        }

        async Task StopsAsync(int exitCode, string message)
        {
            await using var host = await HostProcess.StartWithNatsAsync("i024", new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) }, Ct);
            await host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            host.ExitCode.ShouldBe(exitCode, host.StoppedDescription());
            host.Output.ShouldContain(message);
            await using var schemas = source.CreateCommand("SELECT string_agg(nspname, ',') FROM pg_namespace WHERE nspname LIKE 'wp\\_%'");
            (await schemas.ExecuteScalarAsync(Ct)).ShouldBe("wp_config", "nothing was made");
        }

        await StopsAsync(70, "Install Watchpoint 99.0.0.0 here");
        await using (var other = source.CreateCommand("DELETE FROM wp_config.program_version; INSERT INTO wp_config.running_programs VALUES (gen_random_uuid(), 'gate', '0.5.0.0', now())"))
        {
            await other.ExecuteNonQueryAsync(Ct);
        }

        await StopsAsync(75, "gate (0.5.0.0)");
    }

    [Fact]
    public async Task HST_I_013_An_address_in_use_ends_the_start_with_one_clear_line_and_an_exit_code()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        using var occupant = new TcpListener(IPAddress.Loopback, 0);
        occupant.Start();
        var url = $"http://{occupant.LocalEndpoint}";

        await using var host = await HostProcess.StartWithNatsAsync("i013", new Dictionary<string, JsonNode>
        {
            ["Database"] = HostProcess.DatabaseSection(db.ConnectionString),
            ["Http"] = new JsonObject { ["Urls"] = new JsonArray(url) },
        }, Ct);
        await host.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        host.ExitCode.ShouldBe(75, host.StoppedDescription());
        host.Output.ShouldContain("The node cannot listen, it stops: Failed to bind to address " + url);
        host.Output.ShouldNotContain("Unhandled exception");
        host.Output.ShouldNotContain("BackgroundService failed", customMessage: "what had started is stopped, not torn down");
    }

    [Fact]
    public async Task HST_I_003_Management_endpoints_only_on_management_port()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        await using var host = await HostProcess.StartWithNatsAsync(
            "i003", new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) }, Ct);

        using var http = new HttpClient();
        var managementResponded = await PollAsync(TimeSpan.FromSeconds(30), host, async () =>
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{host.ManagementPort}/metrics", Ct);
            return resp.StatusCode == HttpStatusCode.OK;
        });

        managementResponded.ShouldBeTrue(host.StoppedDescription());
        using var main = await http.GetAsync($"http://127.0.0.1:{host.MainPort}/metrics", Ct);
        main.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("spec", "PIP")]
    public async Task PIP_I_016_Host_runs_the_pipeline()
    {
        // With the other host tests: hosts started side by side would compete for the default management port.
        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        await using var host = await HostProcess.StartWithNatsAsync(
            "pipi016", new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) }, Ct);

        // The node becomes ready: streams provisioned (Infrastructure), recovery done, workers running.
        using var http = new HttpClient();
        await Eventually.UntilAsync(
            () =>
            {
                host.HasExited.ShouldBeFalse(host.StoppedDescription());
                try
                {
                    using var response = http.Send(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{host.MainPort}/health/ready"), Ct);
                    return response.StatusCode == HttpStatusCode.OK;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "the host with the pipeline is ready",
            TimeSpan.FromMilliseconds(200),
            Ct);

        // Its three streams exist on its NATS server.
        await using var client = new NatsClient(host.NatsUrl);
        var js = client.CreateJetStreamContext();
        foreach (var (stream, subject) in new[] { ("WP_LOG", "wp.log.>"), ("WP_CFG", "wp.cfg.>"), ("WP_SYS", "wp.sys.>"), ("WP_AUT", "wp.aut.>") })
        {
            var config = (await js.GetStreamAsync(stream, cancellationToken: Ct)).Info.Config;
            config.Subjects.ShouldBe([subject]);
        }
    }

    [Fact]
    public async Task HST_I_004_systemd_notify()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            Assert.Skip("systemd notify is only supported on Linux");
        }

        await using var db = await postgres.CreateDatabaseAsync(nameof(HostIntegrationTests), Ct);
        var socketPath = Path.Combine(Path.GetTempPath(), $"notify_{Guid.NewGuid():N}.sock");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(socketPath));
        try
        {
            await using var host = await HostProcess.StartWithNatsAsync(
                "i004",
                new Dictionary<string, JsonNode> { ["Database"] = HostProcess.DatabaseSection(db.ConnectionString) },
                Ct,
                new Dictionary<string, string> { ["NOTIFY_SOCKET"] = socketPath, ["WATCHDOG_USEC"] = "2000000" });

            var buffer = new byte[1024];
            var readyReceived = false;
            var watchdogPings = 0;
            var sw = Stopwatch.StartNew();

            // WATCHDOG_USEC = 2 s → a WATCHDOG=1 ping every second; wait for READY=1 and two pings.
            while (sw.Elapsed < TimeSpan.FromSeconds(30) && !host.HasExited && !(readyReceived && watchdogPings >= 2))
            {
                using var receive = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                receive.CancelAfter(TimeSpan.FromMilliseconds(500));
                try
                {
                    var received = await socket.ReceiveAsync(buffer, SocketFlags.None, receive.Token);
                    var message = System.Text.Encoding.UTF8.GetString(buffer, 0, received);
                    readyReceived |= message.Contains("READY=1", StringComparison.Ordinal);
                    if (message.Contains("WATCHDOG=1", StringComparison.Ordinal))
                    {
                        watchdogPings++;
                    }
                }
                catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
                {
                }
            }

            readyReceived.ShouldBeTrue();
            watchdogPings.ShouldBeGreaterThanOrEqualTo(2);

            // READY=1 is sent only after Edge: readiness must already be 200.
            using var http = new HttpClient();
            using var ready = await http.GetAsync($"http://127.0.0.1:{host.ManagementPort}/health/ready", Ct);
            ready.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            File.Delete(socketPath);
        }
    }

    /// <summary>Deletes a data folder once the host on it is disposed (declared before the host).</summary>
    private sealed class DeleteOnDispose(string path) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Directory.Delete(path, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<bool> PollAsync(TimeSpan timeout, HostProcess host, Func<Task<bool>> probe)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !host.HasExited)
        {
            try
            {
                if (await probe())
                {
                    return true;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, Ct);
        }

        return false;
    }
}
