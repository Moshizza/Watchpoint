using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>
/// Enables native compression on every history table (spec HIS §9): a no-op without TimescaleDB. The compression parameters
/// (segment-by column, age) are fixed per table, so one idempotent pass at start-up is enough. The first pass runs before the
/// writers, because on a new database they would compete for the tables; it is short, as the store does not wait for a busy table.
/// Only when it failed is it repeated with back-off, next to the writers.
/// </summary>
internal sealed class CompressionManager(IHistoryStore store, HistorySettings settings, TimeProvider time, ILogger<CompressionManager> logger,
    HistoryPassLog? passes = null)
{
    /// <summary>Runs one pass; a failure is logged.</summary>
    /// <returns><see langword="false"/> when the pass failed and <see cref="ApplyAsync"/> must repeat it.</returns>
    public async Task<bool> TryApplyAsync(CancellationToken ct)
    {
        try
        {
            await store.ApplyCompressionAsync(ct).ConfigureAwait(false);
            passes?.Succeeded(HistoryJobKind.Compression);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
#pragma warning disable CA1031 // The database may still be starting, or a job holds the table: compression is retried.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            HistoryLog.RetentionFailed(logger, ex.GetType().Name);
            passes?.Failed(HistoryJobKind.Compression, ex);
            return false;
        }
    }

    /// <summary>Repeats the pass with back-off until it succeeds or <paramref name="ct"/> is cancelled.</summary>
    public async Task ApplyAsync(CancellationToken ct)
    {
        var delay = settings.RetryDelayMin;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (await TryApplyAsync(ct).ConfigureAwait(false))
            {
                return;
            }

            delay = delay + delay < settings.RetryDelayMax ? delay + delay : settings.RetryDelayMax;
        }
    }
}
