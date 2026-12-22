using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Health.Internal.Aggregation;
using Watchpoint.Health.Internal.Api;
using Watchpoint.Health.Internal.Bundle;
using Watchpoint.Health.Internal.Capacity;
using Watchpoint.Health.Internal.History;

namespace Watchpoint.Health.Internal;

/// <summary>
/// The node's health loops: collect and publish every 10 s, refresh the live topic, evaluate capacity hourly, purge
/// expired bundles; on stop, flush the history bucket.
/// </summary>
internal sealed class HealthLoops(
    NodeHealthMonitor monitor,
    HealthService service,
    HealthLiveState live,
    CapacityAdvisor advisor,
    HealthHistory history,
    DiagnosticBundleBuilder bundles,
    TimeProvider time,
    ILogger<HealthLoops> logger) : BackgroundService
{
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await history.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextHourly = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(NodeHealthMonitor.Interval, time);
        do
        {
            try
            {
                var now = time.GetUtcNow();
                await monitor.RunOnceAsync(now, stoppingToken).ConfigureAwait(false);
                if (now >= nextHourly)
                {
                    nextHourly = now + CapacityAdvisor.Interval;
                    await advisor.EvaluateAsync(now, stoppingToken).ConfigureAwait(false);
                    await bundles.PurgeAsync(stoppingToken).ConfigureAwait(false);
                }

                live.Publish(service.Snapshot());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                HealthLog.LoopFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
