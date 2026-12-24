using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Retention;

/// <summary>
/// Creates the aggregates (spec HIS §10) and, without TimescaleDB, ticks the fallback jobs that fill the plain aggregate
/// tables incrementally. With TimescaleDB the continuous aggregates refresh themselves through their own policy, so the
/// ticking loop becomes a cheap no-op (the store reports nothing written).
/// </summary>
internal sealed class AggregatesManager(IHistoryStore store, HistorySettings settings, TimeProvider time, ILogger<AggregatesManager> logger,
    HistoryPassLog? passes = null)
{
    /// <summary>Ensures the schema, then ticks every <see cref="HistorySettings.AggregateRefreshInterval"/> until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        using var timer = new PeriodicTimer(settings.AggregateRefreshInterval, time);
        do
        {
            await TickAsync(ct).ConfigureAwait(false);
        }
        while (!ct.IsCancellationRequested && await WaitAsync(timer, ct).ConfigureAwait(false));
    }

    /// <summary>Runs one refresh pass; exceptions are caught and logged, the next tick retries.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        try
        {
            var written = await store.RefreshAggregatesAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
            passes?.Succeeded(HistoryJobKind.Aggregates);
            if (written.Count > 0)
            {
                var rows = written.Values.Sum();
                HistoryLog.AggregatesRefreshed(logger, rows, written.Count);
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
            passes?.Failed(HistoryJobKind.Aggregates, ex);
        }
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        var delay = settings.RetryDelayMin;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await store.EnsureAggregatesSchemaAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The database may still be starting: the schema is retried.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                HistoryLog.SchemaFailed(logger, ex.GetType().Name);
                passes?.Failed(HistoryJobKind.Aggregates, ex);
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

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
