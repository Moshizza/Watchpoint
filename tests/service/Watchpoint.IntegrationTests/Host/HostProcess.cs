using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Npgsql;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>A <c>Watchpoint.Host</c> process started with its own settings file, data folder and free ports.</summary>
internal sealed class HostProcess : IAsyncDisposable, INodeLog
{
    private readonly Process _process;
    private readonly string _tempDir;
    private readonly bool _keepData;
    private NatsContainerFixture? _nats;
    private OutputLines _output = new();

    private HostProcess(Process process, string tempDir, bool keepData, int mainPort, int managementPort)
    {
        _process = process;
        _tempDir = tempDir;
        _keepData = keepData;
        MainPort = mainPort;
        ManagementPort = managementPort;
        NodeLogs.Add(this);
    }

    public string LogName { get; private init; } = "";

    public int MainPort { get; }

    public int ManagementPort { get; }

    /// <summary>The data folder (<c>Paths:Data</c>); binaries are in its <c>bin</c> subfolder.</summary>
    public string DataDirectory => _tempDir;

    /// <summary>The URL of the host's own NATS server (<see cref="StartWithNatsAsync"/>).</summary>
    public string NatsUrl => _nats?.Url ?? throw new InvalidOperationException("The host was not started with its own NATS server.");

    public bool HasExited => _process.HasExited;

    /// <summary>How long the host kept the processors busy since it started.</summary>
    public TimeSpan ProcessorTime
    {
        get
        {
            _process.Refresh();
            return _process.TotalProcessorTime;
        }
    }

    /// <summary>Gets the last lines (at most 200) the host wrote to its standard output and error, for diagnostics.</summary>
    public string Output => _output.ToString();

    public IReadOnlyList<string> LastLines(int count) => _output.Tail(count);

    public int ExitCode => _process.ExitCode;

    /// <summary>Why a host that stopped is worth reading: its exit code and the last lines it wrote.</summary>
    public string StoppedDescription() => $"the host stopped (exit code {(HasExited ? ExitCode.ToString(CultureInfo.InvariantCulture) : "running")}). Host output:{Environment.NewLine}{Output}";

    /// <summary>The <c>Database</c> section in the <c>StorageSettings.Bind</c> format for one PostgreSQL database.</summary>
    public static JsonObject DatabaseSection(string connectionString, string startupWait = "PT30S")
    {
        var cs = new NpgsqlConnectionStringBuilder(connectionString);
        return new JsonObject
        {
            ["StartupWait"] = startupWait,
            ["AllowInsecureRemote"] = true,
            ["Databases"] = new JsonObject
            {
                ["default"] = new JsonObject
                {
                    ["Host"] = cs.Host,
                    ["Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
                    ["Name"] = cs.Database,
                    ["Username"] = cs.Username,
                    ["PasswordDev"] = cs.Password,
                    ["Tls"] = "Disable",
                },
            },
        };
    }

    /// <summary>
    /// Starts a host with a NATS server of its own (a container that lives as long as the host). The host's event log
    /// reserves gigabytes of JetStream storage (PIP §5.1), which would starve the tests sharing the assembly's NATS
    /// server; see <see cref="NatsUrl"/>.
    /// </summary>
    public static async Task<HostProcess> StartWithNatsAsync(
        string name,
        Dictionary<string, JsonNode> sections,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null,
        string? dataDirectory = null)
    {
        var nats = NatsContainerFixture.WithOptions(new ContainerFixtureOptions());
        try
        {
            await nats.StartAsync(ct);
            sections["Nats"] = new JsonObject { ["Mode"] = "External", ["Url"] = nats.Url };

            // The test server has no TLS, and its address is not always a loopback one (Docker in Docker).
            sections["Log"] = new JsonObject { ["MaxBytes"] = "1GB", ["AllowInsecureRemote"] = "true" };
            var host = Start(name, sections, environment, dataDirectory);
            host._nats = nats;
            return host;
        }
        catch
        {
            await nats.DisposeAsync();
            throw;
        }
    }

    /// <summary>A new, empty data folder for <see cref="Start"/> (to prepare files before the host starts, or to start a second host on it).</summary>
    public static string NewDataDirectory(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"wp_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Starts the host in Development with <paramref name="sections"/> added to the generated settings. NATS is
    /// External unless a <c>Nats</c> section says otherwise (Bundled needs the nats-server binary in <c>bin</c>); the
    /// host needs a reachable NATS server for its event log (see <see cref="StartWithNatsAsync"/>).
    /// With <paramref name="dataDirectory"/> the folder is used as is and kept when the host is disposed.
    /// </summary>
    public static HostProcess Start(
        string name,
        IReadOnlyDictionary<string, JsonNode> sections,
        IReadOnlyDictionary<string, string>? environment = null,
        string? dataDirectory = null)
    {
        // The first address the test chose, if it chose any.
        var mainPort = sections.GetValueOrDefault("Http")?["Urls"]?[0] is { } url ? new Uri(url.GetValue<string>()).Port : TestPorts.Free();
        var managementPort = TestPorts.Free();
        var tempDir = dataDirectory ?? NewDataDirectory(name);
        var config = new JsonObject
        {
            ["Node"] = new JsonObject { ["Environment"] = "Development", ["Name"] = name },
            ["Http"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{mainPort}") },
            ["Management"] = new JsonObject { ["Urls"] = new JsonArray($"http://127.0.0.1:{managementPort}") },
            ["Nats"] = new JsonObject { ["Mode"] = "External" },
            ["Paths"] = new JsonObject
            {
                ["Data"] = tempDir,
                ["Logs"] = Path.Combine(tempDir, "logs"),
                ["Packages"] = Path.Combine(tempDir, "packages"),
                ["Binaries"] = Path.Combine(tempDir, "bin"),
            },
        };
        foreach (var (key, value) in sections)
        {
            config[key] = value.DeepClone();
        }

        // An https host also opens the desktop sign-in listener (default port 8444): hosts running side by side
        // would collide on it, so each one gets a free port unless the test chose one.
        if (config["Http"] is JsonObject http && http["DesktopSignIn"] is null)
        {
            http["DesktopSignIn"] = new JsonObject { ["Port"] = TestPorts.Free() };
        }

        var configPath = Path.Combine(tempDir, "watchpoint.json");

        // A restart on an existing data directory (RestartHostAsync): the previous boot's Program.EnsureIds
        // generated and persisted Node:Id and Site:Id into this same file (they're meant to be stable
        // across restarts, HST §4, IDN §6.2). The config built above never carries those ids (sections never sets
        // them), so without this, each restart would regenerate a fresh Site:Id that no longer matches the one
        // already stored in the registry database the restart reuses, and the registry-site health check would
        // fail forever. Carry the previously-persisted ids forward instead of letting the overwrite below erase them.
        if (File.Exists(configPath) && JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject previous)
        {
            foreach (var section in new[] { "Node", "Site" })
            {
                if (previous[section] is JsonObject previousSection && previousSection["Id"] is JsonValue id)
                {
                    ((JsonObject)(config[section] ??= new JsonObject()))["Id"] = id.DeepClone();
                }
            }
        }

        File.WriteAllText(configPath, config.ToJsonString());
        return Launch(configPath, tempDir, dataDirectory is not null, mainPort, managementPort, environment);
    }

    /// <summary>Starts the host on a data folder whose <c>watchpoint.json</c> is used as it is; both ports are read from it.</summary>
    public static HostProcess StartAsIs(string dataDirectory)
    {
        var configPath = Path.Combine(dataDirectory, "watchpoint.json");
        var config = JsonNode.Parse(File.ReadAllText(configPath))!;
        int Port(string section) => new Uri(config[section]!["Urls"]![0]!.GetValue<string>()).Port;
        return Launch(configPath, dataDirectory, true, Port("Http"), Port("Management"), null);
    }

    private static HostProcess Launch(string configPath, string tempDir, bool keepData, int mainPort, int managementPort, IReadOnlyDictionary<string, string>? environment)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { HostDll(), $"--config={configPath}" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        // A CI runner under systemd passes INVOCATION_ID down: the Development host would then refuse to start as a
        // "service" (HST §12, HST-U-048). The test host is a console run.
        process.StartInfo.EnvironmentVariables.Remove("INVOCATION_ID");
        process.StartInfo.EnvironmentVariables.Remove("NOTIFY_SOCKET");
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            process.StartInfo.EnvironmentVariables[key] = value;
        }

        // Drain the redirected streams so the child never blocks on a full pipe; the first and last lines are kept for diagnostics.
        var output = new OutputLines();
        process.OutputDataReceived += (_, e) => output.Add(e.Data);
        process.ErrorDataReceived += (_, e) => output.Add(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new HostProcess(process, tempDir, keepData, mainPort, managementPort) { _output = output, LogName = Path.GetFileName(tempDir) };
    }

    /// <summary>Kills the host process only (not its children), as a crash or <c>kill -9</c> would.</summary>
    public async Task KillHostOnlyAsync(CancellationToken ct)
    {
        _process.Kill(entireProcessTree: false);
        await _process.WaitForExitAsync(ct);
    }

    public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

    /// <summary>Asks the host to stop as a service manager would (SIGTERM; Linux and macOS only).</summary>
    public void RequestStop()
    {
        using var kill = Process.Start(new ProcessStartInfo("kill", ["-TERM", _process.Id.ToString(CultureInfo.InvariantCulture)]) { UseShellExecute = false })
            ?? throw new InvalidOperationException("kill could not be started.");
        kill.WaitForExit();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
        }

        _process.Dispose();
        if (_nats is not null)
        {
            await _nats.DisposeAsync();
        }

        if (_keepData)
        {
            return;
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Log files may still be held for a moment; the temp folder is cleaned by the OS.
        }
    }

    private static string HostDll()
    {
        var hostDll = Path.Combine(AppContext.BaseDirectory, "Watchpoint.Host.dll");
        if (!File.Exists(hostDll))
        {
            throw new FileNotFoundException("Watchpoint.Host.dll is not next to the integration tests.", hostDll);
        }

        return hostDll;
    }

    /// <summary>
    /// The first and last lines a process wrote. The start matters as much as the end: a host that is asked for its health
    /// while it starts logs so much that the last lines alone no longer show when it started and what it did first.
    /// </summary>
    internal sealed class OutputLines
    {
        private const int First = 60;
        private const int Last = 200;
        private readonly Lock _gate = new();
        private readonly List<string> _first = [];
        private readonly Queue<string> _last = new();
        private int _leftOut;

        public void Add(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_first.Count < First)
                {
                    _first.Add(line);
                    return;
                }

                _last.Enqueue(line);
                if (_last.Count > Last)
                {
                    _last.Dequeue();
                    _leftOut++;
                }
            }
        }

        public IReadOnlyList<string> Tail(int count)
        {
            lock (_gate)
            {
                return [.. _first.Concat(_last).TakeLast(count)];
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                IEnumerable<string> gap = _leftOut == 0 ? [] : [string.Create(CultureInfo.InvariantCulture, $"... {_leftOut} lines left out ...")];
                return string.Join(Environment.NewLine, [.. _first, .. gap, .. _last]);
            }
        }
    }
}
