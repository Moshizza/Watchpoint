using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres.History;

/// <summary>
/// The rows of one person (spec HIS §12). The references of compressed rows have no index: every request reads all history once per table.
/// </summary>
internal sealed partial class PostgresHistoryStore
{
    private const int MaxRelated = 100;

    private const string EventOfPerson =
        "(t.person_refs @> ARRAY[@person] OR EXISTS (SELECT 1 FROM unnest(@refs) r WHERE t.payload->r->>'v' = @person OR t.title_args->r->>'v' = @person))";

    private const string TitleOfPerson = "EXISTS (SELECT 1 FROM unnest(@refs) r WHERE t.body->'detail'->>('titleArg.' || r) = @person)";

    private const string PropertyOfPerson = "(t.v_json->>'k' = 'obj' AND EXISTS (SELECT 1 FROM unnest(@refs) r WHERE t.v_json->'v'->>r = @person))";

    // A title without a reference: it has a name of the person, and nothing personal that is not the person's.
    private const string TitleByName =
        $"""
        (NOT {TitleOfPerson} AND CASE WHEN jsonb_typeof(t.body->'detail') = 'object' THEN
          EXISTS (SELECT 1 FROM unnest(@fields, @values) x(f, v) WHERE x.f <> ALL(@refs) AND t.body->'detail'->>('titleArg.' || x.f) = x.v)
          AND NOT EXISTS (
            SELECT 1 FROM jsonb_each_text(t.body->'detail') d(k, v)
            WHERE d.v <> '' AND d.k = ANY({TitleKeys}) AND NOT EXISTS (SELECT 1 FROM unnest(@fields, @values) x(f, v) WHERE d.k = 'titleArg.' || x.f AND d.v = x.v))
          ELSE false END)
        """;

    public async Task<HistorySubject> FindSubjectAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, int sample, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Not committed: a search leaves nothing behind.
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var subject = await SubjectAsync(connection, transaction, person, fields, ct).ConfigureAwait(false);
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        DateTimeOffset? first = null;
        DateTimeOffset? last = null;
        foreach (var (table, from) in new[]
        {
            ("events", "tmp_subject"),
            ("alarm_timeline", $"wp_history.alarm_timeline t WHERE {TitleOfPerson}"),
            ("property_changes", $"wp_history.property_changes t WHERE {PropertyOfPerson}"),
        })
        {
            await using var command = subject.Command($"SELECT count(*), min(time), max(time) FROM {from}", connection, transaction);
            var (count, min, max) = (await ReadAsync(command, r => (r.GetInt64(0), At(r, 1), At(r, 2)), ct).ConfigureAwait(false))[0];
            rows[table] = count;
            first = min < first || first is null ? min ?? first : first;
            last = max > last || last is null ? max ?? last : last;
        }

        await using var titles = subject.Command($"SELECT count(*) FROM wp_history.alarm_timeline t WHERE {TitleByName}", connection, transaction);
        var byName = (long)(await titles.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        await using var newest = subject.Command("SELECT id, time, kind, source_name FROM tmp_subject ORDER BY time DESC, id DESC LIMIT @sample", connection, transaction);
        newest.Parameters.AddWithValue("sample", sample);
        var events = await ReadAsync(newest, r => new HistorySubjectEvent(r.GetGuid(0), At(r, 1)!.Value, r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)), ct).ConfigureAwait(false);
        await transaction.RollbackAsync(ct).ConfigureAwait(false);
        return new HistorySubject(rows, byName, first, last, subject.Related(), events);
    }

    public async IAsyncEnumerable<HistorySubjectRow> ReadSubjectAsync(string person, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SET LOCAL timezone = 'UTC'", ct).ConfigureAwait(false);
        var subject = new Subject(person, [], []);
        foreach (var (table, sql) in new[]
        {
            ("events",
                $$"""
                SELECT jsonb_build_object('id', id, 'time', time, 'sourceTime', source_time, 'kind', kind, 'device', entity_id, 'deviceName', source_name,
                  'locations', location_names, 'data', (SELECT coalesce(jsonb_object_agg(key, value->'v'), '{}') FROM jsonb_each(t.payload || coalesce(t.personal, '{}'))))
                FROM wp_history.events t WHERE {{EventOfPerson}} ORDER BY time, id
                """),
            ("alarm_timeline",
                $"""
                SELECT jsonb_build_object('alarm', alarm_id, 'time', time, 'kind', kind, 'title',
                  (SELECT jsonb_object_agg(substr(key, 10), value) FROM jsonb_each(t.body->'detail') WHERE key LIKE 'titleArg.%'))
                FROM wp_history.alarm_timeline t WHERE {TitleOfPerson} ORDER BY time, record_id
                """),
            ("property_changes",
                $"""
                SELECT jsonb_build_object('device', device_id, 'property', path, 'time', time, 'value', v_json->'v')
                FROM wp_history.property_changes t WHERE {PropertyOfPerson} ORDER BY time, record_id
                """),
        })
        {
            await using var command = subject.Command(sql, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                yield return new HistorySubjectRow(table, reader.GetString(0));
            }
        }
    }

    public async Task<IHistoryEraseSession> BeginEraseAsync(string person, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
    {
        var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var subject = await SubjectAsync(connection, transaction, person, fields, ct).ConfigureAwait(false);
            var days = new List<HistoryPurgeDay>();
            foreach (var table in new[] { "alarm_timeline", "property_changes", "events" })
            {
                await using var command = subject.Command(
                    $"SELECT DISTINCT (t.time AT TIME ZONE 'UTC')::date FROM wp_history.{table} t WHERE {OfPerson(table)} ORDER BY 1", connection, transaction);
                days.AddRange((await ReadAsync(command, r => r.GetFieldValue<DateOnly>(0), ct).ConfigureAwait(false)).Select(d => new HistoryPurgeDay(table, d)));
            }

            // Keeps the fields learnt from the events of the person.
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new EraseSession(connection, await IsTimescaleAsync(connection, ct).ConfigureAwait(false), subject, days);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string OfPerson(string table) => table switch
    {
        "events" => EventOfPerson,
        "alarm_timeline" => $"({TitleOfPerson} OR {TitleByName})",
        _ => PropertyOfPerson,
    };

    private static DateTimeOffset? At(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);

    /// <summary>Copies the events of the person to <c>tmp_subject</c> until the transaction ends, and reads the names and references in them.</summary>
    private static async Task<Subject> SubjectAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string person, IReadOnlyCollection<HistoryPersonalField> fields, CancellationToken ct)
    {
        await AddFieldsAsync(connection, transaction, fields, ct).ConfigureAwait(false);
        var subject = new Subject(person, [], []);
        await using (var copy = subject.Command(
            $"""
            CREATE TEMP TABLE tmp_subject ON COMMIT DROP AS
            SELECT time, id, kind, source_name, payload, personal, title_args, person_refs FROM wp_history.events t WHERE {EventOfPerson}
            """,
            connection,
            transaction))
        {
            await copy.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ExecuteAsync(
            connection,
            transaction,
            """
            INSERT INTO wp_history.personal_fields (kind, field)
            SELECT DISTINCT t.kind, k FROM tmp_subject t, jsonb_object_keys(t.personal) k WHERE t.personal IS NOT NULL ON CONFLICT DO NOTHING
            """,
            ct).ConfigureAwait(false);
        await using var command = subject.Command(
            $"""
            SELECT DISTINCT x.f, x.v FROM tmp_subject t, LATERAL (
              SELECT key, value->>'v' FROM jsonb_each(t.personal) WHERE value->>'k' = 'str'
              UNION ALL SELECT d.field, a->d.field->>'v' FROM ({DeclaredOfEvent}) d, unnest(ARRAY[t.payload, t.title_args]) a WHERE a->d.field->>'k' = 'str'
              UNION ALL SELECT r, a->r->>'v' FROM unnest(@refs) r, unnest(ARRAY[t.payload, t.title_args]) a
              UNION ALL SELECT '', v FROM unnest(t.person_refs) v
            ) x(f, v) WHERE {Reference("x.v")}
            """,
            connection,
            transaction);
        var found = await ReadAsync(command, r => (Field: r.GetString(0), Value: r.GetString(1)), ct).ConfigureAwait(false);
        return new Subject(person, [.. found.Select(f => f.Field)], [.. found.Select(f => f.Value)]);
    }

    /// <summary>A person: the reference, and the names and references of the person's events as pairs of field and value.</summary>
    private sealed record Subject(string Person, string[] Fields, string[] Values)
    {
        public IReadOnlyList<string> Related() =>
        [
            .. Fields.Zip(Values)
                .Where(p => (p.First.Length == 0 || HistoryPersonReferences.Fields.Contains(p.First, StringComparer.Ordinal)) && !string.Equals(p.Second, Person, StringComparison.Ordinal))
                .Select(p => p.Second).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxRelated),
        ];

        public void Bind(NpgsqlCommand command)
        {
            command.Parameters.Add(new NpgsqlParameter("person", NpgsqlDbType.Text) { Value = Person });
            command.Parameters.Add(new NpgsqlParameter<string[]>("fields", Fields));
            command.Parameters.Add(new NpgsqlParameter<string[]>("values", Values));
        }

        public NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = PurgeTimeoutSeconds };
            Bind(command);
            command.Parameters.Add(References());
            return command;
        }
    }

    private sealed class EraseSession(NpgsqlConnection connection, bool timescale, Subject subject, IReadOnlyList<HistoryPurgeDay> days)
        : DayCleaner(connection, timescale), IHistoryEraseSession
    {
        public IReadOnlyList<HistoryPurgeDay> Days => days;

        protected override string Condition(PurgeTable table) => OfPerson(table.Name);

        protected override void Bind(NpgsqlCommand command) => subject.Bind(command);

        public async Task<long> EraseDayAsync(
            HistoryPurgeDay day,
            Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> pseudonyms,
            CancellationToken ct)
        {
            await using var transaction = await BeginDayAsync(ct).ConfigureAwait(false);
            var rows = await CleanAsync(transaction, day, pseudonyms, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return rows;
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
