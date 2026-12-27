using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

/// <summary>The times in which values were not known, and what held before a period (spec HIS §5.1, §7.1).</summary>
internal sealed partial class PostgresHistoryStore
{
    /// <summary>Before any row of history. Gaps were not recorded before their table was there: nothing is said about that time.</summary>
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
        q.Param("paths", request.Items.Select(i => i.Path).Append(HistoryGaps.Unreachable).Append(HistoryGaps.Disabled).Distinct(StringComparer.Ordinal).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text);
        q.Param("from", Utc(request.From), NpgsqlDbType.TimestampTz);
        q.Param("to", Utc(request.To), NpgsqlDbType.TimestampTz);
        var gaps = await ReadAsync(
            """
            SELECT entity_id, path, started, ended, seq FROM wp_history.value_gaps
            WHERE entity_id = ANY(@entities) AND path = ANY(@paths) AND started < @to AND (ended IS NULL OR ended > @from) ORDER BY started
            """,
            q,
            timeout,
            r => new HistoryGap(r.GetGuid(0), r.GetString(1), Time(r, 2), r.IsDBNull(3) ? null : Time(r, 3), r.GetInt64(4)),
            ct).ConfigureAwait(false);
        var recorded = await ReadAsync("SELECT seen FROM wp_history.recorded", new QueryBuilder(), timeout, r => Time(r, 0), ct).ConfigureAwait(false);
        return new HistoryKnown(earlier, gaps, recorded.Count == 0 ? null : recorded[0]);
    }

    public async Task WriteGapsAsync(IReadOnlyList<HistoryGapEnd> ends, IReadOnlyList<HistoryGap> gaps, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ends);
        ArgumentNullException.ThrowIfNull(gaps);
        await InTransactionAsync(
            async (connection, transaction) =>
            {
                // An end counts for what began earlier by the clock or in the log: after a failover the clocks of two nodes may disagree a little, and the
                // sequences of a replaced log begin again.
                await using (var end = new NpgsqlCommand(
                    """
                    UPDATE wp_history.value_gaps g SET ended = greatest(g.started, e.time)
                    FROM unnest(@entities, @paths, @times, @seqs) e(entity_id, path, time, seq)
                    WHERE g.entity_id = e.entity_id AND g.path = e.path AND g.ended IS NULL AND (g.started <= e.time OR g.seq < e.seq)
                    """,
                    connection,
                    transaction))
                {
                    end.Parameters.Add(new NpgsqlParameter<Guid[]>("entities", [.. ends.Select(e => e.EntityId)]));
                    end.Parameters.Add(new NpgsqlParameter<string[]>("paths", [.. ends.Select(e => e.Path)]));
                    end.Parameters.Add(new NpgsqlParameter("times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = ends.Select(e => Utc(e.Time)).ToArray() });
                    end.Parameters.Add(new NpgsqlParameter<long[]>("seqs", [.. ends.Select(e => e.Sequence)]));
                    await end.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // A repeated batch finds its own rows: it may end one that lasted, and takes nothing back. One without a length begins again: when a
                // replaced log is read a second time, an end from before it can have ended it.
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO wp_history.value_gaps AS v (entity_id, path, started, ended, seq)
                    SELECT DISTINCT ON (g.entity_id, g.path, g.started) g.entity_id, g.path, g.started, g.ended, g.seq
                    FROM unnest(@entities, @paths, @starts, @ends, @seqs) WITH ORDINALITY g(entity_id, path, started, ended, seq, place)
                    WHERE g.ended IS NOT NULL OR NOT EXISTS (
                      SELECT 1 FROM wp_history.value_gaps o WHERE o.entity_id = g.entity_id AND o.path = g.path AND o.ended IS NULL AND o.started <> g.started)
                    ORDER BY g.entity_id, g.path, g.started, g.place DESC
                    ON CONFLICT (entity_id, path, started) DO UPDATE SET ended = EXCLUDED.ended, seq = EXCLUDED.seq
                    WHERE EXCLUDED.seq > v.seq OR v.ended <= v.started OR (v.ended IS NULL AND EXCLUDED.ended IS NOT NULL)
                    """,
                    connection,
                    transaction);
                insert.Parameters.Add(new NpgsqlParameter<Guid[]>("entities", [.. gaps.Select(g => g.EntityId)]));
                insert.Parameters.Add(new NpgsqlParameter<string[]>("paths", [.. gaps.Select(g => g.Path)]));
                insert.Parameters.Add(new NpgsqlParameter("starts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = gaps.Select(g => Utc(g.Started)).ToArray() });
                insert.Parameters.Add(new NpgsqlParameter("ends", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = gaps.Select(g => g.Ended is { } e ? Utc(e) : (DateTime?)null).ToArray() });
                insert.Parameters.Add(new NpgsqlParameter<long[]>("seqs", [.. gaps.Select(g => g.Sequence)]));
                return await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<(Guid EntityId, string Path)>> GetOpenGapsAsync(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT entity_id, path FROM wp_history.value_gaps WHERE ended IS NULL", connection);
        List<(Guid, string)> open = [];
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            open.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return open;
    }

    public async Task RecordedAsync(DateTimeOffset until, DateTimeOffset runningSince, TimeSpan tolerance, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended, seq)
            SELECT @everything, '', seen, @since, 0 FROM wp_history.recorded WHERE seen < @since - @tolerance ON CONFLICT DO NOTHING;
            INSERT INTO wp_history.recorded AS r (seen) VALUES (@until) ON CONFLICT (only_one) DO UPDATE SET seen = greatest(r.seen, EXCLUDED.seen)
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter<Guid>("everything", HistoryGaps.Everything));
        command.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = Utc(runningSince) });
        command.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.TimestampTz) { Value = Utc(until) });
        command.Parameters.Add(new NpgsqlParameter("tolerance", NpgsqlDbType.Interval) { Value = tolerance });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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

    /// <summary>
    /// The first gaps of a site: everything before now, because nobody recorded what was not known, and the devices and servers whose last health
    /// event says that they are offline.
    /// </summary>
    private static async Task BeginGapsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO wp_history.recorded (seen) VALUES (@now) ON CONFLICT DO NOTHING;
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended, seq) VALUES (@everything, '', @first, @now, 0);
            INSERT INTO wp_history.value_gaps (entity_id, path, started, ended, seq)
            SELECT entity_id, '', time, NULL, seq FROM (
              SELECT DISTINCT ON (entity_id) entity_id, time, kind, seq FROM wp_history.events
              WHERE kind IN ('health.wentOffline', 'health.cameOnline') AND entity_id IS NOT NULL ORDER BY entity_id, time DESC) last
            WHERE kind = 'health.wentOffline';
            """,
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid>("everything", HistoryGaps.Everything));
        command.Parameters.Add(new NpgsqlParameter("first", NpgsqlDbType.TimestampTz) { Value = _beforeAll });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = Utc(now) });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Gaps are kept as long as any number of a property: without them an old series would look known.</summary>
    private static async Task DropGapsAsync(NpgsqlConnection connection, IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, CancellationToken ct)
    {
        if (!retentionByTable.TryGetValue("property_changes", out var values) || !retentionByTable.TryGetValue(HistoryAggregates.PropertyHourly, out var hours))
        {
            return;
        }

        await using var command = new NpgsqlCommand("DELETE FROM wp_history.value_gaps WHERE ended < @cutoff", connection);
        command.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = Utc(now - (values > hours ? values : hours)) });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
