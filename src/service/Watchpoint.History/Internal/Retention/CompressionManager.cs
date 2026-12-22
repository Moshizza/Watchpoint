using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>
/// Enables native compression on every history table (spec HIS §9): a no-op without TimescaleDB. The compression parameters
/// (segment-by column, age) are fixed per table, so one idempotent pass at start-up is enough; it retries with back-off like
/// schema creation while the database is not ready yet.
/// </summary>
internal sealed class CompressionManager(IHistoryStore store, HistorySettings settings, TimeProvider time, ILogger<CompressionManager> logger)
{
    /// <summary>Applies compression, retrying with back-off until it succeeds or <paramref name="ct"/> is cancelled.</summary>
    public async Task ApplyAsync(CancellationToken ct)
    {
        var delay = settings.RetryDelayMin;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await store.ApplyCompressionAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The database may still be starting: compression is retried.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                HistoryLog.RetentionFailed(logger, ex.GetType().Name);
            }

            try
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay + delay < settings.RetryDelayMax ? delay + delay : settings.RetryDelayMax;
        }
    }
}
