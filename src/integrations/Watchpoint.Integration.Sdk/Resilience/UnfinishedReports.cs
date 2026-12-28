using System.Collections.Concurrent;

namespace Watchpoint.Integration.Sdk.Resilience;

/// <summary>
/// The events a connector has reported and whose cursor or acknowledgement waits for the sink, apart from its receive loop (INT S4). A
/// connector that stops gives them a moment: most are done at once, and one that is not is reported again by the next instance.
/// Those of a device that is not imported yet can take longer than a stop may, so the moment is short.
/// </summary>
public sealed class UnfinishedReports
{
    /// <summary>The most a stop waits.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<Task, bool> _tasks = new();

    /// <summary>Remembers one until it has ended.</summary>
    /// <param name="task">Ends when the cursor is stored or the source has its acknowledgement; it handles its own failures.</param>
    public void Add(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        _tasks[task] = true;
        _ = task.ContinueWith(t => _tasks.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Waits until all have ended, also those that come meanwhile, but no longer than <see cref="Patience"/>.</summary>
    /// <returns>A task that never fails.</returns>
    public async Task FinishAsync()
    {
        using var enough = new CancellationTokenSource(Patience);
        while (!enough.IsCancellationRequested && _tasks.Keys.Where(t => !t.IsCompleted).ToList() is { Count: > 0 } open)
        {
            await Task.WhenAll(open).WaitAsync(enough.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
