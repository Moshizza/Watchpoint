namespace Watchpoint.Health.Contracts;

/// <summary>The latest health of one node, as it publishes it every 10 s (spec HLT §6).</summary>
/// <param name="Node">The node.</param>
/// <param name="At">When it was taken.</param>
/// <param name="Items">The node's items after thresholds.</param>
/// <param name="SiteReport">The latest report of the site-wide items this node knows (its own when it reports them), or null.</param>
/// <param name="Roaming">The statuses of the <see cref="HealthScope.Roaming"/> items on this node, or null when it does not send them.</param>
public sealed record NodeHealthSnapshot(HealthNode Node, DateTimeOffset At, IReadOnlyList<HealthItem> Items, SiteHealthReport? SiteReport = null,
    IReadOnlyList<RoamingHealthLevel>? Roaming = null);

/// <summary>The status of a metric of a roaming item on the node that has it now (spec HLT §6).</summary>
/// <param name="ItemId">The item id.</param>
/// <param name="Metric">The metric key, or <c>state</c> for the state the item reports.</param>
/// <param name="Status">The status; <see cref="HealthStatus.Unknown"/> when the item is here and its status is not decided yet.</param>
/// <param name="Value">The value (0 for a state).</param>
/// <param name="Threshold">The threshold of <paramref name="Status"/>, or null.</param>
/// <param name="Unit">The metric unit, or null.</param>
public sealed record RoamingHealthLevel(string ItemId, string Metric, HealthStatus Status, decimal Value, decimal? Threshold, string? Unit);

/// <summary>
/// Carries node snapshots between the nodes of the cluster (spec HLT §6): ephemeral, latest-wins, never part of the
/// durable log.
/// </summary>
public interface IHealthSnapshotChannel
{
    /// <summary>Publishes this node's snapshot.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes once it is sent.</returns>
    ValueTask PublishAsync(NodeHealthSnapshot snapshot, CancellationToken ct);

    /// <summary>Receives the snapshots of every node, this one included.</summary>
    /// <param name="handler">Called for each snapshot received, possibly concurrently with other calls.</param>
    /// <returns>A handle that stops the subscription when disposed.</returns>
    IDisposable Subscribe(Action<NodeHealthSnapshot> handler);
}
