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

    /// <summary>Gets how long a ready host may stay without sending its status before it is killed as hung (<c>Hosts:Isolated:LivenessTimeout</c>).</summary>
    public TimeSpan LivenessTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the interval of the hosts' status messages (10 s; sent in Welcome).</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long a host runs without connector instances before it is stopped (<c>Hosts:Isolated:IdleStopDelay</c>).</summary>
    public TimeSpan IdleStopDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the delays before restarting a host that failed, in order; the last repeats (1, 2, 4, 8, 16, 32, 60 s).</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(32), TimeSpan.FromSeconds(60)];

    /// <summary>Gets the failures within <see cref="CrashLoopWindow"/> that make a crash loop (<c>Hosts:CrashLoop:Count</c>).</summary>
    public int CrashLoopCount { get; init; } = 5;

    /// <summary>Gets the window of <see cref="CrashLoopCount"/> (<c>Hosts:CrashLoop:Window</c>).</summary>
    public TimeSpan CrashLoopWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets how long a host in a crash loop stays faulted before one more try (<c>Hosts:CrashLoop:Cooldown</c>).</summary>
    public TimeSpan CrashLoopCooldown { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets how long the node waits for a host whose link dropped to resume its session before it is restarted (2 min, IHO §5.4).</summary>
    public TimeSpan ResumeWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets how long the node waits for a host's answer to an inbound HTTP call before it answers 504 (30 s, IHO §5.3).</summary>
    public TimeSpan InboundTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the consecutive request timeouts of one connector instance that make its host hung (3).</summary>
    public int HungAfterTimeouts { get; init; } = 3;

    /// <summary>
    /// Gets the 32-bit host program for packages declaring <c>hostArchitecture: x86</c> (Windows only). Empty:
    /// <c>integration-host-x86/Watchpoint.IntegrationHost.exe</c> under the node's folder.
    /// </summary>
    public string HostProgramX86 { get; init; } = string.Empty;

    /// <summary>
    /// Gets the cgroup v2 folder (delegated to the service) under which Linux hosts get their own cgroup. Empty: the service's own
    /// cgroup. When it cannot be used, the managed heap limit is the fallback (event 1955).
    /// </summary>
    public string CgroupRoot { get; init; } = string.Empty;

    /// <summary>Gets the items per observation batch (500).</summary>
    public int MaxBatchItems { get; init; } = 500;

    /// <summary>Gets the log events per second per connector instance (200).</summary>
    public int LogEventsPerSecond { get; init; } = 200;

    /// <summary>Gets how long a remote host pairing code is valid (<c>Hosts:PairingCodeLifetime</c>, 15 min, IHO §8).</summary>
    public TimeSpan PairingCodeLifetime { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets the pair requests allowed per client address and minute (10, IHO §8).</summary>
    public int PairRequestsPerMinute { get; init; } = 10;

    /// <summary>Gets the refused pair requests after which a valid code is burnt (5, IHO §8).</summary>
    public int PairingCodeMaxFailures { get; init; } = 5;

    /// <summary>Gets the validity of remote host certificates (1 year; renewed at 2/3, IHO §8).</summary>
    public TimeSpan RemoteCertificateValidity { get; init; } = TimeSpan.FromDays(365);

    /// <summary>
    /// Gets the host link listeners for remote hosts (<c>Hosts:Remote:Urls</c>, default <c>https://0.0.0.0:7444</c>): HTTP/2, TLS 1.3,
    /// client certificate required. Empty: remote hosts cannot connect.
    /// </summary>
    public IReadOnlyList<string> RemoteUrls { get; init; } = ["https://0.0.0.0:7444"];

    /// <summary>
    /// Gets the addresses given to remote hosts at pairing (<c>Hosts:Remote:PublicAddresses</c>), in the order they try them. Empty:
    /// <c>https://&lt;machine name&gt;:&lt;port&gt;</c> of each <see cref="RemoteUrls"/> entry.
    /// </summary>
    public IReadOnlyList<string> RemotePublicAddresses { get; init; } = [];

    /// <summary>Gets how long a remote host may stay away and still resume its session (<c>Hosts:ResumeWindow</c>, 24 h).</summary>
    public TimeSpan RemoteResumeWindow { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Gets how long a remote host stays unavailable before its connections start on their backup host (<c>Hosts:FailoverDelay</c>, 2 min).</summary>
    public TimeSpan FailoverDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the node waits for a remote host to end an abandoned instance, its restart included, before the successor
    /// starts and the connection says that the old one may still run.
    /// </summary>
    internal TimeSpan EndInstanceWait { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the age beyond which replayed events are flagged <c>replayed</c> (<c>Hosts:ReplayAlarmCutoff</c>, 15 min, IHO §10).</summary>
    public TimeSpan ReplayAlarmCutoff { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Gets the size limit of a remote host's durable observation buffer (<c>Hosts:BufferMaxMb</c>, 512 MiB, IHO §10), sent in <c>Welcome</c>.</summary>
    public long RemoteBufferMaxBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Gets the age beyond which a remote host's buffer drops events (<c>Hosts:BufferMaxAge</c>, 7 days, IHO §10), sent in <c>Welcome</c>.</summary>
    public TimeSpan RemoteBufferMaxAge { get; init; } = TimeSpan.FromDays(7);
}

/// <summary>Error codes of integration hosts (IHO §12).</summary>
public static class HostingErrors
{
    /// <summary><c>iho.host.unavailable</c>: the host is not running and could not be reached.</summary>
    public const string HostUnavailable = "iho.host.unavailable";

    /// <summary><c>iho.host.crash_loop</c>: the host failed too often; it is faulted until its cooldown ends or it is restarted by hand.</summary>
    public const string HostCrashLoop = "iho.host.crash_loop";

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

    /// <summary><c>iho.store.changed</c>: a store write a remote host made while no node was there came after another one.</summary>
    public const string StoreChanged = "iho.store.changed";

    /// <summary>
    /// The <see cref="Exception.Data"/> key under which an exception thrown for a connector fault in an isolated host carries the
    /// type name of the connector's own exception (e.g. <c>InvalidOperationException</c>).
    /// </summary>
    public const string ConnectorExceptionTypeKey = "watchpoint.connectorExceptionType";

    /// <summary>Gets whether a call failed because the connector's host could not be reached, not because of the connector.</summary>
    /// <param name="exception">What the call threw.</param>
    /// <returns><see langword="true"/> for <see cref="HostUnavailable"/> and <see cref="LinkLost"/>.</returns>
    public static bool IsHostUnavailable(Exception exception) =>
        exception is Internal.Protocol.HostLinkException { Code: HostUnavailable or LinkLost };

    /// <summary>The type name to show for a connector exception: the connector's own type when it ran in an isolated host.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The type name.</returns>
    public static string ExceptionTypeOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Data[ConnectorExceptionTypeKey] as string ?? exception.GetType().Name;
    }

    /// <summary>The host is disabled by an administrator.</summary>
    public const string HostDisabled = "iho.host.disabled";

    /// <summary>No host has this id.</summary>
    public const string HostNotFound = "iho.host.not_found";

    /// <summary>The reason of the connections of a disabled host.</summary>
    public const string ConnectionHostDisabled = "irt.host.disabled";

    /// <summary>An inbound HTTP path the instance already registered.</summary>
    public const string InboundPathInUse = "iho.inbound.path_in_use";

    /// <summary>An inbound HTTP route the node cannot serve (bad auth, undeclared secret field, connection stopping).</summary>
    public const string InboundRefused = "iho.inbound.refused";

    /// <summary>A remote host still has connections assigned (primary or backup).</summary>
    public const string HostInUse = "iho.host.in_use";

    /// <summary>A pairing code that is malformed, unknown, used, burnt, or refused for this request.</summary>
    public const string PairingCodeInvalid = "iho.pairing.code_invalid";

    /// <summary>A pairing code past its lifetime.</summary>
    public const string PairingCodeExpired = "iho.pairing.code_expired";

    /// <summary>Too many pair requests from one address.</summary>
    public const string PairingRateLimited = "iho.pairing.rate_limited";

    /// <summary>A package could not be fetched by a remote host.</summary>
    public const string PackageTransferFailed = "iho.package.transfer_failed";

    /// <summary>A package fetched by a remote host failed its local verification.</summary>
    public const string PackageSignatureInvalid = "iho.package.signature_invalid";
}
