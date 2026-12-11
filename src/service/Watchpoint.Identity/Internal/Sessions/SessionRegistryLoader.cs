using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Watchpoint.Identity.Internal.Sessions;

/// <summary>
/// Loads the <see cref="SessionRegistry"/> asynchronously once the node runs, retrying while the database is not ready, so that
/// its synchronous checks (<see cref="SessionRegistry.IsRevoked"/>, <see cref="SessionRegistry.ListActive"/>) never open a
/// connection (#272).
/// </summary>
internal sealed class SessionRegistryLoader(SessionRegistry sessions, TimeProvider clock, ILogger<SessionRegistryLoader>? logger = null)
    : BackgroundService
{
    private static readonly Action<ILogger, Exception?> _loadFailed =
        LoggerMessage.Define(LogLevel.Warning, new EventId(2751, "SessionRegistryLoadFailed"), "Session registry load failed; trying again");

    private readonly ILogger _logger = logger ?? NullLogger<SessionRegistryLoader>.Instance;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!sessions.IsLoaded)
            {
                try
                {
                    await sessions.LoadAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    _loadFailed(_logger, ex);
                    await Task.Delay(UserCacheRefresher.RetryDelay, clock, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
