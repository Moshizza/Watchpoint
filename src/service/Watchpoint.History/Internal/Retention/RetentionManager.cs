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
    HistoryConfigSignal? signal = null)
{
    /// <summary>Runs until <paramref name="ct"/> is cancelled, ticking every <see cref="HistorySettings.RetentionInterval"/> and when the retention was published.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(settings.RetentionInterval, time);
        Task<bool>? tick = null;
        Task? changed = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await TickAsync(ct).ConfigureAwait(false);

                // Whichever does not complete is awaited again next time: a timer allows one waiter, and a signal must not go to an old one.
                tick ??= timer.WaitForNextTickAsync(ct).AsTask();
                changed ??= signal?.WaitRetentionAsync(ct) ?? Task.Delay(Timeout.InfiniteTimeSpan, ct);
                await Task.WhenAny(tick, changed).ConfigureAwait(false);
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

    /// <summary>Runs one pass: resolve settings, apply retention, report sizes. Exceptions are caught and logged; the next tick retries.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        try
        {
            var overrides = await store.GetRetentionOverridesAsync(ct).ConfigureAwait(false);
            var resolved = HistoryRetentionSettings.Resolve(overrides, logger);
            var retentionByTable = resolved.ToTableRetention();
            var result = await store.ApplyRetentionAsync(retentionByTable, time.GetUtcNow(), ct).ConfigureAwait(false);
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
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The database may be unavailable: the next tick retries.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.RetentionFailed(logger, ex.GetType().Name);
        }
    }
}
