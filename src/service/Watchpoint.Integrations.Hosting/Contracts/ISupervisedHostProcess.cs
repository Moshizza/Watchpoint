namespace Watchpoint.Integrations.Hosting.Contracts;

/// <summary>A helper process started by a <see cref="IHostProcessLauncher"/> (the script host, SCR §4).</summary>
public interface ISupervisedHostProcess : IDisposable
{
    /// <summary>Gets a task completing with the exit code when the process exits.</summary>
    Task<int> Exited { get; }

    /// <summary>Gets the last lines the process wrote on stderr (at most 200).</summary>
    IReadOnlyList<string> StderrTail { get; }

    /// <summary>Gets why the process ended when its limiter knows (<c>memoryLimit</c>), once it has exited.</summary>
    string? ExitReason { get; }

    /// <summary>Kills the process (its whole tree).</summary>
    void Kill();
}
