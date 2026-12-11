using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Watchpoint.Identity.Internal;

/// <summary>
/// Loads the <see cref="UserCache"/> once the node runs (retrying while the database is not ready), then refreshes it every
/// <see cref="Interval"/> and soon after a missed read, so that the writes of other nodes reach this one (spec IDN §4).
/// Users that changed elsewhere are announced through <see cref="Contracts.IUserDirectory.Changed"/>.
/// </summary>
internal sealed class UserCacheRefresher(UserCache cache, UserDirectory directory, TimeProvider clock, ILogger<UserCacheRefresher>? logger = null)
    : BackgroundService
{
    /// <summary>Period of the refresh once loaded.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Delay before trying again while the first load fails, and the least time between two refreshes.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private static readonly Action<ILogger, Exception?> _refreshFailed =
        LoggerMessage.Define(LogLevel.Warning, new EventId(2750, "UserCacheRefreshFailed"), "User cache refresh failed; trying again");

    private readonly ILogger _logger = logger ?? NullLogger<UserCacheRefresher>.Instance;
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Loads or refreshes the cache once and announces the users that changed.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task RefreshOnceAsync(CancellationToken ct)
    {
        foreach (var change in await cache.RefreshAsync(ct).ConfigureAwait(false))
        {
            directory.RaiseChanged(change);
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        cache.RefreshRequested += Wake;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan next;
                try
                {
                    await RefreshOnceAsync(stoppingToken).ConfigureAwait(false);
                    next = Interval;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // The database may not be migrated or reachable yet: the synchronous reads keep their direct path until
                    // the first load (UserDirectory), and every later failure leaves the last cache in place.
                    _refreshFailed(_logger, ex);
                    next = cache.Current is null ? RetryDelay : Interval;
                }

                await WaitAsync(next, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            cache.RefreshRequested -= Wake;
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
        catch (ObjectDisposedException)
        {
            // Stopped.
        }
    }

    /// <summary>Waits for the period or a requested refresh, whichever comes first, but at least <see cref="RetryDelay"/>.</summary>
    private async Task WaitAsync(TimeSpan period, CancellationToken ct)
    {
        await Task.Delay(RetryDelay, clock, ct).ConfigureAwait(false);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(period - RetryDelay, clock, both.Token);
        var woken = _wake.WaitAsync(both.Token);
        await Task.WhenAny(delay, woken).ConfigureAwait(false);
        await both.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }
}
