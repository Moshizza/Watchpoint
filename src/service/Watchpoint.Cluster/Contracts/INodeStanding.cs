namespace Watchpoint.Cluster.Contracts;

/// <summary>Says whether the licence covers this node (spec LIC §10). Without it every node does.</summary>
public interface INodeStanding
{
    /// <summary>
    /// Gets until when a node that the licence does not cover has time to get one, or <see langword="null"/> for a node that is covered. Until then and after it
    /// the node is on standby (CLU §4.6): it works only when no other node can.
    /// </summary>
    DateTimeOffset? StandbyUntil { get; }
}
