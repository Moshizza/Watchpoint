using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Shutdown;

namespace Watchpoint.Licensing.Internal.Portal;

/// <summary>
/// Looks for answers to the requests sent online and checks an online-validated licence in (spec LIC §8, §9); in a
/// cluster one node at a time. Without a portal address it does nothing at all.
/// </summary>
internal sealed class PortalWorker(PortalClient portal, OnlineRequests requests, CheckInService checkIn, TimeProvider time,
    ILogger<PortalWorker> logger, ILeaseManager? leases = null) : BackgroundService, IOutsideWork
{
    public static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    // Longer than the slowest tick: three polls and a check-in, each up to the client's time limit.
    public static readonly TimeSpan LeaseTime = TimeSpan.FromMinutes(5);

    private static readonly LeaseKey _lease = LeaseKey.Singleton("licensing-portal");

    public string Name => "LicensingPortal";

    public void BeginNothing()
    {
        // FinishAsync stops at once.
    }

    public Task FinishAsync(CancellationToken ct) => StopAsync(ct);

    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (!portal.Configured)
        {
            return;
        }

        Lease? lease = null;
        if (leases is not null)
        {
            var taken = await leases.TryAcquireAsync(_lease, LeaseTime, ct).ConfigureAwait(false);
            if (!taken.IsSuccess)
            {
                return;
            }

            lease = taken.Value;
        }

        try
        {
            await requests.PollDueAsync(ct).ConfigureAwait(false);
            await checkIn.RunDueAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (lease is not null)
            {
                await leases!.ReleaseAsync(lease, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!portal.Configured)
        {
            return;
        }

        using var timer = new PeriodicTimer(Tick, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LicensingLog.ValidationFailed(logger, ex);
            }
        }
    }
}
