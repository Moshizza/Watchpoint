namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>The state of an isolated host (IHO §6.2).</summary>
public enum HostState
{
    /// <summary>Not running: never started, stopped when idle, or stopped with the node.</summary>
    Stopped,

    /// <summary>Started; its session is not open yet.</summary>
    Starting,

    /// <summary>Its session is open.</summary>
    Ready,

    /// <summary>It failed; a restart is scheduled after a delay.</summary>
    Backoff,

    /// <summary>Crash loop: it failed too often and waits for its cooldown (or a restart by hand).</summary>
    Faulted,

    /// <summary>Being stopped (idle, node stopping).</summary>
    Stopping,
}

/// <summary>An entry of a host's event timeline (IHO §6.2; stored and shown by the host registry, T4.01c).</summary>
/// <param name="At">When it happened.</param>
/// <param name="Kind">
/// What happened: <c>starting</c>, <c>ready</c>, <c>exited</c>, <c>readyTimeout</c>, <c>hung</c>, <c>restartScheduled</c>, <c>crashLoop</c>,
/// <c>idleStop</c>, <c>stopped</c>, <c>limiter</c>.
/// </param>
/// <param name="Detail">A short text for administrators (never secret values).</param>
public sealed record HostTimelineEvent(DateTimeOffset At, string Kind, string Detail)
{
    /// <summary>Gets the exit code of an <c>exited</c> event.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Gets the last lines the host wrote on stderr (at most 200) of an <c>exited</c> event.</summary>
    public IReadOnlyList<string> StderrTail { get; init; } = [];
}

/// <summary>Observes the isolated hosts of the node (the registry, T4.01c; the system event <c>integrations.hostCrashLoop</c>).</summary>
public interface IHostObserver
{
    /// <summary>Called for every timeline event of a host, in order. Must not block.</summary>
    /// <param name="hostId">The host.</param>
    /// <param name="groupKey">Its group key (IHO §6.1).</param>
    /// <param name="state">Its state after the event.</param>
    /// <param name="timelineEvent">The event.</param>
    void OnHostEvent(string hostId, string groupKey, HostState state, HostTimelineEvent timelineEvent);
}

/// <summary>
/// A connector instance that runs in a host (the proxy of <see cref="IIsolatedHosts"/>): tells the runtime when its host cannot run it.
/// Until then the instance reports its status as any connector; after a host restart it initializes itself again in the new host.
/// </summary>
public interface IHostedInstance
{
    /// <summary>Raised when the host cannot run the instance for a while (crash loop: <c>irt.host.crash_loop</c>). Handlers must not block.</summary>
    event EventHandler<HostFaultedEventArgs>? HostFaulted;
}

/// <summary>Why a host cannot run an instance.</summary>
/// <param name="code">The reason code for the connection state (<c>irt.host.crash_loop</c>).</param>
public sealed class HostFaultedEventArgs(string code) : EventArgs
{
    /// <summary>Gets the reason code for the connection state.</summary>
    public string Code { get; } = code;
}
