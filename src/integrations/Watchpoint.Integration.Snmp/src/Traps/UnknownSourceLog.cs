namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>
/// Which traps from unknown sources are logged (C-SNMP §6.3). Anyone can forge source addresses, so next to the limit of one line per
/// source and interval there is one for all sources together, which also bounds the sources remembered.
/// </summary>
internal sealed class UnknownSourceLog(TimeSpan interval)
{
    /// <summary>The most sources logged in one interval.</summary>
    public const int MaxPerInterval = 20;

    private readonly Dictionary<string, DateTimeOffset> _logged = new(StringComparer.Ordinal);
    private DateTimeOffset? _fullLogged;

    /// <summary>What to log for a trap from <paramref name="source"/>: the source, that the limit is reached, or nothing.</summary>
    public UnknownSourceLine Next(string source, DateTimeOffset now)
    {
        lock (_logged)
        {
            if (_logged.TryGetValue(source, out var last) && now - last < interval)
            {
                return UnknownSourceLine.None;
            }

            if (_logged.Count >= MaxPerInterval)
            {
                foreach (var old in _logged.Where(l => now - l.Value >= interval).Select(l => l.Key).ToList())
                {
                    _logged.Remove(old);
                }
            }

            if (_logged.Count < MaxPerInterval)
            {
                _logged[source] = now;
                return UnknownSourceLine.Source;
            }

            if (_fullLogged is { } full && now - full < interval)
            {
                return UnknownSourceLine.None;
            }

            _fullLogged = now;
            return UnknownSourceLine.Full;
        }
    }
}

/// <summary>The line to log for a trap from an unknown source.</summary>
internal enum UnknownSourceLine
{
    None,
    Source,
    Full,
}
