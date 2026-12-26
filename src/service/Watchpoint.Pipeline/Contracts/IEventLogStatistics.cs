namespace Watchpoint.Pipeline.Contracts;

/// <summary>The lag of one durable consumer of the event log.</summary>
/// <param name="Consumer">The consumer name.</param>
/// <param name="Lag">Records not yet acknowledged.</param>
/// <param name="Position">The sequence in its stream up to which it has acknowledged every record it wants.</param>
public sealed record EventLogConsumerStatistics(string Consumer, long Lag, long Position = 0);

/// <summary>The event log as the NATS server describes it (spec HLT §5).</summary>
/// <param name="MembersUp">Servers holding the <c>WP_LOG</c> stream that are online.</param>
/// <param name="MembersTotal">Servers that should hold it.</param>
/// <param name="StorageUsedBytes">JetStream file storage used by the account.</param>
/// <param name="StorageMaxBytes">The account limit, or null when the account has none.</param>
/// <param name="Consumers">The durable consumers.</param>
/// <param name="ReservedBytes">The bytes <c>WP_LOG</c> may hold.</param>
/// <param name="IngestBytesPerSecond">What <c>WP_LOG</c> took per second lately, or null until two readings are far enough apart.</param>
/// <param name="Retention">The configured <c>Log:Retention</c>.</param>
/// <param name="AtFloor">Whether the stream is sized at its 64 MB floor.</param>
public sealed record EventLogStatistics(int MembersUp, int MembersTotal, long StorageUsedBytes, long? StorageMaxBytes,
    IReadOnlyList<EventLogConsumerStatistics> Consumers, long ReservedBytes, double? IngestBytesPerSecond, TimeSpan Retention, bool AtFloor);

/// <summary>Read-only statistics of the event log: metadata requests only, no message is read.</summary>
public interface IEventLogStatistics
{
    /// <summary>Reads them now.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The statistics, or null when NATS is not connected or does not answer. Never throws otherwise.</returns>
    ValueTask<EventLogStatistics?> ReadAsync(CancellationToken ct);
}
