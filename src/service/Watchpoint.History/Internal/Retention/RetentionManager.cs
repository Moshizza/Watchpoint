using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Configuration;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>
/// Applies retention (spec HIS §8) on a periodic tick: resolves the effective settings from <c>wp_historyconfig.settings</c> over
/// the spec defaults, applies them (TimescaleDB retention policies, or dropping/creating partitions), and reports the table
/// sizes (<c>watchpoint.history.size</c>).
/// </summary>
internal sealed class RetentionManager(IHistoryStore store, HistorySettings settings, TimeProvider time, HistoryMetrics metrics, ILogger<RetentionManager> logger,
    HistoryConfigSignal? signal = null, HistoryPassLog? passes = null)
{
    private readonly DateTimeOffset _started = time.GetUtcNow();
    private bool _archivedElsewhere;

    /// <summary>Runs until <paramref name="ct"/> is cancelled, ticking every <see cref="HistorySettings.RetentionInterval"/>, when the retention was published, and with back-off after a failed pass.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(settings.RetentionInterval, time);
        Task<bool>? tick = null;
        Task? changed = null;
        var delay = settings.RetryDelayMin;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var applied = await TickAsync(ct).ConfigureAwait(false);

                // Whichever does not complete is awaited again next time: a timer allows one waiter, and a signal must not go to an old one.
                tick ??= timer.WaitForNextTickAsync(ct).AsTask();
                changed ??= signal?.WaitRetentionAsync(ct) ?? Task.Delay(Timeout.InfiniteTimeSpan, ct);
                if (applied)
                {
                    delay = settings.RetryDelayMin;
                    var other = _archivedElsewhere ? Task.Delay(settings.ArchiveInterval, time, ct) : tick;
                    await Task.WhenAny(tick, changed, other).ConfigureAwait(false);
                }
                else
                {
                    // A lock conflict or a database that is starting must not leave a table without its policy until the next interval.
                    await Task.WhenAny(tick, changed, Task.Delay(delay, time, ct)).ConfigureAwait(false);
                    delay = delay + delay < settings.RetryDelayMax ? delay + delay : settings.RetryDelayMax;
                }

                if (changed.IsCompleted)
                {
                    await changed.ConfigureAwait(false);
                    changed = null;
                }

                if (tick.IsCompleted)
                {
                    if (!await tick.ConfigureAwait(false))
                    {
                        return;
                    }

                    tick = null;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Runs one pass: resolve settings, apply retention, report sizes. Exceptions are caught and logged.</summary>
    /// <returns><see langword="false"/> when the pass failed and must be retried.</returns>
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        try
        {
            var overrides = await store.GetRetentionOverridesAsync(ct).ConfigureAwait(false);
            var resolved = HistoryRetentionSettings.Resolve(overrides, logger);
            var retentionByTable = resolved.ToTableRetention();
            var result = await store.ApplyRetentionAsync(retentionByTable, time.GetUtcNow(), ArchiveUse(), ct).ConfigureAwait(false);
            foreach (var (table, chunks) in result.ChunksDropped)
            {
                if (chunks > 0)
                {
                    HistoryLog.RetentionDropped(logger, chunks, table, retentionByTable[table]);
                }
            }

            foreach (var (table, bytes) in await store.GetTableSizesAsync(ct).ConfigureAwait(false))
            {
                metrics.SetSize(table, bytes);
            }

            _archivedElsewhere = result.ArchivedElsewhere;
            passes?.ArchivedElsewhere(result.ArchivedElsewhere);
            passes?.Succeeded(HistoryJobKind.Retention);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The database may be unavailable: the pass is retried with back-off.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.RetentionFailed(logger, ex.GetType().Name);
            passes?.Failed(HistoryJobKind.Retention, ex);
            return false;
        }
    }

    /// <summary>
    /// The nodes may all have been off for long, and this one may be back first: nobody is forgotten in its first day.
    /// </summary>
    private HistoryArchiveUse ArchiveUse() => new(
        settings.NodeId, settings.ArchivePath is not null, time.GetUtcNow() - _started >= TimeSpan.FromDays(1) ? settings.ArchiveKeep : null);
}
