using System.Collections.Concurrent;

namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>A trap as the diagnostics <c>traps</c> action shows it.</summary>
/// <param name="At">When it arrived.</param>
/// <param name="Source">The sender address.</param>
/// <param name="Version">The SNMP version, or empty when undecoded.</param>
/// <param name="Notification">The notification (MIB name when known).</param>
/// <param name="Outcome">What happened: the devices and events, or why it was dropped.</param>
internal sealed record TrapRecord(DateTimeOffset At, string Source, string Version, string Notification, string Outcome);

/// <summary>Trap counters and recent traps of a connection (diagnostics <c>traps</c> and <c>stats</c>).</summary>
internal sealed class TrapStats
{
    /// <summary>The number of recent traps kept.</summary>
    public const int RecentCapacity = 200;

    /// <summary>The number of sources counted apart; traps of further ones are counted together.</summary>
    public const int MaxSources = 1000;

    /// <summary>The key of the sources counted together.</summary>
    public const string OtherSources = "other sources";

    private readonly ConcurrentQueue<TrapRecord> _recent = new();

    public long Received;
    public long Mapped;
    public long Unmapped;
    public long UnknownSources;
    public long BadCommunity;
    public long Undecodable;
    public long Duplicates;
    public long Acknowledged;

    /// <summary>Gets the traps received per source address.</summary>
    public ConcurrentDictionary<string, long> BySource { get; } = new(StringComparer.Ordinal);

    public static void Count(ref long counter) => Interlocked.Increment(ref counter);

    public void Record(TrapRecord record)
    {
        // Source addresses can be forged: the map must not grow with them.
        var source = BySource.ContainsKey(record.Source) || BySource.Count < MaxSources ? record.Source : OtherSources;
        BySource.AddOrUpdate(source, 1, (_, n) => n + 1);
        _recent.Enqueue(record);
        while (_recent.Count > RecentCapacity && _recent.TryDequeue(out _))
        {
        }
    }

    /// <summary>Gets the most recent traps, newest first.</summary>
    public IReadOnlyList<TrapRecord> Recent(int count) => [.. _recent.Reverse().Take(count)];
}
