using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Watchpoint.IntegrationTests.Host;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// Real <c>nats-server</c> processes for the cluster tests (spec CLU §13, no containers): one JetStream node, or a JetStream
/// cluster of 3 (two nodes + witness have the same Raft behaviour). The pinned binary comes from
/// <see cref="NatsServerBinary"/>; ports are free ports of the machine.
/// </summary>
internal sealed class NatsTestCluster : IAsyncDisposable
{
    private readonly string _binary;
    private readonly string _folder;
    private readonly Process?[] _processes;
    private readonly int[] _clientPorts;
    private readonly int[] _clusterPorts;
    private readonly int[] _monitorPorts;

    private NatsTestCluster(string binary, string folder, int size)
    {
        _binary = binary;
        _folder = folder;
        _processes = new Process?[size];
        var ports = FreePorts(3 * size);
        _clientPorts = ports[..size];
        _clusterPorts = ports[size..(2 * size)];
        _monitorPorts = ports[(2 * size)..];
    }

    /// <summary>Gets the number of servers.</summary>
    public int Size => _processes.Length;

    /// <summary>Gets the client URL of every server, comma separated (the client reconnects to another on loss).</summary>
    public string Urls => string.Join(",", Enumerable.Range(0, Size).Select(ClientUrl));

    /// <summary>Returns the client URL of a server.</summary>
    public string ClientUrl(int node) => string.Create(CultureInfo.InvariantCulture, $"nats://127.0.0.1:{_clientPorts[node]}");

    /// <summary>Starts the servers and waits until they are ready (and, in a cluster, JetStream has a meta leader).</summary>
    public static async Task<NatsTestCluster> StartAsync(int size, CancellationToken ct)
    {
        var binary = await NatsServerBinary.GetAsync(ct);

        // The free ports are released before the servers bind them: another process may take one first. A server that
        // exits during start-up (address in use) makes the whole cluster start again on new ports.
        for (var attempt = 1; ; attempt++)
        {
            var cluster = await TryStartAsync(binary, size, ct);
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

    private static async Task<NatsTestCluster?> TryStartAsync(string binary, int size, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "watchpoint-clu-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        var cluster = new NatsTestCluster(binary, folder, size);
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

    /// <summary>Waits until every running server answers its JetStream health check.</summary>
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
    }

    public ValueTask DisposeAsync()
    {
        for (var i = 0; i < Size; i++)
        {
            Kill(i);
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

        return ValueTask.CompletedTask;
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

    private static int[] FreePorts(int count)
    {
        var listeners = new TcpListener[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                listeners[i] = new TcpListener(IPAddress.Loopback, 0);
                listeners[i].Start();
            }

            return [.. listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener?.Stop();
            }
        }
    }

    private static string Name(int node) => string.Create(CultureInfo.InvariantCulture, $"n{node}");

    private string ConfigPath(int node) => Path.Combine(_folder, Name(node) + ".conf");

    private string Config(int node)
    {
        var store = Path.Combine(_folder, Name(node) + "-js").Replace('\\', '/');
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"server_name: {Name(node)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"listen: 127.0.0.1:{_clientPorts[node]}\n");
        sb.Append(CultureInfo.InvariantCulture, $"http: 127.0.0.1:{_monitorPorts[node]}\n");
        sb.Append(CultureInfo.InvariantCulture, $"jetstream {{ store_dir: \"{store}\" }}\n");
        if (Size > 1)
        {
            var routes = string.Join(", ", Enumerable.Range(0, Size)
                .Where(i => i != node)
                .Select(i => string.Create(CultureInfo.InvariantCulture, $"nats-route://127.0.0.1:{_clusterPorts[i]}")));
            sb.Append(CultureInfo.InvariantCulture, $"cluster {{ name: wp-test, listen: 127.0.0.1:{_clusterPorts[node]}, routes: [{routes}] }}\n");
        }

        return sb.ToString();
    }
}

/// <summary>A server of a <see cref="NatsTestCluster"/> exited while it started.</summary>
internal sealed class ServerExitedException(string message) : Exception(message);
