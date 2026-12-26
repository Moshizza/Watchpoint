using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Contracts;

/// <summary>A role a node takes in the cluster (spec CLU §4); a node has every role by default.</summary>
public enum NodeRole
{
    /// <summary>Serves the API and the user interface.</summary>
    Front,

    /// <summary>Runs connections to integrated systems.</summary>
    Integration,

    /// <summary>Owns pipeline partitions.</summary>
    Pipeline,

    /// <summary>Writes history.</summary>
    History,

    /// <summary>Handles media.</summary>
    Media,
}

/// <summary>The state of a node (spec CLU §4).</summary>
public enum NodeState
{
    /// <summary>Joined, first heartbeat not yet written.</summary>
    Joining,

    /// <summary>Working.</summary>
    Active,

    /// <summary>Handing its work over; it takes none.</summary>
    Draining,

    /// <summary>Drained: it has no work and takes none, ready for maintenance, until somebody lets it work again.</summary>
    Drained,

    /// <summary>Kept out of work (licence or majority).</summary>
    Standby,

    /// <summary>Cannot write to the cluster stores (no quorum): all owned work is stopped.</summary>
    Isolated,

    /// <summary>Removed from the cluster.</summary>
    Left,

    /// <summary>Not seen for <see cref="ClusterSettings.UnreachableAfter"/>: shown by the other members, never written by a node.</summary>
    Unreachable,
}

/// <summary>The load a node reports with its heartbeat.</summary>
/// <param name="Cpu">The CPU use of the process over all processors, 0 to 1, averaged.</param>
/// <param name="MemoryBytes">The working set in bytes.</param>
/// <param name="Partitions">The partitions owned.</param>
/// <param name="Connections">The connections owned.</param>
/// <param name="Devices">The devices of the owned connections.</param>
/// <param name="EventRate">The observations per second of the owned partitions, averaged.</param>
public sealed record NodeLoad(double Cpu, long MemoryBytes, int Partitions, int Connections, int Devices, double EventRate)
{
    /// <summary>Gets an empty load.</summary>
    public static NodeLoad Empty { get; } = new(0, 0, 0, 0, 0, 0);

    /// <summary>Gets the observations waiting in the most loaded partition.</summary>
    public long Backlog { get; init; }
}

/// <summary>A member of the cluster as its last heartbeat describes it (spec CLU §4).</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">The display name.</param>
/// <param name="Roles">The roles.</param>
/// <param name="State">The state.</param>
/// <param name="Version">The product version.</param>
/// <param name="Endpoints">The https and nats endpoints.</param>
/// <param name="Os">The operating system.</param>
/// <param name="LastHeartbeat">The time of the last heartbeat (writer's clock).</param>
/// <param name="Load">The load.</param>
public sealed record NodeInfo(
    NodeId Id,
    string Name,
    IReadOnlySet<NodeRole> Roles,
    NodeState State,
    string Version,
    IReadOnlyList<Uri> Endpoints,
    string Os,
    DateTimeOffset LastHeartbeat,
    NodeLoad Load)
{
    /// <summary>Gets the site the node belongs to (REG §4); a node of another site never joins.</summary>
    public Guid SiteId { get; init; }

    /// <summary>Gets the runtime identifier (<c>linux-x64</c>, <c>win-x64</c>), which the platforms of a package name; empty when a node does not say.</summary>
    public string Runtime { get; init; } = string.Empty;

    /// <summary>Gets the remote integration hosts linked to the node.</summary>
    public IReadOnlyList<Guid> Hosts { get; init; } = [];

    /// <summary>Gets until when a node on <see cref="NodeState.Standby"/> has time to get a licence; <see langword="null"/> when it has one.</summary>
    public DateTimeOffset? StandbyUntil { get; init; }

    /// <summary>Gets a value indicating whether the node can take work of <paramref name="role"/>.</summary>
    /// <param name="role">The role.</param>
    /// <returns><see langword="true"/> when the node is <see cref="NodeState.Active"/> and has the role.</returns>
    public bool CanWork(NodeRole role) => State == NodeState.Active && Roles.Contains(role);
}

/// <summary>What changed about a member.</summary>
public enum MembershipChangeKind
{
    /// <summary>First seen.</summary>
    Joined,

    /// <summary>Its heartbeat changed roles, state or load.</summary>
    Updated,

    /// <summary>Not seen for the unreachable timeout.</summary>
    Unreachable,

    /// <summary>Removed (left or deleted).</summary>
    Left,
}

/// <summary>A change of the member list.</summary>
/// <param name="Node">The member after the change.</param>
/// <param name="Kind">The kind of change.</param>
public sealed record MembershipChange(NodeInfo Node, MembershipChangeKind Kind);

/// <summary>The members of the cluster and the quorum of this node (spec CLU §4).</summary>
public interface IClusterMembership
{
    /// <summary>Gets this node's id.</summary>
    NodeId Self { get; }

    /// <summary>Gets the known members, this node included, ordered by id.</summary>
    IReadOnlyList<NodeInfo> Members { get; }

    /// <summary>Gets a value indicating whether this node can write to the cluster stores (JetStream majority reachable).</summary>
    bool HasQuorum { get; }

    /// <summary>Raised when a member joins, changes, becomes unreachable or leaves.</summary>
    event Action<MembershipChange>? Changed;

    /// <summary>Raised when <see cref="HasQuorum"/> changes.</summary>
    event Action<bool>? QuorumChanged;
}
