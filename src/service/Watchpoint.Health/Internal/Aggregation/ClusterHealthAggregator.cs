using System.Collections.Concurrent;
using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>
/// Merges the latest snapshot of every node (spec HLT §6): a node whose snapshot is older than <see cref="StaleAfter"/>, or
/// a cluster member that never published, is <see cref="HealthStatus.Unknown"/>, and so are the items it last reported.
/// Items with the same id from several nodes (site-wide and roaming items) appear once. A roaming item counts with its best
/// status, for its nodes too: a node is not in error for a remote host that is connected to another one.
/// </summary>
internal sealed class ClusterHealthAggregator : IDisposable
{
    /// <summary>The age after which a node snapshot is stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, NodeHealthSnapshot> _latest = new();
    private readonly Func<IReadOnlyList<HealthNode>> _members;
    private readonly IDisposable _subscription;

    /// <summary>Creates an aggregator subscribed to the channel.</summary>
    /// <param name="channel">The snapshot channel.</param>
    /// <param name="members">The current cluster members (a member that never published is shown Unknown).</param>
    public ClusterHealthAggregator(IHealthSnapshotChannel channel, Func<IReadOnlyList<HealthNode>> members)
    {
        _members = members;
        _subscription = channel.Subscribe(Receive);
    }

    /// <summary>The site snapshot at <paramref name="at"/>.</summary>
    /// <param name="at">Now.</param>
    /// <param name="recommendations">The capacity recommendations to include.</param>
    /// <returns>The snapshot.</returns>
    public HealthSnapshot Snapshot(DateTimeOffset at, IReadOnlyList<Recommendation> recommendations)
    {
        var nodes = new List<NodeHealth>();
        var items = new List<HealthItem>();
        var known = new HashSet<Guid>();
        var best = _latest.Values.Where(s => at - s.At <= StaleAfter && s.Roaming is not null)
            .SelectMany(s => s.Items.IntersectBy(s.Roaming!.Select(r => r.ItemId), i => i.Id, StringComparer.Ordinal))
            .Where(i => i.Status != HealthStatus.Unknown)
            .GroupBy(i => i.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.Status.Rank()).ThenByDescending(i => i.At).First(), StringComparer.Ordinal);
        foreach (var latest in _latest.Values.OrderBy(s => s.Node.Name, StringComparer.Ordinal))
        {
            known.Add(latest.Node.Id);
            var stale = at - latest.At > StaleAfter;
            IEnumerable<HealthItem> nodeItems = stale ? latest.Items.Select(i => i with { Status = HealthStatus.Unknown }) : latest.Items.Select(i => best.GetValueOrDefault(i.Id, i));
            items.AddRange(nodeItems);
            var status = stale ? HealthStatus.Unknown : HealthStatuses.Worst(nodeItems.Select(i => i.Status));
            nodes.Add(new NodeHealth(latest.Node.Id, latest.Node.Name, latest.Node.Roles, status, latest.At));
        }

        foreach (var member in _members().Where(m => !known.Contains(m.Id)).OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            nodes.Add(new NodeHealth(member.Id, member.Name, member.Roles, HealthStatus.Unknown, null));
        }

        // Site-wide items (database, event log…) are measured by every node: keep one, fresh before stale, then the latest.
        var merged = items.GroupBy(i => i.Id, StringComparer.Ordinal)
            .Select(g => g.OrderBy(i => i.Status == HealthStatus.Unknown).ThenByDescending(i => i.At).ThenByDescending(i => i.Status.Rank()).First())
            .ToList();
        var overall = HealthStatuses.Worst(nodes.Select(n => n.Status).Concat(merged.Select(i => i.Status)));
        return new HealthSnapshot(at, overall, nodes, merged, recommendations);
    }

    /// <summary>Forgets a node that left the cluster.</summary>
    /// <param name="node">The node id.</param>
    public void Forget(Guid node) => _latest.TryRemove(node, out _);

    public void Dispose() => _subscription.Dispose();

    private void Receive(NodeHealthSnapshot snapshot) =>
        _latest.AddOrUpdate(snapshot.Node.Id, snapshot, (_, current) => snapshot.At >= current.At ? snapshot : current);
}
