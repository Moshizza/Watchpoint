using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Bi;

/// <summary>
/// Makes the views for BI tools beside the work of the node (spec RPT §7.1): the history and the audit trail make their tables after the start, and a
/// database that refuses the views must not stop a node. It goes on looking, because an administrator may make the role by hand.
/// </summary>
internal sealed partial class BiViews(BiDatabases databases, DatabaseGate gate, TimeProvider time, ILogger<BiViews> logger) : BackgroundService
{
    /// <summary>How soon it tries again while something is missing.</summary>
    public static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>How often it looks when all is there.</summary>
    public static readonly TimeSpan Later = TimeSpan.FromMinutes(10);

    private bool _said;

    /// <summary>One round over all databases.</summary>
    /// <returns>Whether all views are there.</returns>
    internal async Task<bool> InstallAsync(CancellationToken ct)
    {
        var ready = true;
        foreach (var database in databases.All())
        {
            try
            {
                ready &= await database.Access.InstallAsync(ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                ready = false;
                if (!_said)
                {
                    LogFailed(database.Database.Key, ex);
                    _said = true;
                }
            }
        }

        _said &= !ready;
        return ready;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await gate.Opened.WaitAsync(stoppingToken).ConfigureAwait(false);
        while (true)
        {
            await Task.Delay(await InstallAsync(stoppingToken).ConfigureAwait(false) ? Later : Soon, time, stoppingToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 3280, Level = LogLevel.Warning, Message = "The views for BI tools could not be made in the database {Database}; trying again")]
    private partial void LogFailed(string database, Exception exception);
}
