using Microsoft.Extensions.Diagnostics.HealthChecks;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>
/// Readiness of the registry (spec REG §4 R1, §12): unhealthy with reason <c>siteId</c> while the stored site row's
/// id differs from the installation's configured <c>Site:Id</c> (2026-11 architecture review, D12), and until the registry is loaded. The node then
/// serves no traffic and, in a cluster, does not join (CLU-U-081) until the operator corrects <c>Site:Id</c> and
/// restarts.
/// </summary>
internal sealed class RegistrySiteHealthCheck(IRegistryReader reader, SiteId configuredSiteId, RegistrySnapshotStore? store = null) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (store is { IsLoaded: false })
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The registry is not loaded yet."));
        }

        if (reader.Site.Id != configuredSiteId)
        {
            var data = new Dictionary<string, object> { ["reason"] = "siteId" };
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"The database belongs to site {reader.Site.Id}, but this node is set up for site {configuredSiteId}: set Site:Id to the site of the database and start the node again.",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy());
    }
}
