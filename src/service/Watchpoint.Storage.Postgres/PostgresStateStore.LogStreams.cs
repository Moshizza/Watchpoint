using Npgsql;
using NpgsqlTypes;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Postgres;

/// <summary><c>wp_state.log_streams</c> (spec PIP §5.6).</summary>
internal sealed partial class PostgresStateStore : IEventLogIdentityStore
{
    async Task<EventLogIdentity?> IEventLogIdentityStore.ReadAsync(string stream, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT generation, created, sequence, record_id, record_time, replaced_at, newest_had, newest_now, acknowledged_at, acknowledged_by, resume_from, known_as "
            + "FROM wp_state.log_streams WHERE stream = @stream",
            connection);
        command.Parameters.AddWithValue("stream", stream);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        DateTimeOffset? Time(int column) => reader.IsDBNull(column) ? null : reader.GetFieldValue<DateTimeOffset>(column);
        var replaced = Time(5) is { } at
            ? new EventLogReplacement(at, Time(6), Time(7), Time(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? 1 : reader.GetInt64(10))
            : null;
        return new EventLogIdentity(
            stream, reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3), Time(4), replaced,
            reader.IsDBNull(11) ? null : reader.GetInt64(11));
    }

    async Task<bool> IEventLogIdentityStore.TryWriteAsync(EventLogIdentity row, int? expectedGeneration, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            expectedGeneration is null
                ? "INSERT INTO wp_state.log_streams (stream, generation, created, sequence, record_id, record_time, replaced_at, newest_had, newest_now, acknowledged_at, acknowledged_by, resume_from, known_as) "
                    + "VALUES (@stream, @generation, @created, @sequence, @record, @time, @at, @had, @now, @ackAt, @ackBy, @resume, @knownAs) ON CONFLICT (stream) DO NOTHING"
                : "UPDATE wp_state.log_streams SET generation = @generation, created = @created, sequence = @sequence, record_id = @record, record_time = @time, "
                    + "replaced_at = @at, newest_had = @had, newest_now = @now, resume_from = @resume, known_as = @knownAs, "
                    // Within a generation an acknowledgement given meanwhile stays.
                    + "acknowledged_at = CASE WHEN generation = @generation THEN acknowledged_at ELSE @ackAt END, "
                    + "acknowledged_by = CASE WHEN generation = @generation THEN acknowledged_by ELSE @ackBy END "
                    + "WHERE stream = @stream AND generation = @expected AND (generation <> @generation OR sequence <= @sequence)",
            connection);
        void Add(string name, NpgsqlDbType type, object? value) => command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        Add("stream", NpgsqlDbType.Text, row.Stream);
        Add("generation", NpgsqlDbType.Integer, row.Generation);
        Add("created", NpgsqlDbType.Bigint, row.Created);
        Add("sequence", NpgsqlDbType.Bigint, row.Sequence);
        Add("record", NpgsqlDbType.Text, row.RecordId);
        Add("time", NpgsqlDbType.TimestampTz, row.RecordTime?.UtcDateTime);
        Add("at", NpgsqlDbType.TimestampTz, row.Replaced?.At.UtcDateTime);
        Add("had", NpgsqlDbType.TimestampTz, row.Replaced?.NewestHad?.UtcDateTime);
        Add("now", NpgsqlDbType.TimestampTz, row.Replaced?.NewestNow?.UtcDateTime);
        Add("ackAt", NpgsqlDbType.TimestampTz, row.Replaced?.AcknowledgedAt?.UtcDateTime);
        Add("ackBy", NpgsqlDbType.Text, row.Replaced?.AcknowledgedBy);
        Add("resume", NpgsqlDbType.Bigint, row.Replaced?.ResumeFrom);
        Add("knownAs", NpgsqlDbType.Bigint, row.KnownAs);
        if (expectedGeneration is { } expected)
        {
            Add("expected", NpgsqlDbType.Integer, expected);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    async Task<bool> IEventLogIdentityStore.TryClaimRecreationAsync(string stream, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE wp_state.log_streams SET recreate_claim_until = @until WHERE stream = @stream AND (recreate_claim_until IS NULL OR recreate_claim_until <= @now)",
            connection);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("now", now.UtcDateTime);
        command.Parameters.AddWithValue("until", until.UtcDateTime);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    async Task<bool> IEventLogIdentityStore.AcknowledgeAsync(string stream, int generation, string by, DateTimeOffset at, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "UPDATE wp_state.log_streams SET acknowledged_at = @at, acknowledged_by = @by "
            + "WHERE stream = @stream AND generation = @generation AND replaced_at IS NOT NULL AND acknowledged_at IS NULL",
            connection);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("by", by);
        command.Parameters.AddWithValue("at", at.UtcDateTime);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }
}
