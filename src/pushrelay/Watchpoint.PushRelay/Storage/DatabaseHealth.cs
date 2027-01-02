using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Watchpoint.PushRelay.Storage;

/// <summary>Ready when the database answers.</summary>
internal sealed class DatabaseHealth(RelayDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await db.Database.CanConnectAsync(cancellationToken) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
}
