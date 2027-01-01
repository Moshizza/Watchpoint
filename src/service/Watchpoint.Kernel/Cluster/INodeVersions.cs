namespace Watchpoint.Kernel.Cluster;

/// <summary>The versions of the nodes of a cluster (spec CLU §10), for what only works when all nodes know it. The host implements it.</summary>
public interface INodeVersions
{
    /// <summary>Gets the nodes with their versions while these differ; empty when all have the same, and on a single node.</summary>
    IReadOnlyList<string> Mixed { get; }
}
