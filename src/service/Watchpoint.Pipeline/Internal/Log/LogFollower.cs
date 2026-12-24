using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// Follows a stream without a stored position (spec PIP §5.4): asks for the end of the stream every poll interval and reads what is new
/// up to it. Nothing stays in JetStream: a read uses a consumer of its own that the server removes.
/// </summary>
internal sealed class LogFollower(ILogBroker broker, string streamName, IReadOnlyList<string> filters, int maxBatch, TimeSpan pollInterval,
    PipelineOptions options, TimeProvider timeProvider, ILogger logger)
{
    public async IAsyncEnumerable<LogFollowerBatch> ReadAsync(long? fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        var state = await StateAsync(ct).ConfigureAwait(false);
        var next = fromSequence is { } from ? Math.Max(from, 1) : state.LastSequence + 1;
        yield return new LogFollowerBatch([], next - 1);
        while (true)
        {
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
                    records.Add(record);
                    if (records.Count == maxBatch)
                    {
                        next = record.Sequence + 1;
                        yield return new LogFollowerBatch(records, record.Sequence);
                        records = [];
                    }
                }

                next = end + 1;
                yield return new LogFollowerBatch(records, end);
            }

            await Task.Delay(pollInterval, timeProvider, ct).ConfigureAwait(false);
            state = await StateAsync(ct).ConfigureAwait(false);
        }
    }

    private ValueTask<BrokerStreamState> StateAsync(CancellationToken ct) =>
        BrokerRetry.RunAsync(token => broker.GetStateAsync(streamName, token), options, timeProvider, logger, ct);
}
