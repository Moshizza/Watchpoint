using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.History;

namespace Watchpoint.Health.Internal.Sources;

/// <summary>
/// The database (spec HLT §5): a timed probe each sample (p95 over the last 30), and on PostgreSQL the size, connections,
/// oldest transaction and standby replay lag from the server's statistics views.
/// </summary>
internal sealed class DatabaseHealthSource(IDbContextFactory<HealthDbContext> factory, TimeProvider time) : IDatabaseHealthSource
{
    private const int Window = 30;

    private const string PostgresStatistics = """
        SELECT pg_database_size(current_database()),
               (SELECT count(*) FROM pg_stat_activity),
               current_setting('max_connections')::int,
               coalesce((SELECT extract(epoch FROM max(now() - xact_start)) FROM pg_stat_activity WHERE xact_start IS NOT NULL AND pid <> pg_backend_pid()), 0),
               (SELECT extract(epoch FROM max(replay_lag)) FROM pg_stat_replication),
               coalesce((SELECT sum(pg_total_relation_size(c.oid)) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'wp_history'), 0)
        """;

    private readonly Lock _gate = new();
    private readonly Queue<double> _latencies = new();

    public async ValueTask<DatabaseSample> SampleAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            var started = time.GetTimestamp();
            await using (var probe = connection.CreateCommand())
            {
                probe.CommandText = "SELECT 1";
                await probe.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }

            var p95 = Record(time.GetElapsedTime(started).TotalMilliseconds);
            if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) != true)
            {
                return new DatabaseSample(true, p95, 0, 0, null, 0, 0);
            }

            await using var statistics = connection.CreateCommand();
            statistics.CommandText = PostgresStatistics; // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli (constant text, no input)
            await using var reader = await statistics.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return new DatabaseSample(true, p95, Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt32(2),
                reader.IsDBNull(4) ? null : Convert.ToDouble(reader.GetValue(4), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt64(0),
                Convert.ToDouble(reader.GetValue(3), System.Globalization.CultureInfo.InvariantCulture),
                HistoryBytes: Convert.ToInt64(reader.GetValue(5), System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or TimeoutException)
        {
            return new DatabaseSample(false, 0, 0, 0, null, 0, 0);
        }
    }

    private double Record(double latency)
    {
        lock (_gate)
        {
            _latencies.Enqueue(latency);
            while (_latencies.Count > Window)
            {
                _latencies.Dequeue();
            }

            var sorted = _latencies.Order().ToArray();
            return Math.Round(sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(0.95 * sorted.Length) - 1)], 1);
        }
    }
}
