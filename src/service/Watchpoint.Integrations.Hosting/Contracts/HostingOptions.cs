namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>The <c>Hosts:*</c> settings of isolated hosts (IHO §11).</summary>
public sealed record HostingOptions
{
    /// <summary>Gets the time a started host has to open its session (<c>Hosts:Isolated:ReadyTimeout</c>).</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets the time hosts have to stop their connections when the node stops, before they are killed.</summary>
    public TimeSpan ShutdownGrace { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Gets the host link endpoint: a Unix domain socket path (Linux, macOS) or a pipe name (Windows). Empty: a
    /// per-process name in the temporary folder (<c>wp-hostlink-&lt;pid&gt;-&lt;random&gt;.sock</c>) or <c>watchpoint-hostlink-&lt;pid&gt;-&lt;random&gt;</c>.
    /// </summary>
    public string Endpoint { get; init; } = string.Empty;

    /// <summary>
    /// Gets the host program: <c>Watchpoint.IntegrationHost</c> (apphost) or <c>Watchpoint.IntegrationHost.dll</c> (run with the
    /// current <c>dotnet</c>). Empty: <c>integration-host/</c> under the node's folder, where the build deploys it.
    /// </summary>
    public string HostProgram { get; init; } = string.Empty;

    /// <summary>Gets the items per observation batch (500).</summary>
    public int MaxBatchItems { get; init; } = 500;

    /// <summary>Gets the log events per second per connector instance (200).</summary>
    public int LogEventsPerSecond { get; init; } = 200;
}

/// <summary>Error codes of integration hosts (IHO §12).</summary>
public static class HostingErrors
{
    /// <summary><c>iho.host.unavailable</c>: the host is not running and could not be reached.</summary>
    public const string HostUnavailable = "iho.host.unavailable";

    /// <summary><c>iho.host.start_failed</c>: the host process did not start or did not open its session in time.</summary>
    public const string HostStartFailed = "iho.host.start_failed";

    /// <summary><c>iho.protocol.version_unsupported</c>: the host and the node share no protocol version.</summary>
    public const string ProtocolVersionUnsupported = "iho.protocol.version_unsupported";

    /// <summary><c>iho.session.refused</c>: unknown host or wrong one-time token.</summary>
    public const string SessionRefused = "iho.session.refused";

    /// <summary><c>iho.link.timeout</c>: the host did not reply in time.</summary>
    public const string LinkTimeout = "iho.link.timeout";

    /// <summary><c>iho.link.lost</c>: the link to the host dropped before the reply.</summary>
    public const string LinkLost = "iho.link.lost";

    /// <summary><c>iho.secret.undeclared</c>: a connector asked for a secret field its connection does not declare.</summary>
    public const string SecretUndeclared = "iho.secret.undeclared";
}
