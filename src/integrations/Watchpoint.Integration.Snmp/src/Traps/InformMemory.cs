namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>
/// The informs seen lately, to recognise retransmissions (C-SNMP §6.3): each is kept for <paramref name="window"/>, and no more
/// than <see cref="Max"/> of them, the oldest going first. One whose event the sink still holds is never forgotten.
/// </summary>
internal sealed class InformMemory(TimeSpan window, Func<string, bool> held)
{
    public const int DefaultMax = 10_000;

    private readonly Lock _lock = new();
    private readonly LinkedList<(string Key, DateTimeOffset At)> _order = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, DateTimeOffset At)>> _known = new(StringComparer.Ordinal);
    private long _forgotten;

    public int Max { get; set; } = DefaultMax;

    /// <summary>Gets the informs forgotten before their window ended, because there were too many.</summary>
    public long Forgotten => Interlocked.Read(ref _forgotten);

    /// <summary>Whether the inform is known; if not it is from now on, and <paramref name="full"/> says another had to go.</summary>
    public bool Seen(string key, DateTimeOffset now, out bool full)
    {
        full = false;
        lock (_lock)
        {
            var node = _order.First;
            while (node is not null && now - node.Value.At > window)
            {
                var next = node.Next;
                if (!held(node.Value.Key))
                {
                    Drop(node);
                }

                node = next;
            }

            if (_known.ContainsKey(key))
            {
                return true;
            }

            for (node = _order.First; node is not null && _known.Count >= Max; node = node.Next)
            {
                if (!held(node.Value.Key))
                {
                    Drop(node);
                    Interlocked.Increment(ref _forgotten);
                    full = true;
                    break;
                }
            }

            _known[key] = _order.AddLast((key, now));
            return false;
        }
    }

    /// <summary>Keeps the inform for a whole window from <paramref name="now"/>.</summary>
    public void Refresh(string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_known.Remove(key, out var node))
            {
                _order.Remove(node);
            }

            _known[key] = _order.AddLast((key, now));
        }
    }

    public void Remove(string key)
    {
        lock (_lock)
        {
            if (_known.Remove(key, out var node))
            {
                _order.Remove(node);
            }
        }
    }

    private void Drop(LinkedListNode<(string Key, DateTimeOffset At)> node)
    {
        _known.Remove(node.Value.Key);
        _order.Remove(node);
    }
}
