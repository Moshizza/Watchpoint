namespace Watchpoint.ScriptHost.Isolates;

/// <summary>
/// The CPU share of one script over a sliding window (SCR §5: 25 % of one core over 1 min by default). Invocations wait in the
/// queue while the share is used up. Thread-safe.
/// </summary>
internal sealed class CpuShareMeter(TimeSpan window, int sharePercent)
{
    private readonly Lock _lock = new();
    private readonly Queue<(DateTimeOffset At, TimeSpan Used)> _slices = new();
    private TimeSpan _total;

    /// <summary>Gets the CPU time allowed within the window.</summary>
    public TimeSpan Budget { get; } = window * sharePercent / 100.0;

    /// <summary>Records a slice of execution that ended at <paramref name="at"/>.</summary>
    public void Record(DateTimeOffset at, TimeSpan used)
    {
        lock (_lock)
        {
            _slices.Enqueue((at, used));
            _total += used;
            TrimLocked(at);
        }
    }

    /// <summary>Gets the CPU time used within the window ending at <paramref name="now"/>.</summary>
    public TimeSpan Used(DateTimeOffset now)
    {
        lock (_lock)
        {
            TrimLocked(now);
            return _total;
        }
    }

    /// <summary>Gets whether the share is used up at <paramref name="now"/> (new invocations wait).</summary>
    public bool Exceeded(DateTimeOffset now) => Used(now) >= Budget;

    /// <summary>When enough slices leave the window for the share to be available again (<paramref name="now"/> when it is).</summary>
    public DateTimeOffset AvailableAt(DateTimeOffset now)
    {
        lock (_lock)
        {
            TrimLocked(now);
            var total = _total;
            foreach (var (at, used) in _slices)
            {
                if (total < Budget)
                {
                    return now;
                }

                total -= used;
                if (total < Budget)
                {
                    return at + window;
                }
            }

            return now;
        }
    }

    private void TrimLocked(DateTimeOffset now)
    {
        while (_slices.Count > 0 && _slices.Peek().At <= now - window)
        {
            _total -= _slices.Dequeue().Used;
        }
    }
}
