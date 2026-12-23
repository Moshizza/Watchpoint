using System.Data.Common;
using Microsoft.Extensions.Logging;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Internal;

internal sealed class StorageStartup(StoreMapHolder holder, MigrationRunner migrations, TimeProvider clock, ILogger<StorageStartup> logger)
    : IStorageStartup
{
    private static readonly TimeSpan[] _backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    public async Task WaitForDatabasesAsync(CancellationToken ct)
    {
        var map = holder.Map;
        holder.LogWarnings(logger);
        migrations.ValidateRegistrations();
        var deadline = clock.GetUtcNow() + map.StartupWait;
        foreach (var db in map.UsedDatabases)
        {
            var provider = map.ProviderOf(db);
            for (var attempt = 0; ; attempt++)
            {
                var probe = await provider.ProbeAsync(db, ct).ConfigureAwait(false);
                if (probe.TryGetValue(out var info, out var error))
                {
                    StorageLog.DatabaseReachable(logger, db.Key, db.ProviderId, info.ServerVersion);
                    if (!provider.CapabilitiesFor(info).TimeSeriesExtension)
                    {
                        StorageLog.TimescaleMissing(logger, db.Key);
                    }

                    break;
                }

                if (error.Code.Value != StorageErrors.UnavailableCode)
                {
                    throw new StorageStartupException(error, StorageStartupException.Software);
                }

                await DelayAsync(db, attempt, deadline, error.DeveloperDetail ?? error.Code.Value, null, ct).ConfigureAwait(false);
            }
        }
    }

    public Task MigrateAsync(CancellationToken ct) => migrations.RunAsync(ct);

    public async Task LoadAsync(Func<CancellationToken, Task> load, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(load);
        var map = holder.Map;
        var deadline = clock.GetUtcNow() + map.StartupWait;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await load(ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsUnavailable(ex))
            {
                await DelayAsync(map.Database(StoreKind.Configuration), attempt, deadline, ex.GetBaseException().Message, ex, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Whether the database could not be used for a passing reason: the driver calls it transient, the connection failed before
    /// the server answered (no SQLSTATE), or the server is starting or stopping (class 57P). An answer such as a missing table or
    /// a refused password is permanent, and so is a refused synchronous open, which is a defect of the caller.
    /// </summary>
    private static bool IsUnavailable(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is DbException db)
            {
                return ex.GetBaseException() is not NotSupportedException
                    && (db.IsTransient || db.SqlState is null || db.SqlState.StartsWith("57P", StringComparison.Ordinal));
            }
        }

        return false;
    }

    private async Task DelayAsync(DatabaseDefinition db, int attempt, DateTimeOffset deadline, string reason, Exception? cause, CancellationToken ct)
    {
        var remaining = deadline - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            throw new StorageStartupException(StorageErrors.Unavailable(db.Key), StorageStartupException.TempFail, cause);
        }

        var delay = _backoff[Math.Min(attempt, _backoff.Length - 1)];
        delay = delay < remaining ? delay : remaining;
        StorageLog.DatabaseUnreachable(logger, db.Key, (long)delay.TotalMilliseconds, db.ToString(), reason);
        await Task.Delay(delay, clock, ct).ConfigureAwait(false);
    }
}
