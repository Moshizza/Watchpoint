using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// Follows a stream without a stored position (spec PIP §5.4): asks for the end of the stream every poll interval and reads what is new
/// up to it. Nothing stays in JetStream: a read uses a consumer of its own that the server removes.
/// </summary>
internal sealed class LogFollower(ILogBroker broker, string streamName, IReadOnlyList<string> filters, int maxBatch, TimeSpan pollInterval,
    PipelineOptions options, TimeProvider timeProvider, ILogger logger, LogStream stream = LogStream.Log, IEventLogIdentity? identity = null)
{
    /// <summary>How many of the ids handed out are remembered, to recognise what a replaced stream holds a second time.</summary>
    private const int Remembered = 10_000;

    private readonly HashSet<Guid> _seen = [];
    private readonly Queue<Guid> _order = new();

    public async IAsyncEnumerable<LogFollowerBatch> ReadAsync(long? fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        var state = await StateAsync(ct).ConfigureAwait(false);
        var generation = identity?.Generation(stream) ?? 0;
        var next = fromSequence is { } from ? Math.Max(from, 1) : state.LastSequence + 1;
        yield return new LogFollowerBatch([], next - 1) { Generation = generation };
        while (true)
        {
            if (identity is not null)
            {
                // A stream that ends before this follower's position is looked at at once, not at the next look of the watcher.
                var current = state.LastSequence + 1 < next
                    ? await identity.CheckAsync(stream, null, ct).ConfigureAwait(false)
                    : identity.Generation(stream);
                if (current != generation)
                {
                    generation = current;
                    next = identity.ResumeFrom(stream);
                    fromSequence = next;
                    state = await StateAsync(ct).ConfigureAwait(false);
                    yield return new LogFollowerBatch([], next - 1) { Generation = generation };
                }
            }

            var first = state.Messages > 0 ? state.FirstSequence : state.LastSequence + 1;
            if (next < first && fromSequence < 1)
            {
                next = first; // wanted: whatever there is
                fromSequence = first;
            }
            else if (next < first)
            {
                // The retention removed records this node had not read. They cannot come any more: go on with the oldest there is.
                PipelineLog.FollowerBehindRetention(logger, streamName, next, first);
                next = first;
            }

            var end = state.LastSequence;
            if (next <= end)
            {
                var records = new List<LogRecord>();
                await foreach (var record in LogReplay.ReadAsync(broker, streamName, filters, next, end, options, timeProvider, logger, ct).ConfigureAwait(false))
                {
                    if (!Fresh(record.Envelope.Id))
                    {
                        continue;
                    }

                    records.Add(record);
                    if (records.Count == maxBatch)
                    {
                        next = record.Sequence + 1;
                        yield return new LogFollowerBatch(records, record.Sequence) { Generation = generation };
                        records = [];
                    }
                }

                next = end + 1;
                yield return new LogFollowerBatch(records, end) { Generation = generation };
            }

            await Task.Delay(pollInterval, timeProvider, ct).ConfigureAwait(false);
            state = await StateAsync(ct).ConfigureAwait(false);
        }
    }

    private bool Fresh(Guid id)
    {
        if (identity is null)
        {
            return true;
        }

        if (!_seen.Add(id))
        {
            return false;
        }

        _order.Enqueue(id);
        if (_order.Count > Remembered)
        {
            _seen.Remove(_order.Dequeue());
        }

        return true;
    }

    private ValueTask<BrokerStreamState> StateAsync(CancellationToken ct) =>
        BrokerRetry.RunAsync(token => broker.GetStateAsync(streamName, token), options, timeProvider, logger, ct);
}
