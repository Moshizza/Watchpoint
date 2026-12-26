using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>Reads a range of a stream (spec PIP §5.4); the reader and the follower share it.</summary>
internal static class LogReplay
{
    /// <summary>
    /// Yields the records from <paramref name="fromSequence"/> to <paramref name="end"/>. When the broker breaks off, it resumes after the
    /// last record it yielded; after <c>Log:AppendTimeout</c> without an answer it fails.
    /// </summary>
    public static async IAsyncEnumerable<LogRecord> ReadAsync(ILogBroker broker, string streamName, IReadOnlyList<string> filters, long fromSequence, long end,
        PipelineOptions options, TimeProvider timeProvider, ILogger logger, [EnumeratorCancellation] CancellationToken ct)
    {
        var next = Math.Max(fromSequence, 1);
        var delay = options.RetryDelayMin;
        var failingSince = (long?)null;
        var lastLog = long.MinValue;
        while (next <= end)
        {
            var enumerator = broker.ReadAsync(streamName, filters, next, end, ct).GetAsyncEnumerator(ct);
            var completed = false;
            try
            {
                while (true)
                {
                    BrokerDelivery delivery;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            completed = true;
                            break;
                        }

                        delivery = enumerator.Current;
                    }
                    catch (BrokerUnavailableException ex)
                    {
                        failingSince ??= timeProvider.GetTimestamp();
                        if (timeProvider.GetElapsedTime(failingSince.Value) >= options.AppendTimeout)
                        {
                            throw new PipelineException(PipelineErrors.LogUnavailable(ex.Message), ex);
                        }

                        BrokerRetry.LogThrottled(logger, timeProvider, ref lastLog, ex.Message);
                        break;
                    }

                    if (delivery.Sequence < next)
                    {
                        continue;
                    }

                    next = delivery.Sequence + 1;
                    failingSince = null;
                    delay = options.RetryDelayMin;
                    if (LogNaming.IsMark(delivery.Subject))
                    {
                        continue;
                    }

                    if (LogMessageCodec.Decode(delivery, out var reason) is { } record)
                    {
                        yield return record;
                    }
                    else
                    {
                        PipelineLog.RecordUndecodable(logger, delivery.Sequence, streamName, reason!);
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (completed)
            {
                yield break;
            }

            await Task.Delay(delay, timeProvider, ct).ConfigureAwait(false);
            delay = BrokerRetry.Next(delay, options);
        }
    }
}
