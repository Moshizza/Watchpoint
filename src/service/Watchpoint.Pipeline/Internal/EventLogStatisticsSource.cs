using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal;

/// <summary>
/// The statistics of the event log (spec HLT §5). The ingest rate comes from how far the last sequence of <c>WP_LOG</c>
/// moved between readings, times the mean size of a message, over at most ten minutes: a full stream does not grow.
/// </summary>
internal sealed class EventLogStatisticsSource(ILogBrokerStatistics broker, PipelineOptions options, TimeProvider time) : IEventLogStatistics
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _minSpan = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(3);

    private readonly LogNaming _naming = new(options);
    private readonly Queue<(long At, long Sequence, long Marks)> _samples = new();

    public async ValueTask<EventLogStatistics?> ReadAsync(CancellationToken ct)
    {
        if (!broker.IsConnected)
        {
            return null;
        }

        BrokerStatistics s;
        try
        {
            using var deadline = new Deadline(_timeout, time, ct);
            s = await broker.ReadStatisticsAsync(_naming.StreamName(LogStream.Log),
                [_naming.StreamName(LogStream.Cfg), _naming.StreamName(LogStream.Sys), _naming.StreamName(LogStream.Aut), _naming.StreamName(LogStream.Log)], deadline.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null; // no answer: the health items are unknown
        }

        return new EventLogStatistics(s.MembersUp, s.MembersTotal, s.StorageUsedBytes, s.StorageMaxBytes,
            [.. s.Consumers.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => new EventLogConsumerStatistics(c.Name, c.Lag, c.Position))],
            s.StreamMaxBytes, Rate(s), options.Retention, s.StreamMaxBytes <= options.MinStreamBytes);
    }

    private double? Rate(BrokerStatistics s)
    {
        var now = time.GetTimestamp();
        lock (_samples)
        {
            // A stream that was recreated starts again: what was seen before says nothing about it.
            if (_samples.Count > 0 && s.StreamLastSequence < _samples.Last().Sequence)
            {
                _samples.Clear();
            }

            while (_samples.Count > 0 && time.GetElapsedTime(_samples.Peek().At, now) > _window)
            {
                _samples.Dequeue();
            }

            _samples.Enqueue((now, s.StreamLastSequence, s.StreamMarks));
            var (at, sequence, marks) = _samples.Peek();
            var span = time.GetElapsedTime(at, now);
            if (span < _minSpan)
            {
                return null;
            }

            // Marks take a number and next to no room: they are no records.
            var appended = Math.Max(0, s.StreamLastSequence - sequence - Math.Max(0, s.StreamMarks - marks));
            var records = s.StreamMessages - s.StreamMarks;
            var size = records > 0 ? (double)s.StreamBytes / records : 0;
            return appended * size / span.TotalSeconds;
        }
    }
}
