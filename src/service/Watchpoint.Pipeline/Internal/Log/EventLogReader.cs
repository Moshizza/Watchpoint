using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// The log reader (spec PIP §5.4). A replay covers the sequences up to the last one present when it started; when the
/// broker breaks off, the replay resumes after the last record it yielded, so nothing is skipped or repeated.
/// </summary>
internal sealed class EventLogReader(
    ILogBroker broker, PipelineOptions options, TimeProvider timeProvider, ILogger<EventLogReader> logger, IEventLogIdentity? identity = null)
    : IEventLogReader
{
    private readonly LogNaming _naming = new(options);

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) =>
        ReadAsync(LogStream.Log, [_naming.PartitionFilter(partition)], fromSequence, ct);

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        return partitions.Count == 0
            ? AsyncEnumerable.Empty<LogRecord>()
            : ReadAsync(LogStream.Log, _naming.PartitionFilters(partitions), fromSequence, ct);
    }

    public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) =>
        stream is LogStream.Cfg or LogStream.Sys or LogStream.Aut
            ? ReadAsync(stream, [_naming.StreamSubjects(stream)], fromSequence, ct)
            : throw new ArgumentOutOfRangeException(nameof(stream), stream, "ReadGlobalAsync reads WP_CFG, WP_SYS or WP_AUT only.");

    public async ValueTask<long> GetLastSequenceAsync(CancellationToken ct) =>
        (await StateAsync(LogStream.Log, ct).ConfigureAwait(false)).LastSequence;

    public async ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct)
    {
        var state = await StateAsync(LogStream.Log, ct).ConfigureAwait(false);
        return state.Messages > 0 ? state.FirstSequence : state.LastSequence + 1;
    }

    public async ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct)
    {
        // One rule with the running node (spec PIP §5.6, STA §8.4): the stream is looked at now, also for a restore of the server's files.
        var generation = identity is null ? 0 : await identity.CheckAsync(stream, null, ct).ConfigureAwait(false);
        var state = await StateAsync(stream, ct).ConfigureAwait(false);
        return new LogStreamEnd(identity?.Stream(stream) ?? (state.Created.UtcTicks + generation), state.LastSequence) { ResumeFrom = identity?.ResumeFrom(stream) ?? 1 };
    }

    public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, CancellationToken ct)
    {
        var name = _naming.StreamName(stream);
        var filter = partition is { } p ? _naming.PartitionFilter(p) : _naming.StreamSubjects(stream);
        return BrokerRetry.RunAsync(FindAsync, options, timeProvider, logger, ct);

        async ValueTask<long?> FindAsync(CancellationToken token)
        {
            if (await broker.FindSequenceAsync(name, [filter], from, token).ConfigureAwait(false) is { } found)
            {
                return found;
            }

            // The server that answers may be one that has just come back (#419): there is nothing only when the leader has nothing either.
            return await broker.GetLastTimeAsync(name, filter, token).ConfigureAwait(false) is { } last && last >= from
                ? throw new BrokerUnavailableException($"The server that searched {name} is behind: it has nothing since {from:O}, the last record is of {last:O}.")
                : null;
        }
    }

    private ValueTask<BrokerStreamState> StateAsync(LogStream stream, CancellationToken ct) =>
        BrokerRetry.RunAsync(token => broker.GetStateAsync(_naming.StreamName(stream), token), options, timeProvider, logger, ct);

    private async IAsyncEnumerable<LogRecord> ReadAsync(
        LogStream stream, IReadOnlyList<string> filters, long fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        var streamName = _naming.StreamName(stream);
        var end = (await StateAsync(stream, ct).ConfigureAwait(false)).LastSequence;
        await foreach (var record in LogReplay.ReadAsync(broker, streamName, filters, fromSequence, end, options, timeProvider, logger, ct).ConfigureAwait(false))
        {
            yield return record;
        }
    }
}
