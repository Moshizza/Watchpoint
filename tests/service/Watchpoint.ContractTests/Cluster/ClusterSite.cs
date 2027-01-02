using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Cluster;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.IntegrationTests.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Pipeline.Internal.Log;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>
/// A site of complete nodes (spec CLU §13, layer I): real host processes with the production times of the cluster, three NATS servers, one
/// database, and a simulated system outside of the nodes, which goes on when a node dies.
/// </summary>
internal sealed class ClusterSite : IAsyncDisposable
{
    private readonly PostgresDatabase _db;
    private readonly string _package;
    private readonly List<Node> _nodes = [];
    private readonly int[] _remotePorts = [TestPorts.Free(), TestPorts.Free(), TestPorts.Free()];
    private string? _siteId;

    private ClusterSite(PostgresDatabase db, NatsTestCluster nats, Simulators.Wpsim simulator, string package)
    {
        _db = db;
        Nats = nats;
        Simulator = simulator;
        _package = package;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public NatsTestCluster Nats { get; }

    public Simulators.Wpsim Simulator { get; }

    /// <summary>Gets a value indicating whether the first node makes the connection to the simulated system; else the test does.</summary>
    public bool Connects { get; init; } = true;

    /// <summary>Gets a value indicating whether every node has a media gateway.</summary>
    public bool Video { get; init; }

    public string Database => _db.ConnectionString;

    public static async Task<ClusterSite> StartAsync(PostgresContainerFixture postgres, string name, SimulatorSettings simulator, bool connects = true, bool video = false)
    {
        var db = await postgres.CreateDatabaseAsync("Contract." + name, Ct);
        var nats = await NatsTestCluster.StartAsync(3, Ct);
        var sim = await Simulators.Wpsim.StartAsync(simulator);
        var package = HostProcess.NewDataDirectory("package");
        using (var key = new TestKey("dev-cluster"))
        {
            key.WriteDevelopmentKey(Path.Combine(package, "integrations", "dev-keys"));
            SimulatorPackage.Stage(Simulators.ContentSource, AppContext.BaseDirectory, Path.Combine(package, "builtin", "simulator"), key);
        }

        return new ClusterSite(db, nats, sim, package) { Connects = connects, Video = video };
    }

    /// <summary>Starts a node on a NATS server. The first one makes the site; the others have its secrets and its certificate authority, as a node that joins (CLU §4.1).</summary>
    public async Task<Node> StartNodeAsync(string name, int nats, string? data = null)
    {
        var folder = data ?? HostProcess.NewDataDirectory(name);
        if (data is null)
        {
            Copy(_package, folder);
            if (_nodes.Count > 0)
            {
                Copy(Path.Combine(_nodes[0].Data, "secrets"), Path.Combine(folder, "secrets"));
                var authority = Directory.EnumerateFiles(_nodes[0].Data, "site-ca.crt", SearchOption.AllDirectories).Single();
                var target = Path.Combine(folder, Path.GetRelativePath(_nodes[0].Data, authority));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(authority, target);
            }
        }

        var seed = Path.Combine(folder, "seed.json");
        var site = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ContractNode.RepositoryRoot(), "deploy", "dev", "seed", "sample-site.json"), Ct))!;
        if (Connects)
        {
            site["connections"]![0]!["settings"] = Settings();
        }
        else
        {
            site["connections"] = new JsonArray();
        }

        await File.WriteAllTextAsync(seed, site.ToJsonString(), Ct);
        var https = TestPorts.Free();
        var sections = new Dictionary<string, JsonNode>
        {
            ["Database"] = HostProcess.DatabaseSection(Database),
            ["Dev"] = new JsonObject { ["SeedFile"] = seed },
            ["Integrations"] = new JsonObject { ["BuiltinPath"] = Path.Combine(folder, "builtin") },
            ["Nats"] = new JsonObject { ["Mode"] = "External", ["Url"] = Nats.ClientUrl(nats) },
            ["Log"] = new JsonObject { ["MaxBytes"] = "1GB", ["AllowInsecureRemote"] = "true" },
            ["Identity"] = new JsonObject { ["Mfa"] = new JsonObject { ["RequireFor"] = "none" } },
            ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{TestPorts.Free()}", $"https://127.0.0.1:{https}") },
            ["Hosts"] = new JsonObject
            {
                // Remote hosts know every node (IHO §9); a node listens once a host is paired.
                ["Remote"] = new JsonObject
                {
                    ["Urls"] = new JsonArray($"https://127.0.0.1:{_remotePorts[nats]}"),
                    ["PublicAddresses"] = new JsonArray([.. _remotePorts.Select(p => JsonValue.Create($"https://127.0.0.1:{p}"))]),
                },
            },
            // Work changes hands only by the failures of a test, not to spread it (CLU §9).
            ["Cluster"] = new JsonObject { ["Enabled"] = "true", ["Rebalance"] = new JsonObject { ["Enabled"] = "false" } },
        };
        if (Video)
        {
            await Go2rtcBinary.InstallAsync(Path.Combine(folder, "bin"), Ct);
            sections["Video"] = new JsonObject { ["WebRtcPort"] = TestPorts.Free() };
        }

        if (_siteId is not null)
        {
            sections["Site"] = new JsonObject { ["Id"] = _siteId };
        }

        var node = new Node(name, HostProcess.Start(name, sections, dataDirectory: folder), folder, new Uri($"https://127.0.0.1:{https}"));
        _nodes.Add(node);
        await node.ReadyAsync();
        _siteId ??= JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "watchpoint.json"), Ct))!["Site"]!["Id"]!.GetValue<string>();
        await node.SignInAsync();
        return node;
    }

    /// <summary>The settings of a connection to the simulated system.</summary>
    public JsonObject Settings() => new() { ["mode"] = "remote", ["url"] = Simulator.SocketUrl };

    /// <summary>Every record of the event log; its marks are none (PIP §5.4).</summary>
    public async Task<List<LogEnvelope>> ReadLogAsync()
    {
        await using var client = new NatsConnection(new NatsOpts { Url = Nats.Urls });
        var js = new NatsJSContext(client);
        var stream = await js.GetStreamAsync("WP_LOG", cancellationToken: Ct);
        var left = (long)stream.Info.State.Messages;
        var consumer = await js.CreateOrderedConsumerAsync("WP_LOG", new NatsJSOrderedConsumerOpts { DeliverPolicy = ConsumerConfigDeliverPolicy.All, InactiveThreshold = TimeSpan.FromSeconds(5) }, Ct);
        var result = new List<LogEnvelope>();
        while (left > 0)
        {
            await foreach (var message in consumer.FetchAsync<byte[]>(new NatsJSFetchOpts { MaxMsgs = (int)Math.Min(left, 5000), Expires = TimeSpan.FromSeconds(5) }, cancellationToken: Ct))
            {
                left--;
                if (!LogNaming.IsMark(message.Subject))
                {
                    result.Add(LogEnvelopeJson.Deserialize(message.Data!));
                }
            }
        }

        return result;
    }

    /// <summary>The devices of the simulated system: native id → device id.</summary>
    public static async Task<Dictionary<string, Guid>> DevicesAsync(Node node)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await node.GetAsync("api/v1/devices?limit=500" + (cursor is null ? null : "&cursor=" + Uri.EscapeDataString(cursor)));
            foreach (var device in page["items"]!.AsArray())
            {
                result[device!["nativeId"]!.GetValue<string>()] = device["id"]!.GetValue<Guid>();
            }

            cursor = page["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        return result;
    }

    /// <summary>Waits until a node runs every partition and the connection, and says how long it took.</summary>
    public static async Task<TimeSpan> TakenOverAsync(Node by, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        await Eventually.UntilAsync(
            async () =>
            {
                by.Host.HasExited.ShouldBeFalse(by.Host.StoppedDescription());
                var leases = await by.LeasesAsync();
                return leases.Count(l => l.Owner == by.Id && l.Key.StartsWith("partition", StringComparison.Ordinal)) == Partitioning.PartitionCount
                    && leases.Any(l => l.Owner == by.Id && l.Key.StartsWith("connection", StringComparison.Ordinal))
                    && await by.ConnectionStateAsync() == "connected";
            },
            limit, $"{by.Name} runs the partitions and the connection", TimeSpan.FromMilliseconds(200), Ct);
        return watch.Elapsed;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }

        await Simulator.DisposeAsync();
        await Nats.DisposeAsync();
        await _db.DisposeAsync();
        foreach (var folder in _nodes.Select(n => n.Data).Append(_package).Distinct())
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>A node and the administrator's client on it.</summary>
    internal sealed class Node(string name, HostProcess host, string data, Uri https) : IAsyncDisposable
    {
        public string Name { get; } = name;

        public HostProcess Host { get; } = host;

        public string Data { get; } = data;

        public Uri Https { get; } = https;

        public HttpClient Http { get; } = new() { BaseAddress = new Uri($"http://127.0.0.1:{host.MainPort}/") };

        public Guid Id => Guid.Parse(JsonNode.Parse(File.ReadAllText(Path.Combine(Data, "watchpoint.json")))!["Node"]![nameof(Id)]!.GetValue<string>());

        public string Token { get; private set; } = string.Empty;

        public async Task ReadyAsync() => await Eventually.UntilAsync(
            async () =>
            {
                Host.HasExited.ShouldBeFalse(Host.StoppedDescription());
                try
                {
                    using var response = await Http.GetAsync(new Uri("health/ready", UriKind.Relative), Ct);
                    return response.IsSuccessStatusCode;
                }
                catch (HttpRequestException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(120), $"{Name} is ready", TimeSpan.FromMilliseconds(200), Ct);

        public async Task SignInAsync()
        {
            using var response = await Http.PostAsJsonAsync("api/v1/auth/sign-in",
                new { login = "admin", password = "Dev-Watchpoint-1!", clientKind = "desktop", clientInstanceId = "cluster-tests-" + Guid.NewGuid().ToString("N") }, Ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
            Token = body["accessToken"]?.GetValue<string>() ?? throw new InvalidOperationException("Sign-in did not return tokens: " + body.ToJsonString());
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }

        public async Task<JsonNode> GetAsync(string path)
        {
            using var response = await Http.GetAsync(new Uri(path, UriKind.Relative), Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            return response.IsSuccessStatusCode ? JsonNode.Parse(text)! : throw new InvalidOperationException($"{path} on {Name}: {(int)response.StatusCode} {text}");
        }

        /// <summary>The leases as this node sees them, by key.</summary>
        public async Task<List<(string Key, Guid Owner, ulong Token)>> LeasesAsync()
        {
            var body = await GetAsync("api/v1/cluster/leases");
            var items = body as JsonArray ?? body["items"]!.AsArray();
            return [.. items.Select(l => (l!["key"]!.GetValue<string>(), l["owner"]!.GetValue<Guid>(), l["token"]!.GetValue<ulong>()))];
        }

        public async Task<string?> ConnectionStateAsync() =>
            (await GetAsync("api/v1/connections"))["items"]!.AsArray().FirstOrDefault()?["status"]?["state"]?.GetValue<string>();

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Host.DisposeAsync();
        }
    }
}
