namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>The figures of the broker that the health statistics are made of; <c>StreamMarks</c> of the messages are marks and no records (spec PIP §5.4).</summary>
internal sealed record BrokerStatistics(long StorageUsedBytes, long? StorageMaxBytes, int MembersUp, int MembersTotal,
    long StreamBytes, long StreamMessages, long StreamLastSequence, long StreamMaxBytes, IReadOnlyList<(string Name, long Lag, long Position)> Consumers, long StreamMarks = 0);

/// <summary>Reads the metadata of the broker.</summary>
internal interface ILogBrokerStatistics
{
    bool IsConnected { get; }

    /// <summary>Reads the account, the stream <paramref name="logStream"/> and the durable consumers of <paramref name="streams"/>.</summary>
    /// <exception cref="BrokerUnavailableException">The broker did not answer.</exception>
    ValueTask<BrokerStatistics> ReadStatisticsAsync(string logStream, IReadOnlyList<string> streams, CancellationToken ct);
}
