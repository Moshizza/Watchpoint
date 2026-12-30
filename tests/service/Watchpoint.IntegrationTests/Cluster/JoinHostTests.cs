using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Npgsql;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Ctl;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
using Watchpoint.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>A new node joins with <c>wpctl</c> and a token (spec CLU §4.1, §4.5): two whole hosts, PostgreSQL, real event log servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class JoinHostTests(PostgresContainerFixture postgres)
{
    /// <summary>For what takes longer: the API answers 429 to a session that asks every 20 ms for half a minute.</summary>
    private static readonly TimeSpan _seldom = TimeSpan.FromMilliseconds(500);

    private const string Password = "Dev-Watchpoint-1!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_003_A_node_joins_with_a_token_and_its_certificates_and_secrets_work()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(JoinHostTests), Ct);
        var (a, b) = (HostProcess.NewDataDirectory("i003a"), HostProcess.NewDataDirectory("i003b"));
        using var packageKey = new TestKey("dev-cluster");
        try
        {
            await PrepareAsync(packageKey, a, b);
            await using var first = await StartFirstAsync(a, db.ConnectionString);
            await ReadyAsync(first);
            using var admin = await SignInAsync(first);
            var token = await TokenAsync(admin);

            await WriteSettingsAsync(b, "node-b");
            var url = $"https://127.0.0.1:{first.MainPort}";

            // Two nodes without a witness: only when somebody says so, and the token is not lost by the question.
            var refused = await JoinAsync(b, token, url);
            (refused.Code, Directory.Exists(Path.Combine(b, "join.pending")), Directory.Exists(Path.Combine(b, "secrets"))).ShouldBe((1, false, false), refused.Text);
            refused.Text.ShouldContain("only the first keeps the event log");
            refused.Text.ShouldContain("--without-witness");
            var joined = await JoinAsync(b, token, url, "--without-witness");
            joined.Code.ShouldBe(0, joined.Text);
            joined.Text.ShouldNotContain(token.Split('.')[1]);
            Directory.Exists(Path.Combine(b, "join.pending")).ShouldBeFalse();
            (await JoinAsync(b, token, url, "--without-witness")).Text.ShouldContain("a site of its own");

            // The secrets are those of the cluster, sealed: no key of a certificate is a plain file.
            (await File.ReadAllBytesAsync(Path.Combine(b, "secrets", "master.key"), Ct)).ShouldBe(await File.ReadAllBytesAsync(Path.Combine(a, "secrets", "master.key"), Ct));
            Directory.GetFiles(b, "*", SearchOption.AllDirectories).Where(f => !f.Contains("nats-server", StringComparison.Ordinal))
                .ShouldAllBe(f => !File.ReadAllText(f).Contains("PRIVATE KEY", StringComparison.Ordinal));

            // Half of a join does not start.
            Directory.CreateDirectory(Path.Combine(b, "join.pending"));
            await using (var half = HostProcess.StartAsIs(b))
            {
                await half.WaitForExitAsync(Ct);
                (half.ExitCode, half.Output.Contains("wpctl cluster join --continue", StringComparison.Ordinal)).ShouldBe((78, true), half.StoppedDescription());
            }

            Directory.Delete(Path.Combine(b, "join.pending"));
            await using (var second = HostProcess.StartAsIs(b))
            {
                await ReadyAsync(second);
                await Eventually.UntilAsync(async () => await StatesAsync(admin) is ["active", "active"], TimeSpan.FromSeconds(30), "two members", ct: Ct);

                // Its server certificate is of the site CA, and the administrator of the site signs in here too.
                using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(a, "certs", "site-ca.crt"));
                using var there = await SignInAsync(second, ca);
                (await StatesAsync(there)).ShouldBe(["active", "active"]);

                // Their event log servers are one cluster: the new node sees the work of the first one, through its own server (work moves to it with T9.03).
                var partitions = await PartitionOwnersAsync(there);
                partitions.Count.ShouldBe(64);
                partitions.ShouldBe(await PartitionOwnersAsync(admin));

                // Only the first has the event log: the new one may be stopped, the first not, and health says so.
                var ids = await MembersAsync(there, m => (Name: m["name"]!.GetValue<string>(), Id: m["id"]!.GetValue<Guid>()));
                var (one, two) = (ids.Single(n => n.Name != "node-b"), ids.Single(n => n.Name == "node-b"));
                await Eventually.UntilAsync(async () => await StopReasonsAsync(there) is var reasons && reasons[one.Id] == NodeStop.OneServer && reasons[two.Id] is null,
                    TimeSpan.FromSeconds(60), "what stopping each does", ct: Ct);
                (await admin.PostAsync($"api/v1/cluster/nodes/{one.Id}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                var item = "cluster.stop." + one.Id.ToString("N");
                await Eventually.UntilAsync(async () => await HealthMessageAsync(admin, item) == "health.messages.clusterStopOneServer", TimeSpan.FromSeconds(60), "health warns", ct: Ct);
                (await HealthMessageAsync(admin, "cluster.witness")).ShouldBe("health.messages.clusterOnlyLog");
                (await admin.PostAsync($"api/v1/cluster/nodes/{one.Id}/undrain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                await Eventually.UntilAsync(async () => await HealthMessageAsync(admin, item) is null, TimeSpan.FromSeconds(60), "health is quiet", ct: Ct);

                // Drained and stopped, the first node goes on with everything.
                await DoorsImportedAsync(admin);
                (await admin.PostAsync($"api/v1/cluster/nodes/{two.Id}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                await Eventually.UntilAsync(async () => (await MembersAsync(admin, m => (Id: m["id"]!.GetValue<Guid>(), State: m["state"]!.GetValue<string>()))).Contains((two.Id, "drained")),
                    TimeSpan.FromSeconds(60), "the new node is drained", ct: Ct);
                (await StopReasonsAsync(admin)).Where(x => x.Key == two.Id).ShouldAllBe(x => x.Value == null || x.Value == NodeStop.Unknown);
                second.RequestStop();
                await second.WaitForExitAsync(Ct);
            }

            var stopped = DateTimeOffset.UtcNow;
            await Eventually.UntilAsync(async () => await HasSiteEventSinceAsync(admin, stopped), TimeSpan.FromSeconds(60), "an event is recorded", ct: Ct);

            await OpensAsync(admin, "door-0001");

            // It may be restarted meanwhile: alone, it goes on.
            first.RequestStop();
            await first.WaitForExitAsync(Ct);
            await using var again = HostProcess.StartAsIs(a);
            await ReadyAsync(again);
            using var alone = await SignInAsync(again);
            await OpensAsync(alone, "door-0002");
        }
        finally
        {
            Directory.Delete(a, recursive: true);
            Directory.Delete(b, recursive: true);
        }
    }

    [Fact]
    public async Task CLU_I_039_The_work_goes_on_when_a_node_is_killed_and_the_third_node_gives_the_event_log_three_copies()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(JoinHostTests), Ct);
        var (a, b, c) = (HostProcess.NewDataDirectory("i039a"), HostProcess.NewDataDirectory("i039b"), HostProcess.NewDataDirectory("i039c"));
        using var packageKey = new TestKey("dev-cluster");
        HostProcess? first = null, second = null, third = null;
        try
        {
            await PrepareAsync(packageKey, a, b, c);
            first = await StartFirstAsync(a, db.ConnectionString);
            await ReadyAsync(first);
            using var atFirst = await SignInAsync(first);
            await DoorsImportedAsync(atFirst);
            async Task<HostProcess> JoinedAsync(string node, string name, params string[] more)
            {
                await WriteSettingsAsync(node, name);
                var joined = await JoinAsync(node, await TokenAsync(atFirst), $"https://127.0.0.1:{first.MainPort}", more);
                joined.Code.ShouldBe(0, joined.Text);
                return HostProcess.StartAsIs(node);
            }

            second = await JoinedAsync(b, "node-b", "--without-witness");
            await ReadyAsync(second);

            await Eventually.UntilAsync(async () => await StatesAsync(atFirst) is ["active", "active"], TimeSpan.FromSeconds(60), "both are active", ct: Ct);

            // The second has all the work and is killed: the first takes it over, although nobody else is there.
            var one = (await MembersAsync(atFirst, m => (Name: m["name"]!.GetValue<string>(), Id: m["id"]!.GetValue<Guid>()))).Single(n => n.Name != "node-b").Id;
            (await atFirst.PostAsync($"api/v1/cluster/nodes/{one}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await Eventually.UntilAsync(async () => (await MembersAsync(atFirst, m => (Id: m["id"]!.GetValue<Guid>(), State: m["state"]!.GetValue<string>()))).Contains((one, "drained")),
                TimeSpan.FromSeconds(60), "the first is drained", ct: Ct);
            await second.DisposeAsync();
            second = null;
            (await atFirst.PostAsync($"api/v1/cluster/nodes/{one}/undrain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await OpensAsync(atFirst, "door-0001");

            // The third (nobody asks whether two are accepted) is killed as soon as the second has its part of the event log: the two go on, and it gets its own later.
            second = HostProcess.StartAsIs(b);
            await ReadyAsync(second);
            using var atSecond = await SignInAsync(second);
            third = await JoinedAsync(c, "node-c");
            await HasItsPartAsync(b);
            await third.DisposeAsync();
            third = null;
            await OpensAsync(atSecond, "door-0002");

            // CLU-I-040. Two that need each other, and one is away: the first says that it has no leader, but is not isolated, and all is well as soon as the other is back.
            // Had the third been counted before it was killed, the first is one of three, and then it may be isolated (CLU §4).
            var ofThree = await SizeAsync(b) == 3;
            await second.DisposeAsync();
            second = null;
            var item = "log.leader." + one.ToString("N");
            await Eventually.UntilAsync(async () => await LeaderAsync(atFirst) is (false, var state, { }) && (state == "active" || (ofThree && state == "isolated")), TimeSpan.FromSeconds(90), "it says so", _seldom, Ct);
            await Eventually.UntilAsync(async () => await HealthMessageAsync(atFirst, item) == "health.messages.eventLogNoLeader", TimeSpan.FromSeconds(60), "health too", _seldom, Ct);
            second = HostProcess.StartAsIs(b);
            await ReadyAsync(second);
            await Eventually.UntilAsync(async () => await LeaderAsync(atFirst) is (true, "active", null) && await HealthMessageAsync(atFirst, item) is null, TimeSpan.FromSeconds(60), "there is one again", _seldom, Ct);
            await OpensAsync(atSecond, "door-0002");
            third = HostProcess.StartAsIs(c);
            await ReadyAsync(third);
            await Eventually.UntilAsync(async () => await StopReasonsAsync(atSecond) is { Count: 3 } reasons && reasons.Values.All(r => r is null), TimeSpan.FromSeconds(120), "every node may be stopped", _seldom, Ct);

            // Now the first may be killed too, and what it had recorded is there.
            var recorded = await LogAsync(a);
            await first.DisposeAsync();
            first = null;
            await OpensAsync(atSecond, "door-0003");
            (await LogAsync(b)).Take(recorded.Count).ShouldBe(recorded);
        }
        finally
        {
            foreach (var host in new[] { first, second, third }.OfType<HostProcess>())
            {
                await host.DisposeAsync();
            }

            foreach (var node in new[] { a, b, c })
            {
                Directory.Delete(node, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CLU_I_041_A_connection_deleted_on_the_node_that_does_not_run_it_leaves_nothing()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(JoinHostTests), Ct);
        var (a, b) = (HostProcess.NewDataDirectory("i041a"), HostProcess.NewDataDirectory("i041b"));
        using var packageKey = new TestKey("dev-cluster");
        try
        {
            await PrepareAsync(packageKey, a, b);
            await using var first = await StartFirstAsync(a, db.ConnectionString);
            await ReadyAsync(first);
            using var atFirst = await SignInAsync(first);
            await DoorsImportedAsync(atFirst);
            await WriteSettingsAsync(b, "node-b");
            var joined = await JoinAsync(b, await TokenAsync(atFirst), $"https://127.0.0.1:{first.MainPort}", "--without-witness");
            joined.Code.ShouldBe(0, joined.Text);
            await using var second = HostProcess.StartAsIs(b);
            await ReadyAsync(second);
            using var atSecond = await SignInAsync(second);
            await Eventually.UntilAsync(async () => await StatesAsync(atFirst) is ["active", "active"], TimeSpan.FromSeconds(60), "both are active", ct: Ct);
            var one = (await MembersAsync(atFirst, m => (Name: m["name"]!.GetValue<string>(), Id: m["id"]!.GetValue<Guid>()))).Single(n => n.Name != "node-b").Id;
            (await atFirst.PostAsync($"api/v1/cluster/nodes/{one}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await Eventually.UntilAsync(async () => (await MembersAsync(atFirst, m => (Id: m["id"]!.GetValue<Guid>(), State: m["state"]!.GetValue<string>()))).Contains((one, "drained")),
                TimeSpan.FromSeconds(60), "the second runs the connections", ct: Ct);

            // One that is imported long ago, one in the middle of its import, and one whose first part is being written: what the other node writes a moment
            // later must not count.
            var seeded = JsonNode.Parse(await atFirst.GetStringAsync("api/v1/connections", Ct))!["items"]!.AsArray().Single()!;
            await DeletedAsync(seeded["id"]!.GetValue<Guid>());
            var middle = await CreatedAsync("Middle");
            await Eventually.UntilAsync(async () => await CountAsync("devices") > 0, TimeSpan.FromSeconds(60), "a part of the import is in", ct: Ct);
            await DeletedAsync(middle);
            var beginning = await CreatedAsync("Beginning");
            await Eventually.UntilAsync(() => second.Output.Contains($"Connection {beginning} (Beginning) state Starting → Connected", StringComparison.Ordinal), TimeSpan.FromSeconds(60), "the import begins", ct: Ct);
            await DeletedAsync(beginning);

            async Task<Guid> CreatedAsync(string name)
            {
                using var created = await atFirst.PostAsJsonAsync("api/v1/connections", new
                {
                    name,
                    packageId = SimulatorPackage.Id,
                    serverType = "sim.server",
                    settings = new { profile = "custom", doors = 0, areas = 0, zonesPerArea = 0, inputs = 6_000, outputs = 0, analogs = 0, seed = 7 },
                    locationId = seeded["locationId"]!.GetValue<Guid>(),
                    autoImport = true,
                    startNow = true,
                }, Ct);
                var body = await created.Content.ReadAsStringAsync(Ct);
                created.StatusCode.ShouldBe(HttpStatusCode.Created, body);
                return JsonNode.Parse(body)!["id"]!.GetValue<Guid>();
            }

            async Task DeletedAsync(Guid id)
            {
                using var deleted = await atFirst.DeleteAsync($"api/v1/connections/{id}?deleteDevices=true", Ct);
                deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Ct));
                await Eventually.UntilAsync(() => second.Output.Contains($"Connection {id} deleted on another node", StringComparison.Ordinal), TimeSpan.FromSeconds(30), "the other node stops it", ct: Ct);
                (await atSecond.GetAsync($"api/v1/connections/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
                (await CountAsync("servers"), await CountAsync("devices")).ShouldBe((0, 0), second.Output);
            }

            async Task<long> CountAsync(string table)
            {
                await using var sql = new NpgsqlConnection(db.ConnectionString);
                await sql.OpenAsync(Ct);
                await using var command = new NpgsqlCommand($"SELECT count(*) FROM wp_registry.{table}", sql);
                return (long)(await command.ExecuteScalarAsync(Ct))!;
            }
        }
        finally
        {
            Directory.Delete(a, recursive: true);
            Directory.Delete(b, recursive: true);
        }
    }

    [Fact]
    public async Task CLU_I_031_What_the_new_node_cannot_reach_is_said_and_nothing_is_put_in_its_place()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(JoinHostTests), Ct);
        var connection = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var data = HostProcess.NewDataDirectory("i029");
        try
        {
            var config = Path.Combine(data, "watchpoint.json");
            await File.WriteAllTextAsync(config, new JsonObject { ["Paths"] = new JsonObject { ["Data"] = data }, ["Node"] = new JsonObject { ["Name"] = "node-b" } }.ToJsonString(), Ct);
            var pending = new PendingJoin(data, Path.Combine(data, "nats"), config);
            pending.Create();
            WriteSecrets(pending.Folder, connection.Password!);
            JoinPlan Plan(int port, string route) => new(
                Guid.CreateVersion7(), Guid.CreateVersion7(), new Dictionary<string, string>
                {
                    ["Database:AllowInsecureRemote"] = "true", ["Database:Databases:default:Host"] = connection.Host!, ["Database:Databases:default:Port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["Database:Databases:default:Name"] = connection.Database!, ["Database:Databases:default:Username"] = connection.Username!, ["Database:Databases:default:Tls"] = "Disable",
                },
                [route], [new ClusterPeer(Guid.CreateVersion7(), "a", new string('a', 64), "a")]);
            async Task ContinueAsync(JoinPlan plan, string what)
            {
                pending.Write(plan);
                using var text = new StringWriter();
                var code = await CtlApp.RunAsync(["cluster", "join", "--continue", "--config", config], new CtlConsole(text, text, _ => null), Ct);
                (code, text.ToString().Contains(what, StringComparison.Ordinal), text.ToString().Contains("--continue", StringComparison.Ordinal)).ShouldBe((75, true, true), text.ToString());
                text.ToString().ShouldNotContain(connection.Password!);
                Directory.GetDirectories(data).Select(Path.GetFileName).ShouldBe(["join.pending"]);
            }

            await ContinueAsync(Plan(TestPorts.Free(), "nats-route://127.0.0.1:1"), "does not reach the database");
            await ContinueAsync(Plan(connection.Port, $"nats-route://127.0.0.1:{TestPorts.Free()}"), "does not reach an event log server");

            // Something answers, but it is none of the known nodes.
            using var stranger = new TcpListener(IPAddress.Loopback, 0);
            stranger.Start();
            await ContinueAsync(Plan(connection.Port, $"nats-route://127.0.0.1:{((IPEndPoint)stranger.LocalEndpoint).Port}"), "does not reach an event log server");
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    /// <summary>What an installation puts on a machine, and the simulator on every node: which one runs the connection is for the cluster to say.</summary>
    private static async Task PrepareAsync(TestKey packageKey, params string[] nodes)
    {
        foreach (var data in nodes)
        {
            Directory.CreateDirectory(Path.Combine(data, "bin"));
            File.Copy(await NatsServerBinary.GetAsync(Ct), Path.Combine(data, "bin", NatsServerBinary.FileName));
            packageKey.WriteDevelopmentKey(Path.Combine(data, "integrations", "dev-keys"));
            SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(data, "builtin", "simulator"), packageKey);
        }
    }

    /// <summary>The first node of the site, in a cluster of its own.</summary>
    private static async Task<HostProcess> StartFirstAsync(string a, string connection)
    {
        // A database on localhost is another one on another machine: no token for it.
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToString();

        // As after the set-up of a site: the password is a secret of the node, not a setting.
        var options = new SecretsOptions { DataDirectory = a, MasterKeyProvider = FileMasterKeyProvider.ProviderName };
        new BootstrapSecretStore(options, new MasterKeyAccessor(options, _ => null, NullLogger<MasterKeyAccessor>.Instance), NullLogger<BootstrapSecretStore>.Instance)
            .Write("database.default", Encoding.UTF8.GetBytes(new NpgsqlConnectionStringBuilder(connection).Password!)).IsSuccess.ShouldBeTrue();
        await File.WriteAllTextAsync(Path.Combine(a, "seed.json"), $$"""
            { "site": { "name": "Site", "timeZone": "Europe/Paris" }, "locations": [ { "key": "hq", "name": "HQ", "kind": "site" } ], "users": [ { "login": "admin", "password": "{{Password}}", "administrator": true } ],
              "connections": [ { "package": "watchpoint.integration.simulator", "serverType": "sim.server", "name": "Simulator", "location": "hq", "autoImport": true, "secrets": {},
                "settings": { "profile": "office", "doors": 20, "areas": 1, "zonesPerArea": 1, "seed": 3, "activity": "busy" } } ] }
            """, Ct);
        var section = HostProcess.DatabaseSection(connection);
        var server = section["Databases"]!["default"]!.AsObject();
        server.Remove("PasswordDev");
        server["Host"] = address;
        return HostProcess.Start("node-a", new Dictionary<string, JsonNode>
        {
            ["Database"] = section,
            ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"https://127.0.0.1:{TestPorts.Free()}") },
            ["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["DiskMarginMb"] = 16, ["Port"] = TestPorts.Free(), ["ClusterPort"] = TestPorts.Free() },
            ["Log"] = new JsonObject { ["MaxBytes"] = "1GB" },
            ["Cluster"] = new JsonObject { ["Enabled"] = true },
            ["Dev"] = new JsonObject { ["SeedFile"] = Path.Combine(a, "seed.json") },
            ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(a, "builtin") },
            ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
        }, null, a);
    }

    /// <summary>A new node: installed, configured for its machine, never started.</summary>
    private static async Task WriteSettingsAsync(string data, string name) =>
        await File.WriteAllTextAsync(Path.Combine(data, "watchpoint.json"), new JsonObject
        {
            ["node"] = new JsonObject { ["Environment"] = "Development", ["Name"] = name },
            ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"https://127.0.0.1:{TestPorts.Free()}"), ["DesktopSignIn"] = new JsonObject { ["Port"] = TestPorts.Free() } },
            ["Management"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{TestPorts.Free()}") },
            ["Paths"] = new JsonObject { ["Data"] = data, ["Logs"] = Path.Combine(data, "logs"), ["Packages"] = Path.Combine(data, "packages"), ["Binaries"] = Path.Combine(data, "bin") },
            ["Nats"] = new JsonObject { ["Port"] = TestPorts.Free(), ["ClusterPort"] = TestPorts.Free(), ["ServerName"] = "mine" },
            ["Log"] = new JsonObject { ["MaxBytes"] = "1GB" },
            ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(data, "builtin") },
            ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
        }.ToJsonString(), Ct);

    /// <summary>What a cluster would have given to this node.</summary>
    private static void WriteSecrets(string folder, string password)
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nodeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authority = new CertificateRequest("CN=Test CA", caKey, HashAlgorithmName.SHA256);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        using var ca = authority.CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(100));
        using var node = new CertificateRequest("CN=b", nodeKey, HashAlgorithmName.SHA256).Create(ca, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(90), [1, 2, 3]);
        var exported = JsonSerializer.SerializeToUtf8Bytes(new
        {
            masterKey = RandomNumberGenerator.GetBytes(32),
            bootstrap = new Dictionary<string, byte[]> { ["database.default"] = Encoding.UTF8.GetBytes(password), [SiteCertificateService.CaKeyName] = caKey.ExportPkcs8PrivateKey() },
        });
        JoinedNodeSecrets.Write(new SecretsOptions { DataDirectory = folder, MasterKeyProvider = FileMasterKeyProvider.ProviderName }, exported,
            new JoinedNodeCertificates(ca.ExportCertificatePem(), node.ExportCertificatePem(), nodeKey, node.ExportCertificatePem(), nodeKey), NullLoggerFactory.Instance).IsSuccess.ShouldBeTrue();
    }

    private static async Task<(int Code, string Text)> JoinAsync(string data, string token, string url, params string[] more)
    {
        using var text = new StringWriter();
        var code = await CtlApp.RunAsync(["cluster", "join", url, "--config", Path.Combine(data, "watchpoint.json"), .. more], new CtlConsole(text, text, _ => token), Ct);
        return (code, text.ToString());
    }

    private static async Task<List<string>> PartitionOwnersAsync(HttpClient client) =>
        [.. JsonNode.Parse(await client.GetStringAsync("api/v1/cluster/leases?prefix=partition.", Ct))!["items"]!.AsArray().Select(l => l!["key"] + " " + l["owner"]).Order(StringComparer.Ordinal)];

    private static async Task<(bool HasQuorum, string? State, string? NoLeaderSince)> LeaderAsync(HttpClient client)
    {
        var cluster = JsonNode.Parse(await client.GetStringAsync("api/v1/cluster", Ct))!;
        return (cluster["hasQuorum"]!.GetValue<bool>(), cluster["state"]?.GetValue<string>(), cluster["noLogLeaderSince"]?.ToJsonString());
    }

    private static Task<List<string>> StatesAsync(HttpClient client) => MembersAsync(client, m => m["state"]!.GetValue<string>());

    private static async Task<List<T>> MembersAsync<T>(HttpClient client, Func<JsonNode, T> read) =>
        [.. JsonNode.Parse(await client.GetStringAsync("api/v1/cluster", Ct))!["members"]!.AsArray().Select(m => read(m!))];

    private static async Task<Dictionary<Guid, string?>> StopReasonsAsync(HttpClient client) =>
        (await MembersAsync(client, m => (Id: m["id"]!.GetValue<Guid>(), Reason: m["stop"]!["reason"]?.GetValue<string>()))).ToDictionary(m => m.Id, m => m.Reason);

    private static async Task<string?> HealthMessageAsync(HttpClient client, string item) =>
        JsonNode.Parse(await client.GetStringAsync("api/v1/health", Ct))!["items"]!.AsArray().SingleOrDefault(i => i!["id"]!.GetValue<string>() == item)?["message"]?["key"]!.GetValue<string>();

    private static Task DoorsImportedAsync(HttpClient client) =>
        Eventually.UntilAsync(
            async () => JsonNode.Parse(await client.GetStringAsync("api/v1/devices?limit=500", Ct))!["items"]!.AsArray().Any(d => d!["nativeId"]!.GetValue<string>() == "door-0001"),
            TimeSpan.FromSeconds(60), "the simulator's doors are imported", ct: Ct);

    /// <summary>A command is carried out. While the work changes hands it is refused, as it must be, and nothing else goes on for it: it is sent again.</summary>
    private static async Task OpensAsync(HttpClient client, string door)
    {
        var device = JsonNode.Parse(await client.GetStringAsync("api/v1/devices?limit=500", Ct))!["items"]!.AsArray().Single(d => d!["nativeId"]!.GetValue<string>() == door)!["id"]!.GetValue<Guid>();
        await Eventually.UntilAsync(
            async () =>
            {
                using var answer = await client.PostAsJsonAsync("api/v1/commands", new { target = new { deviceId = device }, command = "openable.open", arguments = new { } }, Ct);
                if (!answer.IsSuccessStatusCode)
                {
                    return false;
                }

                var id = JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!["id"];
                await Eventually.UntilAsync(async () => JsonNode.Parse(await client.GetStringAsync($"api/v1/commands/{id}", Ct))!["state"]!.GetValue<string>() == "verified",
                    TimeSpan.FromSeconds(30), $"the command to {door} is verified", ct: Ct);
                return true;
            },
            TimeSpan.FromSeconds(60), $"a command to {door} is carried out", ct: Ct);
    }

    /// <summary>What is recorded, as the event log server of a node gives it.</summary>
    private static async Task<List<string>> LogAsync(string data)
    {
        await using var nats = Connect(data, "watchpoint");
        var records = new List<string>();
        while (true)
        {
            var answer = await nats.RequestAsync<byte[], byte[]>("$JS.API.STREAM.MSG.GET.WP_LOG", Encoding.UTF8.GetBytes($$"""{"seq":{{records.Count + 1}}}"""), cancellationToken: Ct);
            if (JsonNode.Parse(answer.Data!)!["message"] is not { } message)
            {
                return records;
            }

            records.Add(message.ToJsonString());
        }
    }

    /// <summary>Waits until the server of a node has its part of the event log, beside that of another server.</summary>
    private static async Task HasItsPartAsync(string data)
    {
        // The third is counted as well a few seconds after the second, so exactly two are easily missed.
        List<int> seen = [];
        try
        {
            await Eventually.UntilAsync(async () =>
            {
                var size = await SizeAsync(data);
                if (seen.Count == 0 || seen[^1] != size)
                {
                    seen.Add(size);
                }

                return size >= 2;
            }, TimeSpan.FromSeconds(60), "the second has its part", ct: Ct);
        }
        catch (TestAssertionException ex)
        {
            throw new TestAssertionException($"{ex.Message} Servers in the cluster of the event log, one after the other (0: no answer): {string.Join(", ", seen)}.", ex);
        }
    }

    /// <summary>How many servers have a part of the event log, as the server of a node knows it; 0 while it has none itself.</summary>
    private static async Task<int> SizeAsync(string data)
    {
        try
        {
            await using var nats = Connect(data, "watchpoint-system");
            await nats.ConnectAsync();
            var answer = await nats.RequestAsync<byte[], byte[]>($"$SYS.REQ.SERVER.{nats.ServerInfo!.Id}.JSZ", [], cancellationToken: Ct);
            return JsonNode.Parse(answer.Data!)!["data"]!["meta_cluster"]?["cluster_size"]?.GetValue<int>() ?? 0;
        }
        catch (NatsException)
        {
            // It is restarted.
            return 0;
        }
    }

    private static NatsConnection Connect(string data, string user)
    {
        var config = File.ReadAllText(Path.Combine(data, "nats", "nats.conf"));
        var password = Regex.Match(config, $"user: \"{user}\", password: \"([^\"]+)\"").Groups[1].Value;
        return new NatsConnection(new NatsOpts { Url = "nats://" + Regex.Match(config, "listen: (127.0.0.1:[0-9]+)").Groups[1].Value, AuthOpts = new NatsAuthOpts { Username = user, Password = password } });
    }

    /// <summary>Whether something that happened at a door after that time is in the log.</summary>
    private static async Task<bool> HasSiteEventSinceAsync(HttpClient client, DateTimeOffset from)
    {
        var range = $"from={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}&to={Uri.EscapeDataString(from.AddHours(1).ToString("O", CultureInfo.InvariantCulture))}";
        return JsonNode.Parse(await client.GetStringAsync($"api/v1/events?{range}&limit=200", Ct))!["items"]!.AsArray()
            .Any(e => e!["kind"]!.GetValue<string>() is var kind && (kind.StartsWith("accessEvents.", StringComparison.Ordinal) || kind.StartsWith("doorPosition.", StringComparison.Ordinal)));
    }

    private static async Task<string> TokenAsync(HttpClient admin)
    {
        var proof = JsonNode.Parse(await (await admin.PostAsJsonAsync("api/v1/auth/step-up", new { password = Password }, Ct)).Content.ReadAsStringAsync(Ct))!["stepUpToken"]!.GetValue<string>();
        using var created = await admin.PostAsJsonAsync("api/v1/cluster/join-tokens", new { stepUpToken = proof }, Ct);
        var body = await created.Content.ReadAsStringAsync(Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, body);
        return JsonNode.Parse(body)!["token"]!.GetValue<string>();
    }

    private static async Task<HttpClient> SignInAsync(HostProcess host, X509Certificate2? ca = null)
    {
        var client = Client(host, ca);
        using var answer = await client.PostAsJsonAsync("api/v1/auth/sign-in", new { login = "admin", password = Password, clientKind = "desktop", clientInstanceId = "desktop-i003" }, Ct);
        var body = await answer.Content.ReadAsStringAsync(Ct);
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", JsonNode.Parse(body)!["accessToken"]!.GetValue<string>());
        return client;
    }

    private static HttpClient Client(HostProcess host, X509Certificate2? ca)
    {
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (ca is null)
                {
                    return true;
                }

                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(certificate!);
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{host.MainPort}/") };
    }

    private static async Task ReadyAsync(HostProcess host)
    {
        using var client = Client(host, null);
        await Eventually.UntilAsync(
            async () =>
            {
                host.HasExited.ShouldBeFalse(host.StoppedDescription());
                try
                {
                    using var response = await client.GetAsync("health/ready", Ct);
                    return response.StatusCode == HttpStatusCode.OK;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "ready",
            ct: Ct);
    }
}
