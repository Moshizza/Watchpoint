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
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Ctl;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Integrations.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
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
    private const string Password = "Dev-Watchpoint-1!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_003_A_node_joins_with_a_token_and_its_certificates_and_secrets_work()
    {
        // A database on localhost is another one on another machine: no token for it.
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToString();
        await using var db = await postgres.CreateDatabaseAsync(nameof(JoinHostTests), Ct);
        var database = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var (a, b) = (HostProcess.NewDataDirectory("i003a"), HostProcess.NewDataDirectory("i003b"));
        using var packageKey = new TestKey("dev-cluster");
        try
        {
            foreach (var data in new[] { a, b })
            {
                Directory.CreateDirectory(Path.Combine(data, "bin"));
                File.Copy(await NatsServerBinary.GetAsync(Ct), Path.Combine(data, "bin", NatsServerBinary.FileName));

                // Both have the simulator: which node runs the connection is for the cluster to say.
                packageKey.WriteDevelopmentKey(Path.Combine(data, "integrations", "dev-keys"));
                SimulatorPackage.Stage(AppContext.BaseDirectory, Path.Combine(data, "builtin", "simulator"), packageKey);
            }

            // As after the set-up of a site: the password is a secret of the node, not a setting.
            var options = new SecretsOptions { DataDirectory = a, MasterKeyProvider = FileMasterKeyProvider.ProviderName };
            new BootstrapSecretStore(options, new MasterKeyAccessor(options, _ => null, NullLogger<MasterKeyAccessor>.Instance), NullLogger<BootstrapSecretStore>.Instance)
                .Write("database.default", Encoding.UTF8.GetBytes(database.Password!)).IsSuccess.ShouldBeTrue();
            await File.WriteAllTextAsync(Path.Combine(a, "seed.json"), $$"""
                { "site": { "name": "Site", "timeZone": "Europe/Paris" }, "locations": [ { "key": "hq", "name": "HQ", "kind": "site" } ], "users": [ { "login": "admin", "password": "{{Password}}", "administrator": true } ],
                  "connections": [ { "package": "watchpoint.integration.simulator", "serverType": "sim.server", "name": "Simulator", "location": "hq", "autoImport": true, "secrets": {},
                    "settings": { "profile": "office", "doors": 20, "areas": 1, "zonesPerArea": 1, "seed": 3, "activity": "busy" } } ] }
                """, Ct);
            var ports = Enumerable.Range(0, 4).Select(_ => TestPorts.Free()).ToArray();
            var section = HostProcess.DatabaseSection(db.ConnectionString);
            var server = section["Databases"]!["default"]!.AsObject();
            server.Remove("PasswordDev");
            server["Host"] = address;
            await using var first = HostProcess.Start("node-a", new Dictionary<string, JsonNode>
            {
                ["Database"] = section,
                ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"https://127.0.0.1:{TestPorts.Free()}") },
                ["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["DiskMarginMb"] = 16, ["Port"] = ports[0], ["ClusterPort"] = ports[1] },
                ["Log"] = new JsonObject { ["MaxBytes"] = "1GB" },
                ["Cluster"] = new JsonObject { ["Enabled"] = true },
                ["Dev"] = new JsonObject { ["SeedFile"] = Path.Combine(a, "seed.json") },
                ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(a, "builtin") },
                ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
            }, null, a);
            await ReadyAsync(first);
            using var admin = await SignInAsync(first);
            var token = await TokenAsync(admin);

            // The new node: installed, configured for this machine, never started.
            await File.WriteAllTextAsync(Path.Combine(b, "watchpoint.json"), new JsonObject
            {
                ["node"] = new JsonObject { ["Environment"] = "Development", ["Name"] = "node-b" },
                ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"https://127.0.0.1:{TestPorts.Free()}"), ["DesktopSignIn"] = new JsonObject { ["Port"] = TestPorts.Free() } },
                ["Management"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{TestPorts.Free()}") },
                ["Paths"] = new JsonObject { ["Data"] = b, ["Logs"] = Path.Combine(b, "logs"), ["Packages"] = Path.Combine(b, "packages"), ["Binaries"] = Path.Combine(b, "bin") },
                ["Nats"] = new JsonObject { ["Port"] = ports[2], ["ClusterPort"] = ports[3], ["ServerName"] = "mine" },
                ["Log"] = new JsonObject { ["MaxBytes"] = "1GB" },
                ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(b, "builtin") },
                ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
            }.ToJsonString(), Ct);
            var url = $"https://127.0.0.1:{first.MainPort}";

            // Two servers without a witness: only when somebody says so, and the token is not lost by the question.
            var refused = await JoinAsync(b, token, url);
            (refused.Code, Directory.Exists(Path.Combine(b, "join.pending")), Directory.Exists(Path.Combine(b, "secrets"))).ShouldBe((1, false, false), refused.Text);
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

                // Two servers: neither node may be stopped, and the answer says what stopping it would do. The log of before is on the first one's.
                var ids = await MembersAsync(there, m => (Name: m["name"]!.GetValue<string>(), Id: m["id"]!.GetValue<Guid>()));
                var (one, two) = (ids.Single(n => n.Name != "node-b"), ids.Single(n => n.Name == "node-b"));
                await Eventually.UntilAsync(async () => await StopReasonsAsync(there) is var reasons && reasons[one.Id] == NodeStop.TwoServersStops && reasons[two.Id] == NodeStop.TwoServersDegraded,
                    TimeSpan.FromSeconds(60), "what stopping each does", ct: Ct);

                // Drained, health says that the new one must not be stopped yet, and why; let work again, it says nothing.
                (await admin.PostAsync($"api/v1/cluster/nodes/{two.Id}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                var item = "cluster.stop." + two.Id.ToString("N");
                await Eventually.UntilAsync(async () => await HealthMessageAsync(admin, item) == "health.messages.clusterStopTwoServersDegraded", TimeSpan.FromSeconds(60), "health warns", ct: Ct);
                (await admin.PostAsync($"api/v1/cluster/nodes/{two.Id}/undrain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                await Eventually.UntilAsync(async () => await HealthMessageAsync(admin, item) is null, TimeSpan.FromSeconds(60), "health is quiet", ct: Ct);

                // Drained and stopped, the first node goes on recording (only in part, CLU §10; what is asked here is what holds every time).
                await DoorsImportedAsync(admin);
                (await admin.PostAsync($"api/v1/cluster/nodes/{two.Id}/drain", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                await Eventually.UntilAsync(async () => (await MembersAsync(admin, m => (Id: m["id"]!.GetValue<Guid>(), State: m["state"]!.GetValue<string>()))).Contains((two.Id, "drained")),
                    TimeSpan.FromSeconds(60), "the new node is drained", ct: Ct);
                second.RequestStop();
                await second.WaitForExitAsync(Ct);
            }

            var stopped = DateTimeOffset.UtcNow;
            await Eventually.UntilAsync(async () => await HasSiteEventSinceAsync(admin, stopped), TimeSpan.FromSeconds(60), "an event is recorded", ct: Ct);

            // It must not be restarted meanwhile: alone, its event log does not work, and it gives the start up.
            first.RequestStop();
            await first.WaitForExitAsync(Ct);
            await using var again = HostProcess.StartAsIs(a);
            await again.WaitForExitAsync(Ct);
            (again.ExitCode != 0, again.Output.Contains("did not accept a client connection", StringComparison.Ordinal)).ShouldBe((true, true), again.StoppedDescription());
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

    private static Task<List<string>> StatesAsync(HttpClient client) => MembersAsync(client, m => m["state"]!.GetValue<string>());

    private static async Task<List<T>> MembersAsync<T>(HttpClient client, Func<JsonNode, T> read) =>
        [.. JsonNode.Parse(await client.GetStringAsync("api/v1/cluster", Ct))!["members"]!.AsArray().Select(m => read(m!))];

    private static async Task<Dictionary<Guid, string?>> StopReasonsAsync(HttpClient client) =>
        (await MembersAsync(client, m => (Id: m["id"]!.GetValue<Guid>(), Reason: m["stop"]!["reason"]?.GetValue<string>()))).ToDictionary(m => m.Id, m => m.Reason);

    private static async Task<string?> HealthMessageAsync(HttpClient client, string item) =>
        JsonNode.Parse(await client.GetStringAsync("api/v1/health", Ct))!["items"]!.AsArray().SingleOrDefault(i => i!["id"]!.GetValue<string>() == item)?["message"]!["key"]!.GetValue<string>();

    private static Task DoorsImportedAsync(HttpClient client) =>
        Eventually.UntilAsync(
            async () => JsonNode.Parse(await client.GetStringAsync("api/v1/devices?limit=500", Ct))!["items"]!.AsArray().Any(d => d!["nativeId"]!.GetValue<string>() == "door-0001"),
            TimeSpan.FromSeconds(60), "the simulator's doors are imported", ct: Ct);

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
