namespace Watchpoint.Storage.Contracts;

/// <summary>
/// Start-up work of the storage module, run by the host's start-up tasks (HST §5.3): phase <c>Infrastructure</c> calls
/// <see cref="WaitForDatabasesAsync"/>, phase <c>Schema</c> calls <see cref="MigrateAsync"/>. Failures throw
/// <see cref="StorageStartupException"/> carrying the exit code (78 settings, 75 database unreachable, 70 migration).
/// </summary>
public interface IStorageStartup
{
    /// <summary>Validates settings, then probes every database used by a store until reachable or <c>Database:StartupWait</c> elapses.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task WaitForDatabasesAsync(CancellationToken ct);

    /// <summary>Runs the migration procedure of STO §6.3 on every database.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task MigrateAsync(CancellationToken ct);

    /// <summary>
    /// Runs a module's start-up load. While the configuration database is unavailable (starting, failing over) it is tried again
    /// with the delays and the limit of <see cref="WaitForDatabasesAsync"/> (STO §6.3); any other failure is thrown at once.
    /// </summary>
    /// <param name="load">The load; it must be safe to run again after a failure.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    /// <exception cref="StorageStartupException">The database stayed unavailable for <c>Database:StartupWait</c> (exit code 75).</exception>
    Task LoadAsync(Func<CancellationToken, Task> load, CancellationToken ct);
}
