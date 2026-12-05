using Microsoft.Extensions.Diagnostics.HealthChecks;
using Watchpoint.Cluster.Internal.Membership;

namespace Watchpoint.Cluster.Internal;

/// <summary>
/// Readiness of the cluster (spec CLU §4): degraded with reason <c>noQuorum</c> while the node is isolated. The API stays up
/// read-only, so the node is not taken out of rotation for it. A node that does not join for a foreign <c>Site:Id</c> is
/// reported by the registry's check (reason <c>siteId</c>, CLU-U-081).
/// </summary>
internal sealed class ClusterHealthCheck(MembershipService membership) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!membership.HasQuorum)
        {
            var data = new Dictionary<string, object> { ["reason"] = "noQuorum" };
            return Task.FromResult(HealthCheckResult.Degraded("No cluster quorum: the node is isolated and read-only.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy());
    }
}
