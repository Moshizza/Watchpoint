using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

/// <summary>
/// The privacy purge (spec HIS §12). Compressed chunks are updated in place: that locks rows of the old chunk only, so nothing that
/// records waits. A payload is <c>{"field":{"k":"str","v":…}}</c>, an object property <c>{"k":"obj","v":{…}}</c>, the title arguments of
/// an alarm are plain strings.
/// </summary>
internal sealed partial class PostgresHistoryStore
{
    private const string PurgeLock = "hashtext('wp_history_privacy')";

    /// <summary>Held for a day of rows: a purge and an erase of the same chunk would fail on each other's compressed rows.</summary>
    private const string DayLock = "SELECT pg_advisory_xact_lock(hashtext('wp_history_privacy_day'))";

    /// <summary>The longest statement of a purge: one day of a large site.</summary>
    private const int PurgeTimeoutSeconds = 3600;

    private const string DeclaredOfEvent =
        "SELECT f.field FROM wp_history.personal_fields f WHERE f.kind = t.kind AND f.field <> ALL(@refs)";

    // A property carries what the events of its capability declare: accessEvents.lastAccess what accessEvents.granted does.
    private const string DeclaredOfProperty =
        "SELECT f.field FROM wp_history.personal_fields f WHERE split_part(f.kind, '.', 1) = split_part(t.path, '.', 1) AND f.field <> ALL(@refs)";

    // The row does not say which event raised the alarm: every known field counts, references too.
    private const string TitleKeys =
        "ARRAY(SELECT 'titleArg.' || field FROM wp_history.personal_fields UNION SELECT 'titleArg.' || r FROM unnest(@refs) r)";

    /// <summary>In the order of the purge: the events first, their rows show which fields are personal.</summary>
    private static readonly PurgeTable[] _purgeTables =
    [
        new(
            "events",
            "entity_id",
            $"""
            t.personal IS NOT NULL
            OR EXISTS (SELECT 1 FROM unnest(t.person_refs) v WHERE {Reference("v")})
            OR EXISTS (SELECT 1 FROM unnest(@refs) r WHERE {Reference("(t.payload->r->>'v')")} OR {Reference("(t.title_args->r->>'v')")})
            OR EXISTS ({DeclaredOfEvent} AND (t.payload ? f.field OR t.title_args ? f.field))
            """,
            $"""
            personal = NULL,
            person_refs = (SELECT array_agg(DISTINCT coalesce(p.pseudonym, v)) FROM unnest(t.person_refs) v LEFT JOIN tmp_pseudonyms p ON p.reference = v),
            payload = (t.payload - ARRAY({DeclaredOfEvent})) || {Replaced("t.payload")},
            title_args = (t.title_args - ARRAY({DeclaredOfEvent})) || {Replaced("t.title_args")}
            """,
            "SELECT unnest(t.person_refs) UNION ALL SELECT t.payload->r->>'v' FROM unnest(@refs) r UNION ALL SELECT t.title_args->r->>'v' FROM unnest(@refs) r"),
        new(
            "alarm_timeline",
            "alarm_id",
            $"jsonb_typeof(t.body->'detail') = 'object' AND t.body->'detail' ?| {TitleKeys}",
            $"body = jsonb_set(t.body, '{{detail}}', (t.body->'detail') - {TitleKeys})",
            null),
        new(
            "property_changes",
            "device_id",
            $"""
            t.v_json->>'k' = 'obj' AND (
              EXISTS (SELECT 1 FROM unnest(@refs) r WHERE {Reference("(t.v_json->'v'->>r)")})
              OR EXISTS ({DeclaredOfProperty} AND t.v_json->'v' ? f.field))
            """,
            $$"""
            v_json = jsonb_set(t.v_json, '{v}', ((t.v_json->'v') - ARRAY({{DeclaredOfProperty}})) || coalesce(
              (SELECT jsonb_object_agg(r, p.pseudonym) FROM unnest(@refs) r JOIN tmp_pseudonyms p ON p.reference = t.v_json->'v'->>r), '{}'))
            """,
            "SELECT t.v_json->'v'->>r FROM unnest(@refs) r"),
    ];

    public IHistoryPrivacyStore Privacy => this;

    public async Task<IHistoryPurgeSession?> TryBeginPurgeAsync(CancellationToken ct)
    {
        var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand($"SELECT pg_try_advisory_lock({PurgeLock})", connection);
            if ((bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                return new PurgeSession(connection, await IsTimescaleAsync(connection, ct).ConfigureAwait(false));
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

    public async Task<IReadOnlyDictionary<string, long>> CountPersonalRowsAsync(
        DateTimeOffset before, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Counted with the fields known now, as a purge would first remember them. The transaction is not committed.
        await AddFieldsAsync(connection, transaction, fields, ct).ConfigureAwait(false);
        await using (var learn = new NpgsqlCommand(LearnSql("wp_history.events", "t.time < @to"), connection, transaction) { CommandTimeout = PurgeTimeoutSeconds })
        {
            learn.Parameters.Add(Time("to", before));
            await learn.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in _purgeTables)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT count(*) FROM wp_history.{table.Name} t WHERE t.time < @to AND ({table.Personal})", connection, transaction)
            {
                CommandTimeout = PurgeTimeoutSeconds,
            };
            command.Parameters.Add(Time("to", before));
            command.Parameters.Add(References());
            result[table.Name] = (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        await transaction.RollbackAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>Whether a text is a reference that still has to be replaced.</summary>
    private static string Reference(string text) => $"({text} <> '' AND {text} !~ '^{HistoryPersonReferences.PseudonymPrefix}[0-9a-f]{{16}}$')";

    private static string Replaced(string column) =>
        $"coalesce((SELECT jsonb_object_agg(r, jsonb_build_object('k', 'str', 'v', p.pseudonym)) FROM unnest(@refs) r JOIN tmp_pseudonyms p ON p.reference = {column}->r->>'v'), '{{}}')";

    /// <summary>The fields that were split off as personal when the event was written: also those of system events and of packages removed since.</summary>
    private static string LearnSql(string rows, string condition) =>
        $"""
        INSERT INTO wp_history.personal_fields (kind, field)
        SELECT DISTINCT t.kind, k FROM {rows} t, jsonb_object_keys(t.personal) k WHERE t.personal IS NOT NULL AND {condition}
        ON CONFLICT DO NOTHING
        """;

    private static NpgsqlParameter Time(string name, DateTimeOffset value) => new(name, NpgsqlDbType.TimestampTz) { Value = value.UtcDateTime };

    private static NpgsqlParameter<string[]> References() => new NpgsqlParameter<string[]>("refs", [.. HistoryPersonReferences.Fields]);

    private static async Task AddFieldsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO wp_history.personal_fields (kind, field) SELECT * FROM unnest(@kinds, @fields) ON CONFLICT DO NOTHING", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string[]>("kinds", [.. fields.Select(f => f.Kind)]));
        command.Parameters.Add(new NpgsqlParameter<string[]>("fields", [.. fields.Select(f => f.Field)]));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Notes the old days of a batch in the transaction that writes it, so that the purge comes back to them. The purge reads the notes
    /// before the rows: a batch that commits later leaves its note for the next pass.
    /// </summary>
    private static Task<int> MarkLateDaysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, string batch, CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            $"INSERT INTO wp_history.late_days (table_name, day) SELECT DISTINCT '{table}', (time AT TIME ZONE 'UTC')::date FROM {batch} WHERE time < now() - INTERVAL '12 hours'",
            ct);

    private static async Task<List<T>> ReadAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        var result = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(read(reader));
        }

        return result;
    }

    /// <summary>Creates <c>tmp_pseudonyms</c> with the pseudonym of every reference.</summary>
    private static async Task AddPseudonymsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<string> references,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, "CREATE TEMP TABLE tmp_pseudonyms (reference text PRIMARY KEY, pseudonym text NOT NULL) ON COMMIT DROP", ct).ConfigureAwait(false);
        if (references.Count == 0)
        {
            return;
        }

        var map = await pseudonyms(references, ct).ConfigureAwait(false);
        await using var insert = new NpgsqlCommand("INSERT INTO tmp_pseudonyms SELECT * FROM unnest(@references, @pseudonyms)", connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter<string[]>("references", [.. references]));
        insert.Parameters.Add(new NpgsqlParameter<string[]>("pseudonyms", [.. references.Select(r => map[r])]));
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "ANALYZE tmp_pseudonyms", ct).ConfigureAwait(false);
    }

    /// <summary>A table with personal data.</summary>
    /// <param name="Name">The table.</param>
    /// <param name="Segment">The column its chunks are compressed by.</param>
    /// <param name="Personal">The condition of a row <c>t</c> that carries personal data.</param>
    /// <param name="Cleaned">The assignments that remove it.</param>
    /// <param name="References">The query of the references of a row; null when they are removed, not replaced.</param>
    private sealed record PurgeTable(string Name, string Segment, string Personal, string Cleaned, string? References);

    /// <summary>Removes the personal data of rows, one day of a table in one transaction.</summary>
    private abstract class DayCleaner(NpgsqlConnection connection, bool timescale)
    {
        protected NpgsqlConnection Connection => connection;

        /// <summary>Which rows <c>t</c> of the table, besides that they carry personal data.</summary>
        protected abstract string Condition(PurgeTable table);

        /// <summary>Adds the parameters of <see cref="Condition"/>.</summary>
        protected abstract void Bind(NpgsqlCommand command);

        /// <summary>Begins the transaction of a day, after the one of the other purge or erase.</summary>
        protected async Task<NpgsqlTransaction> BeginDayAsync(CancellationToken ct)
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                await using (var turn = new NpgsqlCommand(DayLock, connection, transaction) { CommandTimeout = PurgeTimeoutSeconds })
                {
                    await turn.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await ExecuteAsync(connection, transaction, $"SET LOCAL lock_timeout = '{PolicyLockTimeout}'", ct).ConfigureAwait(false);
                if (timescale)
                {
                    // The limit (100,000 rows) is meant for updates that reach further than intended; this one is a day of a table.
                    await ExecuteAsync(connection, transaction, "SET LOCAL timescaledb.max_tuples_decompressed_per_dml_transaction = 0", ct).ConfigureAwait(false);
                }

                return transaction;
            }
            catch
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        protected async Task<long> CleanAsync(
            NpgsqlTransaction transaction,
            HistoryPurgeDay day,
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
            CancellationToken ct)
        {
            var table = _purgeTables.Single(t => string.Equals(t.Name, day.Table, StringComparison.Ordinal));
            // Only the segments with personal data are decompressed.
            var (segments, unsegmented) = await SegmentsAsync(transaction, table, day, ct).ConfigureAwait(false);
            long rows = 0;
            if (segments.Length > 0 || unsegmented)
            {
                await FillPseudonymsAsync(transaction, table, day, pseudonyms, ct).ConfigureAwait(false);
                if (segments.Length > 0)
                {
                    await using var update = RowsCommand(UpdateSql(table, $"t.{table.Segment} = ANY(@segments)"), transaction, day);
                    update.Parameters.Add(new NpgsqlParameter<Guid[]>("segments", segments));
                    rows += await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (unsegmented)
                {
                    await using var update = RowsCommand(UpdateSql(table, $"t.{table.Segment} IS NULL"), transaction, day);
                    rows += await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (timescale)
                {
                    await RecompressAsync(transaction, day, ct).ConfigureAwait(false);
                }
            }

            return rows;
        }

        private string UpdateSql(PurgeTable table, string segment) =>
            $"UPDATE wp_history.{table.Name} t SET {table.Cleaned} WHERE t.time >= @from AND t.time < @to AND {segment} AND ({table.Personal}) AND ({Condition(table)})";

        private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        protected NpgsqlCommand Command(string sql, NpgsqlTransaction transaction, HistoryPurgeDay day)
        {
            var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = PurgeTimeoutSeconds };
            command.Parameters.Add(Time("from", Midnight(day.Day)));
            command.Parameters.Add(Time("to", Midnight(day.Day.AddDays(1))));
            command.Parameters.Add(References());
            return command;
        }

        private NpgsqlCommand RowsCommand(string sql, NpgsqlTransaction transaction, HistoryPurgeDay day)
        {
            var command = Command(sql, transaction, day);
            Bind(command);
            return command;
        }

        private async Task<(Guid[] Segments, bool Unsegmented)> SegmentsAsync(NpgsqlTransaction transaction, PurgeTable table, HistoryPurgeDay day, CancellationToken ct)
        {
            await using var command = RowsCommand(
                $"SELECT DISTINCT t.{table.Segment} FROM wp_history.{table.Name} t WHERE t.time >= @from AND t.time < @to AND ({table.Personal}) AND ({Condition(table)})", transaction, day);
            var found = await ReadAsync(command, r => r.IsDBNull(0) ? (Guid?)null : r.GetGuid(0), ct).ConfigureAwait(false);
            return ([.. found.OfType<Guid>()], found.Contains(null));
        }

        private async Task FillPseudonymsAsync(
            NpgsqlTransaction transaction,
            PurgeTable table,
            HistoryPurgeDay day,
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
            CancellationToken ct)
        {
            IReadOnlyList<string> references = [];
            if (table.References is not null)
            {
                await using var select = RowsCommand(
                    $"SELECT DISTINCT x.v FROM wp_history.{table.Name} t, LATERAL ({table.References}) x(v) WHERE t.time >= @from AND t.time < @to AND {Reference("x.v")} AND ({Condition(table)})",
                    transaction,
                    day);
                references = await ReadAsync(select, r => r.GetString(0), ct).ConfigureAwait(false);
            }

            await AddPseudonymsAsync(connection, transaction, references, pseudonyms, ct).ConfigureAwait(false);
        }

        private async Task RecompressAsync(NpgsqlTransaction transaction, HistoryPurgeDay day, CancellationToken ct)
        {
            await using var command = Command(
                """
                SELECT count(compress_chunk(format('%I.%I', chunk_schema, chunk_name)::regclass)) FROM timescaledb_information.chunks
                WHERE hypertable_schema = 'wp_history' AND hypertable_name = @table AND is_compressed AND range_start < @to AND range_end > @from
                """,
                transaction,
                day);
            command.Parameters.AddWithValue("table", day.Table);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class PurgeSession(NpgsqlConnection connection, bool timescale) : DayCleaner(connection, timescale), IHistoryPurgeSession
    {
        protected override string Condition(PurgeTable table) => "true";

        protected override void Bind(NpgsqlCommand command)
        {
        }

        public Task AddPersonalFieldsAsync(IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct) => AddFieldsAsync(Connection, null, fields, ct);

        public async Task<HistoryPurgePlan> PlanAsync(DateOnly before, IReadOnlyDictionary<string, DateOnly> sooner, CancellationToken ct)
        {
            var days = new List<HistoryPurgeDay>();
            foreach (var table in _purgeTables)
            {
                // From the oldest row on; days whose rows retention has dropped are over.
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH oldest AS (SELECT (min(time) AT TIME ZONE 'UTC')::date AS day FROM wp_history.{table.Name})
                    SELECT d::date FROM oldest, generate_series(oldest.day, @before::date - 1, INTERVAL '1 day') d
                    WHERE NOT EXISTS (SELECT 1 FROM wp_history.purged_days p WHERE p.table_name = @table AND p.day = d::date)
                       OR EXISTS (SELECT 1 FROM wp_history.late_days l WHERE l.table_name = @table AND l.day = d::date)
                    ORDER BY 1
                    """,
                    Connection);
                command.Parameters.AddWithValue("table", table.Name);
                command.Parameters.Add(new NpgsqlParameter<DateOnly>("before", sooner.TryGetValue(table.Name, out var due) && due > before ? due : before));
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    days.Add(new HistoryPurgeDay(table.Name, reader.GetFieldValue<DateOnly>(0)));
                }
            }

            await using var first = new NpgsqlCommand("SELECT min(purged_at) FROM wp_history.purged_days", Connection);
            return new HistoryPurgePlan(
                days,
                await first.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc), TimeSpan.Zero) : null);
        }

        public async Task<long> PurgeDayAsync(
            HistoryPurgeDay day,
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
            CancellationToken ct)
        {
            await using var transaction = await BeginDayAsync(ct).ConfigureAwait(false);

            // Read before the rows: what is noted later stays for the next pass.
            var late = await LateAsync(transaction, day, ct).ConfigureAwait(false);
            if (string.Equals(day.Table, "events", StringComparison.Ordinal))
            {
                await using var learn = Command(LearnSql("wp_history.events", "t.time >= @from AND t.time < @to"), transaction, day);
                await learn.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var rows = await CleanAsync(transaction, day, pseudonyms, ct).ConfigureAwait(false);
            await using (var done = new NpgsqlCommand(
                """
                WITH noted AS (DELETE FROM wp_history.late_days WHERE id = ANY(@late))
                INSERT INTO wp_history.purged_days AS p (table_name, day, rows, purged_at) VALUES (@table, @day, @rows, now())
                ON CONFLICT (table_name, day) DO UPDATE SET rows = p.rows + EXCLUDED.rows, purged_at = EXCLUDED.purged_at
                """,
                Connection,
                transaction))
            {
                done.Parameters.Add(new NpgsqlParameter<long[]>("late", late));
                done.Parameters.AddWithValue("table", day.Table);
                done.Parameters.Add(new NpgsqlParameter<DateOnly>("day", day.Day));
                done.Parameters.AddWithValue("rows", rows);
                await done.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return rows;
        }

        public async Task ForgetDroppedDaysAsync(CancellationToken ct)
        {
            foreach (var table in _purgeTables)
            {
                // One statement: a note and the late row it stands for are seen together or not at all.
                await using var command = new NpgsqlCommand(
                    $"""
                    WITH oldest AS (SELECT coalesce((min(time) AT TIME ZONE 'UTC')::date, 'infinity') AS day FROM wp_history.{table.Name}),
                    late AS (DELETE FROM wp_history.late_days l USING oldest o WHERE l.table_name = @table AND l.day < o.day)
                    DELETE FROM wp_history.purged_days p USING oldest o WHERE p.table_name = @table AND p.day < o.day
                    """,
                    Connection);
                command.Parameters.AddWithValue("table", table.Name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({PurgeLock})", Connection);
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
            {
                // The connection is gone, and the lock with it.
            }

            await Connection.DisposeAsync().ConfigureAwait(false);
        }

        private async Task<long[]> LateAsync(NpgsqlTransaction transaction, HistoryPurgeDay day, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("SELECT id FROM wp_history.late_days WHERE table_name = @table AND day = @day", Connection, transaction);
            command.Parameters.AddWithValue("table", day.Table);
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("day", day.Day));
            return [.. await ReadAsync(command, r => r.GetInt64(0), ct).ConfigureAwait(false)];
        }
    }
}
