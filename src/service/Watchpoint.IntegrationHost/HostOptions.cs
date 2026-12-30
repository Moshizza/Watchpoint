namespace Watchpoint.IntegrationHost;

/// <summary>How the host was started (command line, IHO §3).</summary>
internal sealed record HostOptions
{
    /// <summary>The protocol versions this host speaks.</summary>
    public const uint MinProtocol = 1;

    /// <summary>The newest protocol version this host speaks.</summary>
    public const uint MaxProtocol = 1;

    /// <summary>Environment variable holding the one-time session token of an isolated host (never on the command line).</summary>
    public const string TokenVariable = "WATCHPOINT_HOST_TOKEN";

    public required string HostId { get; init; }

    /// <summary>Unix domain socket path (Linux, macOS) or pipe name (Windows) of the node's host link.</summary>
    public required string Endpoint { get; init; }

    public string SessionToken { get; init; } = string.Empty;

    /// <summary>Gets whether this is a remote host (T4.02): it says so in Hello and never gives up reconnecting.</summary>
    public bool Remote { get; init; }

    /// <summary>
    /// Gets whether this process is certainly started again when it ends (T4.01g): a remote host installed as a service
    /// (<see cref="Remote.ServiceRestart"/>). Only then may it end itself for an instance that does not end.
    /// </summary>
    public bool RestartedByService { get; init; }

    /// <summary>How long an instance the node asks to end has to end (less than the node's request timeout).</summary>
    public TimeSpan EndBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a host restarting for a stuck instance may take before it is ended anyway.</summary>
    public TimeSpan RestartDeadline { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a host whose link dropped tries to resume its session before it exits (2 min, IHO §5.4).</summary>
    public TimeSpan ResumeWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The pause between two attempts to reconnect.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Items per observation batch until the node's Welcome says otherwise.</summary>
    public int MaxBatchItems { get; init; } = 500;

    /// <summary>Reports waiting for the node from which on only the newest value of a property waits (isolated hosts, IHO §5.3).</summary>
    public int MaxBufferedObservations { get; init; } = 100_000;

    /// <summary>
    /// About how much memory the waiting reports may take before some are dropped (isolated hosts, IHO §5.3): a third of what the
    /// process may use, at most 512 MB.
    /// </summary>
    public long MaxBufferedBytes { get; init; } = Math.Min(512L * 1024 * 1024, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 3);

    /// <summary>Log events per second per connector instance.</summary>
    public int LogEventsPerSecond { get; init; } = 200;

    /// <summary>Parses <c>--isolated --host-id &lt;id&gt; --endpoint &lt;path&gt;</c>.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="environment">Reads an environment variable.</param>
    /// <returns>The options, or <see langword="null"/> with the reason.</returns>
    public static (HostOptions? Options, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        string? hostId = null, endpoint = null;
        var isolated = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--isolated":
                    isolated = true;
                    break;
                case "--host-id" when i + 1 < args.Count:
                    hostId = args[++i];
                    break;
                case "--endpoint" when i + 1 < args.Count:
                    endpoint = args[++i];
                    break;
                default:
                    return (null, $"Unknown argument '{args[i]}'.");
            }
        }

        if (!isolated)
        {
            return (null, "Only --isolated is supported (remote hosts: T4.02).");
        }

        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(endpoint))
        {
            return (null, "--host-id and --endpoint are required.");
        }

        return (new HostOptions { HostId = hostId, Endpoint = endpoint, SessionToken = environment(TokenVariable) ?? string.Empty }, null);
    }
}
