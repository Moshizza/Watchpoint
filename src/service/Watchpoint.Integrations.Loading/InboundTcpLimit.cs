namespace Watchpoint.Integrations.Loading;

/// <summary>
/// The open connections one inbound TCP listener of a connector accepts (IRT §8): one more is closed at once. Used by the node
/// and by the isolated host.
/// </summary>
public sealed class InboundTcpLimit(TimeProvider time)
{
    public const int MaxConnections = 256;

    private int _open;
    private long _refused;
    private long _lastLogged = long.MinValue;

    /// <summary>Gets the connections refused since the listener started.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>Takes a place for an accepted connection; when there is none, <paramref name="log"/> says whether to log it (once a minute).</summary>
    public bool TryEnter(out bool log)
    {
        log = false;
        if (Interlocked.Increment(ref _open) <= MaxConnections)
        {
            return true;
        }

        Interlocked.Decrement(ref _open);
        Interlocked.Increment(ref _refused);
        var now = time.GetUtcNow().Ticks;
        var last = Interlocked.Read(ref _lastLogged);
        log = (last == long.MinValue || now - last >= TimeSpan.TicksPerMinute) && Interlocked.CompareExchange(ref _lastLogged, now, last) == last;
        return false;
    }

    /// <summary>Gives back the place of a connection that ended.</summary>
    public void Exit() => Interlocked.Decrement(ref _open);
}
