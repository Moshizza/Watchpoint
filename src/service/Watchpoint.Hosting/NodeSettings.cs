using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Hosting;

/// <summary>
/// Node environment mode.
/// </summary>
public enum NodeEnvironment
{
    /// <summary>Production environment.</summary>
    Production,

    /// <summary>Development environment.</summary>
    Development,
}

/// <summary>
/// Mode of NATS messaging engine.
/// </summary>
public enum NatsMode
{
    /// <summary>Bundled NATS server managed by supervisor.</summary>
    Bundled,

    /// <summary>External NATS server.</summary>
    External,
}

/// <summary>
/// Node settings bound to configuration options.
/// </summary>
public sealed class NodeSettings : IValidatableObject
{
    /// <summary>Node section options.</summary>
    public NodeSection Node { get; set; } = new();

    /// <summary>Site section options.</summary>
    public SiteSection Site { get; set; } = new();

    /// <summary>Path options.</summary>
    public PathsSection Paths { get; set; } = new();

    /// <summary>HTTP endpoint options.</summary>
    public HttpSection Http { get; set; } = new();

    /// <summary>Management endpoint options.</summary>
    public ManagementSection Management { get; set; } = new();

    /// <summary>NATS messaging options.</summary>
    public NatsSection Nats { get; set; } = new();

    /// <summary>Logging options.</summary>
    public LoggingSection Logging { get; set; } = new();

    /// <summary>Telemetry options.</summary>
    public TelemetrySection Telemetry { get; set; } = new();

    /// <summary>Development options.</summary>
    public DevSection Dev { get; set; } = new();

    /// <summary>Shutdown options.</summary>
    public ShutdownSection Shutdown { get; set; } = new();

    /// <summary>
    /// Binds node settings from configuration (spec HST §4). A list that the configuration sets replaces its default:
    /// the configuration binder appends array items to a list's initial value, so without this step
    /// <c>Http:Urls = ["http://127.0.0.1:5000"]</c> would also keep listening on <c>https://0.0.0.0:8443</c>.
    /// </summary>
    /// <param name="configuration">The configuration root.</param>
    /// <returns>The bound settings.</returns>
    public static NodeSettings Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var settings = new NodeSettings();
        if (IsSet(configuration, "Node:Roles"))
        {
            settings.Node.Roles = [];
        }

        if (IsSet(configuration, "Http:Urls"))
        {
            settings.Http.Urls = [];
        }

        if (IsSet(configuration, "Management:Urls"))
        {
            settings.Management.Urls = [];
        }

        configuration.Bind(settings);
        return settings;

        static bool IsSet(IConfiguration configuration, string key) => configuration.GetSection(key).GetChildren().Any();
    }

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var results = new List<ValidationResult>();

        // Node
        if (Node.Id != Guid.Empty && !IsValidV7(Node.Id))
        {
            results.Add(new ValidationResult("Node:Id must be a valid UUIDv7.", [nameof(Node), nameof(Node.Id)]));
        }

        // Site
        if (Site.Id != Guid.Empty && !IsValidV7(Site.Id))
        {
            results.Add(new ValidationResult("Site:Id must be a valid UUIDv7.", [nameof(Site), nameof(Site.Id)]));
        }

        var nameErrors = NameRules.Validate(Node.Name, "/node/name");
        if (nameErrors.Count > 0)
        {
            foreach (var err in nameErrors)
            {
                results.Add(new ValidationResult($"Node:Name is invalid: {err.Code.Value}", [nameof(Node), nameof(Node.Name)]));
            }
        }

        var allowedRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "front", "integration", "pipeline", "history", "media"
        };
        foreach (var role in Node.Roles)
        {
            if (!allowedRoles.Contains(role))
            {
                results.Add(new ValidationResult($"Node:Roles contains unknown role '{role}'.", [nameof(Node), nameof(Node.Roles)]));
            }
        }

        // Http
        if (Http.Urls.Count == 0)
        {
            results.Add(new ValidationResult("Http:Urls must contain at least one URL.", [nameof(Http), nameof(Http.Urls)]));
        }
        else
        {
            foreach (var url in Http.Urls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    results.Add(new ValidationResult($"Http:Urls contains invalid URL '{url}'.", [nameof(Http), nameof(Http.Urls)]));
                }
            }
        }

        if (!string.IsNullOrEmpty(Http.Certificate.Path) && !File.Exists(Http.Certificate.Path))
        {
            results.Add(new ValidationResult($"Http:Certificate:Path file does not exist: '{Http.Certificate.Path}'.", [nameof(Http), nameof(Http.Certificate)]));
        }

        if (Http.DesktopSignIn.Port is < 0 or > 65535)
        {
            results.Add(new ValidationResult("Http:DesktopSignIn:Port must be 0 (off) or a port number.", [nameof(Http), nameof(Http.DesktopSignIn)]));
        }
        else if (Http.DesktopSignIn.Port > 0 && Http.Urls.Any(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Port == Http.DesktopSignIn.Port))
        {
            results.Add(new ValidationResult("Http:DesktopSignIn:Port must not be a port of Http:Urls.", [nameof(Http), nameof(Http.DesktopSignIn)]));
        }

        // Management
        if (Management.Urls.Count == 0)
        {
            results.Add(new ValidationResult("Management:Urls must contain at least one URL.", [nameof(Management), nameof(Management.Urls)]));
        }
        else
        {
            foreach (var url in Management.Urls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    results.Add(new ValidationResult($"Management:Urls contains invalid URL '{url}'.", [nameof(Management), nameof(Management.Urls)]));
                }
            }
        }

        // Nats
        if (Nats.Port < 1 || Nats.Port > 65535)
        {
            results.Add(new ValidationResult($"Nats:Port must be between 1 and 65535, got {Nats.Port}.", [nameof(Nats), nameof(Nats.Port)]));
        }

        if (Nats.DiskMarginMb is < 0 or > 10240)
        {
            results.Add(new ValidationResult($"Nats:DiskMarginMb must be between 0 and 10240, got {Nats.DiskMarginMb}.", [nameof(Nats), nameof(Nats.DiskMarginMb)]));
        }

        if (Nats.ClusterPort < 1 || Nats.ClusterPort > 65535 || Nats.ClusterPort == Nats.Port)
        {
            results.Add(new ValidationResult(
                $"Nats:ClusterPort must be between 1 and 65535 and differ from Nats:Port, got {Nats.ClusterPort}.", [nameof(Nats), nameof(Nats.ClusterPort)]));
        }

        foreach (var route in Nats.Routes)
        {
            if (!Uri.TryCreate(route, UriKind.Absolute, out var routeUri) || routeUri.Scheme != "nats-route" || routeUri.Port <= 0
                || route.Contains('"', StringComparison.Ordinal))
            {
                results.Add(new ValidationResult($"Nats:Routes contains invalid route '{route}' (expected nats-route://host:port).", [nameof(Nats), nameof(Nats.Routes)]));
            }
        }

        if (Nats.ServerName is { } serverName && (serverName.Length == 0 || serverName.Any(c => char.IsWhiteSpace(c) || c == '"')))
        {
            results.Add(new ValidationResult("Nats:ServerName must not be empty or contain spaces or quotes.", [nameof(Nats), nameof(Nats.ServerName)]));
        }

        if (!string.IsNullOrEmpty(Nats.Url) && !Uri.TryCreate(Nats.Url, UriKind.Absolute, out _))
        {
            results.Add(new ValidationResult($"Nats:Url contains invalid URL '{Nats.Url}'.", [nameof(Nats), nameof(Nats.Url)]));
        }

        // The token of the development stack (deploy/dev) is public: never accepted in Production.
        if (Node.Environment != NodeEnvironment.Development && string.Equals(Nats.Token, NatsSection.DevelopmentToken, StringComparison.Ordinal))
        {
            results.Add(new ValidationResult("Nats:Token is the development token; it is only allowed when Node:Environment = Development.", [nameof(Nats), nameof(Nats.Token)]));
        }

        // Logging
        if (Logging.RetainedFileCount < 1 || Logging.RetainedFileCount > 365)
        {
            results.Add(new ValidationResult($"Logging:RetainedFileCount must be between 1 and 365, got {Logging.RetainedFileCount}.", [nameof(Logging), nameof(Logging.RetainedFileCount)]));
        }

        // Telemetry
        if (!string.IsNullOrEmpty(Telemetry.Otlp.Endpoint) && !Uri.TryCreate(Telemetry.Otlp.Endpoint, UriKind.Absolute, out _))
        {
            results.Add(new ValidationResult($"Telemetry:Otlp:Endpoint contains invalid URL '{Telemetry.Otlp.Endpoint}'.", [nameof(Telemetry), nameof(Telemetry.Otlp)]));
        }

        // Half of it is for what is under way outside, which takes up to 7 s (spec HST §5.3).
        if (Shutdown.TimeoutDuration < TimeSpan.FromSeconds(20) || Shutdown.TimeoutDuration > TimeSpan.FromMinutes(5))
        {
            results.Add(new ValidationResult($"Shutdown:Timeout must be between PT20S and PT5M, got {Shutdown.Timeout}.", [nameof(Shutdown), nameof(Shutdown.Timeout)]));
        }

        return results;
    }

    /// <summary>Checks whether a Guid is a valid UUIDv7.</summary>
    public static bool IsValidV7(Guid value)
    {
        if (value == Guid.Empty)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        // version 7: 4 most significant bits of byte 6 are 0111 (0x70)
        var version = bytes[6] >> 4;
        // variant 1 (RFC 4122/9562): 2 most significant bits of byte 8 are 10 (0x80)
        var variant = bytes[8] >> 6;
        return version == 7 && variant == 2;
    }
}

/// <summary>Node section.</summary>
public sealed class NodeSection
{
    /// <summary>Node ID (v7 UUID).</summary>
    public Guid Id { get; set; }

    /// <summary>Node display name.</summary>
    public string Name { get; set; } = System.Environment.MachineName;

    /// <summary>Node roles in cluster.</summary>
    public List<string> Roles { get; set; } = ["front", "integration", "pipeline", "history", "media"];

    /// <summary>Environment mode.</summary>
    public NodeEnvironment Environment { get; set; } = NodeEnvironment.Production;
}

/// <summary>
/// Site section (spec HST §4). The site id names the installation as a whole: it is shared by every node of a cluster
/// and forms the issuer of access tokens (IDN §6.2, <c>urn:watchpoint:site:&lt;siteId&gt;</c>).
/// </summary>
public sealed class SiteSection
{
    /// <summary>Site ID (v7 UUID); generated at first start and written back to <c>watchpoint.json</c> when empty.</summary>
    public Guid Id { get; set; }
}

/// <summary>Paths section.</summary>
public sealed class PathsSection
{
    /// <summary>Data directory.</summary>
    public string? Data { get; set; }

    /// <summary>Logs directory.</summary>
    public string? Logs { get; set; }

    /// <summary>Packages directory.</summary>
    public string? Packages { get; set; }

    /// <summary>File store directory (spec FIL §5); <c>files</c> in the data folder by default.</summary>
    public string? Files { get; set; }

    /// <summary>Binaries directory.</summary>
    public string? Binaries { get; set; }
}

/// <summary>Certificate settings.</summary>
public sealed class CertificateSection
{
    /// <summary>Path to certificate file.</summary>
    public string? Path { get; set; }

    /// <summary>Password or secret reference.</summary>
    public string? Password { get; set; }
}

/// <summary>HTTP settings.</summary>
public sealed class HttpSection
{
    /// <summary>Listening URLs.</summary>
    public List<string> Urls { get; set; } = ["https://0.0.0.0:8443"];

    /// <summary>Certificate options.</summary>
    public CertificateSection Certificate { get; set; } = new();

    /// <summary>The desktop certificate sign-in listener (spec HST §4.1, DSK §11.1).</summary>
    public DesktopSignInSection DesktopSignIn { get; set; } = new();

    /// <summary>
    /// The port of the desktop mTLS sign-in listener, or <see langword="null"/> when there is none: <see cref="DesktopSignInSection.Port"/>
    /// is 0, or no <c>https</c> URL is configured.
    /// </summary>
    /// <returns>The port.</returns>
    public int? EffectiveDesktopSignInPort() =>
        DesktopSignIn.Port > 0 && DesktopSignInHosts().Count > 0 ? DesktopSignIn.Port : null;

    /// <summary>The hosts the desktop sign-in listener binds: those of the <c>https</c> entries of <see cref="Urls"/>, without duplicates.</summary>
    /// <returns>The hosts.</returns>
    public IReadOnlyList<string> DesktopSignInHosts() =>
        [.. Urls.Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri : null)
            .Where(u => u is not null && u.Scheme == Uri.UriSchemeHttps).Select(u => u!.Host).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>Desktop certificate sign-in listener settings.</summary>
public sealed class DesktopSignInSection
{
    /// <summary>Port of the mTLS listener; 0 turns it off.</summary>
    public int Port { get; set; } = 8444;
}

/// <summary>Management endpoints settings.</summary>
public sealed class ManagementSection
{
    /// <summary>Management URLs.</summary>
    public List<string> Urls { get; set; } = ["http://127.0.0.1:9464"];
}

/// <summary>NATS settings.</summary>
public sealed class NatsSection
{
    /// <summary>NATS mode.</summary>
    public NatsMode Mode { get; set; } = NatsMode.Bundled;

    /// <summary>NATS URL.</summary>
    public string Url { get; set; } = "nats://127.0.0.1:4222";

    /// <summary>NATS port.</summary>
    public int Port { get; set; } = 4222;

    /// <summary>NATS JetStream store path.</summary>
    public string? StorePath { get; set; }

    /// <summary>Megabytes kept free for the bundled server on a full disk (HST §7.5), at most 5 % of the disk; 0 keeps nothing.</summary>
    public int DiskMarginMb { get; set; } = 512;

    /// <summary>The server name of the bundled server, unique in the cluster; <c>Node:Id</c> when empty (CLU §4).</summary>
    public string? ServerName { get; set; }

    /// <summary>The port of the bundled server's cluster routes (CLU §4); used when <see cref="Routes"/> is not empty.</summary>
    public int ClusterPort { get; set; } = 6222;

    /// <summary>The routes to the other cluster members (<c>nats-route://host:port</c>), written at join; empty = single node.</summary>
    public List<string> Routes { get; set; } = [];

    /// <summary>The token of the development compose stack (<c>deploy/dev</c>); refused outside Development.</summary>
    public const string DevelopmentToken = "devtoken";

    /// <summary>Authentication token of an External NATS server (the bundled server generates its own). Never logged.</summary>
    public string? Token { get; set; }
}

/// <summary>Logging settings.</summary>
public sealed class LoggingSection
{
    /// <summary>Minimum log level.</summary>
    public string MinimumLevel { get; set; } = "Information";

    /// <summary>Category overrides.</summary>
    public Dictionary<string, string> Overrides { get; set; } = new()
    {
        ["Microsoft.AspNetCore"] = "Warning"
    };

    /// <summary>Number of daily retained log files.</summary>
    public int RetainedFileCount { get; set; } = 31;
}

/// <summary>OTLP telemetry section.</summary>
public sealed class OtlpSection
{
    /// <summary>OTLP endpoint URL.</summary>
    public string? Endpoint { get; set; }
}

/// <summary>Telemetry section.</summary>
public sealed class TelemetrySection
{
    /// <summary>OTLP settings.</summary>
    public OtlpSection Otlp { get; set; } = new();
}

/// <summary>Dev settings.</summary>
public sealed class DevSection
{
    /// <summary>Seed file path.</summary>
    public string? SeedFile { get; set; }
}

/// <summary>Shutdown settings.</summary>
public sealed class ShutdownSection
{
    private TimeSpan _timeout = TimeSpan.FromSeconds(30);

    /// <summary>Shutdown timeout duration.</summary>
    public string Timeout
    {
        get => System.Xml.XmlConvert.ToString(_timeout);
        set => _timeout = System.Xml.XmlConvert.ToTimeSpan(value);
    }

    /// <summary>Gets the resolved timeout TimeSpan.</summary>
    public TimeSpan TimeoutDuration => _timeout;
}
