using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// The log writer (spec PIP §5.4). Each partition (and each global stream) is a lane: at most one publish of a lane is
/// in flight, and the next record of the lane is sent only after the previous one was acknowledged. Lanes run
/// concurrently, so at most 66 publishes are in flight. This is what keeps the order of a partition when a publish
/// must be repeated: with several unacknowledged publishes of one partition in flight, a lost first publish and a
/// stored second one could never be put back in order. A repeated publish carries the same message id, so JetStream
/// stores the record once. Nothing is queued inside the writer: callers wait for their lane.
/// <para>
/// In a cluster (spec CLU §5) partition records are fenced: the partition must be owned (<see cref="IWorkOwnership"/>),
/// each record carries the header <c>Wp-Fence</c> with the lease token, and is published with
/// <c>Nats-Expected-Last-Subject-Sequence</c> on <c>wp.log.&lt;pp&gt;.&gt;</c>, so that two writers of one partition
/// never interleave. On "wrong last sequence" the writer reads the last record of the partition: its own record (an
/// acknowledgement was lost) is adopted, an unchanged sequence is retried, anything else means a newer owner wrote:
/// the partition is given up (<c>cluster.fence.stale_token</c>).
/// </para>
/// </summary>
internal sealed class EventLogWriter : IEventLogWriter, IDisposable
{
    private const int GlobalLanes = 3;

    private readonly ILogBroker _broker;
    private readonly ILogRecordTypeRegistry _registry;
    private readonly PipelineOptions _options;
    private readonly LogNaming _naming;
    private readonly TimeProvider _timeProvider;
    private readonly PipelineMetrics _metrics;
    private readonly ILogger<EventLogWriter> _logger;
    private readonly SemaphoreSlim[] _lanes;
    private readonly IWorkOwnership _ownership;
    private readonly FencedLane?[] _fenced = new FencedLane?[Partitioning.PartitionCount];
    private long _lastUnavailableLog = long.MinValue;

    public EventLogWriter(
        ILogBroker broker,
        ILogRecordTypeRegistry registry,
        PipelineOptions options,
        TimeProvider timeProvider,
        PipelineMetrics metrics,
        ILogger<EventLogWriter> logger,
        IWorkOwnership? ownership = null)
    {
        _ownership = ownership ?? new SingleNodeWorkOwnership();
        _broker = broker;
        _registry = registry;
        _options = options;
        _naming = new LogNaming(options);
        _timeProvider = timeProvider;
        _metrics = metrics;
        _logger = logger;
        _lanes = new SemaphoreSlim[Partitioning.PartitionCount + GlobalLanes];
        for (var i = 0; i < _lanes.Length; i++)
        {
            _lanes[i] = new SemaphoreSlim(1, 1);
        }
    }

    public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => AppendAsync(records, null, ct);

    /// <param name="records">The records.</param>
    /// <param name="held">Receives the ids of the records the log says it already held: nothing was stored for them now.</param>
    /// <param name="ct">The cancellation token.</param>
    internal async ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, HashSet<Guid>? held, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return [];
        }

        // Validate and encode everything first: an invalid record must not leave a part of the batch in the log.
        var started = _timeProvider.GetTimestamp();
        var stream = _naming.StreamName(LogStream.Log);
        var messages = new BrokerMessage[records.Count];
        var byLane = new Dictionary<int, List<int>>();
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i] ?? throw new ArgumentException("A record is null.", nameof(records));
            messages[i] = Prepare(LogStream.Log, stream, record);
            if (!byLane.TryGetValue(record.P, out var indexes))
            {
                byLane[record.P] = indexes = [];
            }

            indexes.Add(i);
        }

        var sequences = new long[records.Count];
        using var deadline = new CancellationTokenSource(_options.AppendTimeout, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        if (byLane.Count == 1)
        {
            await AppendLaneAsync(records[0].P, byLane[records[0].P], messages, sequences, held, budget.Token, ct).ConfigureAwait(false);
        }
        else
        {
            var lanes = new List<Task>(byLane.Count);
            foreach (var (lane, indexes) in byLane)
            {
                lanes.Add(AppendLaneAsync(lane, indexes, messages, sequences, held, budget.Token, ct));
            }

            try
            {
                await Task.WhenAll(lanes).ConfigureAwait(false);
            }
            catch (Exception) when (lanes.Exists(t => t.IsFaulted))
            {
                // Report a log failure rather than the cancellation of another lane.
                var failed = lanes.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!).ToList();
                throw failed.Find(e => e is PipelineException) ?? failed[0];
            }
        }

        foreach (var record in records)
        {
            _metrics.RecordAppended(record.Kind);
        }

        _metrics.AppendCompleted(_timeProvider.GetElapsedTime(started));
        return sequences;
    }

    public async ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (stream is not (LogStream.Cfg or LogStream.Sys or LogStream.Aut))
        {
            throw new ArgumentOutOfRangeException(nameof(stream), stream, "AppendGlobalAsync appends to WP_CFG, WP_SYS or WP_AUT only.");
        }

        var started = _timeProvider.GetTimestamp();
        BrokerMessage[] messages = [Prepare(stream, _naming.StreamName(stream), record)];
        var sequences = new long[1];
        using var deadline = new CancellationTokenSource(_options.AppendTimeout, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var lane = Partitioning.PartitionCount + (int)stream - (int)LogStream.Cfg;
        await AppendLaneAsync(lane, [0], messages, sequences, null, budget.Token, ct).ConfigureAwait(false);
        _metrics.RecordAppended(record.Kind);
        _metrics.AppendCompleted(_timeProvider.GetElapsedTime(started));
        return sequences[0];
    }

    public void Dispose()
    {
        foreach (var lane in _lanes)
        {
            lane.Dispose();
        }
    }

    private BrokerMessage Prepare(LogStream stream, string streamName, LogEnvelope record)
    {
        var valid = record.Validate(stream);
        if (!valid.IsSuccess)
        {
            throw new PipelineException(valid.Error);
        }

        if (!_registry.TryGetSchemaVersion(record.Kind, out var schema))
        {
            throw new PipelineException(PipelineErrors.RecordInvalid(record.Id, $"kind '{record.Kind}' is not registered"));
        }

        var encoded = LogMessageCodec.Encode(record, schema, Activity.Current);
        if (encoded.Size > _options.MaxMessageSize)
        {
            throw new PipelineException(PipelineErrors.RecordTooLarge(record.Id, encoded.Size, _options.MaxMessageSize));
        }

        return new BrokerMessage(streamName, _naming.Subject(stream, record.P, record.Kind), encoded.MessageId, encoded.Headers, encoded.Payload);
    }

    private async Task AppendLaneAsync(
        int lane, List<int> indexes, BrokerMessage[] messages, long[] sequences, HashSet<Guid>? held, CancellationToken budget,
        CancellationToken ct)
    {
        var stream = messages[indexes[0]].Stream;
        _metrics.Writes.Tries(stream);
        try
        {
            await AppendInOrderAsync(lane, indexes, messages, sequences, held, budget, ct).ConfigureAwait(false);
            _metrics.Writes.Takes(stream);
        }
        catch (PipelineException ex) when (ex.Error.Code.Value == PipelineErrors.LogUnavailableCode)
        {
            _metrics.Writes.Refuses(stream);
            throw;
        }
    }

    private async Task AppendInOrderAsync(
        int lane, List<int> indexes, BrokerMessage[] messages, long[] sequences, HashSet<Guid>? held, CancellationToken budget,
        CancellationToken ct)
    {
        var gate = _lanes[lane];
        try
        {
            await gate.WaitAsync(budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("timed out waiting for earlier appends of the partition"));
        }

        try
        {
            var fenced = lane < Partitioning.PartitionCount && _ownership.IsClustered;
            foreach (var index in indexes)
            {
                var ack = fenced
                    ? await PublishFencedAsync(lane, messages[index], budget, ct).ConfigureAwait(false)
                    : await PublishUntilAckedAsync(messages[index], budget, ct).ConfigureAwait(false);
                sequences[index] = ack.Sequence;
                if (ack.Duplicate && held is not null)
                {
                    lock (held)
                    {
                        held.Add(Guid.Parse(messages[index].MessageId));
                    }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One fenced publish of a partition record (spec CLU §5). Runs inside the partition's lane.</summary>
    private async ValueTask<BrokerAck> PublishFencedAsync(int partition, BrokerMessage message, CancellationToken budget, CancellationToken ct)
    {
        var fence = _ownership.PartitionFence(partition)
            ?? throw new PipelineException(PipelineErrors.PartitionNotOwned(partition));
        var filter = _naming.PartitionFilter(partition);
        var state = _fenced[partition];
        if (state is null || state.Fence != fence)
        {
            // A new lease (gained, or taken back): the partition's last sequence is read again from the log.
            var last = await ReadLastAsync(message.Stream, filter, budget, ct).ConfigureAwait(false);
            _fenced[partition] = state = new FencedLane(fence, last?.Sequence ?? 0);
        }

        var headers = new List<KeyValuePair<string, string>>(message.Headers.Count + 1);
        headers.AddRange(message.Headers);
        headers.Add(new(FenceHeader, fence.ToString(CultureInfo.InvariantCulture)));
        while (true)
        {
            var attempt = message with
            {
                Headers = headers,
                ExpectedLastSubjectSequence = state.Last,
                ExpectedLastSubjectSequenceSubject = filter,
            };
            try
            {
                var ack = await PublishUntilAckedAsync(attempt, budget, ct).ConfigureAwait(false);
                state.Last = Math.Max(state.Last, ack.Sequence);
                return ack;
            }
            catch (BrokerWrongLastSequenceException)
            {
                var last = await ReadLastAsync(message.Stream, filter, budget, ct).ConfigureAwait(false);
                if (last is not null && string.Equals(last.MessageId, message.MessageId, StringComparison.Ordinal))
                {
                    state.Last = last.Sequence; // stored by an attempt whose acknowledgement was lost
                    return new BrokerAck(last.Sequence, Duplicate: true);
                }

                if ((last?.Sequence ?? 0) == state.Last)
                {
                    continue;
                }

                // Another writer only moves the end of the partition forward. Behind what this node wrote, the log was put back
                // from a backup or lost (spec PIP §5.6): the partition is still this node's, and its end is the one read now.
                if ((last?.Sequence ?? 0) < state.Last && _ownership.PartitionFence(partition) == fence)
                {
                    state.Last = last?.Sequence ?? 0;
                    continue;
                }

                // Another writer appended to the partition: this node is not its owner any more.
                _fenced[partition] = null;
                _ownership.ReportFencedOut(partition);
                throw new PipelineException(PipelineErrors.FencedOut(partition, fence));
            }
        }
    }

    private async ValueTask<BrokerLastMessage?> ReadLastAsync(string stream, string filter, CancellationToken budget, CancellationToken ct)
    {
        var delay = _options.RetryDelayMin;
        while (true)
        {
            try
            {
                using var attempt = new CancellationTokenSource(_options.AttemptTimeout, _timeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget, attempt.Token);
                return await _broker.GetLastAsync(stream, filter, linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BrokerUnavailableException || (ex is OperationCanceledException && !budget.IsCancellationRequested))
            {
                BrokerRetry.LogThrottled(_logger, _timeProvider, ref _lastUnavailableLog, ex.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("the last record of the partition could not be read"));
            }

            try
            {
                await Task.Delay(delay, _timeProvider, budget).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("the last record of the partition could not be read"));
            }

            delay = BrokerRetry.Next(delay, _options);
        }
    }

    /// <summary>The header carrying the fencing token of a partition record (spec CLU §5).</summary>
    internal const string FenceHeader = "Wp-Fence";

    /// <summary>The fencing state of a partition lane: the lease token and the last sequence written on the partition.</summary>
    private sealed class FencedLane(ulong fence, long last)
    {
        public ulong Fence { get; } = fence;

        public long Last { get; set; } = last;
    }

    private async ValueTask<BrokerAck> PublishUntilAckedAsync(BrokerMessage message, CancellationToken budget, CancellationToken ct)
    {
        var delay = _options.RetryDelayMin;
        var reason = "no acknowledgement";
        Exception? last = null;
        while (true)
        {
            using var attempt = new CancellationTokenSource(_options.AttemptTimeout, _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(budget, attempt.Token);
            try
            {
                var ack = await _broker.PublishAsync(message, linked.Token).ConfigureAwait(false);
                return ack;
            }
            catch (BrokerRejectedException ex)
            {
                var id = Guid.Parse(message.MessageId);
                throw new PipelineException(
                    ex.TooLarge
                        ? PipelineErrors.RecordTooLarge(id, message.Payload.Length, _options.MaxMessageSize)
                        : PipelineErrors.RecordInvalid(id, ex.Message),
                    ex);
            }
            catch (BrokerUnavailableException ex)
            {
                last = ex;
                reason = ex.Message;
            }
            catch (OperationCanceledException) when (!budget.IsCancellationRequested)
            {
                reason = "the acknowledgement timed out";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable(reason), last);
            }

            // The same message (same id) is sent again: if the lost attempt was stored, JetStream answers "duplicate".
            BrokerRetry.LogThrottled(_logger, _timeProvider, ref _lastUnavailableLog, reason);
            try
            {
                await Task.Delay(delay, _timeProvider, budget).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable(reason), last);
            }

            delay = BrokerRetry.Next(delay, _options);
        }
    }
}
