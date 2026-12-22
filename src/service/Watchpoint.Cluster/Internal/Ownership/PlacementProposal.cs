using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Ownership;

/// <summary>
/// Proposes the node that acquires a free or expired lease first (spec CLU §7 step 2); the other eligible nodes back off for
/// <see cref="ClusterSettings.TakeoverGrace"/>, and the compare-and-set decides between nodes that try at the same time.
/// T9.03 replaces the rendezvous proposal with the placement engine (spec CLU §9: roles, pins, load).
/// </summary>
internal interface IPlacementProposal
{
    /// <summary>Returns the proposed owner of a lease.</summary>
    /// <param name="key">The lease.</param>
    /// <param name="candidates">The eligible members (reachable, active or joining, with the role of the work).</param>
    /// <returns>The proposed node, or <see langword="null"/> without candidates.</returns>
    NodeId? Propose(LeaseKey key, IReadOnlyList<NodeInfo> candidates);
}

/// <summary>The proposal of T9.01/T9.02: the rendezvous hash of the key over the candidates (the same on every node).</summary>
internal sealed class RendezvousPlacement : IPlacementProposal
{
    /// <summary>Gets the shared instance.</summary>
    public static RendezvousPlacement Instance { get; } = new();

    public NodeId? Propose(LeaseKey key, IReadOnlyList<NodeInfo> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return Rendezvous.Preferred(key.Value, candidates.Select(c => c.Id));
    }
}
