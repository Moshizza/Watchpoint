namespace Watchpoint.Integration.Snmp.Traps;

/// <summary>Trap counters of a connection (diagnostics <c>traps</c> and <c>stats</c>).</summary>
internal sealed class TrapStats
{
    public long Received;
    public long Mapped;
    public long Unmapped;
    public long UnknownSources;
    public long BadCommunity;
    public long Undecodable;
    public long Duplicates;
    public long Acknowledged;

    public static void Count(ref long counter) => Interlocked.Increment(ref counter);
}
