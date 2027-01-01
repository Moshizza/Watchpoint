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

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, long toSequence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        return partitions.Count == 0
            ? AsyncEnumerable.Empty<LogRecord>()
            : LogReplay.ReadAsync(
                broker, _naming.StreamName(LogStream.Log), _naming.PartitionFilters(partitions), fromSequence, toSequence, options, timeProvider, logger, ct);
    }

    public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) =>
        stream is LogStream.Cfg or LogStream.Sys or LogStream.Aut
            ? ReadAsync(stream, [_naming.StreamSubjects(stream)], fromSequence, ct)
            : throw new ArgumentOutOfRangeException(nameof(stream), stream, "ReadGlobalAsync reads WP_CFG, WP_SYS or WP_AUT only.");

    public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, long toSequence, CancellationToken ct) =>
        stream is LogStream.Cfg or LogStream.Sys or LogStream.Aut
            ? LogReplay.ReadAsync(
                broker, _naming.StreamName(stream), [_naming.StreamSubjects(stream)], fromSequence, toSequence, options, timeProvider, logger, ct)
            : throw new ArgumentOutOfRangeException(nameof(stream), stream, "ReadGlobalAsync reads WP_CFG, WP_SYS or WP_AUT only.");

    public IAsyncEnumerable<LogRecord> ReadKindsAsync(LogStream stream, IReadOnlyList<string> kinds, long fromSequence, long toSequence, CancellationToken ct) =>
        LogReplay.ReadAsync(
            broker, _naming.StreamName(stream), _naming.KindFilters(stream, kinds), fromSequence, toSequence, options, timeProvider, logger, ct);

    public async ValueTask<long> GetRecoverySequenceAsync(LogStream stream, CancellationToken ct) =>
        (await StateAsync(stream, ct, recovery: true).ConfigureAwait(false)).LastSequence;

    public async ValueTask<long> GetLastSequenceAsync(CancellationToken ct) =>
        (await StateAsync(LogStream.Log, ct).ConfigureAwait(false)).LastSequence;

    public async ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct)
    {
        // Only a lower bound: what was there before it is gone for good, whoever says so. Nothing to confirm.
        var state = await SimpleStateAsync(ct).ConfigureAwait(false);
        return state.Messages > 0 ? state.FirstSequence : state.LastSequence + 1;
    }

    public async ValueTask<long> GetKnownSequenceAsync(CancellationToken ct) => (await SimpleStateAsync(ct).ConfigureAwait(false)).LastSequence;

    private ValueTask<BrokerStreamState> SimpleStateAsync(CancellationToken ct) =>
        BrokerRetry.RunAsync(token => broker.GetStateAsync(_naming.StreamName(LogStream.Log), token), options, timeProvider, logger, ct);

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => EndAsync(stream, recovery: false, ct);

    public ValueTask<LogStreamEnd?> GetRecoveryEndAsync(LogStream stream, CancellationToken ct) => EndAsync(stream, recovery: true, ct);

    private async ValueTask<LogStreamEnd?> EndAsync(LogStream stream, bool recovery, CancellationToken ct)
    {
        // One rule with the running node (spec PIP §5.6, STA §8.4): the stream is looked at now, also for a restore of the server's files.
        var generation = identity is null ? 0 : await identity.CheckAsync(stream, null, ct).ConfigureAwait(false);
        var state = await StateAsync(stream, ct, recovery).ConfigureAwait(false);
        return new LogStreamEnd(identity?.Stream(stream) ?? (state.Created.UtcTicks + generation), state.LastSequence) { ResumeFrom = identity?.ResumeFrom(stream) ?? 1 };
    }

    public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, CancellationToken ct) =>
        FindAsync(stream, partition, from, null, ct);

    public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, long toSequence, CancellationToken ct) =>
        FindAsync(stream, partition, from, toSequence, ct);

    private ValueTask<long?> FindAsync(LogStream stream, int? partition, DateTimeOffset from, long? toSequence, CancellationToken ct)
    {
        var name = _naming.StreamName(stream);
        var filter = partition is { } p ? _naming.PartitionFilter(p) : _naming.StreamSubjects(stream);
        return BrokerRetry.RunAsync(token => broker.FindSequenceAsync(name, [filter], from, toSequence, token), options, timeProvider, logger, ct);
    }

    private ValueTask<BrokerStreamState> StateAsync(LogStream stream, CancellationToken ct, bool recovery = false) =>
        BrokerRetry.RunAsync(token => broker.GetConfirmedStateAsync(_naming.StreamName(stream), recovery, token), options, timeProvider, logger, ct);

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
