using System.Diagnostics.Metrics;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;

namespace Watchpoint.Cluster.Internal;

/// <summary>
/// The cluster metrics (spec CLU §12): members by state, quorum, leases owned by this node, fence rejections.
/// <c>watchpoint.cluster.failover.duration</c> comes with the failover sequence (T9.02).
/// </summary>
internal sealed class ClusterMetrics
{
    public const string MeterName = "Watchpoint.Cluster";

    public ClusterMetrics(IMeterFactory meters, MembershipService membership, QuorumMonitor quorum, LeaseRenewer renewer, OwnershipService ownership)
    {
        var meter = meters.Create(MeterName);
        meter.CreateObservableGauge("watchpoint.cluster.members", () => Members(membership), "{node}", "Cluster members by state");
        meter.CreateObservableGauge("watchpoint.cluster.quorum", () => quorum.HasQuorum ? 1 : 0, null, "1 while this node can write to the cluster KV");
        meter.CreateObservableGauge("watchpoint.cluster.leases.owned", () => renewer.Held.Count(h => h.IsHeld), "{lease}", "Leases held by this node");
        var rejections = meter.CreateCounter<long>("watchpoint.cluster.fence.rejections", "{rejection}", "Writes refused for a stale fencing token");
        ownership.FencedOut += () => rejections.Add(1);
    }

    private static IEnumerable<Measurement<int>> Members(MembershipService membership)
    {
        var members = membership.Members;
        foreach (var state in Enum.GetValues<NodeState>())
        {
            yield return new Measurement<int>(members.Count(m => m.State == state), new KeyValuePair<string, object?>("state", state.ToString().ToLowerInvariant()));
        }
    }
}
