namespace Watchpoint.Health.Contracts;

/// <summary>The health summary of one cluster node (spec HLT §4, §6).</summary>
/// <param name="NodeId">The node id.</param>
/// <param name="Name">The node name.</param>
/// <param name="Roles">The node roles (camelCase).</param>
/// <param name="Status">The worst status of its items, or <see cref="HealthStatus.Unknown"/> when its snapshot is stale.</param>
/// <param name="At">When its latest snapshot was taken, or null if none was received.</param>
public sealed record NodeHealth(Guid NodeId, string Name, IReadOnlyList<string> Roles, HealthStatus Status, DateTimeOffset? At);

/// <summary>The health of the site: every node, every item, the capacity recommendations (spec HLT §4).</summary>
/// <param name="At">When the snapshot was assembled.</param>
/// <param name="Overall">The worst status of the nodes and items.</param>
/// <param name="Nodes">The nodes.</param>
/// <param name="Items">The items of every node and of the site.</param>
/// <param name="Recommendations">The current capacity recommendations.</param>
public sealed record HealthSnapshot(
    DateTimeOffset At,
    HealthStatus Overall,
    IReadOnlyList<NodeHealth> Nodes,
    IReadOnlyList<HealthItem> Items,
    IReadOnlyList<Recommendation> Recommendations);
