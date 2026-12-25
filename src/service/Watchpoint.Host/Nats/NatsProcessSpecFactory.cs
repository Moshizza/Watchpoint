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
    private readonly Lock _peersGate = new();

    /// <summary>Initializes a new instance of the <see cref="NatsProcessSpecFactory"/> class.</summary>
    /// <param name="settings">The node settings.</param>
    /// <param name="paths">The node paths.</param>
    /// <param name="freeBytes">Returns the free bytes of the disk holding a folder; the real disk when <see langword="null"/>.</param>
    /// <param name="certificates">The certificates of the node, for a member of a cluster.</param>
    public NatsProcessSpecFactory(NodeSettings settings, NodePaths paths, Func<string, long>? freeBytes = null, ISiteCertificateService? certificates = null)
    {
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

    /// <summary>Gets the name of the server in the cluster.</summary>
    public string ServerName => string.IsNullOrEmpty(_settings.Nats.ServerName) ? _settings.Node.Id.ToString() : _settings.Nats.ServerName;

    /// <summary>Gets a value indicating whether the bundled server is a member of a cluster that checks the keys of the nodes.</summary>
    public bool ChecksPeers => _settings.Nats is { Mode: NatsMode.Bundled, Routes.Count: > 0 } && _certificates is not null && File.Exists(PeersPath);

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
            var config = BuildConfig(EnsureToken());
            var renewed = File.Exists(RouteCertificatePath) && File.ReadAllText(RouteCertificatePath) != certificate;
            if (File.Exists(ConfigPath) && File.ReadAllText(ConfigPath) == config)
            {
                return renewed;
            }

            WriteOwnerOnly(ConfigPath, config);
            return true;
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
    public NatsEndpoint SystemEndpoint() => new(Url(), EnsureToken(SystemTokenPath), SystemUser);

    /// <summary>The file storage limit of the last configuration built, or null when none was.</summary>
    public long? MaxFileStoreBytes { get; private set; }

    /// <summary>Builds the content of <c>nats.conf</c>.</summary>
    /// <param name="token">The authentication token.</param>
    /// <returns>The configuration text.</returns>
    public string BuildConfig(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        var store = Path.Combine(StorePath, "store");
        var free = Directory.Exists(StorePath) ? _freeBytes(StorePath) : 0;

        // Once per start: a list of nodes that changes must not change the size of the store with it.
        var maxFileStore = MaxFileStoreBytes ?? Math.Max(free / 5, MinFileStoreBytes);
        MaxFileStoreBytes = maxFileStore;
        var config = new StringBuilder();
        config.Append("# Generated by Watchpoint at every start; changes are overwritten.\n");
        config.Append(CultureInfo.InvariantCulture, $"listen: 127.0.0.1:{_settings.Nats.Port}\n");
        config.Append(CultureInfo.InvariantCulture, $"server_name: \"{Quote(ServerName)}\"\n");
        config.Append("jetstream {\n");
        config.Append(CultureInfo.InvariantCulture, $"  store_dir: \"{Quote(store)}\"\n");
        config.Append("  max_memory_store: 256MB\n");
        config.Append(CultureInfo.InvariantCulture, $"  max_file_store: {maxFileStore}\n");
        config.Append("}\n");
        config.Append("authorization {\n");
        if (ChecksPeers)
        {
            // A token and a system user do not go together. The streams stay where they are: both are the default account.
            config.Append(CultureInfo.InvariantCulture, $"  users: [ {{ user: \"{User}\", password: \"{Quote(token)}\" }} ]\n");
        }
        else
        {
            config.Append(CultureInfo.InvariantCulture, $"  token: \"{Quote(token)}\"\n");
        }

        config.Append("}\n");
        if (ChecksPeers)
        {
            config.Append(CultureInfo.InvariantCulture, $"accounts {{ $SYS {{ users: [ {{ user: \"{SystemUser}\", password: \"{EnsureToken(SystemTokenPath)}\" }} ] }} }}\n");
        }

        config.Append("max_payload: 4MB\n");
        if (_settings.Nats.Routes.Count > 0)
        {
            // A cluster member (CLU §4): JetStream is replicated over the routes; the cluster is named after the site.
            var routes = string.Join(", ", _settings.Nats.Routes.Select(r => "\"" + Quote(r) + "\""));
            config.Append("cluster {\n");
            config.Append(CultureInfo.InvariantCulture, $"  name: \"{_settings.Site.Id}\"\n");
            config.Append(CultureInfo.InvariantCulture, $"  listen: \"0.0.0.0:{_settings.Nats.ClusterPort}\"\n");
            config.Append(CultureInfo.InvariantCulture, $"  routes: [{routes}]\n");
            if (ChecksPeers)
            {
                AppendRouteTls(config);
            }

            config.Append("}\n");
        }

        return config.ToString();
    }

    /// <summary>Writes <c>nats.conf</c> (owner-only: it holds the token) and returns the process to supervise.</summary>
    /// <returns>The process specification of the bundled server.</returns>
    public ProcessSpec Create()
    {
        var token = EnsureToken();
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
        ? new NatsEndpoint(Url(), EnsureToken(), ChecksPeers ? User : null)
        : new NatsEndpoint(_settings.Nats.Url, string.IsNullOrEmpty(_settings.Nats.Token) ? null : _settings.Nats.Token);

    /// <summary>
    /// Both sides of a route show a certificate of the site CA, and its key must be one of the known nodes: the CA also signs the certificates of remote
    /// integration hosts, and one of these opened a route without the list (measured, nats-server 2.15.2).
    /// </summary>
    private void AppendRouteTls(StringBuilder config)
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
            WriteOwnerOnly(path, content);
            config.Append(CultureInfo.InvariantCulture, $"    {name}: \"{Quote(path)}\"\n");
        }

        var keys = string.Join(", ", ReadPeers().Select(p => "\"" + p.Key + "\"").Order(StringComparer.Ordinal));
        config.Append("    verify: true\n");
        config.Append("    timeout: 5\n");
        config.Append(CultureInfo.InvariantCulture, $"    pinned_certs: [{keys}]\n");
        config.Append("  }\n");
    }

    private string RouteCertificatePath => Path.Combine(StorePath, "route.crt");

    private string Url() => string.Create(CultureInfo.InvariantCulture, $"nats://127.0.0.1:{_settings.Nats.Port}");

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
    private static void WriteOwnerOnly(string path, string content)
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

    private void EnsureStoreDirectory()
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
