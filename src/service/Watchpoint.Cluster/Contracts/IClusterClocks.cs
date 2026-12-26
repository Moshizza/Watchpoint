namespace Watchpoint.Cluster.Contracts;

/// <summary>How far the clock of another node is from the one of this node.</summary>
/// <param name="Node">The name of the other node.</param>
/// <param name="Offset">Positive: its clock is ahead.</param>
public sealed record PeerClock(string Node, TimeSpan Offset);

/// <summary>The clocks of the other nodes, from their heartbeats (spec CLU §4): a lease is safe only while the clocks agree within <c>Cluster:MaxClockSkew</c>.</summary>
public interface IClusterClocks
{
    /// <summary>Gets the offsets known now; a node that is not there any more has none.</summary>
    IReadOnlyList<PeerClock> Offsets { get; }
}
