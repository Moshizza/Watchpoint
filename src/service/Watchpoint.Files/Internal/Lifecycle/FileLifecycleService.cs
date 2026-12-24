using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>Collects every hour and checks integrity every week.</summary>
internal sealed class FileLifecycleService(FileGarbageCollector collector, FileIntegrityCheck integrity, TimeProvider time,
    ILogger<FileLifecycleService> logger) : BackgroundService
{
    private static readonly TimeSpan _collectEvery = TimeSpan.FromHours(1);
    private static readonly TimeSpan _checkEvery = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? checkedAt = null;
        using var timer = new PeriodicTimer(_collectEvery, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await collector.RunAsync(stoppingToken).ConfigureAwait(false);
                if (checkedAt is not { } last || time.GetUtcNow() - last >= _checkEvery)
                {
                    await integrity.RunAsync(stoppingToken).ConfigureAwait(false);
                    checkedAt = time.GetUtcNow();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The next tick tries again.
                FilesLog.LifecycleFailed(logger, ex);
            }
        }
    }
}
