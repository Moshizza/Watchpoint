using System.Runtime.ExceptionServices;
using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

internal sealed partial class PostgresHistoryStore
{
    /// <summary>How long a policy change waits for a table or for another node; the pass then fails and the caller retries it.</summary>
    private const string PolicyLockTimeout = "2s";

    private const string RetentionLock = "hashtext('wp_history_retention')";

    private static readonly string[] _aggregateTables = [HistoryAggregates.EventsHourly, HistoryAggregates.AlarmsDaily, HistoryAggregates.PropertyHourly];

    private bool? _policyJobs;

    public async Task<IReadOnlyDictionary<string, int>> GetRetentionOverridesAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT category, retention_days FROM wp_history.settings", connection);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetInt32(1);
        }

        return result;
    }

    public async Task<HistoryRetentionResult> ApplyRetentionAsync(IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, HistoryArchiveUse archive, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
        await NoteArchiveAsync(connection, archive, ct).ConfigureAwait(false);
        await DropGapsAsync(connection, retentionByTable, now, ct).ConfigureAwait(false);
        var elsewhere = !archive.Archives && !await EndArchiveAsync(connection, ct).ConfigureAwait(false);

        if (await IsTimescaleAsync(connection, ct).ConfigureAwait(false))
        {
            foreach (var (table, retention) in retentionByTable)
            {
                // With a new limit what is too old goes now; from then on TimescaleDB drops on its own background schedule.
                dropped[table] = await ApplyRetentionPolicyAsync(connection, table, Days(retention), elsewhere, ct).ConfigureAwait(false);
            }

            return new HistoryRetentionResult(dropped, elsewhere);
        }

        foreach (var table in _tables)
        {
            if (!retentionByTable.TryGetValue(table, out var retention))
            {
                continue;
            }

            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({RetentionLock})", ct).ConfigureAwait(false);
            var existing = await ExistingPartitionsAsync(connection, transaction, table, ct).ConfigureAwait(false);
            var toDrop = elsewhere || await IsArchivedAsync(connection, transaction, ct).ConfigureAwait(false) ? [] : HistoryPartitionPlanner.PlanDrop(existing, now, retention);
            foreach (var partition in toDrop)
            {
                await ExecuteAsync(connection, transaction, $"DROP TABLE IF EXISTS wp_history.{partition.Name}", ct).ConfigureAwait(false);
            }

            await EnsurePartitionsAsync(connection, transaction, table, now, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            dropped[table] = toDrop.Count;
        }

        foreach (var aggregate in _aggregateTables)
        {
            if (!retentionByTable.TryGetValue(aggregate, out var retention))
            {
                continue;
            }

            await using var command = new NpgsqlCommand($"DELETE FROM wp_history.{aggregate} WHERE bucket < @cutoff", connection);
            command.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = (now - retention).UtcDateTime });
            dropped[aggregate] = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new HistoryRetentionResult(dropped, elsewhere);
    }

    public async Task ApplyCompressionAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (!await IsTimescaleAsync(connection, ct).ConfigureAwait(false))
        {
            return;
        }

        PostgresException? busy = null;
        foreach (var plan in HistoryCompression.Tables)
        {
            try
            {
                await ApplyCompressionPlanAsync(connection, plan, ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (string.Equals(ex.SqlState, PostgresErrorCodes.LockNotAvailable, StringComparison.Ordinal))
            {
                // A job or another node is working on this table: the others still get their settings, and the caller retries the pass.
                busy = ex;
            }
        }

        if (busy is not null)
        {
            ExceptionDispatchInfo.Throw(busy);
        }
    }

    public async Task EnsureAggregatesSchemaAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var timescale = await IsTimescaleAsync(connection, ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('wp_history_aggregates'))", ct).ConfigureAwait(false);

        // Under the lock: a newer node may have come in while this one waited for it.
        if (await gate.IsNewerAsync(ct).ConfigureAwait(false))
        {
            await PostgresTables.RequireAsync(connection, timescale
                ? [$"wp_history.{HistoryAggregates.EventsHourly}", $"wp_history.{HistoryAggregates.AlarmsDaily}", $"wp_history.{HistoryAggregates.PropertyHourly}"]
                : PostgresTables.Of(PostgresProvider.EmbeddedSql("continuous_aggregates.sql")), ct).ConfigureAwait(false);
            return;
        }

        if (!timescale)
        {
            await ExecuteAsync(connection, transaction, PostgresProvider.EmbeddedSql("continuous_aggregates.sql"), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        await ExecuteAsync(connection, transaction, $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS wp_history.{HistoryAggregates.EventsHourly}
            WITH (timescaledb.continuous) AS
            SELECT time_bucket('1 hour', time) AS bucket, location_id, kind, severity, count(*) AS count
            FROM wp_history.events GROUP BY 1, 2, 3, 4
            WITH NO DATA
            """, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"""
            SELECT add_continuous_aggregate_policy('wp_history.{HistoryAggregates.EventsHourly}',
                start_offset => INTERVAL '3 hours', end_offset => INTERVAL '1 hour', schedule_interval => INTERVAL '15 minutes', if_not_exists => true)
            """, ct).ConfigureAwait(false);

        await ExecuteAsync(connection, transaction, $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS wp_history.{HistoryAggregates.AlarmsDaily}
            WITH (timescaledb.continuous) AS
            SELECT time_bucket('1 day', time) AS bucket, location_id, rule_key, priority_final,
                   count(*) AS raised_count,
                   count(*) FILTER (WHERE acknowledged_at IS NOT NULL) AS acknowledged_count,
                   avg(EXTRACT(EPOCH FROM (acknowledged_at - time))) FILTER (WHERE acknowledged_at IS NOT NULL) AS avg_time_to_ack_seconds,
                   max(EXTRACT(EPOCH FROM (acknowledged_at - time))) FILTER (WHERE acknowledged_at IS NOT NULL) AS max_time_to_ack_seconds,
                   avg(EXTRACT(EPOCH FROM (closed_at - time))) FILTER (WHERE closed_at IS NOT NULL) AS avg_time_to_close_seconds,
                   count(*) FILTER (WHERE false_alarm) AS false_alarm_count
            FROM wp_history.alarms GROUP BY 1, 2, 3, 4
            WITH NO DATA
            """, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"""
            SELECT add_continuous_aggregate_policy('wp_history.{HistoryAggregates.AlarmsDaily}',
                start_offset => INTERVAL '3 days', end_offset => INTERVAL '1 hour', schedule_interval => INTERVAL '1 hour', if_not_exists => true)
            """, ct).ConfigureAwait(false);

        await ExecuteAsync(connection, transaction, $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS wp_history.{HistoryAggregates.PropertyHourly}
            WITH (timescaledb.continuous) AS
            SELECT time_bucket('1 hour', time) AS bucket, device_id, path, min(v_num) AS min, avg(v_num) AS avg, max(v_num) AS max,
                   last(v_num, time) AS last, count(*) AS count
            FROM wp_history.property_changes WHERE v_num IS NOT NULL GROUP BY 1, 2, 3
            WITH NO DATA
            """, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"""
            SELECT add_continuous_aggregate_policy('wp_history.{HistoryAggregates.PropertyHourly}',
                start_offset => INTERVAL '3 hours', end_offset => INTERVAL '1 hour', schedule_interval => INTERVAL '15 minutes', if_not_exists => true)
            """, ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryJob>?> GetPolicyJobsAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Asked once: the collection every few seconds then costs one query.
        _policyJobs ??= await IsTimescaleAsync(connection, ct).ConfigureAwait(false);
        if (_policyJobs == false)
        {
            return null;
        }

        // Ages are computed by the database, so that a node clock cannot make a job late. job_errors shows its rows only to
        // the job owner: for another user the code and the age of a job that never succeeded are missing, the failures are not.
        const string Jobs = """
            SELECT j.proc_name::text, j.hypertable_name::text, j.scheduled, extract(epoch FROM j.schedule_interval)::float8,
                   extract(epoch FROM now() - coalesce(nullif(s.last_successful_finish, '-infinity'), e.first_start))::float8,
                   greatest(coalesce(s.consecutive_failures, 0), coalesce(s.consecutive_crashes, 0)), e.code,
                   CASE WHEN r.due IS NOT NULL THEN greatest(0, extract(epoch FROM now() - greatest(r.due, pg_postmaster_start_time())))::float8 END
            FROM timescaledb_information.jobs j
            LEFT JOIN _timescaledb_internal.bgw_job_stat s ON s.job_id = j.job_id
            LEFT JOIN LATERAL (
                SELECT min(start_time) AS first_start, (array_agg(sqlerrcode ORDER BY start_time DESC))[1] AS code
                FROM timescaledb_information.job_errors
                WHERE job_id = j.job_id AND s.consecutive_failures > 0) e ON true
            CROSS JOIN LATERAL (
                SELECT CASE WHEN coalesce(s.consecutive_failures, 0) > 0
                            THEN coalesce(nullif(s.last_successful_finish, '-infinity'), e.first_start)
                            ELSE nullif(s.next_start, '-infinity') END AS due) r
            WHERE j.hypertable_schema = 'wp_history'
              AND j.proc_name IN ('policy_retention', 'policy_compression', 'policy_refresh_continuous_aggregate')
            """;
        await using var command = new NpgsqlCommand(Jobs, connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var jobs = new List<HistoryJob>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = reader.GetString(0) switch
            {
                "policy_retention" => HistoryJobKind.Retention,
                "policy_compression" => HistoryJobKind.Compression,
                _ => HistoryJobKind.Aggregates,
            };
            var failures = reader.GetInt32(5);
            jobs.Add(new HistoryJob(
                kind,
                reader.GetString(1),
                reader.GetBoolean(2),
                TimeSpan.FromSeconds(reader.GetDouble(3)),
                reader.IsDBNull(4) ? null : TimeSpan.FromSeconds(reader.GetDouble(4)),
                failures,
                failures == 0 || reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : TimeSpan.FromSeconds(reader.GetDouble(7))));
        }

        return jobs;
    }

    public async Task<IReadOnlyDictionary<string, long>> RefreshAggregatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (await IsTimescaleAsync(connection, ct).ConfigureAwait(false))
        {
            // Continuous aggregates refresh themselves through their policy.
            return new Dictionary<string, long>(StringComparer.Ordinal);
        }

        var written = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [HistoryAggregates.EventsHourly] = await RefreshEventsHourlyAsync(connection, now, ct).ConfigureAwait(false),
            [HistoryAggregates.AlarmsDaily] = await RefreshAlarmsDailyAsync(connection, now, ct).ConfigureAwait(false),
            [HistoryAggregates.PropertyHourly] = await RefreshPropertyHourlyAsync(connection, now, ct).ConfigureAwait(false),
        };
        return written;
    }

    public async Task<IReadOnlyDictionary<string, long>> GetTableSizesAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var sizes = await IsTimescaleAsync(connection, ct).ConfigureAwait(false)
            ? """
              SELECT coalesce(
                hypertable_size((SELECT format('%I.%I', materialization_hypertable_schema, materialization_hypertable_name)::regclass
                                 FROM timescaledb_information.continuous_aggregates WHERE format('%I.%I', view_schema, view_name) = @name)),
                hypertable_size((SELECT format('%I.%I', hypertable_schema, hypertable_name)::regclass
                                 FROM timescaledb_information.hypertables WHERE format('%I.%I', hypertable_schema, hypertable_name) = @name)),
                pg_total_relation_size(@name::regclass))
              """
            : "SELECT coalesce((SELECT sum(pg_total_relation_size(relid)) FROM pg_partition_tree(@name::regclass)), pg_total_relation_size(@name::regclass))";
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in _tables.Concat(_aggregateTables))
        {
            // The rows are in the chunks or partitions, those of an aggregate in a table of its own: the relation itself is empty.
            await using var command = new NpgsqlCommand(sizes, connection);
            command.Parameters.AddWithValue("name", $"wp_history.{table}");
            try
            {
                result[table] = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (PostgresException ex) when (string.Equals(ex.SqlState, "42P01", StringComparison.Ordinal))
            {
                // The table (an aggregate that was never created, or a hypertable reported through its chunks) is not there yet.
            }
        }

        return result;
    }

    /// <summary>Recomputes the window since the watermark (minus a safety margin for late alarm updates), oldest to <paramref name="now"/> minus lag.</summary>
    private static async Task<long> RefreshEventsHourlyAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken ct)
    {
        var (from, to) = await WindowAsync(connection, HistoryAggregates.EventsHourly, now, TimeSpan.FromMinutes(5), TimeSpan.FromHours(3), ct).ConfigureAwait(false);
        if (to <= from)
        {
            return 0;
        }

        const string Sql = """
            INSERT INTO wp_history.events_hourly (bucket, location_id, kind, severity, count)
            SELECT date_bin('1 hour', time, TIMESTAMPTZ '2000-01-01'), location_id, kind, severity, count(*)
            FROM wp_history.events WHERE time >= @from AND time < @to GROUP BY 1, 2, 3, 4
            ON CONFLICT (bucket, location_id, kind, severity) DO UPDATE SET count = EXCLUDED.count
            """;
        var rows = await ExecuteWindowAsync(connection, Sql, from, to, ct).ConfigureAwait(false);
        await AdvanceWatermarkAsync(connection, HistoryAggregates.EventsHourly, to, ct).ConfigureAwait(false);
        return rows;
    }

    private static async Task<long> RefreshAlarmsDailyAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken ct)
    {
        var (from, to) = await WindowAsync(connection, HistoryAggregates.AlarmsDaily, now, TimeSpan.FromHours(1), TimeSpan.FromDays(3), ct).ConfigureAwait(false);
        if (to <= from)
        {
            return 0;
        }

        const string Sql = """
            INSERT INTO wp_history.alarms_daily (bucket, location_id, rule_key, priority_final, raised_count, acknowledged_count,
                avg_time_to_ack_seconds, max_time_to_ack_seconds, avg_time_to_close_seconds, false_alarm_count)
            SELECT date_bin('1 day', time, TIMESTAMPTZ '2000-01-01'), location_id, rule_key, priority_final,
                   count(*),
                   count(*) FILTER (WHERE acknowledged_at IS NOT NULL),
                   avg(EXTRACT(EPOCH FROM (acknowledged_at - time))) FILTER (WHERE acknowledged_at IS NOT NULL),
                   max(EXTRACT(EPOCH FROM (acknowledged_at - time))) FILTER (WHERE acknowledged_at IS NOT NULL),
                   avg(EXTRACT(EPOCH FROM (closed_at - time))) FILTER (WHERE closed_at IS NOT NULL),
                   count(*) FILTER (WHERE false_alarm)
            FROM wp_history.alarms WHERE time >= @from AND time < @to GROUP BY 1, 2, 3, 4
            ON CONFLICT (bucket, location_id, rule_key, priority_final) DO UPDATE SET
                raised_count = EXCLUDED.raised_count, acknowledged_count = EXCLUDED.acknowledged_count,
                avg_time_to_ack_seconds = EXCLUDED.avg_time_to_ack_seconds, max_time_to_ack_seconds = EXCLUDED.max_time_to_ack_seconds,
                avg_time_to_close_seconds = EXCLUDED.avg_time_to_close_seconds, false_alarm_count = EXCLUDED.false_alarm_count
            """;
        var rows = await ExecuteWindowAsync(connection, Sql, from, to, ct).ConfigureAwait(false);
        await AdvanceWatermarkAsync(connection, HistoryAggregates.AlarmsDaily, to, ct).ConfigureAwait(false);
        return rows;
    }

    private static async Task<long> RefreshPropertyHourlyAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken ct)
    {
        var (from, to) = await WindowAsync(connection, HistoryAggregates.PropertyHourly, now, TimeSpan.FromMinutes(5), TimeSpan.FromHours(3), ct).ConfigureAwait(false);
        if (to <= from)
        {
            return 0;
        }

        const string Sql = """
            INSERT INTO wp_history.property_hourly (bucket, device_id, path, min, avg, max, last, count)
            SELECT date_bin('1 hour', time, TIMESTAMPTZ '2000-01-01'), device_id, path, min(v_num), avg(v_num), max(v_num),
                   (array_agg(v_num ORDER BY time DESC))[1], count(*)
            FROM wp_history.property_changes WHERE v_num IS NOT NULL AND time >= @from AND time < @to GROUP BY 1, 2, 3
            ON CONFLICT (bucket, device_id, path) DO UPDATE SET min = EXCLUDED.min, avg = EXCLUDED.avg, max = EXCLUDED.max, last = EXCLUDED.last, count = EXCLUDED.count
            """;
        var rows = await ExecuteWindowAsync(connection, Sql, from, to, ct).ConfigureAwait(false);
        await AdvanceWatermarkAsync(connection, HistoryAggregates.PropertyHourly, to, ct).ConfigureAwait(false);
        return rows;
    }

    private static async Task<long> ExecuteWindowAsync(NpgsqlConnection connection, string sql, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = from.UtcDateTime });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = to.UtcDateTime });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The window to (re)compute: from the watermark minus a margin (late updates, e.g. an alarm acknowledged after its bucket), to <paramref name="now"/> minus <paramref name="lag"/>; empty before the first margin's worth of history.</summary>
    private static async Task<(DateTimeOffset From, DateTimeOffset To)> WindowAsync(NpgsqlConnection connection, string name, DateTimeOffset now, TimeSpan lag, TimeSpan margin, CancellationToken ct)
    {
        DateTimeOffset? watermark = null;
        await using (var select = new NpgsqlCommand("SELECT watermark FROM wp_history.aggregate_watermarks WHERE name = @name", connection))
        {
            select.Parameters.AddWithValue("name", name);
            if (await select.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime stored)
            {
                watermark = new DateTimeOffset(DateTime.SpecifyKind(stored, DateTimeKind.Utc), TimeSpan.Zero);
            }
        }

        return HistoryAggregateWindow.Compute(watermark, now, lag, margin);
    }

    private static async Task AdvanceWatermarkAsync(NpgsqlConnection connection, string name, DateTimeOffset watermark, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO wp_history.aggregate_watermarks (name, watermark) VALUES (@name, @watermark) ON CONFLICT (name) DO UPDATE SET watermark = EXCLUDED.watermark",
            connection);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.Add(new NpgsqlParameter("watermark", NpgsqlDbType.TimestampTz) { Value = watermark.UtcDateTime });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the retention policy only when its limit changed: removing a policy stops its running job and erases its run statistics.
    /// The advisory lock serialises the nodes, which otherwise delete the same job at once. No limit: no policy, the archive drops.
    /// </summary>
    /// <returns>How many chunks went with the new limit.</returns>
    private static async Task<int> ApplyRetentionPolicyAsync(NpgsqlConnection connection, string table, int retentionDays, bool archived, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({RetentionLock})", ct).ConfigureAwait(false);
        int? days = _tables.Contains(table, StringComparer.Ordinal) && (archived || await IsArchivedAsync(connection, transaction, ct).ConfigureAwait(false)) ? null : retentionDays;
        const string Unchanged = """
            SELECT (SELECT (config->>'drop_after')::interval FROM timescaledb_information.jobs
            WHERE hypertable_schema = 'wp_history' AND hypertable_name = @table AND proc_name = 'policy_retention')
              IS NOT DISTINCT FROM make_interval(days => @days)
            """;
        await using (var command = new NpgsqlCommand(Unchanged, connection, transaction))
        {
            command.Parameters.AddWithValue("table", table);
            command.Parameters.Add(new NpgsqlParameter("days", NpgsqlDbType.Integer) { Value = (object?)days ?? DBNull.Value });
            if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return 0;
            }
        }

        var dropped = 0;
        await ExecuteAsync(connection, transaction, $"SELECT remove_retention_policy('wp_history.{table}', if_exists => true)", ct).ConfigureAwait(false);
        if (days is not null)
        {
            await ExecuteAsync(connection, transaction, $"SELECT add_retention_policy('wp_history.{table}', INTERVAL '{days} days')", ct).ConfigureAwait(false);
            dropped = await DropOldChunksAsync(connection, transaction, table, days.Value, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return dropped;
    }

    /// <summary>
    /// Drops what a new limit makes too old in the transaction that sets it: the job of the policy starts when TimescaleDB has a background worker free,
    /// which can take minutes on a busy server. The scheduler does not see the job before the commit, so the two never drop the same chunk. What cannot be
    /// dropped now is left to the job, which reports its failures (HLT §5).
    /// </summary>
    private static async Task<int> DropOldChunksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, int days, CancellationToken ct)
    {
        const string Savepoint = "drop_old_chunks";
        await transaction.SaveAsync(Savepoint, ct).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand($"SELECT count(*)::int FROM drop_chunks('wp_history.{table}', older_than => INTERVAL '{days} days')", connection, transaction);
            return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }
        catch (PostgresException)
        {
            await transaction.RollbackAsync(Savepoint, ct).ConfigureAwait(false);
            return 0;
        }
    }

    /// <summary>
    /// Sets the compression parameters only when they differ: the <c>ALTER TABLE</c> takes an exclusive lock, so it waits for a running
    /// compression job, and every read and write of the table waits behind it. When they do differ it waits <see cref="PolicyLockTimeout"/> at most.
    /// </summary>
    private async Task ApplyCompressionPlanAsync(NpgsqlConnection connection, HistoryCompression.Plan plan, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // The writers start after this pass, and everything that needs the table queues behind a waiting ALTER TABLE: give up quickly.
        await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('wp_history_compression'))", ct).ConfigureAwait(false);
        if (await gate.IsNewerAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        const string Unchanged = """
            SELECT count(*) = 2
               AND count(*) FILTER (WHERE attname = @segmentBy AND segmentby_column_index = 1) = 1
               AND count(*) FILTER (WHERE attname = 'time' AND orderby_column_index = 1 AND NOT orderby_asc) = 1
            FROM timescaledb_information.compression_settings
            WHERE hypertable_schema = 'wp_history' AND hypertable_name = @table
            """;
        bool unchanged;
        await using (var command = new NpgsqlCommand(Unchanged, connection, transaction))
        {
            command.Parameters.AddWithValue("table", plan.Table);
            command.Parameters.AddWithValue("segmentBy", plan.SegmentBy);
            unchanged = (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        if (!unchanged)
        {
            await ExecuteAsync(
                connection,
                transaction,
                $"ALTER TABLE wp_history.{plan.Table} SET (timescaledb.compress, timescaledb.compress_segmentby = '{plan.SegmentBy}', timescaledb.compress_orderby = 'time DESC')",
                ct).ConfigureAwait(false);
        }

        await ExecuteAsync(
            connection,
            transaction,
            $"SELECT add_compression_policy('wp_history.{plan.Table}', INTERVAL '{plan.AfterDays} days', if_not_exists => true)",
            ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsTimescaleAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var probe = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'timescaledb')", connection);
        return (bool)(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static async Task<IReadOnlyList<HistoryPartitionInfo>> ExistingPartitionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent
            JOIN pg_namespace n ON n.oid = p.relnamespace WHERE n.nspname = 'wp_history' AND p.relname = @table
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("table", table);
        var result = new List<HistoryPartitionInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (HistoryPartitionPlanner.Parse(table, reader.GetString(0)) is { } info)
            {
                result.Add(info);
            }
        }

        return result;
    }

    private static int Days(TimeSpan retention) => Math.Max(1, (int)Math.Round(retention.TotalDays, MidpointRounding.AwayFromZero));
}
