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

    /// <summary>A remote host without a session: paired and never connected yet, or its link is down (IHO §8).</summary>
    Unavailable,
}

/// <summary>The CPU share of an isolated host (IHO §6.3).</summary>
public enum CpuWeight
{
    /// <summary>As the node's other processes.</summary>
    Normal,

    /// <summary>Below them (process priority BelowNormal, cgroup <c>cpu.weight</c> 50).</summary>
    Low,
}

/// <summary>Resource limits of an isolated host (IHO §6.3): the manifest's connector limits, else 1024 MB and normal CPU.</summary>
/// <param name="MemoryLimitMb">The memory limit in megabytes.</param>
/// <param name="CpuWeight">The CPU share.</param>
public sealed record HostResourceLimits(int MemoryLimitMb = 1024, CpuWeight CpuWeight = CpuWeight.Normal)
{
    /// <summary>Gets the defaults: 1024 MB, normal CPU.</summary>
    public static HostResourceLimits Default { get; } = new();

    /// <summary>Gets the memory limit in bytes.</summary>
    public long MemoryBytes => MemoryLimitMb * 1024L * 1024L;

    /// <summary>The limits of a manifest's <c>limits</c> (<c>memoryLimitMb</c>, <c>cpuWeight</c>), the defaults for what it leaves out.</summary>
    /// <param name="memoryLimitMb">The manifest's <c>memoryLimitMb</c>.</param>
    /// <param name="cpuWeight">The manifest's <c>cpuWeight</c> (<c>low</c>, <c>normal</c>).</param>
    /// <returns>The limits.</returns>
    public static HostResourceLimits From(int? memoryLimitMb, string? cpuWeight) =>
        new(memoryLimitMb is > 0 and var mb ? mb : Default.MemoryLimitMb, string.Equals(cpuWeight, "low", StringComparison.OrdinalIgnoreCase) ? CpuWeight.Low : CpuWeight.Normal);

    /// <summary>The limits of a host running instances with both limits: the larger memory, low CPU only if both are low.</summary>
    /// <param name="other">The other limits.</param>
    /// <returns>The merged limits.</returns>
    public HostResourceLimits Merge(HostResourceLimits other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(Math.Max(MemoryLimitMb, other.MemoryLimitMb), CpuWeight == CpuWeight.Low && other.CpuWeight == CpuWeight.Low ? CpuWeight.Low : CpuWeight.Normal);
    }
}

/// <summary>An entry of a host's event timeline (IHO §6.2; stored and shown by the host registry, T4.01c).</summary>
/// <param name="At">When it happened.</param>
/// <param name="Kind">
/// What happened: <c>starting</c>, <c>startFailed</c>, <c>ready</c>, <c>exited</c> (detail: why — <c>exited</c>, <c>hung</c>,
/// <c>readyTimeout</c>, <c>linkLost</c>, <c>memoryLimit</c>…), <c>readyTimeout</c>, <c>hung</c>, <c>linkLost</c>, <c>resumed</c>,
/// <c>restartScheduled</c>, <c>crashLoop</c>, <c>idleStop</c>, <c>stopped</c>.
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

    /// <summary>Called when a host sent its status (resources, every 10 s while ready). Must not block.</summary>
    /// <param name="hostId">The host.</param>
    void OnHostStatus(string hostId)
    {
    }
}

/// <summary>
/// A connector instance that runs in a host (the proxy of <see cref="IIsolatedHosts"/>): tells the runtime when its host cannot run it.
/// Until then the instance reports its status as any connector; after a host restart it initializes itself again in the new host.
/// </summary>
public interface IHostedInstance
{
    /// <summary>Raised when the host cannot run the instance for a while (crash loop: <c>irt.host.crash_loop</c>; remote host unavailable with a backup). Handlers must not block.</summary>
    event EventHandler<HostFaultedEventArgs>? HostFaulted;

    /// <summary>
    /// Gets whether the node cannot reach the host (a remote host whose link is cut, IHO §9): the instance runs on there, but nothing it reports arrives.
    /// </summary>
    bool IsHostUnreachable { get; }

    /// <summary>Starts, prolongs or stops the protocol trace of the instance, running or not yet initialized (IRT §8). Never blocks.</summary>
    /// <param name="until">Until when the trace is on (the node's clock); <see langword="null"/> stops it.</param>
    void SetProtocolTrace(DateTimeOffset? until);

    /// <summary>
    /// Raised when the host of this instance may restart itself to end an instance of another connection (a remote host, IHO §9):
    /// what happens to this one meanwhile is not its connector's doing. Handlers must not block.
    /// </summary>
    event EventHandler<HostRestartExpectedEventArgs>? HostRestartExpected;

    /// <summary>
    /// Raised when the host said what became of an earlier instance of the connection that did not end by itself (a remote
    /// host, IHO §9): before this instance starts, or once it is known. Handlers must not block.
    /// </summary>
    event EventHandler<PredecessorCheckedEventArgs>? PredecessorChecked;

    /// <summary>
    /// Ends an instance that did not stop, initialize or start in time. Nothing is asked of its connector's cooperation and the
    /// instance is never used again. An isolated host's process is killed, and the task completes when it has ended. A remote
    /// host is asked to end the instance, restarting itself if it has to and can; the node waits a bounded time for its answer.
    /// </summary>
    /// <returns>Whether the instance is certainly gone; <see langword="false"/> when it may still run (a remote host).</returns>
    Task<bool> AbandonAsync();
}

/// <summary>A restart the node allowed a host, or took back.</summary>
/// <param name="within">How long it and the start after it may take; zero: the host does not restart after all.</param>
public sealed class HostRestartExpectedEventArgs(TimeSpan within) : EventArgs
{
    /// <summary>Gets how long the restart and the start after it may take; zero: none is expected any more.</summary>
    public TimeSpan Within { get; } = within;
}

/// <summary>What became of an earlier instance that did not end by itself.</summary>
/// <param name="mayRun">Whether it may still run.</param>
public sealed class PredecessorCheckedEventArgs(bool mayRun) : EventArgs
{
    /// <summary>Gets whether it may still run; <see langword="false"/>: it is certainly gone.</summary>
    public bool MayRun { get; } = mayRun;
}

/// <summary>Why a host cannot run an instance.</summary>
/// <param name="code">The reason code for the connection state (<c>irt.host.crash_loop</c>).</param>
/// <param name="relaunch">
/// Whether the instance should be disposed and the connection started again, maybe on another host (a remote host unavailable
/// for <see cref="HostingOptions.FailoverDelay"/> while the connection has a backup host, IHO §9).
/// </param>
public sealed class HostFaultedEventArgs(string code, bool relaunch = false) : EventArgs
{
    /// <summary>Gets the reason code for the connection state.</summary>
    public string Code { get; } = code;

    /// <summary>Gets whether the connection should start again with a new instance (failover).</summary>
    public bool Relaunch { get; } = relaunch;
}
