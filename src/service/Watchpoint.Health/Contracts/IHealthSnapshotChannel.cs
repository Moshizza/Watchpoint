namespace Watchpoint.Health.Contracts;

/// <summary>The latest health of one node, as it publishes it every 10 s (spec HLT §6).</summary>
/// <param name="Node">The node.</param>
/// <param name="At">When it was taken.</param>
/// <param name="Items">The node's items after thresholds.</param>
/// <param name="SiteReport">The latest report of the site-wide items this node knows (its own when it reports them), or null.</param>
public sealed record NodeHealthSnapshot(HealthNode Node, DateTimeOffset At, IReadOnlyList<HealthItem> Items, SiteHealthReport? SiteReport = null);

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
