using System.Data.Common;
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

internal sealed partial class PostgresHistoryStore
{
    private const string QueryTimedOut = "57014";
    private const string UndefinedTable = "42P01";

    public async Task<IReadOnlyList<HistoryEventRow>> QueryEventsAsync(HistoryEventFilter f, int limit, TimeSpan timeout, CancellationToken ct)
    {
        var q = EventFilter(f);
        q.Keyset(f.After, f.Descending);
        var sql = $"SELECT {SelectEvents} FROM wp_history.events{q.WhereSql} ORDER BY time {Direction(f.Descending)}, id {Direction(f.Descending)} LIMIT @limit";
        q.Param("limit", limit, NpgsqlDbType.Integer);
        return await ReadAsync(sql, q, timeout, ReadEvent, ct).ConfigureAwait(false);
    }

    /// <summary>The conditions of an alarm filter, what the reader may see included; without its position.</summary>
    private static QueryBuilder AlarmFilter(HistoryAlarmFilter f)
    {
        var q = new QueryBuilder();
        q.Where("time >= @from AND time < @to", ("from", Utc(f.From), NpgsqlDbType.TimestampTz), ("to", Utc(f.To), NpgsqlDbType.TimestampTz));
        if (f.RuleIds is { Count: > 0 })
        {
            q.Where("rule_id = ANY(@ruleIds)", ("ruleIds", f.RuleIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.RuleKeys is { Count: > 0 })
        {
            q.Where("rule_key = ANY(@ruleKeys)", ("ruleKeys", f.RuleKeys.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        if (f.Sources is { Count: > 0 })
        {
            q.Where("source_id = ANY(@sources)", ("sources", f.Sources.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.States is { Count: > 0 })
        {
            q.Where("state = ANY(@states)", ("states", f.States.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Smallint));
        }

        if (f.MinPriority is { } priority)
        {
            q.Where("priority_final >= @minPriority", ("minPriority", priority, NpgsqlDbType.Integer));
        }

        if (f.MaxPriority is { } maxPriority)
        {
            q.Where("priority_final <= @maxPriority", ("maxPriority", maxPriority, NpgsqlDbType.Integer));
        }

        if (f.Id is { } id)
        {
            q.Where("id = @id", ("id", id, NpgsqlDbType.Uuid));
        }

        if (f.VisibleRules is not null)
        {
            q.Where("rule_id = ANY(@visibleRules)", ("visibleRules", f.VisibleRules.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.HiddenRules is { Count: > 0 })
        {
            q.Where("rule_id <> ALL(@hiddenRules)", ("hiddenRules", f.HiddenRules.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.FalseAlarm is { } falseAlarm)
        {
            q.Where("false_alarm IS NOT DISTINCT FROM @falseAlarm", ("falseAlarm", falseAlarm, NpgsqlDbType.Boolean));
        }

        if (f.LocationsSubtree is { Count: > 0 })
        {
            q.Where("location_ids && @subtree", ("subtree", f.LocationsSubtree.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        q.Scope(f.Scope, "source_id");
        q.Parts(f.Parts, "source_id");
        return q;
    }

    public async Task<IReadOnlyList<HistoryAlarmRow>> QueryAlarmsAsync(HistoryAlarmFilter f, int limit, TimeSpan timeout, CancellationToken ct)
    {
        var q = AlarmFilter(f);
        q.Keyset(f.After, f.Descending);
        var sql = $"SELECT {_selectAlarms} FROM wp_history.alarms{q.WhereSql} ORDER BY time {Direction(f.Descending)}, id {Direction(f.Descending)} LIMIT @limit";
        q.Param("limit", limit, NpgsqlDbType.Integer);
        return await ReadAsync(sql, q, timeout, ReadAlarm, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryAlarmTimelineRow>> GetAlarmTimelineAsync(Guid alarmId, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Param("alarm", alarmId, NpgsqlDbType.Uuid);
        return await ReadAsync(
            "SELECT time, alarm_id, record_id, kind, actor_user, actor_session, client_kind, body::text FROM wp_history.alarm_timeline WHERE alarm_id = @alarm ORDER BY time, record_id",
            q,
            timeout,
            r => new HistoryAlarmTimelineRow(
                Time(r, 0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), Nullable<Guid>(r, 4), Nullable<Guid>(r, 5), Nullable<short>(r, 6), r.GetString(7)),
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryCommandRow>> QueryCommandsAsync(HistoryCommandFilter f, int limit, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Where("time >= @from AND time < @to", ("from", Utc(f.From), NpgsqlDbType.TimestampTz), ("to", Utc(f.To), NpgsqlDbType.TimestampTz));
        if (f.Devices is { Count: > 0 })
        {
            q.Where("device_id = ANY(@devices)", ("devices", f.Devices.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.IssuerUser is { } user)
        {
            q.Where("issuer_user = @issuer", ("issuer", user, NpgsqlDbType.Uuid));
        }

        if (f.Issuers is { } issuers)
        {
            q.Where("issuer_user = ANY(@issuers)", ("issuers", issuers.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.States is { Count: > 0 })
        {
            q.Where("state = ANY(@states)", ("states", f.States.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Smallint));
        }

        if (f.Path is not null)
        {
            q.Where("path = @path", ("path", f.Path, NpgsqlDbType.Text));
        }

        if (f.MinRisk is { } risk)
        {
            q.Where("risk >= @minRisk", ("minRisk", risk, NpgsqlDbType.Smallint));
        }

        if (f.LocationsSubtree is { Count: > 0 })
        {
            q.Where("location_ids && @subtree", ("subtree", f.LocationsSubtree.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        q.Scope(f.Scope, "device_id", f.OwnUser is null ? null : "issuer_user = @ownUser");
        if (f.OwnUser is { } own)
        {
            q.Param("ownUser", own, NpgsqlDbType.Uuid);
        }

        q.Keyset(f.After, f.Descending);
        var sql = $"SELECT {SelectCommands} FROM wp_history.commands{q.WhereSql} ORDER BY time {Direction(f.Descending)}, id {Direction(f.Descending)} LIMIT @limit";
        q.Param("limit", limit, NpgsqlDbType.Integer);
        return await ReadAsync(sql, q, timeout, ReadCommand, ct).ConfigureAwait(false);
    }

    /// <summary>After this an hour of <c>property_hourly</c> does not change any more: what a refresh looks back (spec HIS §10).</summary>
    private const string AggregateSettles = "INTERVAL '3 hours'";

    public async Task<IReadOnlyList<HistorySeriesRow>> QuerySeriesAsync(HistorySeriesRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Param("device", request.DeviceId, NpgsqlDbType.Uuid);
        q.Param("path", request.Path, NpgsqlDbType.Text);
        q.Param("from", Utc(request.From), NpgsqlDbType.TimestampTz);
        q.Param("to", Utc(request.To), NpgsqlDbType.TimestampTz);
        q.Param("limit", request.Limit, NpgsqlDbType.Integer);
        const string filter = "WHERE device_id = @device AND path = @path AND time >= @from AND time < @to";
        if (request.Bucket is not { } bucket)
        {
            return await ReadAsync(
                $"SELECT time, v_num, v_text, v_bool, v_json::text FROM wp_history.property_changes {filter} ORDER BY time, record_id LIMIT @limit",
                q,
                timeout,
                r => new HistorySeriesRow(Time(r, 0), Nullable<decimal>(r, 1), r.IsDBNull(2) ? null : r.GetString(2), Nullable<bool>(r, 3), r.IsDBNull(4) ? null : r.GetString(4), null, null, null, 1),
                ct).ConfigureAwait(false);
        }

        if (HistoryAggregates.CanRouteSeries(bucket))
        {
            try
            {
                return await QuerySeriesFromHourlyAsync(request, bucket, timeout, ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (string.Equals(ex.SqlState, UndefinedTable, StringComparison.Ordinal))
            {
                // The aggregate has not been created yet (EnsureAggregatesSchemaAsync has not run on this database): read the raw table instead.
            }
        }

        q.Param("bucket", bucket, NpgsqlDbType.Interval);
        q.Param("origin", _binOrigin, NpgsqlDbType.TimestampTz);
        return await ReadAsync(
            $"SELECT date_bin(@bucket, time, @origin) AS b, min(v_num), avg(v_num), max(v_num), count(*), {LastNumber}, max(time) FROM wp_history.property_changes {filter} GROUP BY 1 ORDER BY 1 LIMIT @limit",
            q,
            timeout,
            SeriesBucket,
            ct).ConfigureAwait(false);
    }

    /// <summary>The number of the last row of a group; null when it has none or its quality was not good.</summary>
    private const string LastNumber = "(array_agg(CASE WHEN quality = 0 THEN v_num END ORDER BY time DESC, record_id DESC))[1]";

    /// <summary>
    /// Serves a bucketed series of 1 h or a multiple of it from <c>property_hourly</c> (spec HIS §10): the hours are re-aggregated, weighting the
    /// average by each hour's own count, so the result matches computing it from raw rows. An hour the aggregate does not have is read from the raw
    /// table: the last hours, which it gets later, those the period covers in part, and those whose rows came after it was refreshed. All runs of
    /// such hours are read by one statement, each through the index; an hour without rows costs a look into it.
    /// </summary>
    private async Task<IReadOnlyList<HistorySeriesRow>> QuerySeriesFromHourlyAsync(HistorySeriesRequest request, TimeSpan bucket, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Param("device", request.DeviceId, NpgsqlDbType.Uuid);
        q.Param("path", request.Path, NpgsqlDbType.Text);
        q.Param("from", Utc(request.From), NpgsqlDbType.TimestampTz);
        q.Param("to", Utc(request.To), NpgsqlDbType.TimestampTz);
        q.Param("limit", request.Limit, NpgsqlDbType.Integer);
        q.Param("bucket", bucket, NpgsqlDbType.Interval);
        q.Param("origin", _binOrigin, NpgsqlDbType.TimestampTz);
        return await ReadAsync(
            $"""
            WITH hours AS MATERIALIZED (
              SELECT bucket, min, avg, max, last, count, bucket AS last_at FROM wp_history.{HistoryAggregates.PropertyHourly}
              WHERE device_id = @device AND path = @path AND bucket >= @from AND bucket <= least(@to, now() - {AggregateSettles}) - INTERVAL '1 hour'
                AND NOT EXISTS (SELECT 1 FROM wp_history.value_gaps g -- the exact time of its last value matters then
                                WHERE g.entity_id = @device AND g.path = '#moved' AND g.ended > bucket AND g.ended < bucket + INTERVAL '1 hour')),
            runs AS MATERIALIZED (
              SELECT greatest(min(h), @from) AS start, least(max(h) + INTERVAL '1 hour', @to) AS stop
              FROM (SELECT h, h - row_number() OVER (ORDER BY h) * INTERVAL '1 hour' AS run
                    FROM generate_series(date_bin('1 hour', @from, @origin), @to, INTERVAL '1 hour') h
                    WHERE h < @to AND NOT EXISTS (SELECT 1 FROM hours WHERE bucket = h)) missing
              GROUP BY run),
            raw AS (
              SELECT date_bin('1 hour', p.time, @origin) AS bucket, min(p.v_num) AS min, avg(p.v_num) AS avg, max(p.v_num) AS max,
                     {LastNumber} AS last, count(p.v_num) AS count, max(p.time) AS last_at
              FROM runs CROSS JOIN LATERAL (
                SELECT time, v_num, quality, record_id FROM wp_history.property_changes
                WHERE device_id = @device AND path = @path AND time >= runs.start AND time < runs.stop
                  AND time >= @from AND time < @to) p -- known when it is planned: only the chunks of the period are looked at
              GROUP BY 1 HAVING count(p.v_num) > 0)
            SELECT date_bin(@bucket, bucket, @origin) AS b, min(min), sum(avg * count) / sum(count), max(max), sum(count)::bigint,
                   (array_agg(last ORDER BY bucket DESC))[1], max(last_at)
            FROM (SELECT * FROM hours UNION ALL SELECT * FROM raw) one GROUP BY 1 ORDER BY 1 LIMIT @limit
            """,
            q, timeout, SeriesBucket, ct).ConfigureAwait(false);
    }

    private static HistorySeriesRow SeriesBucket(DbDataReader r) => new(
        Time(r, 0), null, null, null, null, Nullable<decimal>(r, 1), Nullable<decimal>(r, 2), Nullable<decimal>(r, 3), checked((int)r.GetInt64(4)),
        Nullable<decimal>(r, 5), Time(r, 6));

    public async Task<IReadOnlyList<HistoryAlarmStatsRow>> AlarmStatsAsync(HistoryAlarmStatsRequest request, TimeSpan timeout, CancellationToken ct)
    {
        if (request.Period is { } unknown && !HistoryAlarmStatsRequest.Periods.Contains(unknown))
        {
            throw new ArgumentException($"Unknown period '{unknown}'.", nameof(request));
        }

        var q = AlarmFilter(request.Filter);
        var groups = request.GroupBy.ToHashSet();
        List<string> keys = [];

        // Every column is always there, so that a row reads the same whatever it is grouped by; only the keys are grouped.
        string Key(bool wanted, string expression, string type)
        {
            if (!wanted)
            {
                return "NULL::" + type;
            }

            keys.Add(expression);
            return expression;
        }

        var period = request.Period is null ? "NULL::timestamptz" : Key(true, "date_trunc(@period, time, @zone)", "timestamptz");
        if (request.Period is not null)
        {
            q.Param("period", request.Period, NpgsqlDbType.Text);
            q.Param("zone", request.TimeZone, NpgsqlDbType.Text);
        }

        var rule = Key(groups.Contains(HistoryAlarmGroup.Rule), "rule_key", "text");
        var bySource = groups.Contains(HistoryAlarmGroup.Source);
        var source = Key(bySource, "source_id", "uuid");
        var location = Key(groups.Contains(HistoryAlarmGroup.Location), "location_id", "uuid");
        var band = Key(groups.Contains(HistoryAlarmGroup.Band), "width_bucket(priority_final, @bands) - 1", "integer");
        if (groups.Contains(HistoryAlarmGroup.Band))
        {
            q.Param("bands", request.Bands.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Integer);
        }

        var user = Key(groups.Contains(HistoryAlarmGroup.AcknowledgedBy), "acknowledged_by", "uuid");
        q.Param("limit", request.Limit, NpgsqlDbType.Integer);
        const string Acknowledge = "extract(epoch FROM acknowledged_at - time)::float8";
        const string Close = "extract(epoch FROM closed_at - time)::float8";
        var sql = $"""
            SELECT {period} AS period, {rule}, {source}, {(bySource ? "(array_agg(source_name ORDER BY time DESC))[1]" : "NULL::text")}, {location}, {band}, {user},
                   count(*) AS raised, count(acknowledged_at), count(closed_at), count(*) FILTER (WHERE false_alarm),
                   avg({Acknowledge}), percentile_cont(0.9) WITHIN GROUP (ORDER BY {Acknowledge}), max({Acknowledge}),
                   avg({Close}), percentile_cont(0.9) WITHIN GROUP (ORDER BY {Close})
            FROM wp_history.alarms{q.WhereSql}
            {(keys.Count == 0 ? "HAVING count(*) > 0" : "GROUP BY " + string.Join(", ", keys))}
            ORDER BY period NULLS FIRST, raised DESC{string.Concat(keys.Skip(request.Period is null ? 0 : 1).Select(k => ", " + k))}
            LIMIT @limit
            """;
        return await ReadAsync(sql, q, timeout, r => new HistoryAlarmStatsRow(
            r.IsDBNull(0) ? null : Time(r, 0), Text(r, 1), Uuid(r, 2), Text(r, 3), Uuid(r, 4), r.IsDBNull(5) ? null : r.GetInt32(5), Uuid(r, 6),
            r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), Seconds(r, 11), Seconds(r, 12), Seconds(r, 13), Seconds(r, 14), Seconds(r, 15)), ct).ConfigureAwait(false);

        static string? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        static Guid? Uuid(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);
        static double? Seconds(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
    }

    public async Task<IReadOnlyList<HistoryEventStatsRow>> EventStatsAsync(HistoryEventStatsRequest request, TimeSpan timeout, CancellationToken ct)
    {
        if (request.Period is { } unknown && !HistoryAlarmStatsRequest.Periods.Contains(unknown))
        {
            throw new ArgumentException($"Unknown period '{unknown}'.", nameof(request));
        }

        var q = EventFilter(request.Filter);
        if (request.SourcesOnly)
        {
            q.Where("entity_id IS NOT NULL");
        }

        List<string> keys = [];
        if (request.Period is not null)
        {
            q.Param("period", request.Period, NpgsqlDbType.Text);
            q.Param("zone", request.TimeZone, NpgsqlDbType.Text);
            keys.Add("date_trunc(@period, time, @zone)");
        }

        var period = keys.FirstOrDefault() ?? "NULL::timestamptz";
        string Key(HistoryEventGroup group, string column, string type)
        {
            if (!request.GroupBy.Contains(group))
            {
                return "NULL::" + type;
            }

            keys.Add(column);
            return column;
        }

        var columns = string.Join(", ", Key(HistoryEventGroup.Kind, "kind", "text"), Key(HistoryEventGroup.Category, "category", "smallint"),
            Key(HistoryEventGroup.Severity, "severity", "smallint"), Key(HistoryEventGroup.Location, "location_id", "uuid"), Key(HistoryEventGroup.Source, "entity_id", "uuid"));
        var name = request.GroupBy.Contains(HistoryEventGroup.Source) ? "(array_agg(source_name ORDER BY time DESC))[1]" : "NULL::text";
        q.Param("limit", request.Limit, NpgsqlDbType.Integer);
        var sql = $"""
            SELECT {period} AS period, {columns}, count(*) AS n, {name}
            FROM wp_history.events{q.WhereSql}
            {(keys.Count == 0 ? "HAVING count(*) > 0" : "GROUP BY " + string.Join(", ", keys))}
            ORDER BY period NULLS FIRST, n DESC{string.Concat(keys.Skip(request.Period is null ? 0 : 1).Select(k => ", " + k))}
            LIMIT @limit
            """;
        return await ReadAsync(sql, q, timeout, r => new HistoryEventStatsRow(
            r.IsDBNull(0) ? null : Time(r, 0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetInt16(2),
            r.IsDBNull(3) ? null : r.GetInt16(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetInt64(6), r.IsDBNull(5) ? null : r.GetGuid(5),
            r.IsDBNull(7) ? null : r.GetString(7)), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HistoryBucketRow>> CountAsync(HistoryCountRequest request, TimeSpan timeout, CancellationToken ct)
    {
        if (!HistoryCountColumns.TryGetColumns(request.Table, out var columns))
        {
            throw new ArgumentException($"Unknown history table '{request.Table}'.", nameof(request));
        }

        foreach (var column in request.GroupBy.Concat(request.Filters.Select(f => f.Column)))
        {
            if (!columns.ContainsKey(column))
            {
                throw new ArgumentException($"Column '{column}' is not whitelisted for {request.Table}.", nameof(request));
            }
        }

        // The aggregates carry only location_id, not the ancestor chain or the source/device id, so they can serve only an
        // unrestricted (no scope) request; a scoped one always falls back to the raw table below.
        if (request.Scope.LocationIds is null && request.Scope.EntityIds is null
            && HistoryAggregates.TryRouteCount(request.Table, request.Bucket, request.GroupBy, [.. request.Filters.Select(f => f.Column)], out var aggregate))
        {
            try
            {
                return await CountFromAggregateAsync(aggregate, request, timeout, ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (string.Equals(ex.SqlState, UndefinedTable, StringComparison.Ordinal))
            {
                // The aggregate has not been created yet (EnsureAggregatesSchemaAsync has not run on this database): read the raw table instead.
            }
        }

        var q = new QueryBuilder();
        q.Where("time >= @from AND time < @to", ("from", Utc(request.From), NpgsqlDbType.TimestampTz), ("to", Utc(request.To), NpgsqlDbType.TimestampTz));
        var n = 0;
        foreach (var filter in request.Filters)
        {
            var name = "f" + (n++).ToString(CultureInfo.InvariantCulture);
            q.Where($"{filter.Column}::text = ANY(@{name})", (name, filter.Values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        q.Scope(request.Scope, request.Table switch { "alarms" => "source_id", "commands" => "device_id", _ => "entity_id" });
        q.Param("bucket", request.Bucket, NpgsqlDbType.Interval);
        q.Param("origin", _binOrigin, NpgsqlDbType.TimestampTz);
        var groups = request.GroupBy.Distinct(StringComparer.Ordinal).ToList();
        var select = new StringBuilder("date_bin(@bucket, time, @origin) AS bucket");
        foreach (var g in groups)
        {
            select.Append(", ").Append(g).Append("::text AS ").Append(g);
        }

        select.Append(", count(*) AS n");
        var groupBy = new StringBuilder("1");
        for (var i = 0; i < groups.Count; i++)
        {
            groupBy.Append(", ").Append((i + 2).ToString(CultureInfo.InvariantCulture));
        }

        return await ReadAsync(
            $"SELECT {select} FROM wp_history.{request.Table}{q.WhereSql} GROUP BY {groupBy} ORDER BY {groupBy}",
            q,
            timeout,
            r =>
            {
                var group = new Dictionary<string, string?>(StringComparer.Ordinal);
                for (var i = 0; i < groups.Count; i++)
                {
                    group[groups[i]] = r.IsDBNull(i + 1) ? null : r.GetString(i + 1);
                }

                return new HistoryBucketRow(Time(r, 0), group, r.GetInt64(groups.Count + 1));
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Answers an unrestricted count request from <paramref name="aggregate"/> (spec HIS §10) instead of the raw table.</summary>
    private async Task<IReadOnlyList<HistoryBucketRow>> CountFromAggregateAsync(string aggregate, HistoryCountRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Where("bucket >= @from AND bucket < @to", ("from", Utc(request.From), NpgsqlDbType.TimestampTz), ("to", Utc(request.To), NpgsqlDbType.TimestampTz));
        var n = 0;
        foreach (var filter in request.Filters)
        {
            var name = "f" + (n++).ToString(CultureInfo.InvariantCulture);
            q.Where($"{filter.Column}::text = ANY(@{name})", (name, filter.Values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        q.Param("bucket", request.Bucket, NpgsqlDbType.Interval);
        q.Param("origin", _binOrigin, NpgsqlDbType.TimestampTz);
        var groups = request.GroupBy.Distinct(StringComparer.Ordinal).ToList();
        var valueColumn = aggregate == HistoryAggregates.EventsHourly ? "count" : "raised_count";
        var select = new StringBuilder("date_bin(@bucket, bucket, @origin) AS b");
        foreach (var g in groups)
        {
            select.Append(", ").Append(g).Append("::text AS ").Append(g);
        }

        select.Append(", sum(").Append(valueColumn).Append(") AS n");
        var groupBy = new StringBuilder("1");
        for (var i = 0; i < groups.Count; i++)
        {
            groupBy.Append(", ").Append((i + 2).ToString(CultureInfo.InvariantCulture));
        }

        return await ReadAsync(
            $"SELECT {select} FROM wp_history.{aggregate}{q.WhereSql} GROUP BY {groupBy} ORDER BY {groupBy}",
            q,
            timeout,
            r =>
            {
                var group = new Dictionary<string, string?>(StringComparer.Ordinal);
                for (var i = 0; i < groups.Count; i++)
                {
                    group[groups[i]] = r.IsDBNull(i + 1) ? null : r.GetString(i + 1);
                }

                return new HistoryBucketRow(Time(r, 0), group, r.GetInt64(groups.Count + 1));
            },
            ct).ConfigureAwait(false);
    }

    private const string SelectEvents =
        "time, id, seq, kind, category, severity, source_time, entity_id, entity_kind, server_id, location_id, location_ids, type_id, tag_keys, " +
        "origin_type, origin_id, payload::text, personal::text, person_refs, title_key, title_args::text, source_name, location_names, correlation::text";

    private static readonly string _selectAlarms = AlarmColumns.Replace("\"owner\"", "\"owner\"::text", StringComparison.Ordinal);

    private const string SelectCommands =
        "time, id, seq, group_id, device_id, device_name, location_ids, path, arguments::text, issuer::text, issuer_user, reason, risk, priority, state, failure::text, " +
        "queued_at, dispatched_at, completed_at, verified_at, attempt, approval::text, correlation::text";

    private static DateTime Utc(DateTimeOffset value) => value.UtcDateTime;

    private static string Direction(bool descending) => descending ? "DESC" : "ASC";

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static DateTimeOffset Time(DbDataReader r, int i) => new(DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc), TimeSpan.Zero);

    private static DateTimeOffset? NullableTime(DbDataReader r, int i) => r.IsDBNull(i) ? null : Time(r, i);

    private static T? Nullable<T>(DbDataReader r, int i)
        where T : struct => r.IsDBNull(i) ? null : r.GetFieldValue<T>(i);

    private static string? Text(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static Guid[]? GuidArray(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<Guid[]>(i);

    private static string[]? TextArray(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<string[]>(i);

    private static HistoryPropertyRow ReadProperty(DbDataReader r) => new(
        Time(r, 0), r.GetGuid(1), r.GetString(2), Nullable<decimal>(r, 3), Text(r, 4), Nullable<bool>(r, 5), Text(r, 6), r.GetInt16(7), NullableTime(r, 8), r.GetGuid(9));

    private static HistoryEventRow ReadEvent(DbDataReader r) => new(
        Time(r, 0), r.GetGuid(1), r.GetInt64(2), r.GetString(3), r.GetInt16(4), r.GetInt16(5), NullableTime(r, 6), Nullable<Guid>(r, 7), Nullable<short>(r, 8),
        Nullable<Guid>(r, 9), Nullable<Guid>(r, 10), GuidArray(r, 11), Text(r, 12), TextArray(r, 13), r.GetInt16(14), Nullable<Guid>(r, 15), r.GetString(16),
        Text(r, 17), TextArray(r, 18), r.GetString(19), r.GetString(20), Text(r, 21), TextArray(r, 22), Text(r, 23));

    private static HistoryAlarmRow ReadAlarm(DbDataReader r) => new(
        Time(r, 0), r.GetGuid(1), r.GetInt64(2), r.GetGuid(3), r.GetString(4), r.GetInt64(5), Nullable<Guid>(r, 6), Nullable<short>(r, 7), Text(r, 8), Nullable<Guid>(r, 9),
        GuidArray(r, 10), Text(r, 11), TextArray(r, 12), r.GetInt16(13), r.GetInt32(14), r.GetInt32(15), r.GetInt32(16), Time(r, 17), NullableTime(r, 18),
        Nullable<Guid>(r, 19), NullableTime(r, 20), NullableTime(r, 21), Nullable<Guid>(r, 22), Text(r, 23), Text(r, 24), r.GetInt32(25), Nullable<Guid>(r, 26),
        Nullable<long>(r, 27), Nullable<bool>(r, 28));

    private static HistoryCommandRow ReadCommand(DbDataReader r) => new(
        Time(r, 0), r.GetGuid(1), r.GetInt64(2), Nullable<Guid>(r, 3), r.GetGuid(4), Text(r, 5), GuidArray(r, 6), r.GetString(7), r.GetString(8), r.GetString(9),
        Nullable<Guid>(r, 10), Text(r, 11), r.GetInt16(12), r.GetInt16(13), r.GetInt16(14), Text(r, 15), NullableTime(r, 16), NullableTime(r, 17), NullableTime(r, 18),
        NullableTime(r, 19), r.GetInt32(20), Text(r, 21), Text(r, 22));

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string sql, QueryBuilder q, TimeSpan timeout, Func<DbDataReader, T> map, CancellationToken ct)
    {
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var set = new NpgsqlCommand("SELECT set_config('statement_timeout', @ms, true)", connection, transaction))
            {
                set.Parameters.AddWithValue("ms", ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture));
                await set.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            q.AddTo(command);
            var result = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(map(reader));
            }

            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == QueryTimedOut)
        {
            throw new HistoryQueryTimeoutException(ex);
        }
    }

    private static QueryBuilder EventFilter(HistoryEventFilter f)
    {
        var q = new QueryBuilder();
        q.Where("time >= @from AND time < @to", ("from", Utc(f.From), NpgsqlDbType.TimestampTz), ("to", Utc(f.To), NpgsqlDbType.TimestampTz));
        if (f.Categories is { Count: > 0 })
        {
            q.Where("category = ANY(@categories)", ("categories", f.Categories.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Smallint));
        }

        if (f.Id is { } id)
        {
            q.Where("id = @id", ("id", id, NpgsqlDbType.Uuid));
        }

        if (f.KindsExact is { Count: > 0 } || f.KindPrefixes is { Count: > 0 })
        {
            var parts = new List<string>();
            if (f.KindsExact is { Count: > 0 })
            {
                parts.Add("kind = ANY(@kinds)");
                q.Param("kinds", f.KindsExact.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
            }

            if (f.KindPrefixes is { Count: > 0 })
            {
                parts.Add("kind LIKE ANY(@kindLikes)");
                q.Param("kindLikes", f.KindPrefixes.Select(p => EscapeLike(p) + "%").ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
            }

            q.Where("(" + string.Join(" OR ", parts) + ")");
        }

        if (f.MinSeverity is { } severity)
        {
            q.Where("severity >= @severity", ("severity", severity, NpgsqlDbType.Smallint));
        }

        if (f.LocationsSubtree is { Count: > 0 })
        {
            q.Where("location_ids && @subtree", ("subtree", f.LocationsSubtree.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.Servers is { Count: > 0 })
        {
            q.Where("server_id = ANY(@servers)", ("servers", f.Servers.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.Entities is { Count: > 0 })
        {
            q.Where("entity_id = ANY(@entities)", ("entities", f.Entities.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        }

        if (f.TagKeys is { Count: > 0 })
        {
            q.Where("tag_keys && @tags", ("tags", f.TagKeys.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        if (f.PersonRef is not null)
        {
            q.Where("person_refs @> @personRef", ("personRef", new[] { f.PersonRef }, NpgsqlDbType.Array | NpgsqlDbType.Text));
        }

        if (f.OperatorUser is { } user)
        {
            q.Where("origin_type = 1 AND origin_id = @operator", ("operator", user, NpgsqlDbType.Uuid));
        }

        if (!string.IsNullOrEmpty(f.Text))
        {
            q.Where("(payload::text ILIKE @text OR title_args::text ILIKE @text)", ("text", "%" + EscapeLike(f.Text) + "%", NpgsqlDbType.Text));
        }

        q.Scope(f.Scope, "entity_id");
        return q;
    }

    /// <summary>Collects the conditions and parameters of one query; names are chosen by the caller, values are never concatenated into the SQL.</summary>
    private sealed class QueryBuilder
    {
        private readonly List<string> _conditions = [];
        private readonly List<NpgsqlParameter> _parameters = [];

        public string WhereSql => _conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", _conditions);

        public void Where(string condition, params (string Name, object Value, NpgsqlDbType Type)[] parameters)
        {
            _conditions.Add(condition);
            foreach (var (name, value, type) in parameters)
            {
                Param(name, value, type);
            }
        }

        public void Param(string name, object value, NpgsqlDbType type) => _parameters.Add(new NpgsqlParameter(name, type) { Value = value });

        public void Scope(HistoryScopeClause scope, string entityColumn, string? orCondition = null)
        {
            string Or(string condition)
            {
                var any = scope.WithoutEntity ? $"{condition} OR {entityColumn} IS NULL" : condition;
                any = orCondition is null ? any : $"{any} OR {orCondition}";
                return $"({any})";
            }


            if (scope.LocationIds is not null)
            {
                Where(Or("location_ids && @scopeLocations"), ("scopeLocations", scope.LocationIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
            }
            else if (scope.EntityIds is not null)
            {
                Where(Or($"{entityColumn} = ANY(@scopeEntities)"), ("scopeEntities", scope.EntityIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid));
            }
        }

        /// <summary>Only the rows one of the parts covers: its place and its priorities together.</summary>
        public void Parts(IReadOnlyList<HistoryPartClause>? parts, string entityColumn)
        {
            if (parts is null || parts.Any(p => p is { Scope: { LocationIds: null, EntityIds: null }, MinPriority: null, MaxPriority: null }))
            {
                return;
            }

            var any = new List<string>();
            for (var i = 0; i < parts.Count; i++)
            {
                var (scope, min, max) = parts[i];
                var n = i.ToString(CultureInfo.InvariantCulture);
                var all = new List<string>();
                if ((scope.LocationIds ?? scope.EntityIds) is { } ids)
                {
                    Param("part" + n, ids.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid);
                    var here = scope.LocationIds is not null ? $"location_ids && @part{n}" : $"{entityColumn} = ANY(@part{n})";
                    all.Add(scope.WithoutEntity ? $"({here} OR {entityColumn} IS NULL)" : here);
                }

                if (min is { } from)
                {
                    Param("partMin" + n, from, NpgsqlDbType.Integer);
                    all.Add($"priority_final >= @partMin{n}");
                }

                if (max is { } to)
                {
                    Param("partMax" + n, to, NpgsqlDbType.Integer);
                    all.Add($"priority_final <= @partMax{n}");
                }

                any.Add("(" + string.Join(" AND ", all) + ")");
            }

            Where(any.Count == 0 ? "false" : "(" + string.Join(" OR ", any) + ")");
        }

        public void Keyset(HistoryKeyset? after, bool descending)
        {
            if (after is null)
            {
                return;
            }

            Where($"(time, id) {(descending ? "<" : ">")} (@afterTime, @afterId)", ("afterTime", after.Time.UtcDateTime, NpgsqlDbType.TimestampTz), ("afterId", after.Id, NpgsqlDbType.Uuid));
        }

        public void AddTo(NpgsqlCommand command)
        {
            foreach (var p in _parameters)
            {
                command.Parameters.Add(p);
            }
        }
    }
}
