using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Host.Nats;

/// <summary>
/// Bundled NATS (spec HST §7.4): locates and checks the <c>nats-server</c> binary, keeps the authentication token,
/// writes <c>nats.conf</c> at every start and builds the <see cref="ProcessSpec"/> for the supervisor.
/// </summary>
public sealed partial class NatsProcessSpecFactory
{
    /// <summary>The name of the supervised process.</summary>
    public const string ProcessName = "nats";

    /// <summary>The logger category of the server's output.</summary>
    public const string LogCategory = "Watchpoint.Child.Nats";

    private const long MinFileStoreBytes = 10L * 1024 * 1024 * 1024;
    private const int TokenBytes = 32;
    private const string User = "watchpoint";
    private const string SystemUser = "watchpoint-system";

    private static readonly TimeSpan _versionTimeout = TimeSpan.FromSeconds(10);

    private readonly NodeSettings _settings;
    private readonly NodePaths _paths;
    private readonly Func<string, long> _freeBytes;
    private readonly ISiteCertificateService? _certificates;
    private readonly bool _cluster;
    private readonly Lock _peersGate = new();
    private readonly Lock _tokenGate = new();
    private string? _token;

    /// <summary>Initializes a new instance of the <see cref="NatsProcessSpecFactory"/> class.</summary>
    /// <param name="settings">The node settings.</param>
    /// <param name="paths">The node paths.</param>
    /// <param name="freeBytes">Returns the free bytes of the disk holding a folder; the real disk when <see langword="null"/>.</param>
    /// <param name="certificates">The certificates of the node, for a member of a cluster.</param>
    /// <param name="cluster">The cluster settings: with <c>Cluster:Enabled</c> and no routes, this node founds the cluster.</param>
    public NatsProcessSpecFactory(
        NodeSettings settings, NodePaths paths, Func<string, long>? freeBytes = null, ISiteCertificateService? certificates = null, ClusterSettings? cluster = null)
    {
        _cluster = cluster is { Enabled: true };
        _certificates = certificates;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _freeBytes = freeBytes ?? (folder => new DriveInfo(folder).AvailableFreeSpace);
    }

    /// <summary>Gets the oldest supported server version (ADR-001: atomic batches, expected-sequence subject header).</summary>
    public static Version MinimumVersion { get; } = new(2, 12, 0);

    /// <summary>Gets the path of the server binary: <c>&lt;Paths:Binaries&gt;/nats-server(.exe)</c>.</summary>
    public string ExecutablePath => Path.Combine(_paths.Binaries, OperatingSystem.IsWindows() ? "nats-server.exe" : "nats-server");

    /// <summary>Gets the folder of the server's files: <c>Nats:StorePath</c>, default <c>&lt;Data&gt;/nats</c>.</summary>
    public string StorePath => string.IsNullOrWhiteSpace(_settings.Nats.StorePath) ? Path.Combine(_paths.Data, "nats") : _settings.Nats.StorePath;

    /// <summary>Gets the path of the generated configuration file.</summary>
    public string ConfigPath => Path.Combine(StorePath, "nats.conf");

    /// <summary>Gets the path of the token file.</summary>
    public string TokenPath => Path.Combine(StorePath, "token");

    /// <summary>Gets the path of the password of the system user, which only this node uses: it asks the server to read its configuration again.</summary>
    public string SystemTokenPath => Path.Combine(StorePath, "system-token");

    /// <summary>Gets the path of the list of the known nodes (CLU §4.2): with it, the server lets in only these.</summary>
    public string PeersPath => Path.Combine(StorePath, "peers.json");

    /// <summary>
    /// Gets the path of the note that this node's server has no part of the event log yet (CLU §4.5). <c>wpctl cluster join</c> writes it; it goes once, when
    /// there are three servers. On the disk, and without it a server has its part: no count of today can make a server start without what it has.
    /// </summary>
    public string WithoutLogPath => Path.Combine(StorePath, "without-log");

    /// <summary>Gets a value indicating whether this node's server has a part of the event log. One without it only passes on what the services ask the others.</summary>
    public bool HoldsLog => !ChecksPeers || !File.Exists(WithoutLogPath) || Directory.Exists(JetStreamPath);

    /// <summary>Gets the name of the server in the cluster.</summary>
    public string ServerName => string.IsNullOrEmpty(_settings.Nats.ServerName) ? _settings.Node.Id.ToString() : _settings.Nats.ServerName;

    /// <summary>Gets a value indicating whether the bundled server is a member of a cluster that checks the keys of the nodes.</summary>
    public bool ChecksPeers => _settings.Nats.Mode == NatsMode.Bundled && _certificates is not null && File.Exists(PeersPath);

    /// <summary>Gets a value indicating whether this node is the first of a cluster: its event log becomes the one of the cluster (CLU §4.3).</summary>
    public bool FoundsCluster => _cluster && _settings.Nats is { Mode: NatsMode.Bundled, Routes.Count: 0 } && _certificates is not null;

    /// <summary>Gets the folder of the event log itself.</summary>
    internal string JetStreamPath => Path.Combine(StorePath, "store");

    /// <summary>The free bytes of the disk of the event log.</summary>
    /// <returns>The bytes.</returns>
    internal long FreeBytes() => _freeBytes(StorePath);

    /// <summary>Parses the output of <c>nats-server --version</c> (<c>nats-server: v2.15.2</c>).</summary>
    /// <param name="output">The output.</param>
    /// <returns>The version, or <see langword="null"/> when the output has none.</returns>
    public static Version? ParseVersion(string? output)
    {
        var match = VersionPattern().Match(output ?? string.Empty);
        return match.Success
            ? new Version(
                int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>Checks a <c>--version</c> output against <see cref="MinimumVersion"/>.</summary>
    /// <param name="output">The output of <c>nats-server --version</c>.</param>
    /// <returns>The version.</returns>
    /// <exception cref="SupervisorException">The version is missing or too old (<c>host.nats.version_unsupported</c>).</exception>
    public static Version EnsureSupported(string? output)
    {
        var version = ParseVersion(output);
        if (version is null || version < MinimumVersion)
        {
            var found = version?.ToString() ?? "unknown";
            throw new SupervisorException(
                HostErrors.NatsVersionUnsupported(found, MinimumVersion.ToString()),
                $"nats-server {found} is not supported: version {MinimumVersion} or later is required.");
        }

        return version;
    }

    /// <summary>Runs <c>nats-server --version</c> and checks the version.</summary>
    /// <param name="timeProvider">The time provider of the 10 s limit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The version of the binary.</returns>
    /// <exception cref="SupervisorException">The binary is missing, or its version is unknown or too old.</exception>
    public async Task<Version> ReadVersionAsync(TimeProvider timeProvider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!File.Exists(ExecutablePath))
        {
            throw new SupervisorException(
                HostErrors.ExecutableMissing(ProcessName, ExecutablePath), $"Bundled NATS server not found: {ExecutablePath}");
        }

        using var timeout = new CancellationTokenSource(_versionTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ExecutablePath,
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        string output;
        try
        {
            process.Start();

            // Both streams are read to the end, so the process cannot block on a full pipe.
            var stdout = process.StandardOutput.ReadToEndAsync(linked.Token);
            var stderr = process.StandardError.ReadToEndAsync(linked.Token);
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            TryKill(process);
            output = string.Empty;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        return EnsureSupported(output);
    }

    /// <summary>Returns the token of the bundled server, creating the owner-only token file at the first start.</summary>
    /// <returns>The token: 32 random bytes, base64url.</returns>
    public string EnsureToken() => EnsureToken(TokenPath);

    /// <summary>
    /// The token of this run. The secrets module takes the file over soon after the server has started (SEC §9), and a new one would shut the services out
    /// at the next change of the configuration.
    /// </summary>
    private string Token()
    {
        lock (_tokenGate)
        {
            return _token ??= EnsureToken();
        }
    }

    private string EnsureToken(string path)
    {
        EnsureStoreDirectory();
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (TokenPattern().IsMatch(existing))
            {
                return existing;
            }
        }

        // 43 characters of [A-Za-z0-9_-]: safe inside a quoted configuration string.
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        WriteOwnerOnly(path, token);
        return token;
    }

    /// <summary>Reads the known nodes.</summary>
    /// <returns>The nodes; empty without a list.</returns>
    public IReadOnlyList<ClusterPeer> ReadPeers() => File.Exists(PeersPath)
        ? JsonSerializer.Deserialize<List<ClusterPeer>>(File.ReadAllBytes(PeersPath), JsonSerializerOptions.Web) ?? []
        : [];

    /// <summary>Writes the known nodes and the configuration that lets them in.</summary>
    /// <param name="peers">The nodes.</param>
    /// <returns>Whether the server has something to read again: the configuration, or the certificate, which was renewed.</returns>
    public bool WritePeers(IReadOnlyList<ClusterPeer> peers)
    {
        ArgumentNullException.ThrowIfNull(peers);
        if (peers.Any(p => !KeyPattern().IsMatch(p.Key)))
        {
            throw new ArgumentException("A key is the SHA-256 of a public key in hex.", nameof(peers));
        }

        lock (_peersGate)
        {
            EnsureStoreDirectory();
            WriteOwnerOnly(PeersPath, JsonSerializer.Serialize(peers, JsonSerializerOptions.Web));
            var certificate = File.Exists(RouteCertificatePath) ? File.ReadAllText(RouteCertificatePath) : null;
            var config = BuildConfig(Token());
            var renewed = File.Exists(RouteCertificatePath) && File.ReadAllText(RouteCertificatePath) != certificate;
            if (File.Exists(ConfigPath) && File.ReadAllText(ConfigPath) == config)
            {
                return renewed;
            }

            WriteOwnerOnly(ConfigPath, config);
            return true;
        }
    }

    /// <summary>From now on this node's server has its part of the event log, also at every later start; the running server has to be restarted.</summary>
    internal void TakeLog()
    {
        lock (_peersGate)
        {
            File.Delete(WithoutLogPath);
            WriteOwnerOnly(ConfigPath, BuildConfig(Token()));
        }
    }

    /// <summary>The configuration and the list of the known nodes as they are, for <see cref="RestoreConfiguration"/>.</summary>
    /// <returns>The files' content.</returns>
    internal (string? Config, string? Peers) ReadConfiguration() =>
        (File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : null, File.Exists(PeersPath) ? File.ReadAllText(PeersPath) : null);

    /// <summary>Puts back what a server refused to replace.</summary>
    /// <param name="before">The content of before.</param>
    internal void RestoreConfiguration((string? Config, string? Peers) before)
    {
        lock (_peersGate)
        {
            if (before.Config is not null)
            {
                WriteOwnerOnly(ConfigPath, before.Config);
            }

            if (before.Peers is not null)
            {
                WriteOwnerOnly(PeersPath, before.Peers);
            }
        }
    }

    /// <summary>The own key as the other nodes know it.</summary>
    /// <returns>The SHA-256 of the public key of the node certificate, lower-case hex.</returns>
    public string OwnKey()
    {
        using var certificate = X509Certificate2.CreateFromPem(_certificates!.GetNodeLink().Certificate);
        return Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>Where the system user connects.</summary>
    /// <returns>The endpoint.</returns>
    public NatsEndpoint SystemEndpoint() => new(Url(_settings.Nats.Port), EnsureToken(SystemTokenPath), SystemUser);

    /// <summary>The file storage limit of the last configuration built, or null when none was.</summary>
    public long? MaxFileStoreBytes { get; private set; }

    /// <summary>Builds the content of <c>nats.conf</c>.</summary>
    /// <param name="token">The authentication token.</param>
    /// <returns>The configuration text.</returns>
    public string BuildConfig(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        var free = Directory.Exists(StorePath) ? _freeBytes(StorePath) : 0;

        // Once per start: a list of nodes that changes must not change the size of the store with it.
        var maxFileStore = MaxFileStoreBytes ?? Math.Max(free / 5, MinFileStoreBytes);
        MaxFileStoreBytes = maxFileStore;
        var member = ChecksPeers;

        // The first node of a cluster knows no other server; without a route the server would start as a single one and not find its streams.
        var routes = _settings.Nats.Routes.Count > 0 || !member ? _settings.Nats.Routes : [LocalRoute(_settings.Nats.ClusterPort)];
        return Build(token, new NatsServerPlan(ServerName, _settings.Nats.Port, HoldsLog ? JetStreamPath : null, maxFileStore)
        {
            ClusterListen = routes.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"0.0.0.0:{_settings.Nats.ClusterPort}") : null,
            Routes = routes,
            Keys = member ? [.. ReadPeers().Select(p => p.Key)] : null,
            HasSystemUser = true,
        });
    }

    /// <summary>The route to a server on this machine.</summary>
    /// <param name="port">Its port for routes.</param>
    /// <returns>The route.</returns>
    internal static string LocalRoute(int port) => string.Create(CultureInfo.InvariantCulture, $"nats-route://127.0.0.1:{port}");

    /// <summary>The configuration of a server of this node.</summary>
    /// <param name="token">The password of the services.</param>
    /// <param name="plan">The server.</param>
    /// <returns>The configuration text.</returns>
    internal string Build(string token, NatsServerPlan plan)
    {
        var config = new StringBuilder();
        config.Append("# Generated by Watchpoint at every start; changes are overwritten.\n");
        config.Append(CultureInfo.InvariantCulture, $"listen: 127.0.0.1:{plan.Port}\n");
        config.Append(CultureInfo.InvariantCulture, $"server_name: \"{Quote(plan.Name)}\"\n");
        if (plan.Store is { } store)
        {
            config.Append("jetstream {\n");
            config.Append(CultureInfo.InvariantCulture, $"  store_dir: \"{Quote(store)}\"\n");
            config.Append("  max_memory_store: 256MB\n");
            config.Append(CultureInfo.InvariantCulture, $"  max_file_store: {plan.MaxFileStore}\n");
            config.Append("}\n");
        }

        // Users, not a token: a token and the system user of a cluster member do not go together, and clients must not depend on which one it is.
        config.Append("authorization {\n");
        config.Append(CultureInfo.InvariantCulture, $"  users: [ {{ user: \"{User}\", password: \"{Quote(token)}\" }} ]\n");
        config.Append("}\n");
        if (plan.Keys is not null || plan.HasSystemUser)
        {
            config.Append(CultureInfo.InvariantCulture, $"accounts {{ $SYS {{ users: [ {{ user: \"{SystemUser}\", password: \"{EnsureToken(SystemTokenPath)}\" }} ] }} }}\n");
        }

        config.Append("max_payload: 4MB\n");
        if (plan.ClusterListen is { } listen)
        {
            // A cluster member (CLU §4): JetStream is replicated over the routes; the cluster is named after the site.
            var routes = string.Join(", ", plan.Routes.Select(r => "\"" + Quote(r) + "\""));
            config.Append("cluster {\n");
            config.Append(CultureInfo.InvariantCulture, $"  name: \"{_settings.Site.Id}\"\n");
            config.Append(CultureInfo.InvariantCulture, $"  listen: \"{listen}\"\n");
            config.Append(CultureInfo.InvariantCulture, $"  routes: [{routes}]\n");

            // The services use only the server of their node. Told of the others, they went there while it restarts, with a password that is not theirs, and gave up.
            config.Append("  no_advertise: true\n");
            if (plan.Keys is { } keys)
            {
                AppendRouteTls(config, keys);
            }

            config.Append("}\n");
        }

        return config.ToString();
    }

    /// <summary>A server that runs for a moment beside or instead of the real one (CLU §4.3); not restarted when it ends.</summary>
    /// <param name="process">The name of the process.</param>
    /// <param name="plan">The server.</param>
    /// <returns>The process.</returns>
    internal ProcessSpec CreateTemporary(string process, NatsServerPlan plan)
    {
        var token = Token();
        var path = Path.Combine(StorePath, process + ".conf");
        lock (_peersGate)
        {
            WriteOwnerOnly(path, Build(token, plan));
        }

        return new ProcessSpec
        {
            Name = process,
            Executable = Path.GetFullPath(ExecutablePath),
            Arguments = ["-c", path],
            WorkingDirectory = StorePath,

            // A large log is read at the start; a port -1 is chosen by the server and nobody needs it.
            Readiness = plan.Port > 0 ? new ReadinessProbe.Tcp("127.0.0.1", plan.Port, TimeSpan.FromMinutes(10)) : ReadinessProbe.None,
            Restart = RestartPolicy.Default with { MaxRestartsInWindow = 0 },
            LogCategory = LogCategory,
            StandardErrorLevel = LogLevel.Debug,
        };
    }

    /// <summary>Where the services (or the system user) reach a temporary server.</summary>
    internal NatsEndpoint TemporaryEndpoint(int port, bool system = false) => system
        ? new NatsEndpoint(Url(port), EnsureToken(SystemTokenPath), SystemUser)
        : new NatsEndpoint(Url(port), Token(), User);

    /// <summary>Writes <c>nats.conf</c> (owner-only: it holds the token) and returns the process to supervise.</summary>
    /// <returns>The process specification of the bundled server.</returns>
    public ProcessSpec Create()
    {
        var token = Token();
        WriteOwnerOnly(ConfigPath, BuildConfig(token));
        return new ProcessSpec
        {
            Name = ProcessName,
            Executable = Path.GetFullPath(ExecutablePath),
            Arguments = ["-c", ConfigPath],
            WorkingDirectory = StorePath,
            Readiness = new ReadinessProbe.Tcp("127.0.0.1", _settings.Nats.Port, TimeSpan.FromSeconds(30)),
            LogCategory = LogCategory,

            // nats-server writes its whole log to stderr.
            StandardErrorLevel = LogLevel.Information,
        };
    }

    /// <summary>Returns where clients connect: the bundled server, or the External server from the settings.</summary>
    /// <returns>The endpoint.</returns>
    public NatsEndpoint Endpoint() => _settings.Nats.Mode == NatsMode.Bundled
        ? new NatsEndpoint(Url(_settings.Nats.Port), Token(), User)
        : new NatsEndpoint(_settings.Nats.Url, string.IsNullOrEmpty(_settings.Nats.Token) ? null : _settings.Nats.Token);

    /// <summary>
    /// Both sides of a route show a certificate of the site CA, and its key must be one of the known nodes: the CA also signs the certificates of remote
    /// integration hosts, and one of these opened a route without the list (measured, nats-server 2.15.2).
    /// </summary>
    private void AppendRouteTls(StringBuilder config, IReadOnlyList<string> known)
    {
        var link = _certificates!.GetNodeLink();
        var files = new (string Name, string Path, string Content)[]
        {
            ("cert_file", RouteCertificatePath, link.Certificate),
            ("key_file", Path.Combine(StorePath, "route.key"), link.Key),
            ("ca_file", Path.Combine(StorePath, "route-ca.crt"), link.Ca),
        };
        config.Append("  tls {\n");
        foreach (var (name, path, content) in files)
        {
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                WriteOwnerOnly(path, content);
            }

            config.Append(CultureInfo.InvariantCulture, $"    {name}: \"{Quote(path)}\"\n");
        }

        var keys = string.Join(", ", known.Select(k => "\"" + k + "\"").Order(StringComparer.Ordinal));
        config.Append("    verify: true\n");
        config.Append("    timeout: 5\n");
        config.Append(CultureInfo.InvariantCulture, $"    pinned_certs: [{keys}]\n");
        config.Append("  }\n");
    }

    private string RouteCertificatePath => Path.Combine(StorePath, "route.crt");

    private static string Url(int port) => string.Create(CultureInfo.InvariantCulture, $"nats://127.0.0.1:{port}");

    [GeneratedRegex("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"v(\d+)\.(\d+)\.(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    /// <summary>Forward slashes (accepted by nats-server on Windows) and escaped quotes: a backslash starts an escape in a quoted string.</summary>
    private static string Quote(string value) => value.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal);

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Not started or already gone.
        }
    }

    /// <summary>Writes a file that only the service account can read; replaced atomically. Windows: the ACL of the data folder applies.</summary>
    internal static void WriteOwnerOnly(string path, string content)
    {
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(temp);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    internal void EnsureStoreDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(StorePath);
        }
        else
        {
            Directory.CreateDirectory(StorePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}

/// <summary>What a server of this node is started with.</summary>
/// <param name="Name">The server name.</param>
/// <param name="Port">The port of the clients, on loopback; -1 lets the server choose.</param>
/// <param name="Store">The folder of JetStream; <see langword="null"/> without JetStream.</param>
/// <param name="MaxFileStore">The most JetStream reserves.</param>
internal sealed record NatsServerPlan(string Name, int Port, string? Store, long MaxFileStore)
{
    /// <summary>Gets the address for routes; <see langword="null"/>: a server on its own.</summary>
    public string? ClusterListen { get; init; }

    /// <summary>Gets the routes.</summary>
    public IReadOnlyList<string> Routes { get; init; } = [];

    /// <summary>Gets the keys of the servers it lets in; <see langword="null"/> without TLS.</summary>
    public IReadOnlyList<string>? Keys { get; init; }

    /// <summary>Gets a value indicating whether the node asks the server how it is, also without TLS (<see cref="EventLogDisk"/>).</summary>
    public bool HasSystemUser { get; init; }
}
