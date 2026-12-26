using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Events.Internal.Live;

/// <summary>
/// Reads the events that are in the log and that the history has not written yet (spec EVT §8). A node needs it once, for what was recorded before it began to follow
/// the log; from then on it remembers what it hears.
/// </summary>
internal sealed class UnstoredEvents(
    IEventLogStatistics statistics, IEventLogReader reader, ILogRecordTypeRegistry registry, RecordProjector projector, ILogger<UnstoredEvents> logger)
{
    /// <summary>The most records of a stream that are read, the last ones: a history that is further behind says so in the health.</summary>
    internal const long MaxRecords = 10_000;

    private static readonly IReadOnlySet<int> _partitions = Enumerable.Range(0, Partitioning.PartitionCount).ToHashSet();

    /// <summary>Reads them.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The events in the order of their stream; <see langword="null"/> when the log does not answer.</returns>
    public async Task<IReadOnlyList<JournalEvent>?> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (await statistics.ReadAsync(ct).ConfigureAwait(false) is not { } now)
            {
                return null;
            }

            List<JournalEvent> found = [];
            if (Position(now, HistoryConsumers.Events) is { } stored)
            {
                // Read up to the end that was asked for: a quiet cluster needs up to a second to prove one, and a client waits (spec PIP §5.4).
                var last = await reader.GetLastSequenceAsync(ct).ConfigureAwait(false);
                await CollectAsync(reader.ReadPartitionsAsync(_partitions, Math.Max(stored + 1, last - MaxRecords), last, ct), global: false, found).ConfigureAwait(false);
            }

            if (Position(now, HistoryConsumers.SystemEvents) is { } storedSystem)
            {
                var last = (await reader.GetEndAsync(LogStream.Sys, ct).ConfigureAwait(false))?.LastSequence;
                var from = Math.Max(storedSystem + 1, (last ?? 0) - MaxRecords);
                var records = last is { } end ? reader.ReadGlobalAsync(LogStream.Sys, from, end, ct) : reader.ReadGlobalAsync(LogStream.Sys, from, ct);
                await CollectAsync(records, global: true, found).ConfigureAwait(false);
            }

            return found;
        }
        catch (PipelineException ex)
        {
            EventsLog.UnstoredNotRead(logger, ex);
            return null;
        }
    }

    /// <summary>A consumer that does not exist yet has written nothing: there is no history either.</summary>
    private static long? Position(EventLogStatistics statistics, string consumer) => statistics.Consumers.FirstOrDefault(c => c.Consumer == consumer)?.Position;

    private async Task CollectAsync(IAsyncEnumerable<LogRecord> records, bool global, List<JournalEvent> found)
    {
        await foreach (var record in records.ConfigureAwait(false))
        {
            if (!RecentEvents.IsStored(record.Envelope.Kind) || !registry.CanRead(record))
            {
                continue;
            }

            try
            {
                if (projector.Project(record, global) is { } e)
                {
                    found.Add(e);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
            {
                EventsLog.ProjectionFailed(logger, ex, record.Envelope.Id, record.Envelope.Kind);
            }
        }
    }
}
