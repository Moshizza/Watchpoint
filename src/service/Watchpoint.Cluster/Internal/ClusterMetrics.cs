using System.Diagnostics.Metrics;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Failover;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;

namespace Watchpoint.Cluster.Internal;

/// <summary>
/// The cluster metrics (spec CLU §12): members by state, quorum, leases owned by this node, fence rejections and the
/// duration of failovers (recorded once per failover, by the node that reports it).
/// </summary>
internal sealed class ClusterMetrics
{
    public const string MeterName = "Watchpoint.Cluster";

    public ClusterMetrics(IMeterFactory meters, MembershipService membership, QuorumMonitor quorum, LeaseRenewer renewer, OwnershipService ownership, FailoverMonitor failover)
    {
        var meter = meters.Create(MeterName);
        meter.CreateObservableGauge("watchpoint.cluster.members", () => Members(membership), "{node}", "Cluster members by state");
        meter.CreateObservableGauge("watchpoint.cluster.quorum", () => quorum.HasQuorum ? 1 : 0, null, "1 while this node can write to the cluster KV");
        meter.CreateObservableGauge("watchpoint.cluster.leases.owned", () => renewer.Held.Count(h => h.IsHeld), "{lease}", "Leases held by this node");
        var rejections = meter.CreateCounter<long>("watchpoint.cluster.fence.rejections", "{rejection}", "Writes refused for a stale fencing token");
        ownership.FencedOut += () => rejections.Add(1);
        var failovers = meter.CreateHistogram<double>("watchpoint.cluster.failover.duration", "s", "From a lost owner's last renewal to its last lease taken over");
        failover.Completed += f => failovers.Record(f.Elapsed.TotalSeconds);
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
