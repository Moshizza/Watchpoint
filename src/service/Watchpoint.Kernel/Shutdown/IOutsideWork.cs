namespace Watchpoint.Kernel.Shutdown;

/// <summary>
/// Work of a module with something outside the node: a device, a provider, a camera. When the node stops, what is under way ends and is noted
/// while the event log and the database are still there (spec HST §5.3). A module registers its own; the host calls all of them.
/// </summary>
public interface IOutsideWork
{
    /// <summary>Gets the name for the log.</summary>
    string Name { get; }

    /// <summary>
    /// Nothing new begins from now on; what did not begin stays open for the next owner or the next start. Called for all modules before the
    /// first <see cref="FinishAsync"/>; it returns at once.
    /// </summary>
    void BeginNothing();

    /// <summary>Ends what is under way and notes what became of it. The modules do this at the same time.</summary>
    /// <param name="ct">Cancelled when the time for this part of the stop is over.</param>
    /// <returns>A task that completes when nothing is under way.</returns>
    Task FinishAsync(CancellationToken ct);
}
