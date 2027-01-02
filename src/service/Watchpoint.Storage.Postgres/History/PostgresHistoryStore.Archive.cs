using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

/// <summary>
/// The archive (spec HIS §11). A day is sealed before it is read: the writers then put its rows into <c>waiting_&lt;table&gt;</c>, so the
/// file, the count and the drop see the same rows without a lock that recording would wait for.
/// </summary>
internal sealed partial class PostgresHistoryStore
{
    private const string ArchiveLock = "hashtext('wp_history_archive')";

    /// <summary>Shared by the writers for the end of their transaction; the seal takes it once, to know that every writer has seen it.</summary>
    private const string SealLock = "hashtext('wp_history_archive_seal')";

    private const string GenerationColumn = "generation";
    private const HistoryArchiveType AtTime = HistoryArchiveType.Time;
    private const HistoryArchiveType Id = HistoryArchiveType.Uuid;
    private const HistoryArchiveType Whole = HistoryArchiveType.Whole;
    private const HistoryArchiveType Words = HistoryArchiveType.Text;

    /// <summary>The archived tables: every column but <c>personal</c> and <c>person_refs</c> of the events.</summary>
    private static readonly FrozenDictionary<string, ArchiveSource> _archive = new ArchiveSource[]
    {
        new(
            "events",
            EventColumns,
            "ON CONFLICT (id, time) DO NOTHING",
            "id",
            null,
            [
                ("time", AtTime, null), ("id", Id, null), ("seq", Whole, null), ("kind", Words, null), ("category", Whole, null),
                ("severity", Whole, null), ("source_time", AtTime, null), ("entity_id", Id, null), ("entity_kind", Whole, null),
                ("server_id", Id, null), ("location_id", Id, null), ("location_ids", Words, "array_to_json(location_ids)"), ("type_id", Words, null),
                ("tag_keys", Words, "array_to_json(tag_keys)"), ("origin_type", Whole, null), ("origin_id", Id, null), ("payload", Words, null),
                ("title_key", Words, null), ("title_args", Words, null), ("source_name", Words, null),
                ("location_names", Words, "array_to_json(location_names)"), ("correlation", Words, null),
            ]),
        new(
            "alarms",
            AlarmColumns,
            AlarmConflict,
            "id",
            "seq",
            [
                ("time", AtTime, null), ("id", Id, null), ("seq", Whole, null), ("rule_id", Id, null), ("rule_key", Words, null),
                ("rule_version", Whole, null), ("source_id", Id, null), ("source_kind", Whole, null), ("source_name", Words, null),
                ("location_id", Id, null), ("location_ids", Words, "array_to_json(location_ids)"), ("type_id", Words, null),
                ("tag_keys", Words, "array_to_json(tag_keys)"), ("state", Whole, null), ("priority_initial", Whole, null),
                ("priority_final", Whole, null), ("count", Whole, null), ("last_occurrence_at", AtTime, null), ("acknowledged_at", AtTime, null),
                ("acknowledged_by", Id, null), ("resolved_at", AtTime, null), ("closed_at", AtTime, null), ("closed_by", Id, null),
                ("report", Words, null), ("owner", Words, "\"owner\""), ("escalation_level", Whole, null), ("procedure_id", Id, null),
                ("procedure_version", Whole, null), ("false_alarm", HistoryArchiveType.Boolean, null), ("generation", Whole, null),
            ]),
        new(
            "alarm_timeline",
            TimelineColumns,
            "ON CONFLICT (record_id, time) DO NOTHING",
            "record_id",
            null,
            [
                ("time", AtTime, null), ("alarm_id", Id, null), ("record_id", Id, null), ("kind", Words, null), ("actor_user", Id, null),
                ("actor_session", Id, null), ("client_kind", Whole, null), ("body", Words, null),
            ]),
        new(
            "commands",
            CommandColumns,
            CommandConflict,
            "id",
            "seq",
            [
                ("time", AtTime, null), ("id", Id, null), ("seq", Whole, null), ("group_id", Id, null), ("device_id", Id, null),
                ("device_name", Words, null), ("location_ids", Words, "array_to_json(location_ids)"), ("path", Words, null), ("arguments", Words, null),
                ("issuer", Words, null), ("issuer_user", Id, null), ("reason", Words, null), ("risk", Whole, null), ("priority", Whole, null),
                ("state", Whole, null), ("failure", Words, null), ("queued_at", AtTime, null), ("dispatched_at", AtTime, null),
                ("completed_at", AtTime, null), ("verified_at", AtTime, null), ("attempt", Whole, null), ("approval", Words, null),
                ("correlation", Words, null), ("generation", Whole, null),
            ]),
        new(
            "property_changes",
            PropertyColumns,
            "ON CONFLICT (record_id, time) DO NOTHING",
            "record_id",
            null,
            [
                // Parquet has no number of any precision: the text is filled when the floating point number is not exactly the value.
                ("time", AtTime, null), ("device_id", Id, null), ("path", Words, null), ("v_num", HistoryArchiveType.Number, "v_num::float8"),
                ("v_num_exact", Words, "CASE WHEN v_num::float8::numeric <> v_num THEN v_num END"), ("v_text", Words, null),
                ("v_bool", HistoryArchiveType.Boolean, null), ("v_json", Words, null), ("quality", Whole, null), ("source_time", AtTime, null),
                ("record_id", Id, null),
            ]),
    }.ToFrozenDictionary(t => t.Name, StringComparer.Ordinal);

    public IHistoryArchiveStore Archive => this;

    IReadOnlyList<HistoryArchiveTable> IHistoryArchiveStore.Tables => [.. _tables.Select(t => _archive[t].Table)];

    public async Task<IHistoryArchiveSession?> TryBeginArchiveAsync(Guid node, CancellationToken ct)
    {
        var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            await NoteArchiveAsync(connection, new HistoryArchiveUse(node, true, null), ct).ConfigureAwait(false);
            await using var command = new NpgsqlCommand($"SELECT pg_try_advisory_lock({ArchiveLock})", connection);
            if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return new ArchiveSession(connection, await IsTimescaleAsync(connection, ct).ConfigureAwait(false));
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Notes whether this node archives, and forgets the nodes that were not seen for long. It waits for the lock of the retention, so
    /// that no node is still dropping rows when the note is made.
    /// </summary>
    private static async Task NoteArchiveAsync(NpgsqlConnection connection, HistoryArchiveUse use, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({RetentionLock})", ct).ConfigureAwait(false);
        await using (var command = new NpgsqlCommand(
            use.Archives
                ? "INSERT INTO wp_history.archive_nodes (node, seen_at) VALUES (@node, now()) ON CONFLICT (node) DO UPDATE SET seen_at = now()"
                : "DELETE FROM wp_history.archive_nodes WHERE node = @node OR seen_at < now() - @keep",
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("node", use.Node);
            command.Parameters.Add(new NpgsqlParameter("keep", NpgsqlDbType.Interval) { Value = (object?)use.Keep ?? DBNull.Value });
            await command.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether any node archives. The caller holds the lock of the retention, so the answer stays true until its transaction ends.</summary>
    private static async Task<bool> IsArchivedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM wp_history.archive_nodes)", connection, transaction);
        return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static string DayOf(string rows) => $"({rows}.time AT TIME ZONE 'UTC')::date";

    /// <summary>Stores a batch: the rows of sealed days wait for the archive, the others go to the history.</summary>
    private static async Task<int> StoreBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, string batch, CancellationToken ct)
    {
        // Two statements: the second one sees every seal that was committed before the lock was given.
        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock_shared({SealLock})", ct).ConfigureAwait(false);
        var archive = _archive[table];
        var waiting = await ExecuteAsync(
            connection,
            transaction,
            $"""
            WITH sealed AS (
              DELETE FROM {batch} b USING wp_history.archived_days a WHERE a.table_name = '{table}' AND a.day = {DayOf("b")} RETURNING b.*)
            INSERT INTO wp_history.waiting_{table} AS {table} ({archive.Stored}) SELECT {archive.Stored} FROM sealed
            {archive.Conflict}{(archive.Version is null ? string.Empty : ", archive_state = 0")}
            """,
            ct).ConfigureAwait(false);
        if (IsPurged(table))
        {
            await MarkLateDaysAsync(connection, transaction, table, batch, ct).ConfigureAwait(false);
        }

        return waiting + await ExecuteAsync(
            connection,
            transaction,
            $"INSERT INTO wp_history.{table} ({archive.Stored}) SELECT {archive.Stored} FROM {batch} {archive.Conflict}",
            ct).ConfigureAwait(false);
    }

    private static bool IsPurged(string table) => _purgeTables.Any(t => string.Equals(t.Name, table, StringComparison.Ordinal));

    /// <summary>
    /// Undoes what an archive that was switched off on every node left behind: sealed days that are still in the history get their waiting rows back,
    /// the other waiting rows are past their limit.
    /// </summary>
    /// <returns><see langword="false"/> while another node archives.</returns>
    private static async Task<bool> EndArchiveAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({RetentionLock})", ct).ConfigureAwait(false);
        if (await IsArchivedAsync(connection, transaction, ct).ConfigureAwait(false))
        {
            return false;
        }

        var some = string.Join(" OR ", _tables.Select(t => $"EXISTS (SELECT 1 FROM wp_history.waiting_{t})"));
        await using (var any = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM wp_history.archived_days WHERE dropped_at IS NULL) OR {some}", connection, transaction))
        {
            if (!(bool)(await any.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return true;
            }
        }

        await using (var turn = new NpgsqlCommand($"SELECT pg_try_advisory_xact_lock({ArchiveLock})", connection, transaction))
        {
            if (!(bool)(await turn.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                // A pass that began before its node was forgotten goes on.
                return false;
            }
        }

        await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({SealLock})", ct).ConfigureAwait(false);
        foreach (var table in _tables)
        {
            var back = $"SELECT w.* FROM wp_history.waiting_{table} w JOIN wp_history.archived_days a ON a.table_name = '{table}' AND a.day = {DayOf("w")} WHERE a.dropped_at IS NULL";
            await ExecuteAsync(connection, transaction, $"CREATE TEMP TABLE tmp_back ON COMMIT DROP AS {back}", ct).ConfigureAwait(false);
            if (IsPurged(table))
            {
                await MarkLateDaysAsync(connection, transaction, table, "tmp_back", ct).ConfigureAwait(false);
            }

            var archive = _archive[table];
            await ExecuteAsync(connection, transaction, $"INSERT INTO wp_history.{table} ({archive.Stored}) SELECT {archive.Stored} FROM tmp_back {archive.Conflict}", ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"DROP TABLE tmp_back; DELETE FROM wp_history.waiting_{table}", ct).ConfigureAwait(false);
        }

        await ExecuteAsync(connection, transaction, "DELETE FROM wp_history.archived_days WHERE dropped_at IS NULL", ct).ConfigureAwait(false);
        await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>How a table is archived.</summary>
    /// <param name="Name">The table.</param>
    /// <param name="Stored">Its columns, as the writers store them.</param>
    /// <param name="Conflict">What storing a row that exists does.</param>
    /// <param name="Key">The column that identifies a row.</param>
    /// <param name="Version">The column of the newest record folded into the row.</param>
    /// <param name="Columns">The archived columns, with their query when it is not the column.</param>
    private sealed record ArchiveSource(
        string Name, string Stored, string Conflict, string Key, string? Version, (string Name, HistoryArchiveType Type, string? Sql)[] Columns)
    {
        public HistoryArchiveTable Table { get; } =
            new(Name, [.. Columns.Select(c => new HistoryArchiveColumn(c.Name, c.Type) { Added = c.Name == GenerationColumn })], Key, Version)
            {
                Generation = Columns.Any(c => c.Name == GenerationColumn) ? GenerationColumn : null,
            };

        /// <summary>The columns in the types of <see cref="HistoryArchiveRows"/>.</summary>
        public string Select { get; } = string.Join(", ", Columns.Select(c => c.Type switch
        {
            HistoryArchiveType.Whole => $"({c.Sql ?? c.Name})::bigint",
            HistoryArchiveType.Text => $"({c.Sql ?? c.Name})::text",
            _ => c.Sql ?? c.Name,
        }));
    }

    private sealed class ArchiveSession(NpgsqlConnection connection, bool timescale) : IHistoryArchiveSession
    {
        public async Task<Guid?> GetTargetAsync(CancellationToken ct)
        {
            await using var command = Command("SELECT id FROM wp_history.archive_target");
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as Guid?;
        }

        public async Task SetTargetAsync(Guid id, CancellationToken ct)
        {
            await using var command = Command("INSERT INTO wp_history.archive_target (id) VALUES (@id) ON CONFLICT (only_one) DO UPDATE SET id = EXCLUDED.id");
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
        }

        public async Task<HistoryArchivePlan> PlanAsync(
            IReadOnlyDictionary<string, TimeSpan> retentionByTable, DateTimeOffset now, CancellationToken ct)
        {
            var parts = new List<HistoryArchivePart>();
            foreach (var table in _tables)
            {
                if (!retentionByTable.TryGetValue(table, out var retention))
                {
                    continue;
                }

                var cutoff = DateOnly.FromDateTime((now - retention).UtcDateTime);
                parts.AddRange(WholeDays(table, await RangesAsync(table, ct).ConfigureAwait(false)).Where(p => p.To <= cutoff));
            }

            await using var last = Command(
                "SELECT greatest((SELECT max(written_at) FROM wp_history.archived_files), (SELECT max(dropped_at) FROM wp_history.archived_days))");
            return new HistoryArchivePlan(
                [.. parts.OrderBy(p => p.To).ThenBy(p => p.From)],
                await last.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc), TimeSpan.Zero) : null);
        }

        public async Task<bool> SealAsync(HistoryArchivePart part, CancellationToken ct)
        {
            // Asked before too: a day that waits for the purge stays open for its late rows.
            if (!await PurgedAsync(part, ct).ConfigureAwait(false))
            {
                return false;
            }

            await using (var seal = PartCommand(
                """
                INSERT INTO wp_history.archived_days AS a (table_name, day, sealed_at)
                SELECT @table, d::date, now() FROM generate_series(@first::date, @last::date - 1, INTERVAL '1 day') d
                ON CONFLICT (table_name, day) DO UPDATE SET rows = NULL, dropped_at = NULL WHERE a.dropped_at IS NOT NULL
                """,
                part))
            {
                await seal.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            // Every writer that began before the seal has ended once this lock is given; the next ones see it.
            await using (var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, $"SELECT pg_advisory_xact_lock({SealLock})", ct).ConfigureAwait(false);
                await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
            }

            return await PurgedAsync(part, ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<(DateOnly Day, long Rows)>> CountAsync(HistoryArchivePart part, CancellationToken ct)
        {
            await using var command = PartCommand(
                $"SELECT {DayOf("t")}, count(*) FROM wp_history.{_archive[part.Table].Name} t WHERE t.time >= @from AND t.time < @to GROUP BY 1 ORDER BY 1", part);
            return await PostgresHistoryStore.ReadAsync(command, r => (r.GetFieldValue<DateOnly>(0), r.GetInt64(1)), ct).ConfigureAwait(false);
        }

        public async Task<HistoryArchivedDay> GetDayAsync(string table, DateOnly day, CancellationToken ct)
        {
            await using var files = DayCommand(
                "SELECT number, path, rows, bytes, sha256 FROM wp_history.archived_files WHERE table_name = @table AND day = @day ORDER BY number", table, day);
            var written = await PostgresHistoryStore.ReadAsync(
                files, r => new HistoryArchiveFile(r.GetInt32(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4)), ct).ConfigureAwait(false);
            await using var rows = DayCommand("SELECT rows FROM wp_history.archived_days WHERE table_name = @table AND day = @day", table, day);
            return new HistoryArchivedDay(await rows.ExecuteScalarAsync(ct).ConfigureAwait(false) as long?, written);
        }

        public async IAsyncEnumerable<HistoryArchiveRows> ReadAsync(
            string table, DateOnly day, bool waiting, int batch, [EnumeratorCancellation] CancellationToken ct)
        {
            var archive = _archive[table];
            var (from, condition) = waiting ? ("waiting_" + archive.Name, " AND t.archive_state = 2") : (archive.Name, string.Empty);
            await using var command = PartCommand(
                $"SELECT {archive.Select} FROM wp_history.{from} t WHERE t.time >= @from AND t.time < @to{condition} ORDER BY t.time, t.{archive.Key}",
                new HistoryArchivePart(table, day, day.AddDays(1)));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var columns = archive.Table.Columns;
            var arrays = Allocate(columns, batch);
            var count = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                for (var i = 0; i < arrays.Length; i++)
                {
                    if (!reader.IsDBNull(i))
                    {
                        Set(arrays[i], count, reader, i);
                    }
                }

                if (++count == batch)
                {
                    yield return new HistoryArchiveRows(count, arrays);
                    arrays = Allocate(columns, batch);
                    count = 0;
                }
            }

            if (count > 0)
            {
                yield return new HistoryArchiveRows(count, arrays);
            }
        }

        public async Task RecordAsync(string table, DateOnly day, IReadOnlyList<HistoryArchiveFile> files, long rows, CancellationToken ct)
        {
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await AddFilesAsync(table, day, files, ct).ConfigureAwait(false);
            await using (var command = DayCommand("UPDATE wp_history.archived_days SET rows = @rows WHERE table_name = @table AND day = @day", table, day))
            {
                command.Parameters.AddWithValue("rows", rows);
                await command.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
        }

        public async Task<bool> DropAsync(HistoryArchivePart part, CancellationToken ct)
        {
            // Counted before the drop takes its locks. The part is sealed: nothing adds rows, and only this session removes any.
            var counted = await CountAsync(part, ct).ConfigureAwait(false);
            await using (var check = PartCommand(
                """
                UPDATE wp_history.archived_days a SET rows = NULL
                FROM generate_series(@first::date, @last::date - 1, INTERVAL '1 day') d
                LEFT JOIN unnest(@days, @rows) c(day, rows) ON c.day = d::date
                WHERE a.table_name = @table AND a.day = d::date AND a.rows IS DISTINCT FROM c.rows
                """,
                part))
            {
                check.Parameters.Add(new NpgsqlParameter<DateOnly[]>("days", [.. counted.Select(c => c.Day)]));
                check.Parameters.Add(new NpgsqlParameter<long[]>("rows", [.. counted.Select(c => c.Rows)]));
                if (await check.ExecuteConfirmedAsync(ct).ConfigureAwait(false) > 0)
                {
                    return false;
                }
            }

            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
            if (timescale)
            {
                await using var drop = PartCommand("SELECT count(*) FROM drop_chunks(('wp_history.' || @table)::regclass, older_than => @to, newer_than => @from)", part);
                await drop.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }
            else
            {
                foreach (var partition in (await ExistingPartitionsAsync(connection, transaction, part.Table, ct).ConfigureAwait(false))
                    .Where(p => p.From >= Midnight(part.From) && p.To <= Midnight(part.To)))
                {
                    await ExecuteAsync(connection, transaction, $"DROP TABLE wp_history.{partition.Name}", ct).ConfigureAwait(false);
                }
            }

            await using (var done = PartCommand(
                "UPDATE wp_history.archived_days SET dropped_at = now(), rows = coalesce(rows, 0) WHERE table_name = @table AND day >= @first AND day < @last", part))
            {
                await done.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
            return true;
        }

        public async Task<IReadOnlyList<(string Table, DateOnly Day)>> PrepareWaitingAsync(
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms, CancellationToken ct)
        {
            var days = new List<(string, DateOnly)>();
            foreach (var table in _tables)
            {
                await using (var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
                {
                    // Rows that come meanwhile keep state 0 and wait for the next pass.
                    if (await ExecuteAsync(connection, transaction, $"UPDATE wp_history.waiting_{table} SET archive_state = 1 WHERE archive_state = 0", ct).ConfigureAwait(false) > 0)
                    {
                        if (_purgeTables.SingleOrDefault(t => string.Equals(t.Name, table, StringComparison.Ordinal)) is { } personal)
                        {
                            await CleanWaitingAsync(transaction, personal, pseudonyms, ct).ConfigureAwait(false);
                        }

                        await ExecuteAsync(connection, transaction, $"UPDATE wp_history.waiting_{table} SET archive_state = 2 WHERE archive_state = 1", ct).ConfigureAwait(false);
                    }

                    await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
                }

                await using var ready = Command(
                    $"""
                    SELECT DISTINCT a.day FROM wp_history.waiting_{table} t JOIN wp_history.archived_days a ON a.table_name = '{table}' AND a.day = {DayOf("t")}
                    WHERE t.archive_state = 2 AND a.rows IS NOT NULL ORDER BY 1
                    """);
                days.AddRange(await PostgresHistoryStore.ReadAsync(ready, r => (table, r.GetFieldValue<DateOnly>(0)), ct).ConfigureAwait(false));
            }

            return days;
        }

        public async Task RecordWaitingAsync(string table, DateOnly day, IReadOnlyList<HistoryArchiveFile> files, CancellationToken ct)
        {
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await AddFilesAsync(table, day, files, ct).ConfigureAwait(false);
            await using (var command = PartCommand(
                $"DELETE FROM wp_history.waiting_{_archive[table].Name} t WHERE t.time >= @from AND t.time < @to AND t.archive_state = 2",
                new HistoryArchivePart(table, day, day.AddDays(1))))
            {
                await command.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitConfirmedAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = Command($"SELECT pg_advisory_unlock({ArchiveLock})");
                await command.ExecuteConfirmedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                // The connection is gone, and the lock with it.
            }

            await connection.DisposeAsync().ConfigureAwait(false);
        }

        private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        /// <summary>Joins chunks that share a day: a day is archived whole.</summary>
        private static List<HistoryArchivePart> WholeDays(string table, IEnumerable<(DateTimeOffset From, DateTimeOffset To)> ranges)
        {
            var parts = new List<HistoryArchivePart>();
            foreach (var range in ranges.OrderBy(r => r.From))
            {
                var from = DateOnly.FromDateTime(range.From.UtcDateTime);
                var to = DateOnly.FromDateTime(range.To.UtcDateTime.AddTicks(-1)).AddDays(1);
                if (parts.Count > 0 && from < parts[^1].To)
                {
                    parts[^1] = parts[^1] with { To = to > parts[^1].To ? to : parts[^1].To };
                }
                else
                {
                    parts.Add(new HistoryArchivePart(table, from, to));
                }
            }

            return parts;
        }

        private static Array[] Allocate(IReadOnlyList<HistoryArchiveColumn> columns, int rows) => [.. columns.Select(c => (Array)(c.Type switch
        {
            HistoryArchiveType.Time => new DateTime?[rows],
            HistoryArchiveType.Uuid => new Guid?[rows],
            HistoryArchiveType.Whole => new long?[rows],
            HistoryArchiveType.Number => new double?[rows],
            HistoryArchiveType.Boolean => new bool?[rows],
            _ => new string?[rows],
        }))];

        private static void Set(Array column, int row, NpgsqlDataReader reader, int ordinal)
        {
            switch (column)
            {
                case DateTime?[] times: times[row] = reader.GetDateTime(ordinal); break;
                case Guid?[] ids: ids[row] = reader.GetGuid(ordinal); break;
                case long?[] integers: integers[row] = reader.GetInt64(ordinal); break;
                case double?[] numbers: numbers[row] = reader.GetDouble(ordinal); break;
                case bool?[] flags: flags[row] = reader.GetBoolean(ordinal); break;
                case string?[] texts: texts[row] = reader.GetString(ordinal); break;
                default: throw new NotSupportedException(column.GetType().Name);
            }
        }

        private NpgsqlCommand Command(string sql) => new(sql, connection) { CommandTimeout = PurgeTimeoutSeconds };

        private NpgsqlCommand PartCommand(string sql, HistoryArchivePart part)
        {
            var command = Command(sql);
            command.Parameters.AddWithValue("table", part.Table);
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("first", part.From));
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("last", part.To));
            command.Parameters.Add(Time("from", Midnight(part.From)));
            command.Parameters.Add(Time("to", Midnight(part.To)));
            return command;
        }

        private NpgsqlCommand DayCommand(string sql, string table, DateOnly day)
        {
            var command = Command(sql);
            command.Parameters.AddWithValue("table", table);
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", day));
            return command;
        }

        private async Task<List<(DateTimeOffset From, DateTimeOffset To)>> RangesAsync(string table, CancellationToken ct)
        {
            if (!timescale)
            {
                await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                return [.. (await ExistingPartitionsAsync(connection, transaction, table, ct).ConfigureAwait(false)).Select(p => (p.From, p.To))];
            }

            await using var command = Command(
                "SELECT range_start, range_end FROM timescaledb_information.chunks WHERE hypertable_schema = 'wp_history' AND hypertable_name = @table");
            command.Parameters.AddWithValue("table", table);
            return await PostgresHistoryStore.ReadAsync(command, r => (r.GetFieldValue<DateTimeOffset>(0), r.GetFieldValue<DateTimeOffset>(1)), ct).ConfigureAwait(false);
        }

        /// <summary>Whether no row of the part can carry personal data.</summary>
        private async Task<bool> PurgedAsync(HistoryArchivePart part, CancellationToken ct)
        {
            if (!IsPurged(part.Table))
            {
                return true;
            }

            await using var command = PartCommand(
                $"""
                SELECT NOT EXISTS (
                  SELECT 1 FROM generate_series(@first::date, @last::date - 1, INTERVAL '1 day') d
                  WHERE (NOT EXISTS (SELECT 1 FROM wp_history.purged_days p WHERE p.table_name = @table AND p.day = d::date)
                         OR EXISTS (SELECT 1 FROM wp_history.late_days l WHERE l.table_name = @table AND l.day = d::date))
                    AND EXISTS (SELECT 1 FROM wp_history.{part.Table} t WHERE t.time >= d::date::timestamp AT TIME ZONE 'UTC'
                                AND t.time < (d::date + 1)::timestamp AT TIME ZONE 'UTC'))
                """,
                part);
            return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        private async Task AddFilesAsync(string table, DateOnly day, IReadOnlyList<HistoryArchiveFile> files, CancellationToken ct)
        {
            foreach (var file in files)
            {
                await AddFileAsync(table, day, file, ct).ConfigureAwait(false);
            }
        }

        private async Task AddFileAsync(string table, DateOnly day, HistoryArchiveFile file, CancellationToken ct)
        {
            await using var command = DayCommand(
                """
                INSERT INTO wp_history.archived_files (table_name, day, number, path, rows, bytes, sha256, written_at)
                VALUES (@table, @day, @number, @path, @rows, @bytes, @sha256, now())
                """,
                table,
                day);
            command.Parameters.AddWithValue("number", file.Number);
            command.Parameters.AddWithValue("path", file.Path);
            command.Parameters.AddWithValue("rows", file.Rows);
            command.Parameters.AddWithValue("bytes", file.Bytes);
            command.Parameters.AddWithValue("sha256", file.Sha256);
            await command.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
        }

        private async Task CleanWaitingAsync(
            NpgsqlTransaction transaction,
            PurgeTable table,
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
            CancellationToken ct)
        {
            if (string.Equals(table.Name, "events", StringComparison.Ordinal))
            {
                await using var learn = Command(LearnSql("wp_history.waiting_events", "t.archive_state = 1"));
                await learn.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            IReadOnlyList<string> references = [];
            if (table.References is not null)
            {
                await using var select = Command(
                    $"SELECT DISTINCT x.v FROM wp_history.waiting_{table.Name} t, LATERAL ({table.References}) x(v) WHERE t.archive_state = 1 AND {Reference("x.v")}");
                select.Parameters.Add(References());
                references = await PostgresHistoryStore.ReadAsync(select, r => r.GetString(0), ct).ConfigureAwait(false);
            }

            await AddPseudonymsAsync(connection, transaction, references, pseudonyms, ct).ConfigureAwait(false);
            await using (var clean = Command($"UPDATE wp_history.waiting_{table.Name} t SET {table.Cleaned} WHERE t.archive_state = 1 AND ({table.Personal})"))
            {
                clean.Parameters.Add(References());
                await clean.ExecuteConfirmedAsync(ct).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, transaction, "DROP TABLE tmp_pseudonyms", ct).ConfigureAwait(false);
        }
    }
}
