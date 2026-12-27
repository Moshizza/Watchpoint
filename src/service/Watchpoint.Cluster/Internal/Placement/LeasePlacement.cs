using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>
/// Proposes the owner of each free lease (spec CLU §7 step 2, §9): the leases that are held count for their owners, then the free ones are given out one
/// after the other, the heaviest connection first. Every node does the same with what it sees; where two see something else for a moment, the grace of the
/// others and the compare-and-set of the lease decide.
/// </summary>
/// <param name="engine">The engine.</param>
/// <param name="source">What the modules know about the connections, or <see langword="null"/>.</param>
/// <param name="orders">What people ordered: a node to drain gets nothing, a pin narrows the choice.</param>
internal sealed class LeasePlacement(IPlacementEngine engine, IPlacementSource? source = null, PlacementOrders? orders = null)
{
    private const double PartitionWeight = 1.0 / Partitioning.PartitionCount;

    /// <summary>Proposes the owners.</summary>
    /// <param name="members">The members.</param>
    /// <param name="connections">The connections to run.</param>
    /// <param name="ownerOf">Who holds a lease now; <see langword="null"/> for a free one.</param>
    /// <returns>The proposed owner of each free lease that some node can take.</returns>
    public IReadOnlyDictionary<LeaseKey, NodeId> Propose(IEnumerable<NodeInfo> members, IReadOnlyCollection<ConnectionId> connections, Func<LeaseKey, NodeId?> ownerOf)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(ownerOf);
        // One that is to be drained takes nothing, whatever it shows yet.
        var all = members.Where(m => orders?.IsDrained(m.Id) != true).ToList();
        var context = new PlacementContext(all.Where(m => m.State is NodeState.Active or NodeState.Joining));

        // The nodes without a licence: only for what no other one can do (spec CLU §4.6).
        var spare = new PlacementContext(all.Where(m => m.State == NodeState.Standby));

        var work = Describe(connections);
        var free = new List<(PlacementConstraint Constraint, double Weight)>();
        foreach (var item in work)
        {
            if (ownerOf(item.Constraint.Key) is { } owner)
            {
                context.Add(owner, item.Weight);
                spare.Add(owner, item.Weight);
            }
            else
            {
                free.Add(item);
            }
        }

        var proposed = new Dictionary<LeaseKey, NodeId>(free.Count);
        foreach (var (constraint, weight) in free)
        {
            if (engine.ChooseOwner(constraint, context) is { } node)
            {
                proposed[constraint.Key] = node;
                context.Add(node, weight);
            }
            else if (engine.ChooseOwner(constraint, spare) is { } standby)
            {
                proposed[constraint.Key] = standby;
                spare.Add(standby, weight);
            }
        }

        return proposed;
    }

    /// <summary>All the work of the cluster, with what it needs and its share of the work of its kind: the partitions, then the connections, the heaviest first.</summary>
    /// <param name="connections">The connections to run.</param>
    /// <returns>The work.</returns>
    public IReadOnlyList<(PlacementConstraint Constraint, double Weight)> Describe(IReadOnlyCollection<ConnectionId> connections)
    {
        ArgumentNullException.ThrowIfNull(connections);

        // A connection without devices is work too.
        var known = connections.Select(c => (Connection: c, Facts: source?.Find(c))).ToList();
        double total = known.Sum(c => 1.0 + (c.Facts?.Devices ?? 0));
        return
        [
            .. Enumerable.Range(0, Partitioning.PartitionCount).Select(p => (new PlacementConstraint(LeaseKey.Partition(p), NodeRole.Pipeline), PartitionWeight)),
            .. known.Select(c => (
                    Constraint: Constrain(c.Connection, c.Facts),
                    Weight: (1.0 + (c.Facts?.Devices ?? 0)) / total))
                .OrderByDescending(c => c.Weight).ThenBy(c => c.Constraint.Key.Value, StringComparer.Ordinal),
        ];
    }

    /// <summary>Returns whether a connection would run on a node if it were pinned to it: the node works, and has the role, the platform and the remote host.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="node">The node.</param>
    /// <param name="members">The members.</param>
    /// <returns><see langword="false"/> when a pin to it does not count now.</returns>
    public bool CanRun(ConnectionId connection, NodeId node, IEnumerable<NodeInfo> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var pinned = Constrain(connection, source?.Find(connection)) with { PinnedTo = new HashSet<NodeId> { node } };
        return engine.ChooseOwner(pinned, new PlacementContext(members.Where(m => m.State == NodeState.Active))) == node;
    }

    private PlacementConstraint Constrain(ConnectionId connection, ConnectionPlacement? facts) => new(
        LeaseKey.Connection(connection), NodeRole.Integration, orders?.PinOf(connection) is { } pin ? new HashSet<NodeId> { NodeId.From(pin.Node) } : null, facts?.Platforms, facts?.RemoteHost);
}
