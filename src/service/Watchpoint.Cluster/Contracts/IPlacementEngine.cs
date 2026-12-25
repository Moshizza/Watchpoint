using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Contracts;

/// <summary>What a node must have, or should have, to take a piece of work (spec CLU §9).</summary>
/// <param name="Key">The lease of the work.</param>
/// <param name="RequiredRole">The role a node needs.</param>
/// <param name="PinnedTo">The nodes somebody chose for the work, or <see langword="null"/>.</param>
/// <param name="Platforms">The runtime identifiers the work runs on (package <c>platforms</c>), or <see langword="null"/> for all.</param>
/// <param name="RemoteHost">The remote integration host that runs the connector: it is linked to one node only.</param>
/// <param name="Avoid">A node that gives the work away.</param>
public sealed record PlacementConstraint(
    LeaseKey Key, NodeRole RequiredRole, IReadOnlySet<NodeId>? PinnedTo = null, IReadOnlyList<string>? Platforms = null, Guid? RemoteHost = null, NodeId? Avoid = null);

/// <summary>What the modules know about a connection that matters for its place.</summary>
/// <param name="Devices">How many devices it has: its weight.</param>
/// <param name="Platforms">The runtime identifiers its package runs on, or <see langword="null"/> when unknown or when it runs on a remote host.</param>
/// <param name="RemoteHost">The remote integration host that runs it, or <see langword="null"/>.</param>
public sealed record ConnectionPlacement(int Devices, IReadOnlyList<string>? Platforms = null, Guid? RemoteHost = null);

/// <summary>What the placement asks the modules about connections and remote hosts; implemented by the host. Never throws.</summary>
public interface IPlacementSource
{
    /// <summary>Gets what matters for the place of a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>What is known, or <see langword="null"/>.</returns>
    ConnectionPlacement? Find(ConnectionId connection);

    /// <summary>Gets the remote integration hosts linked to this node.</summary>
    IReadOnlyList<Guid> LinkedHosts { get; }
}

/// <summary>Chooses the node for a piece of work (spec CLU §9): the same choice on every node that knows the same members and leases.</summary>
public interface IPlacementEngine
{
    /// <summary>
    /// Chooses the owner: the least loaded of the nodes that meet the constraint, the lowest id among equals. The role is needed. The rest narrows the choice
    /// one after the other (the node to avoid, the platforms, the remote host's link, the pin), and what would leave no node does not count: work has an
    /// owner while any node has the role, so a pin never keeps a connection stopped, and a node that cannot run it says why.
    /// </summary>
    /// <param name="constraint">What the work needs.</param>
    /// <param name="context">The nodes and their load.</param>
    /// <returns>The node, or <see langword="null"/> when none has the role.</returns>
    NodeId? ChooseOwner(PlacementConstraint constraint, PlacementContext context);

    /// <summary>
    /// Says what to move so that work is where it can run and no node carries much more than the others (spec CLU §9): the fewest moves, and none that
    /// another one would undo.
    /// </summary>
    /// <param name="snapshot">Who holds what.</param>
    /// <returns>The moves, the most needed first.</returns>
    IReadOnlyList<PlacementMove> Rebalance(PlacementSnapshot snapshot);
}

/// <summary>A piece of work that a node holds.</summary>
/// <param name="Constraint">What it needs.</param>
/// <param name="Weight">Its share of all the work of its kind.</param>
/// <param name="Owner">Who holds it.</param>
/// <param name="Settled">Whether it may move again: it was not moved a moment ago.</param>
public sealed record PlacedWork(PlacementConstraint Constraint, double Weight, NodeId Owner, bool Settled = true);

/// <summary>Who holds what, for a rebalance.</summary>
/// <param name="Nodes">The active members.</param>
/// <param name="Work">The work that is held.</param>
/// <param name="Threshold">How far above the mean load a node may be, e.g. 0.25.</param>
/// <param name="MaxMoves">The most moves now.</param>
/// <param name="MaxBacklog">With more observations than this waiting on a node nothing moves: a move costs a failover.</param>
public sealed record PlacementSnapshot(IReadOnlyList<NodeInfo> Nodes, IReadOnlyList<PlacedWork> Work, double Threshold, int MaxMoves, long MaxBacklog);

/// <summary>A move of a piece of work.</summary>
/// <param name="Key">The lease.</param>
/// <param name="From">Who holds it.</param>
/// <param name="To">Who gets it.</param>
public sealed record PlacementMove(LeaseKey Key, NodeId From, NodeId To);

/// <summary>
/// The nodes that can take work and how loaded they are (spec CLU §9). The load of a node is the sum of four parts, each about 1 for "all there is": its
/// share of the partitions, its share of the connections weighted by their devices, its records per second against <see cref="FullEventRate"/>, and its CPU
/// above one half. The first two come from the leases, which every node sees alike.
/// </summary>
public sealed class PlacementContext
{
    /// <summary>The records per second that count as a full load.</summary>
    public const double FullEventRate = 10_000;

    private readonly Dictionary<NodeId, double> _load;

    /// <summary>Initializes a new instance of the <see cref="PlacementContext"/> class with the measured load of the nodes.</summary>
    /// <param name="nodes">The active and joining members.</param>
    public PlacementContext(IEnumerable<NodeInfo> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        Nodes = [.. nodes.OrderBy(n => n.Id.Value)];
        _load = Nodes.ToDictionary(n => n.Id, n => (Finite(n.Load.EventRate) / FullEventRate) + (2 * Math.Max(0, Math.Min(1, Finite(n.Load.Cpu)) - 0.5)));
    }

    /// <summary>Gets the nodes, by id.</summary>
    public IReadOnlyList<NodeInfo> Nodes { get; }

    /// <summary>Gets the load of a node, with the work added so far.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The load.</returns>
    public double LoadOf(NodeId node) => _load.GetValueOrDefault(node);

    /// <summary>Counts work a node has or will get.</summary>
    /// <param name="node">The node; one that is not in <see cref="Nodes"/> does not count.</param>
    /// <param name="weight">The share of all the work of its kind.</param>
    public void Add(NodeId node, double weight)
    {
        if (_load.TryGetValue(node, out var load))
        {
            _load[node] = load + weight;
        }
    }

    private static double Finite(double value) => double.IsFinite(value) && value > 0 ? value : 0;
}
