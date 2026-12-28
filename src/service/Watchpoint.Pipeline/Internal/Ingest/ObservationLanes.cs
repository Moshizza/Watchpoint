using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>
/// The sender's side of the observations of a cluster (spec PIP §8.1): one lane per connection and partition, with one delivery at a
/// time, to the partition's worker here or to the node that owns the partition. A delivery that is not taken is sent again with the
/// same ids until it is, so nothing is lost and the order is kept while a partition moves; meanwhile the callers wait (back-pressure).
/// Not used on a single node.
/// </summary>
internal sealed class ObservationLanes : IAsyncDisposable
{
    /// <summary>Observations of one delivery at most.</summary>
    internal const int MaxDelivery = 500;

    /// <summary>Bytes of one request at most, unless a single observation is larger.</summary>
    internal const int MaxRequestBytes = 512 * 1024;

    /// <summary>How long the sender waits for an answer before it asks again.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _retryMin = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _retryMax = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _knownFor = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _waitingLogAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _waitingLogInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(ConnectionId Connection, int Partition), Lane> _lanes = new();
    private readonly TaskCompletionSource[] _moved = new TaskCompletionSource[Partitioning.PartitionCount];
    private readonly PartitionRouter _router;
    private readonly ObservationIntake _intake;
    private readonly IObservationTransport _transport;
    private readonly IWorkOwnership _ownership;
    private readonly IEventLogReader _reader;
    private readonly IngestOptions _options;
    private readonly PipelineOptions _logOptions;
    private readonly TimeProvider _time;
    private readonly PipelineMetrics _metrics;
    private readonly ILogger<ObservationLanes> _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private long _known;
    private long _knownAt;
    private bool _stopping;
    private int _disposed;

    public ObservationLanes(
        PartitionRouter router,
        ObservationIntake intake,
        IObservationTransport transport,
        IWorkOwnership ownership,
        IEventLogReader reader,
        IngestOptions options,
        PipelineOptions logOptions,
        TimeProvider time,
        PipelineMetrics metrics,
        ILogger<ObservationLanes> logger)
    {
        _router = router;
        _intake = intake;
        _transport = transport;
        _ownership = ownership;
        _reader = reader;
        _options = options;
        _logOptions = logOptions;
        _time = time;
        _metrics = metrics;
        _logger = logger;
        for (var p = 0; p < _moved.Length; p++)
        {
            _moved[p] = NewSignal();
        }

        _router.RunningChanged += OnRunningChanged;
        _router.BeforeStop = StopAsync;
    }

    /// <summary>Puts an observation in its lane; waits while the lane is full (back-pressure, spec PIP §8).</summary>
    public async ValueTask RouteAsync(IngestItem item, CancellationToken ct)
    {
        Lane lane;
        lock (_gate)
        {
            if (_stopping)
            {
                item.Reject(Stopped());
                return;
            }

            lane = _lanes.GetOrAdd((item.Connection, item.Partition), _ => new Lane(item.Connection, item.Partition, _options.PartitionQueueCapacity));
            lane.Loop ??= Task.Run(() => RunAsync(lane), CancellationToken.None);
            if (_ownership.OwnsConnection(item.Connection))
            {
                lane.Token = _ownership.ConnectionFence(item.Connection);
            }

            // Of an observation left over after the connection moved, it stays the token under which it was read.
            item.Token = lane.Token;
        }

        try
        {
            await lane.Queue.Writer.WriteAsync(item, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            item.Reject(Stopped());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _router.RunningChanged -= OnRunningChanged;
        await StopAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        _stop.Dispose();
    }

    /// <summary>
    /// Nothing new; what waits is still delivered, for at most <paramref name="limit"/>, and then rejected (log 1644): the sink counts it
    /// as lost, never silently.
    /// </summary>
    internal async Task StopAsync(TimeSpan limit, CancellationToken ct)
    {
        lock (_gate)
        {
            _stopping = true;
        }

        foreach (var lane in _lanes.Values)
        {
            lane.Queue.Writer.TryComplete();
        }

        var all = Task.WhenAll(_lanes.Values.Select(l => l.Loop!));
        try
        {
            if (limit > TimeSpan.Zero)
            {
                await all.WaitAsync(limit, _time, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Rejected below.
        }

        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        await all.ConfigureAwait(false);
        var rejected = _lanes.Values.Sum(l => l.TakeRejected());
        if (rejected > 0)
        {
            PipelineLog.StoppedWithBacklog(_logger, rejected);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Error Stopped() => PipelineErrors.LogUnavailable("The pipeline stopped before the observation was processed.");

    private void OnRunningChanged(int partition) => Interlocked.Exchange(ref _moved[partition], NewSignal()).TrySetResult();

    private async Task RunAsync(Lane lane)
    {
        var queue = lane.Queue.Reader;
        var items = new List<IngestItem>(MaxDelivery);
        var bodies = new List<byte[]>(MaxDelivery);
        try
        {
            while (lane.HasPutBack || await queue.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                Take(lane, items, bodies);
                await DeliverAsync(lane, items, bodies).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped: what waits is rejected.
        }

        foreach (var item in items.Where(i => !i.Settled))
        {
            item.Reject(Stopped());
            lane.Rejected++;
        }

        while (lane.Next(out var item, out _))
        {
            item.Reject(Stopped());
            lane.Rejected++;
        }
    }

    /// <summary>The next observations of the lane, all under one lease of the connection, that fit in one request.</summary>
    private void Take(Lane lane, List<IngestItem> items, List<byte[]> bodies)
    {
        items.Clear();
        bodies.Clear();
        var size = 0;
        while (items.Count < MaxDelivery && lane.Next(out var item, out var body))
        {
            if (body.Length > _logOptions.MaxMessageSize)
            {
                item.Reject(PipelineErrors.RecordTooLarge(item.Id, body.Length, _logOptions.MaxMessageSize));
                continue;
            }

            if (items.Count > 0 && (size + body.Length > MaxRequestBytes || item.Token != items[0].Token))
            {
                lane.PutBack(item, body);
                return;
            }

            size += body.Length;
            items.Add(item);
            bodies.Add(body);
        }
    }

    /// <summary>
    /// Delivers <paramref name="items"/> until each has its outcome. Only observations that were not taken are sent again. After an
    /// attempt whose result is not known, the owner first looks in the log for what it already holds: the ids count for as long as the
    /// log keeps the records, whichever node owns the partition by then.
    /// </summary>
    private async Task DeliverAsync(Lane lane, List<IngestItem> items, List<byte[]> bodies)
    {
        if (items.Count == 0)
        {
            return;
        }

        var after = await KnownSequenceAsync().ConfigureAwait(false);
        var unknown = false;
        var number = ++lane.Number;
        var delay = _retryMin;
        var started = _time.GetTimestamp();
        while (true)
        {
            var moved = Volatile.Read(ref _moved[lane.Partition]).Task;
            string reason;
            try
            {
                var result = await AttemptAsync(lane, number, unknown ? after : null, items, bodies).ConfigureAwait(false);
                number = ++lane.Number;
                if (result is null)
                {
                    reason = "it is moving to another node";
                }
                else
                {
                    Learn(result.Sequence);
                    if (Settle(items, bodies, result))
                    {
                        if (lane.Logged)
                        {
                            lane.Logged = false;
                            var seconds = (long)_time.GetElapsedTime(started).TotalSeconds;
                            PipelineLog.ObservationsTakenAgain(_logger, lane.Connection.Value, lane.Partition, seconds);
                        }

                        return;
                    }

                    unknown = true;
                    reason = "its records are not taken by the log";
                }
            }
            catch (NoOwnerException)
            {
                reason = "no node listens for it";
            }
            catch (TimeoutException)
            {
                // The same number again: its owner answers when it is done, another one looks in the log.
                unknown = true;
                reason = "its owner does not answer";
            }
            catch (RequestTooLargeException) when (items.Count == 1)
            {
                items[0].Reject(PipelineErrors.RecordTooLarge(items[0].Id, bodies[0].Length, _logOptions.MaxMessageSize));
                return;
            }
            catch (Exception ex) when (ex is JsonException or RequestTooLargeException)
            {
                // Another version of the service, or a server with a smaller limit: only shown, the observations stay.
                number = ++lane.Number;
                unknown = true;
                reason = ex.Message;
            }

            var waited = _time.GetElapsedTime(started);
            if (waited > _waitingLogAfter && (!lane.Logged || _time.GetElapsedTime(lane.LoggedAt) > _waitingLogInterval))
            {
                (lane.Logged, lane.LoggedAt) = (true, _time.GetTimestamp());
                PipelineLog.ObservationsWaiting(_logger, lane.Connection.Value, (long)waited.TotalSeconds, lane.Partition, reason);
            }

            // At once when the partition starts here.
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            await Task.WhenAny(moved, Task.Delay(delay, _time, pause.Token)).ConfigureAwait(false);
            await pause.CancelAsync().ConfigureAwait(false);
            _stop.Token.ThrowIfCancellationRequested();
            delay = delay + delay < _retryMax ? delay + delay : _retryMax;
        }
    }

    /// <summary>One attempt: here when the partition runs here, otherwise at its owner. <see langword="null"/>: it reached no worker.</summary>
    private async Task<DeliveryResult?> AttemptAsync(Lane lane, long number, long? after, List<IngestItem> items, List<byte[]> bodies)
    {
        if (_ownership.OwnsPartition(lane.Partition))
        {
            return await _intake.DeliverAsync(lane.Partition, lane.Id, number, lane.Connection, items[0].Token, after, items).WaitAsync(_stop.Token).ConfigureAwait(false);
        }

        // The owner takes it only under this lease: one that arrives late, when the partition has moved on, changes nothing.
        var lease = _ownership.PartitionLease(lane.Partition) ?? throw new NoOwnerException("no node is known to have the partition");
        var request = ForwardedObservations.WriteRequest(lane.Id, number, lane.Connection, items[0].Token, after, lease, bodies);
        var asked = _transport.RequestAsync(lane.Partition, request, RequestTimeout, _stop.Token);
        while (!asked.IsCompleted)
        {
            // The partition moved here meanwhile: its former owner may have stopped listening with the request on its way. What it did is in the log.
            var moved = Volatile.Read(ref _moved[lane.Partition]).Task;
            if (_ownership.OwnsPartition(lane.Partition))
            {
                _ = asked.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new TimeoutException("The partition moved here.");
            }

            await Task.WhenAny(asked, moved).ConfigureAwait(false);
        }

        var answer = ForwardedObservations.ReadAnswer(await asked.ConfigureAwait(false));
        if (!answer.Here)
        {
            return null;
        }

        return answer.Outcomes.Count == items.Count
            ? new DeliveryResult(
                [.. answer.Outcomes], answer.Errors.ToDictionary(e => e.Index, e => Error.Create(e.Kind, e.Code) with { DeveloperDetail = e.Detail }), answer.Sequence)
            : throw new JsonException("The answer does not match the request.");
    }

    /// <summary>Reports the outcomes; <see langword="false"/> when some observations are to send again, which stay in the lists.</summary>
    private bool Settle(List<IngestItem> items, List<byte[]> bodies, DeliveryResult result)
    {
        var now = _time.GetTimestamp();
        var left = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            switch (result.Outcomes[i])
            {
                case DeliveryOutcome.Again:
                    (items[left], bodies[left]) = (item, bodies[i]);
                    left++;
                    continue;
                case DeliveryOutcome.Rejected:
                    item.Reject(result.Errors.GetValueOrDefault(i) ?? Error.Internal("The owner of the partition gave no reason."));
                    continue;
                default:
                    if (item.Call.StartedTimestamp is { } received)
                    {
                        _metrics.IngestCompleted(_time.GetElapsedTime(received, now));
                    }

                    item.Settle(result.Outcomes[i] == DeliveryOutcome.Accepted ? IngestOutcome.Accepted : IngestOutcome.Unchanged);
                    continue;
            }
        }

        items.RemoveRange(left, items.Count - left);
        bodies.RemoveRange(left, bodies.Count - left);
        return left == 0;
    }

    private void Learn(long sequence)
    {
        lock (_gate)
        {
            _known = Math.Max(_known, sequence);
        }
    }

    /// <summary>
    /// A sequence of the log that is not after its present end: the records of a delivery not sent yet come after it. Read at most every
    /// 10 s; an older one is right too, it only makes the search longer. So nothing is confirmed here: the first event of a quiet site does not wait.
    /// </summary>
    private async Task<long> KnownSequenceAsync()
    {
        while (true)
        {
            bool read;
            lock (_gate)
            {
                read = _knownAt == 0 || _time.GetElapsedTime(_knownAt) > _knownFor;
                if (!read)
                {
                    return _known;
                }
            }

            try
            {
                var last = await _reader.GetKnownSequenceAsync(_stop.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    // Also when it is lower: the log was restored (§5.4), or an answer was faster than this read.
                    _known = last;
                    _knownAt = _time.GetTimestamp();
                }
            }
            catch (PipelineException)
            {
                lock (_gate)
                {
                    if (_knownAt != 0)
                    {
                        return _known;
                    }
                }

                await Task.Delay(_retryMax, _time, _stop.Token).ConfigureAwait(false);
            }
        }
    }

    private sealed class Lane(ConnectionId connection, int partition, int capacity)
    {
        private (IngestItem Item, byte[] Body)? _putBack;

        public Guid Id { get; } = Guid.NewGuid();

        public ConnectionId Connection { get; } = connection;

        public int Partition { get; } = partition;

        public Channel<IngestItem> Queue { get; } = Channel.CreateBounded<IngestItem>(new BoundedChannelOptions(capacity) { SingleReader = true });

        public Task? Loop { get; set; }

        public ulong? Token { get; set; }

        public long Number { get; set; }

        public bool Logged { get; set; }

        public long LoggedAt { get; set; }

        public int Rejected { get; set; }

        public bool Next(out IngestItem item, out byte[] body)
        {
            if (_putBack is { } waiting)
            {
                (item, body) = waiting;
                _putBack = null;
                return true;
            }

            if (Queue.Reader.TryRead(out item!))
            {
                body = ForwardedObservations.Write(item);
                return true;
            }

            body = [];
            return false;
        }

        public void PutBack(IngestItem item, byte[] body) => _putBack = (item, body);

        public bool HasPutBack => _putBack is not null;

        public int TakeRejected() => (Rejected, Rejected = 0).Item1;
    }
}
