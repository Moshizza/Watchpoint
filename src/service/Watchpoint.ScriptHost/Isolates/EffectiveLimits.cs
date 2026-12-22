using Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.ScriptHost.Isolates;

/// <summary>The limits of one script (SCR §5): the deployed values, the defaults for what is left at 0.</summary>
internal sealed record EffectiveLimits
{
    /// <summary>The largest JSON payload of one message (1 MiB, SCR §4).</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    public long HeapBytes { get; init; } = 64L * 1024 * 1024;

    public TimeSpan CpuPerInvocation { get; init; } = TimeSpan.FromSeconds(2);

    public int CpuSharePercent { get; init; } = 25;

    public int MaxConcurrent { get; init; } = 8;

    public int MaxQueued { get; init; } = 1000;

    public int MaxTimers { get; init; } = 100;

    public int MaxPendingCalls { get; init; } = 50;

    public TimeSpan Registration { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan Drain { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The window of the CPU share.</summary>
    public TimeSpan ShareWindow { get; init; } = TimeSpan.FromMinutes(1);

    public static EffectiveLimits From(ScriptLimits? limits)
    {
        var d = new EffectiveLimits();
        if (limits is null)
        {
            return d;
        }

        return d with
        {
            HeapBytes = limits.HeapBytes > 0 ? (long)limits.HeapBytes : d.HeapBytes,
            CpuPerInvocation = limits.CpuPerInvocationMs > 0 ? TimeSpan.FromMilliseconds(limits.CpuPerInvocationMs) : d.CpuPerInvocation,
            CpuSharePercent = limits.CpuSharePercent is > 0 and <= 100 ? (int)limits.CpuSharePercent : d.CpuSharePercent,
            MaxConcurrent = limits.MaxConcurrent > 0 ? (int)limits.MaxConcurrent : d.MaxConcurrent,
            MaxQueued = limits.MaxQueued > 0 ? (int)limits.MaxQueued : d.MaxQueued,
            MaxTimers = limits.MaxTimers > 0 ? (int)limits.MaxTimers : d.MaxTimers,
            MaxPendingCalls = limits.MaxPendingCalls > 0 ? (int)limits.MaxPendingCalls : d.MaxPendingCalls,
            Registration = limits.RegistrationMs > 0 ? TimeSpan.FromMilliseconds(limits.RegistrationMs) : d.Registration,
            Drain = limits.DrainMs > 0 ? TimeSpan.FromMilliseconds(limits.DrainMs) : d.Drain,
        };
    }
}
