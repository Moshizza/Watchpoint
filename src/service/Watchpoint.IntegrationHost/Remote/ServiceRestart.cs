namespace Watchpoint.IntegrationHost.Remote;

/// <summary>Whether this process is certainly started again when it ends (T4.01g). Never a guess from one sign alone.</summary>
internal static class ServiceRestart
{
    /// <summary>The <c>run</c> option <c>service install</c> writes into the service, which restarts it.</summary>
    public const string Flag = "--restarted-by-service";

    /// <summary>
    /// The option (only <c>service install</c> writes it, beside the restart policy) and the proof that a service manager
    /// runs the process now: systemd's <c>INVOCATION_ID</c>, or on Windows a process of a service (no interactive session).
    /// </summary>
    public static bool IsCertain(bool flag, bool windows, bool interactive, string? invocationId) =>
        flag && (windows ? !interactive : !string.IsNullOrEmpty(invocationId));
}
