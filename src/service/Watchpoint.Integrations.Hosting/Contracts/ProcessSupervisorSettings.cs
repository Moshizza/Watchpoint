namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>The supervision rules of a helper process (IHO §6.2): the <see cref="HostingOptions"/> values by default.</summary>
/// <param name="ReadyTimeout">The time a started process has to open its session.</param>
/// <param name="LivenessTimeout">How long a ready process may stay silent before it is killed as hung.</param>
/// <param name="RestartDelays">The delays before restarting after a failure, in order; the last repeats.</param>
/// <param name="CrashLoopCount">The failures within <paramref name="CrashLoopWindow"/> that make a crash loop.</param>
/// <param name="CrashLoopWindow">The window of <paramref name="CrashLoopCount"/>.</param>
/// <param name="CrashLoopCooldown">How long a process in a crash loop stays faulted before one more try.</param>
public sealed record ProcessSupervisorSettings(
    TimeSpan ReadyTimeout, TimeSpan LivenessTimeout, IReadOnlyList<TimeSpan> RestartDelays, int CrashLoopCount, TimeSpan CrashLoopWindow, TimeSpan CrashLoopCooldown)
{
    /// <summary>The settings of isolated hosts (IHO §6.2).</summary>
    /// <param name="options">The hosting options.</param>
    /// <returns>The settings.</returns>
    public static ProcessSupervisorSettings From(HostingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(options.ReadyTimeout, options.LivenessTimeout, options.RestartDelays, options.CrashLoopCount, options.CrashLoopWindow, options.CrashLoopCooldown);
    }
}
