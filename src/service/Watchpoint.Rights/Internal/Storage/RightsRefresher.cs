using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>In a cluster, reads every <see cref="RightsSync.ReadInterval"/> what the other nodes changed (spec RGT §11.1); alone it does nothing.</summary>
internal sealed class RightsRefresher(RightsSync rights, TimeProvider clock, ILogger<RightsRefresher> logger) : BackgroundService
{
    /// <summary>A read that takes longer is given up: a connection to a server that is gone must not hold up the next one.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private bool _failing;
    private bool _unconfirmed;

    /// <summary>Reads once; a failure is logged once per outage.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReadOnceAsync(CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout, clock);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            await rights.ReadAsync(both.Token).ConfigureAwait(false);
            if (_unconfirmed)
            {
                RightsLog.RightsConfirmed(logger);
            }

            (_failing, _unconfirmed) = (false, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_failing)
            {
                RightsLog.RightsReadFailed(logger, ex);
            }

            _failing = true;
            if (!_unconfirmed && rights.MayMissChanges)
            {
                _unconfirmed = true;
                RightsLog.RightsUnconfirmed(logger, RightsSync.UnconfirmedAfter.TotalSeconds);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!rights.HasOtherNodes)
        {
            return;
        }

        try
        {
            while (true)
            {
                await Task.Delay(RightsSync.ReadInterval, clock, stoppingToken).ConfigureAwait(false);
                if (rights.IsLoaded)
                {
                    // The first read belongs to the start-up, after the schema migrations.
                    await ReadOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
