namespace Watchpoint.Scripting.Contracts;

/// <summary>The limits of a script (SCR §5): the defaults, overridable per script within the site maxima.</summary>
public sealed record ScriptLimits
{
    /// <summary>Gets the defaults.</summary>
    public static ScriptLimits Default { get; } = new();

    /// <summary>Gets the heap of the script's isolate (64 MB); a breach terminates the isolate and restarts the script.</summary>
    public long HeapBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Gets the CPU time one handler invocation may use (2 s), enforced by a watchdog.</summary>
    public TimeSpan CpuPerInvocation { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the share of one core the script may use over a sliding minute (25 %); beyond, invocations wait.</summary>
    public int CpuSharePercent { get; init; } = 25;

    /// <summary>Gets the invocations that may run at once (8); further ones wait in the queue.</summary>
    public int MaxConcurrent { get; init; } = 8;

    /// <summary>Gets the invocations that may wait (1,000); further ones are dropped and counted.</summary>
    public int MaxQueued { get; init; } = 1000;

    /// <summary>Gets the active timers (100).</summary>
    public int MaxTimers { get; init; } = 100;

    /// <summary>Gets the API calls that may be pending (50).</summary>
    public int MaxPendingCalls { get; init; } = 50;

    /// <summary>Gets the time the top-level code (handler registrations) may run (5 s).</summary>
    public TimeSpan Registration { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets how long invocations of a replaced version may run on before they are terminated (30 s).</summary>
    public TimeSpan Drain { get; init; } = TimeSpan.FromSeconds(30);
}
