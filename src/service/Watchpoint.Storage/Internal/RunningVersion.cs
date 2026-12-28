using System.Data.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Internal;

/// <summary>
/// Says every minute that this program runs on the configuration database, so that no newer one migrates it too far under it (spec STO §6.3). One that was
/// out of reach meanwhile, and finds a database that it does not understand, stops. Without a host, as in a tool, there is no start to wait for and nothing to stop.
/// </summary>
internal sealed class RunningVersion(StoreMapHolder holder, StorageProgram program, TimeProvider time, ILogger<RunningVersion> logger, IHostApplicationLifetime? lifetime = null)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The start itself says it (MigrationRunner); it can take longer than the interval, so the first beat waits for its end.
        if (lifetime is not null)
        {
            using var started = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStarted);
            await Task.Delay(Timeout.InfiniteTimeSpan, time, started.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (!await BeatAsync(stoppingToken).ConfigureAwait(false))
                {
                    lifetime?.StopApplication();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <returns>Whether this program can go on with the database.</returns>
    internal async Task<bool> BeatAsync(CancellationToken ct)
    {
        try
        {
            var database = await Store().BeatAsync(program, ct).ConfigureAwait(false);
            if (database is null || database <= program.Version || VersionCompatibility.WorkTogether(database, program.Version))
            {
                return true;
            }

            StorageLog.ProgramTooOld(logger, program.Version, database);
            return false;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            StorageLog.VersionNotSaid(logger, ex.Message);
            return true;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Store().LeaveAsync(program.Node, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or OperationCanceledException or StorageStartupException)
        {
            // Then the others see it some minutes later.
            StorageLog.VersionNotSaid(logger, ex.Message);
        }
    }

    private IVersionStore Store()
    {
        var db = holder.Map.Database(StoreKind.Configuration);
        return holder.Map.ProviderOf(db).CreateVersionStore(db);
    }
}
