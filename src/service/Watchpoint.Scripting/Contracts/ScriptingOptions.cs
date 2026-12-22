namespace Watchpoint.Scripting.Contracts;

/// <summary>The <c>Scripting:*</c> settings (SCR §4–§5).</summary>
public sealed record ScriptingOptions
{
    /// <summary>
    /// Gets the script host program: <c>Watchpoint.ScriptHost</c> (apphost) or <c>Watchpoint.ScriptHost.dll</c>. Empty:
    /// <c>script-host/</c> under the node's folder, where the build deploys it.
    /// </summary>
    public string HostProgram { get; init; } = string.Empty;

    /// <summary>Gets the link endpoint (socket path or pipe name). Empty: a per-process name in the temporary folder.</summary>
    public string Endpoint { get; init; } = string.Empty;

    /// <summary>Gets the memory limit of the whole host process (2 GB, IHO §6.3 limiters).</summary>
    public int MemoryLimitMb { get; init; } = 2048;

    /// <summary>Gets the time a started host has to open its session.</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Gets how long the host may stay without a status before it is killed as hung.</summary>
    public TimeSpan LivenessTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the interval of the host's status messages.</summary>
    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the restart delays after a host failure (as IHO §6.2).</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(32), TimeSpan.FromSeconds(60)];

    /// <summary>Gets the host failures within <see cref="CrashLoopWindow"/> that make a crash loop.</summary>
    public int CrashLoopCount { get; init; } = 5;

    /// <summary>Gets the window of <see cref="CrashLoopCount"/>.</summary>
    public TimeSpan CrashLoopWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets how long a host in a crash loop stays faulted.</summary>
    public TimeSpan CrashLoopCooldown { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets the time the host has to stop when the node stops.</summary>
    public TimeSpan ShutdownGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the failures within <see cref="FailureWindow"/> that suspend a script (10).</summary>
    public int SuspendAfterFailures { get; init; } = 10;

    /// <summary>Gets the window of <see cref="SuspendAfterFailures"/> (5 min).</summary>
    public TimeSpan FailureWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the time after which a suspended script resumes by itself (<c>scr.suspendCooldown</c>, 30 min), or
    /// <see langword="null"/> when only an administrator resumes it.
    /// </summary>
    public TimeSpan? SuspendCooldown { get; init; }

    /// <summary>Gets the invocations buffered per script while the host is down (10,000; the oldest are dropped).</summary>
    public int BufferPerScript { get; init; } = 10_000;

    /// <summary>Gets how long a deployment may take, top-level code included, before it fails as unavailable.</summary>
    public TimeSpan DeployTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
