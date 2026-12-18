namespace Watchpoint.Scripting.Internal.Host;

/// <summary>
/// The failure policy of scripts (SCR §5): an exception or limit breach fails only its invocation; ≥ <c>threshold</c> failures
/// within <c>window</c> suspend the script until it is resumed. Thread-safe.
/// </summary>
internal sealed class FailurePolicy(int threshold, TimeSpan window, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _failures = [];
    private readonly HashSet<Guid> _suspended = [];

    /// <summary>Gets whether the script is suspended.</summary>
    public bool IsSuspended(Guid scriptId)
    {
        lock (_lock)
        {
            return _suspended.Contains(scriptId);
        }
    }

    /// <summary>Gets the failures within the window.</summary>
    public int Recent(Guid scriptId)
    {
        lock (_lock)
        {
            return _failures.TryGetValue(scriptId, out var queue) ? Trim(queue, time.GetUtcNow()) : 0;
        }
    }

    /// <summary>Records a failure; returns the failures within the window when this one suspends the script, else 0.</summary>
    public int Record(Guid scriptId)
    {
        lock (_lock)
        {
            if (_suspended.Contains(scriptId))
            {
                return 0;
            }

            if (!_failures.TryGetValue(scriptId, out var queue))
            {
                _failures[scriptId] = queue = new Queue<DateTimeOffset>();
            }

            var now = time.GetUtcNow();
            queue.Enqueue(now);
            var count = Trim(queue, now);
            if (count < threshold)
            {
                return 0;
            }

            _suspended.Add(scriptId);
            queue.Clear();
            return count;
        }
    }

    /// <summary>Resumes a script with a clean failure history; returns whether it was suspended.</summary>
    public bool Resume(Guid scriptId)
    {
        lock (_lock)
        {
            _failures.Remove(scriptId);
            return _suspended.Remove(scriptId);
        }
    }

    /// <summary>Forgets a script (undeployed).</summary>
    public void Forget(Guid scriptId) => Resume(scriptId);

    private int Trim(Queue<DateTimeOffset> queue, DateTimeOffset now)
    {
        while (queue.Count > 0 && now - queue.Peek() >= window)
        {
            queue.Dequeue();
        }

        return queue.Count;
    }
}
