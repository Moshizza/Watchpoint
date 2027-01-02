using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>
/// Drops the events with a key (INT S7) an earlier instance of the connection has recorded, before they reach the log: so nobody who
/// follows it acts twice. The log itself knows its ids for 2 minutes only, and a server can take longer to start again.
/// </summary>
/// <remarks>
/// Only an event from before this instance can have been recorded by another one. The first such event has the events of the log read from its
/// time on, once; in normal running nothing is read. Made for one instance, so it also holds when a connection is restarted or taken over by
/// another node. The reading has an end and limits: past them an event is recorded without the check, since twice is better than never or a
/// connection that stands still.
/// </remarks>
#pragma warning disable CA1001 // The gate has no wait handle to free.
internal sealed class RecordedEvents(ConnectionId connection, IObservationIngest ingest, IEventLogReader log, TimeProvider time, ILogger logger) : IObservationIngest
#pragma warning restore CA1001
{
    /// <summary>How far the clock of a device may be from the node's.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    /// <summary>How long the log is read, for the whole life of the instance.</summary>
    public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(30);

    /// <summary>How many events of the connection are remembered.</summary>
    public const int MaxEvents = 1_000_000;

    private static readonly IReadOnlyList<string> _kinds = [RecordKinds.Event];

    private readonly DateTimeOffset _before = time.GetUtcNow() + ClockTolerance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _maxEvents = MaxEvents;
    private volatile Known? _known;
    private TimeSpan _spent;
    private long? _end;

    /// <summary>For tests: a limit that is reached sooner.</summary>
    internal RecordedEvents(ConnectionId connection, IObservationIngest ingest, IEventLogReader log, TimeProvider time, ILogger logger, int maxEvents)
        : this(connection, ingest, log, time, logger) => _maxEvents = maxEvents;

    public async ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct)
    {
        DateTimeOffset? oldest = null;
        foreach (var item in batch)
        {
            if (MayBeRecorded(item) && (oldest is null || item.SourceTime < oldest))
            {
                oldest = item.SourceTime;
            }
        }

        if (oldest is not { } from)
        {
            return await ingest.IngestAsync(batch, ct).ConfigureAwait(false);
        }

        var known = await KnownSinceAsync(from, ct).ConfigureAwait(false);
        List<Observation> left = [.. batch.Where(o => !(MayBeRecorded(o) && known.Ids.Contains(o.Id)))];
        var dropped = batch.Count - left.Count;
        if (dropped == 0)
        {
            return await ingest.IngestAsync(batch, ct).ConfigureAwait(false);
        }

        IntegrationLog.EventsRecordedBefore(logger, connection.Value, dropped);
        var result = left.Count == 0 ? new IngestResult(0, 0, 0, []) : await ingest.IngestAsync(left, ct).ConfigureAwait(false);
        return result with { Unchanged = result.Unchanged + dropped };
    }

    private bool MayBeRecorded(Observation item) => item.Kind == ObservationKind.Event && item.Id.Version == 8 && item.SourceTime < _before;

    private async Task<Known> KnownSinceAsync(DateTimeOffset sourceTime, CancellationToken ct)
    {
        // A time the log cannot have is the beginning of it.
        var from = sourceTime > DateTimeOffset.UnixEpoch + ClockTolerance ? sourceTime - ClockTolerance : DateTimeOffset.UnixEpoch;
        if (_known is { } enough && (enough.IsLimited || enough.From <= from))
        {
            return enough;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_known is { } read && (read.IsLimited || read.From <= from))
            {
                return read;
            }

            // The end stays where it is at the first reading: what comes later is of this instance.
            var end = _end ??= await log.GetLastSequenceAsync(ct).ConfigureAwait(false);
            var first = end > 0 ? await log.FindSequenceAsync(LogStream.Log, null, from, end, ct).ConfigureAwait(false) : null;
            return _known = first is { } start ? await ReadAsync(from, start, end, ct).ConfigureAwait(false) : new Known(from, [], IsLimited: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Known> ReadAsync(DateTimeOffset from, long first, long end, CancellationToken ct)
    {
        HashSet<Guid> ids = [];
        var began = time.GetTimestamp();
        var limited = false;
        using var limit = new CancellationTokenSource(MaxTime > _spent ? MaxTime - _spent : TimeSpan.Zero, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await foreach (var record in log.ReadKindsAsync(LogStream.Log, _kinds, first, end, either.Token).ConfigureAwait(false))
            {
                if (record.Envelope.Id.Version != 8 || record.Envelope.Origin.Id != connection.Value)
                {
                    continue;
                }

                if (ids.Count == _maxEvents)
                {
                    limited = true;
                    break;
                }

                ids.Add(record.Envelope.Id);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            limited = true;
        }

        _spent += time.GetElapsedTime(began);
        if (limited)
        {
            IntegrationLog.EventsNotAllChecked(logger, connection.Value, ids.Count, from);
        }

        return new Known(from, ids, limited);
    }

    private sealed record Known(DateTimeOffset From, HashSet<Guid> Ids, bool IsLimited);
}
