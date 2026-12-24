using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Watchpoint.Identity.Internal.Sessions;

/// <summary>
/// Reads the sessions into the <see cref="SessionRegistry"/>: once, retrying while the database is not ready, so that its
/// synchronous checks (<see cref="SessionRegistry.IsRevoked"/>, <see cref="SessionRegistry.ListActive"/>) never open a connection
/// (#272); then, in a cluster, every <see cref="SessionRegistry.ReadInterval"/> what the other nodes changed (spec IDN §6.2).
/// </summary>
internal sealed class SessionRegistryLoader(SessionRegistry sessions, TimeProvider clock, ILogger<SessionRegistryLoader>? logger = null)
    : BackgroundService
{
    /// <summary>A read that takes longer is given up: a connection to a server that is gone must not hold up the next one.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = logger ?? NullLogger<SessionRegistryLoader>.Instance;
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
            await sessions.ReadAsync(both.Token).ConfigureAwait(false);
            if (_unconfirmed)
            {
                IdentityLog.SessionsConfirmed(_logger);
            }

            (_failing, _unconfirmed) = (false, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!_failing)
            {
                IdentityLog.SessionReadFailed(_logger, ex);
            }

            _failing = true;
            if (!_unconfirmed && sessions.IsLoaded && sessions.MayMissRevocations)
            {
                _unconfirmed = true;
                IdentityLog.SessionsUnconfirmed(_logger, SessionRegistry.UnconfirmedAfter.TotalSeconds);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await ReadOnceAsync(stoppingToken).ConfigureAwait(false);
                if (sessions.IsLoaded && !sessions.HasOtherNodes)
                {
                    return;
                }

                await Task.Delay(sessions.IsLoaded ? SessionRegistry.ReadInterval : UserCacheRefresher.RetryDelay, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
