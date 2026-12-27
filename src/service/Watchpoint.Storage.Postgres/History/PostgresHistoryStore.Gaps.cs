using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

/// <summary>The times in which values were not known, and what held before a period (spec HIS §5.1, §7.1).</summary>
internal sealed partial class PostgresHistoryStore
{
    /// <summary>Before any row of history.</summary>
    private static readonly DateTime _beforeAll = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<HistoryKnown> QueryKnownAsync(HistoryKnownRequest request, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<HistoryEarlierValue> earlier;
        try
        {
            earlier = await QueryEarlierAsync(request, aggregate: true, timeout, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (string.Equals(ex.SqlState, UndefinedTable, StringComparison.Ordinal))
        {
            // The aggregate has not been created yet, as in QuerySeriesAsync.
            earlier = await QueryEarlierAsync(request, aggregate: false, timeout, ct).ConfigureAwait(false);
        }

        var q = new QueryBuilder();
        q.Param("entities", request.Entities.Append(HistoryGaps.Everything).Distinct().ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid);
        q.Param("paths", request.Items.Select(i => i.Path).Append(HistoryGaps.Unreachable).Append(HistoryGaps.Disabled).Append(HistoryGaps.Moved).Distinct(StringComparer.Ordinal).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
        q.Param("from", Utc(request.From), NpgsqlDbType.TimestampTz);
        q.Param("to", Utc(request.To), NpgsqlDbType.TimestampTz);
        q.Param("bucket", request.Bucket, NpgsqlDbType.Interval);
        q.Param("origin", _binOrigin, NpgsqlDbType.TimestampTz);
        var gaps = await ReadAsync(
            """
            SELECT entity_id, path, started, ended FROM wp_history.value_gaps
            WHERE entity_id = ANY(@entities) AND path = ANY(@paths) AND started < @to AND (ended IS NULL OR path = '#moved' OR (ended > @from AND (
              ended >= date_bin(@bucket, started, @origin) + @bucket OR
              ended > date_bin(@bucket, least(@to, now(), (SELECT seen FROM wp_history.recorded)), @origin))))
            ORDER BY started
            """,
            q,
            timeout,
            r => new HistoryGap(r.GetGuid(0), r.GetString(1), Time(r, 2), r.IsDBNull(3) ? null : Time(r, 3)),
            ct).ConfigureAwait(false);
        var recorded = await ReadAsync("SELECT seen FROM wp_history.recorded", new QueryBuilder(), timeout, r => Time(r, 0), ct).ConfigureAwait(false);
        return new HistoryKnown(earlier, gaps, recorded.Count == 0 ? null : recorded[0]);
    }

    public async Task<HistoryGapState> BeginGapsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('wp_history_gaps'))", ct).ConfigureAwait(false);
        await using (var begin = new NpgsqlCommand(
            """
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended)
            SELECT @everything, '', @first, @now WHERE NOT EXISTS (SELECT 1 FROM wp_history.recorded) ON CONFLICT DO NOTHING;
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended)
            SELECT entity_id, '', time, NULL FROM (
              SELECT DISTINCT ON (entity_id) entity_id, time, kind FROM wp_history.events
              WHERE kind IN ('health.wentOffline', 'health.cameOnline') AND entity_id IS NOT NULL ORDER BY entity_id, time DESC) last
            WHERE kind = 'health.wentOffline' AND NOT EXISTS (SELECT 1 FROM wp_history.recorded);
            INSERT INTO wp_history.recorded (seen, alive) VALUES (@now, @now) ON CONFLICT DO NOTHING;
            """,
            connection,
            transaction) { CommandTimeout = 0 })
        {
            begin.Parameters.Add(new NpgsqlParameter<Guid>("everything", HistoryGaps.Everything));
            begin.Parameters.Add(new NpgsqlParameter("first", NpgsqlDbType.TimestampTz) { Value = _beforeAll });
            begin.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = Utc(now) });
            await begin.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // The place first: a change stored after it is refused by the place, one before it is in the gaps read next.
        var position = await PositionAsync(connection, transaction, ct).ConfigureAwait(false);
        var open = await OpenAsync(new NpgsqlCommand("SELECT entity_id, path, started FROM wp_history.value_gaps WHERE ended IS NULL", connection, transaction), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new HistoryGapState(open, position);
    }

    public async Task<IReadOnlyList<HistoryGap>?> WriteGapsAsync(HistoryGapChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await PositionAsync(connection, transaction, ct).ConfigureAwait(false) != change.Expected)
        {
            return null;
        }

        await using var command = new NpgsqlCommand(
            """
            UPDATE wp_history.value_gaps v SET ended = greatest(v.started, e.time)
            FROM unnest(@endEntities, @endPaths, @endTimes) e(entity_id, path, time)
            WHERE v.entity_id = e.entity_id AND v.path = e.path AND v.ended IS NULL;

            -- A gap soon after the one before it goes on with that one; the same gap again is this one too. Those that ended first: what lasts is judged after them.
            WITH g AS (
                   SELECT u.entity_id, u.path, u.started, u.ended, (
                     SELECT max(o.started) FROM wp_history.value_gaps o
                     WHERE o.entity_id = u.entity_id AND o.path = u.path AND o.ended IS NOT NULL AND o.started <= u.started AND o.started > u.started - @merged) AS before
                   FROM unnest(@entities, @paths, @starts, @ends) u(entity_id, path, started, ended) WHERE u.ended IS NOT NULL),
                 longer AS (
                   UPDATE wp_history.value_gaps v SET ended = greatest(v.ended, m.ended)
                   FROM (SELECT entity_id, path, before, max(ended) AS ended FROM g WHERE before IS NOT NULL GROUP BY 1, 2, 3) m
                   WHERE v.entity_id = m.entity_id AND v.path = m.path AND v.started = m.before)
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended)
            SELECT entity_id, path, started, max(ended) FROM g WHERE before IS NULL GROUP BY 1, 2, 3 ON CONFLICT DO NOTHING;

            -- One lasts at most of an entity and path. A copy of the log, read again, may bring an older one while a newer one lasts: that one stays.
            WITH g AS (
                   SELECT DISTINCT ON (u.entity_id, u.path) u.entity_id, u.path, u.started, (
                     SELECT max(o.started) FROM wp_history.value_gaps o
                     WHERE o.entity_id = u.entity_id AND o.path = u.path AND o.started <= u.started AND o.started > u.started - @merged) AS before
                   FROM unnest(@entities, @paths, @starts, @ends) u(entity_id, path, started, ended)
                   WHERE u.ended IS NULL AND NOT EXISTS (SELECT 1 FROM wp_history.value_gaps o WHERE o.entity_id = u.entity_id AND o.path = u.path AND o.ended IS NULL)
                   ORDER BY u.entity_id, u.path, u.started),
                 again AS (
                   UPDATE wp_history.value_gaps v SET ended = NULL FROM g WHERE v.entity_id = g.entity_id AND v.path = g.path AND v.started = g.before)
            INSERT INTO wp_history.value_gaps (entity_id, path, started) SELECT entity_id, path, started FROM g WHERE before IS NULL;

            UPDATE wp_history.recorded SET generation = @generation, seq = @seq;
            """,
            connection,
            transaction);
        var (ends, gaps) = (change.Ends, change.Gaps);
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("endEntities", [.. ends.Select(e => e.EntityId)]));
        command.Parameters.Add(new NpgsqlParameter<string[]>("endPaths", [.. ends.Select(e => e.Path)]));
        command.Parameters.Add(new NpgsqlParameter("endTimes", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = ends.Select(e => Utc(e.Time)).ToArray() });
        command.Parameters.Add(new NpgsqlParameter<Guid[]>("entities", [.. gaps.Select(g => g.EntityId)]));
        command.Parameters.Add(new NpgsqlParameter<string[]>("paths", [.. gaps.Select(g => g.Path)]));
        command.Parameters.Add(new NpgsqlParameter("starts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = gaps.Select(g => Utc(g.Started)).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("ends", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = gaps.Select(g => g.Ended is { } e ? Utc(e) : (DateTime?)null).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("merged", NpgsqlDbType.Interval) { Value = HistoryGaps.Merged });
        command.Parameters.Add(new NpgsqlParameter<int>("generation", change.Position.Generation));
        command.Parameters.Add(new NpgsqlParameter<long>("seq", change.Position.Sequence));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var read = new NpgsqlCommand(
            """
            SELECT v.entity_id, v.path, v.started FROM wp_history.value_gaps v
            JOIN (SELECT DISTINCT * FROM unnest(@entities, @paths) u(entity_id, path)) k ON k.entity_id = v.entity_id AND k.path = v.path
            WHERE v.ended IS NULL
            """,
            connection,
            transaction);
        read.Parameters.Add(new NpgsqlParameter<Guid[]>("entities", [.. ends.Select(e => e.EntityId), .. gaps.Select(g => g.EntityId)]));
        read.Parameters.Add(new NpgsqlParameter<string[]>("paths", [.. ends.Select(e => e.Path), .. gaps.Select(g => g.Path)]));
        var open = await OpenAsync(read, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return open;
    }

    public async Task<IReadOnlyDictionary<Guid, Guid?>> GetHomesAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT device_id, home FROM wp_history.device_homes", connection);
        Dictionary<Guid, Guid?> homes = [];
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            homes[reader.GetGuid(0)] = Nullable<Guid>(reader, 1);
        }

        return homes;
    }

    public async Task WriteHomesAsync(IReadOnlyList<HistoryHome> homes, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(homes);
        await InTransactionAsync(
            async (connection, transaction) =>
            {
                await using var command = new NpgsqlCommand(
                    """
                    INSERT INTO wp_history.device_homes (device_id, home, changed) SELECT device_id, home, @at FROM unnest(@devices, @homes) u(device_id, home)
                    ON CONFLICT (device_id) DO UPDATE SET home = EXCLUDED.home, changed = EXCLUDED.changed;
                    INSERT INTO wp_history.value_gaps AS v (entity_id, path, started, ended) SELECT id, '#moved', @first, @at FROM unnest(@moved) id
                    ON CONFLICT (entity_id, path, started) DO UPDATE SET ended = greatest(v.ended, EXCLUDED.ended);
                    """,
                    connection,
                    transaction);
                command.Parameters.Add(new NpgsqlParameter<Guid[]>("devices", [.. homes.Select(h => h.DeviceId)]));
                command.Parameters.Add(new NpgsqlParameter("homes", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = homes.Select(h => h.Home).ToArray() });
                command.Parameters.Add(new NpgsqlParameter<Guid[]>("moved", [.. homes.Where(h => h.Moved).Select(h => h.DeviceId)]));
                command.Parameters.Add(new NpgsqlParameter("first", NpgsqlDbType.TimestampTz) { Value = _beforeAll });
                command.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = Utc(at) });
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    public async Task ResumedAsync(DateTimeOffset runningSince, DateTimeOffset? lastBefore, TimeSpan tolerance, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended)
            SELECT @everything, '', greatest(alive, @last), @since FROM wp_history.recorded WHERE greatest(alive, @last) < @since - @tolerance
            ON CONFLICT DO NOTHING
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter<Guid>("everything", HistoryGaps.Everything));
        command.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = Utc(runningSince) });
        command.Parameters.Add(new NpgsqlParameter("last", NpgsqlDbType.TimestampTz) { Value = lastBefore is { } last ? Utc(last) : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("tolerance", NpgsqlDbType.Interval) { Value = tolerance });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordedAsync(DateTimeOffset until, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("UPDATE wp_history.recorded SET seen = greatest(seen, @until), alive = greatest(alive, @now)", connection);
        command.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = Utc(until) });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = Utc(now) });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The place in the log up to which the gaps are made; held until the transaction ends, so that one node at a time changes them.</summary>
    private static async Task<HistoryLogPosition> PositionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT generation, seq FROM wp_history.recorded FOR UPDATE", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new HistoryLogPosition(reader.GetInt32(0), reader.GetInt64(1))
            : throw new InvalidOperationException("The gaps of history were not begun.");
    }

    private static async Task<List<HistoryGap>> OpenAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using (command.ConfigureAwait(false))
        {
            List<HistoryGap> open = [];
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                open.Add(new HistoryGap(reader.GetGuid(0), reader.GetString(1), Time(reader, 2), null));
            }

            return open;
        }
    }

    /// <summary>
    /// The last row before the period of each item. History is searched as far back as it is kept: a value that does not change has its last row
    /// anywhere, and the index of the raw table (device, path, time) finds it in the first chunk that has one. When retention dropped it, the
    /// aggregate still has the last value of its hour.
    /// </summary>
    private Task<IReadOnlyList<HistoryEarlierValue>> QueryEarlierAsync(HistoryKnownRequest request, bool aggregate, TimeSpan timeout, CancellationToken ct)
    {
        var q = new QueryBuilder();
        q.Param("devices", request.Items.Select(i => i.DeviceId).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid);
        q.Param("paths", request.Items.Select(i => i.Path).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
        q.Param("from", Utc(request.From), NpgsqlDbType.TimestampTz);
        var hours = aggregate
            ? $"""
              SELECT bucket, last FROM wp_history.{HistoryAggregates.PropertyHourly} h
              WHERE r.time IS NULL AND h.device_id = k.device_id AND h.path = k.path AND h.bucket <= @from - INTERVAL '1 hour' ORDER BY h.bucket DESC LIMIT 1
              """
            : "SELECT NULL::timestamptz AS bucket, NULL::numeric AS last";
        return ReadAsync(
            $"""
            SELECT k.device_id, k.path, coalesce(r.time, h.bucket), CASE WHEN r.time IS NULL THEN h.last WHEN r.quality = 0 THEN r.v_num END
            FROM (SELECT DISTINCT * FROM unnest(@devices, @paths) u(device_id, path)) k
            LEFT JOIN LATERAL (
              SELECT time, v_num, quality FROM wp_history.property_changes p
              WHERE p.device_id = k.device_id AND p.path = k.path AND p.time < @from ORDER BY p.time DESC LIMIT 1) r ON true
            LEFT JOIN LATERAL ({hours}) h ON true
            WHERE r.time IS NOT NULL OR h.bucket IS NOT NULL
            """,
            q,
            timeout,
            r => new HistoryEarlierValue(r.GetGuid(0), r.GetString(1), Time(r, 2), Nullable<decimal>(r, 3)),
            ct);
    }

    /// <summary>Gaps are kept as long as any number of a property: without them an old series would look known.</summary>
    private static async Task DropGapsAsync(NpgsqlConnection connection, IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, CancellationToken ct)
    {
        if (!retentionByTable.TryGetValue("property_changes", out var values) || !retentionByTable.TryGetValue(HistoryAggregates.PropertyHourly, out var hours))
        {
            return;
        }

        // One that lasts goes with its device, when that is gone for as long.
        await using var command = new NpgsqlCommand(
            """
            DELETE FROM wp_history.value_gaps WHERE ended < @cutoff;
            DELETE FROM wp_history.value_gaps v USING wp_history.device_homes h WHERE h.device_id = v.entity_id AND h.home IS NULL AND h.changed < @cutoff;
            DELETE FROM wp_history.device_homes WHERE home IS NULL AND changed < @cutoff;
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = Utc(now - (values > hours ? values : hours)) });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
