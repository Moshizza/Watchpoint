using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Net;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// Real <c>nats-server</c> processes for the cluster tests (spec CLU §13, no containers): one JetStream node, or a JetStream
/// cluster of 3 (two nodes + witness have the same Raft behaviour). The pinned binary comes from
/// <see cref="NatsServerBinary"/>; ports are free ports of the machine.
/// </summary>
internal sealed class NatsTestCluster : IAsyncDisposable
{
    /// <summary>Routes a server keeps to each peer: the default pool of 3 and one for the system account.</summary>
    private const int RoutesPerPeer = 4;

    private readonly string _binary;
    private readonly string _folder;
    private readonly Process?[] _processes;
    private readonly int[] _clientPorts;
    private readonly int[] _clusterPorts;
    private readonly int[] _monitorPorts;
    private readonly CuttableLink?[,]? _links;
    private readonly int _deadPort;

    private NatsTestCluster(string binary, string folder, int size, bool partitionable)
    {
        _binary = binary;
        _folder = folder;
        _processes = new Process?[size];
        var ports = FreePorts((3 * size) + 1);
        _clientPorts = ports[..size];
        _clusterPorts = ports[size..(2 * size)];
        _monitorPorts = ports[(2 * size)..(3 * size)];
        _deadPort = ports[3 * size];
        if (partitionable && size > 1)
        {
            // One forwarder per directed pair of servers: route i → j goes through _links[i, j], so a pair can be cut alone.
            _links = new CuttableLink?[size, size];
            for (var i = 0; i < size; i++)
            {
                for (var j = 0; j < size; j++)
                {
                    _links[i, j] = i == j ? null : new CuttableLink(_clusterPorts[j]);
                }
            }
        }
    }

    /// <summary>Gets the number of servers.</summary>
    public int Size => _processes.Length;

    /// <summary>Gets the client URL of every server, comma separated (the client reconnects to another on loss).</summary>
    public string Urls => string.Join(",", Enumerable.Range(0, Size).Select(ClientUrl));

    /// <summary>Returns the client URL of a server.</summary>
    public string ClientUrl(int node) => string.Create(CultureInfo.InvariantCulture, $"nats://127.0.0.1:{_clientPorts[node]}");

    /// <summary>Starts the servers and waits until they are ready (and, in a cluster, JetStream has a meta leader).</summary>
    /// <param name="size">The number of servers.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="partitionable">Whether the routes between servers go through links that <see cref="Partition"/> can cut.</param>
    /// <param name="maxFileStore">The most JetStream reserves on each server.</param>
    public static async Task<NatsTestCluster> StartAsync(int size, CancellationToken ct, bool partitionable = false, long maxFileStore = DefaultMaxFileStore)
    {
        var binary = await NatsServerBinary.GetAsync(ct);

        // The free ports are released before the servers bind them: another process may take one first. A server that
        // exits during start-up (address in use) makes the whole cluster start again on new ports.
        for (var attempt = 1; ; attempt++)
        {
            var cluster = await TryStartAsync(binary, size, partitionable, maxFileStore, ct);
            if (cluster is not null)
            {
                return cluster;
            }

            if (attempt == 3)
            {
                throw new InvalidOperationException("nats-server did not start in 3 attempts (ports taken).");
            }
        }
    }

    private static async Task<NatsTestCluster?> TryStartAsync(string binary, int size, bool partitionable, long maxFileStore, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "watchpoint-clu-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        var cluster = new NatsTestCluster(binary, folder, size, partitionable) { _maxFileStore = maxFileStore };
        for (var i = 0; i < size; i++)
        {
            await File.WriteAllTextAsync(cluster.ConfigPath(i), cluster.Config(i), ct);
        }

        for (var i = 0; i < size; i++)
        {
            cluster.Start(i);
        }

        try
        {
            await cluster.WaitReadyAsync(ct);
        }
        catch (ServerExitedException)
        {
            await cluster.DisposeAsync();
            return null;
        }

        return cluster;
    }

    /// <summary>Cuts (or heals) the routes between two servers, both directions (a network partition; needs <c>partitionable</c>).</summary>
    /// <param name="a">One server.</param>
    /// <param name="b">The other server.</param>
    /// <param name="cut">Whether the link is cut.</param>
    public void Partition(int a, int b, bool cut = true)
    {
        var links = _links ?? throw new InvalidOperationException("The cluster was not started partitionable.");
        links[a, b]!.Cut = cut;
        links[b, a]!.Cut = cut;
    }

    /// <summary>Isolates a server from every other server (or heals it).</summary>
    /// <param name="node">The server.</param>
    /// <param name="cut">Whether its links are cut.</param>
    public void Isolate(int node, bool cut = true)
    {
        for (var other = 0; other < Size; other++)
        {
            if (other != node)
            {
                Partition(node, other, cut);
            }
        }
    }

    /// <summary>Makes a server the leader of a stream and waits until it is.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="node">The server.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task LeadAsync(string stream, int node, CancellationToken ct)
    {
        await using var client = new NatsConnection(new NatsOpts { Url = Urls });
        var js = new NatsJSContext(client);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await js.GetStreamAsync(stream, cancellationToken: ct)).Info.Cluster is var cluster && cluster?.Leader != Name(node))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"{Name(node)} does not become the leader of {stream}; logs: {_folder}");
            }

            // Only a server that has everything is elected, and a second request during an election would undo the first.
            if (cluster is { Leader.Length: > 0 } && cluster.Replicas?.Any(r => r.Name == Name(node) && r is { Current: true, Lag: 0 }) == true)
            {
                await client.RequestAsync<string, string>($"$JS.API.STREAM.LEADER.STEPDOWN.{stream}", $$$"""{"placement":{"preferred":"{{{Name(node)}}}"}}""", cancellationToken: ct);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, ct);
        }
    }

    /// <summary>Removes the messages of a subject filter, as the purge of a deleted target does.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="filter">The subjects.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task PurgeAsync(string stream, string filter, CancellationToken ct)
    {
        await using var client = new NatsConnection(new NatsOpts { Url = Urls });
        await new NatsJSContext(client).PurgeStreamAsync(stream, new StreamPurgeRequest { Filter = filter }, ct);
    }

    /// <summary>Kills a server (no graceful shutdown).</summary>
    public void Kill(int node)
    {
        var process = _processes[node];
        _processes[node] = null;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
    }

    /// <summary>Starts a server that was killed, with its data.</summary>
    public void Start(int node)
    {
        var info = new ProcessStartInfo(_binary)
        {
            ArgumentList = { "-c", ConfigPath(node) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var process = Process.Start(info) ?? throw new InvalidOperationException("nats-server did not start.");
        var log = Path.Combine(_folder, Name(node) + ".log");
        process.OutputDataReceived += (_, e) => Append(log, e.Data);
        process.ErrorDataReceived += (_, e) => Append(log, e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes[node] = process;
    }

    /// <summary>
    /// Waits until every running server answers its JetStream health check and, in a cluster, has all its routes and places a
    /// stream replicated on all of them. The health check alone passes before a meta leader exists. While the servers start,
    /// routes dialled from both sides are closed as duplicates and dialled again; a peer whose route closed stays "offline"
    /// for placement (10005) until its next status message, although <c>/jsz</c> already reports it as current. So the routes
    /// must be complete first (none closes afterwards), and then only a placement shows that every peer is back.
    /// </summary>
    public async Task WaitReadyAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var deadline = DateTime.UtcNow.AddSeconds(60);
        for (var i = 0; i < Size; i++)
        {
            if (_processes[i] is null)
            {
                continue;
            }

            var url = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{_monitorPorts[i]}/healthz?js-enabled-only=true"));
            while (true)
            {
                if (_processes[i] is { HasExited: true })
                {
                    throw new ServerExitedException($"nats-server {Name(i)} exited during start-up; log: {Path.Combine(_folder, Name(i) + ".log")}");
                }

                try
                {
                    using var response = await http.GetAsync(url, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                }

                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"nats-server {Name(i)} not ready; log: {Path.Combine(_folder, Name(i) + ".log")}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, ct);
            }
        }

        while (Size > 1 && !await RoutesCompleteAsync(http, ct))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The routes between the servers are not complete; logs: {_folder}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
        }

        for (var i = 0; Size > 1 && i < Size; i++)
        {
            if (_processes[i] is not null)
            {
                await WaitPlacementAsync(i, deadline, ct);
            }
        }
    }

    /// <summary>What a server has reserved for its streams and what it may store, in bytes.</summary>
    public async Task<(long Reserved, long Max)> StorageAsync(int node, CancellationToken ct)
    {
        using var http = new HttpClient();
        var url = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{_monitorPorts[node]}/jsz"));
        using var json = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        return (json.RootElement.GetProperty("reserved_storage").GetInt64(), json.RootElement.GetProperty("config").GetProperty("max_storage").GetInt64());
    }

    /// <summary>
    /// Places and deletes a small stream: every server has just reported its storage, and reports the next change up to a second later.
    /// </summary>
    public async Task ReportStorageAsync(CancellationToken ct)
    {
        await using var connection = new NatsConnection(NatsOpts.Default with { Url = ClientUrl(0) });
        var js = new NatsJSContext(connection);
        await js.CreateStreamAsync(new StreamConfig("report", ["report"]) { NumReplicas = Size, MaxBytes = 1024 }, ct);
        await js.DeleteStreamAsync("report", ct);
    }

    private async Task<bool> RoutesCompleteAsync(HttpClient http, CancellationToken ct)
    {
        var running = Enumerable.Range(0, Size).Where(i => _processes[i] is not null).ToList();
        foreach (var i in running)
        {
            try
            {
                var url = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{_monitorPorts[i]}/routez"));
                using var json = JsonDocument.Parse(await http.GetStringAsync(url, ct));
                if (json.RootElement.GetProperty("num_routes").GetInt32() != RoutesPerPeer * (running.Count - 1))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return false; // not answering yet
            }
        }

        return true;
    }

    /// <summary>Places and deletes a throwaway stream, replicated on every running server, through one server.</summary>
    private async Task WaitPlacementAsync(int node, DateTime deadline, CancellationToken ct)
    {
        await using var connection = new NatsConnection(NatsOpts.Default with { Url = ClientUrl(node), RequestTimeout = TimeSpan.FromSeconds(1) });
        var js = new NatsJSContext(connection);
        var name = "ready-" + Name(node);
        var config = new StreamConfig(name, [name]) { NumReplicas = _processes.Count(p => p is not null), Storage = StreamConfigStorage.Memory };
        while (true)
        {
            try
            {
                await js.CreateStreamAsync(config, ct);
                await js.DeleteStreamAsync(name, ct);
                return;
            }
            catch (Exception ex) when (ex is NatsException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"JetStream places no replicated stream through {Name(node)} ({ex.Message}); logs: {_folder}", ex);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = 0; i < Size; i++)
        {
            Kill(i);
        }

        if (_links is not null)
        {
            foreach (var link in _links)
            {
                if (link is not null)
                {
                    await link.DisposeAsync();
                }
            }
        }

        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static readonly Lock _logLock = new();

    private static void Append(string path, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_logLock)
        {
            File.AppendAllText(path, line + "\n");
        }
    }

    private static int[] FreePorts(int count) => [.. Enumerable.Range(0, count).Select(_ => TestPorts.Free())];

    public static string Name(int node) => string.Create(CultureInfo.InvariantCulture, $"n{node}");

    private string ConfigPath(int node) => Path.Combine(_folder, Name(node) + ".conf");

    /// <summary>Without a limit a server takes a share of the free disk, and what a test sees would depend on it.</summary>
    private const long DefaultMaxFileStore = 15L << 30;

    private long _maxFileStore = DefaultMaxFileStore;

    private string Config(int node)
    {
        var store = Path.Combine(_folder, Name(node) + "-js").Replace('\\', '/');
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"server_name: {Name(node)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"listen: 127.0.0.1:{_clientPorts[node]}\n");
        sb.Append(CultureInfo.InvariantCulture, $"http: 127.0.0.1:{_monitorPorts[node]}\n");
        sb.Append(CultureInfo.InvariantCulture, $"jetstream {{ store_dir: \"{store}\", max_file_store: {_maxFileStore} }}\n");
        if (Size > 1)
        {
            var routes = string.Join(", ", Enumerable.Range(0, Size)
                .Where(i => i != node)
                .Select(i => string.Create(CultureInfo.InvariantCulture, $"nats-route://127.0.0.1:{_links?[node, i]!.Port ?? _clusterPorts[i]}")));

            // With cuttable links, the address a server gossips to its peers is dead, so a cut link is not healed by a direct route.
            var advertise = _links is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $", advertise: \"127.0.0.1:{_deadPort}\"");
            sb.Append(CultureInfo.InvariantCulture, $"cluster {{ name: wp-test, listen: 127.0.0.1:{_clusterPorts[node]}, routes: [{routes}]{advertise} }}\n");
        }

        return sb.ToString();
    }
}

/// <summary>A server of a <see cref="NatsTestCluster"/> exited while it started.</summary>
internal sealed class ServerExitedException(string message) : Exception(message);
