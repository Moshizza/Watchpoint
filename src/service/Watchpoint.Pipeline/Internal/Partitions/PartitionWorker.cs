using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal.Partitions;

/// <summary>What a partition worker needs; shared by the 64 workers.</summary>
internal sealed record PartitionServices(
    IngestOptions Options,
    PipelineOptions LogOptions,
    IEventLogWriter Writer,
    IEventLogReader Reader,
    ILogRecordTypeRegistry Registry,
    IReadOnlyList<IPartitionSubscriber> Subscribers,
    ISideEffectQueue SideEffects,
    TimeProvider Time,
    PipelineMetrics Metrics,
    ILogger Logger,
    IEventLogIdentity? Identity = null,
    RecordsAside? Aside = null,
    PersonalValues? Personal = null)
{
    /// <summary>The soft budget of subscriber calls, shared by every worker (spec PIP §7.3, log 1646).</summary>
    public SubscriberBudget Budget { get; } = new(Options.SubscriberBudget, Time);
}

/// <summary>
/// The worker of one partition (spec PIP §7.2, §7.3): reads validated observations from its bounded channel, detects
/// changes, appends the records and only then calls the subscribers, in order. Everything the worker owns (the last
/// value cache, the partition context, its sequence) is touched by its loop only — one call at a time — so no state is
/// shared between workers; a failure in one worker never reaches another.
/// </summary>
internal sealed class PartitionWorker : IAsyncDisposable
{
    private readonly PartitionServices _services;
    private readonly IngestOptions _options;
    private readonly Channel<IngestItem> _input;
    private readonly Channel<ControlItem> _control;
    private readonly CancellationTokenSource _abort = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly PartitionContext _context;
    private readonly List<IngestItem> _batch;
    private readonly bool[] _isRecord;
    private readonly List<LogEnvelope> _envelopes = [];
    private readonly List<int> _envelopeItems = [];
    private readonly Dictionary<(Guid Target, PropertyPath Property), (WpValue Value, Quality Quality)> _stagedProperties = [];
    private readonly Dictionary<Guid, HealthRecordBody> _stagedHealth = [];
    private TaskCompletionSource _tickSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private List<LogEnvelope>? _recoveryFollowUps;
    private ITimer? _timer;
    private Task? _loop;
    private int _tickDue;
    private int _generation;
    private readonly HashSet<Guid> _held = []; // of the input appended last: what the log already held
    private LogAnchor? _applied; // the last record this partition applied, in the generation above

    public PartitionWorker(int partition, PartitionServices services)
    {
        Partition = partition;
        _services = services;
        _options = services.Options;
        _input = Channel.CreateBounded<IngestItem>(new BoundedChannelOptions(_options.PartitionQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
        _control = Channel.CreateBounded<ControlItem>(new BoundedChannelOptions(_options.ControlQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
        _context = new PartitionContext(partition, services.SideEffects);
        _batch = new List<IngestItem>(_options.MaxBatch);
        _isRecord = new bool[_options.MaxBatch];
    }

    public int Partition { get; }

    public LastValueCache Cache { get; } = new();

    /// <summary>The sequence of the last record of this partition that was appended or replayed.</summary>
    public long Sequence { get; private set; }

    /// <summary>When the worker started (<see cref="TimeProvider.GetTimestamp"/>).</summary>
    public long StartedAt { get; private set; }

    /// <summary>How many records that subscribers or posted work emitted were given up. Read on the worker's loop.</summary>
    public long DroppedRecords { get; private set; }

    public int Queued => _input.Reader.Count;

    public ChannelWriter<IngestItem> Input => _input.Writer;

    public ChannelWriter<ControlItem> Control => _control.Writer;

    // ---- Recovery (spec PIP §7.4): called by the router before the worker starts, one call at a time. ----

    /// <summary>
    /// Takes the generation of the log as it is before the positions of this partition are read: what was replaced until then is in what
    /// is read, what is replaced from now on is told to the subscribers.
    /// </summary>
    public void TakeGeneration() => _generation = _services.Identity?.Generation(LogStream.Log) ?? 0;

    public void BeginRecovery() => Invoke(null, Guid.Empty, s => s.OnRecoveryStarting(Partition));

    /// <summary>
    /// Applies replayed records: the cache follows the log, and each subscriber receives the records after its
    /// checkpoint. Follow-up records emitted meanwhile are kept until the end of the replay.
    /// </summary>
    public void Replay(IReadOnlyList<LogRecord> records, IReadOnlyList<long?> checkpoints)
    {
        _context.IsRecovering = true;
        _context.Now = _services.Time.GetUtcNow();
        _context.CurrentSequence = Sequence = records[^1].Sequence;
        _applied = new LogAnchor(Sequence, records[^1].Envelope.Id);
        foreach (var record in records)
        {
            Cache.Apply(record, _services.Registry);
        }

        // A follow-up emitted earlier in the replay that the log already holds was appended before the node stopped.
        if (_recoveryFollowUps is { Count: > 0 })
        {
            RemoveReplayed(_recoveryFollowUps, records);
        }

        // What waits for the registry and was not in a loaded snapshot is handed out once, when the registry has it (spec PIP §7.6).
        var replayed = _services.Aside?.Again(Partition, records) ?? records;
        for (var i = 0; i < _services.Subscribers.Count; i++)
        {
            if (checkpoints[i] is not { } checkpoint)
            {
                continue;
            }

            var first = 0;
            while (first < replayed.Count && replayed[first].Sequence <= checkpoint)
            {
                first++;
            }

            if (first == replayed.Count)
            {
                continue;
            }

            var slice = first == 0 ? replayed : replayed.Skip(first).ToList();
            Invoke(_services.Subscribers[i], slice[0].Envelope.Id, s => s.OnRecords(_context, slice));
        }

        if (_context.TakeFollowUps() is { } emitted)
        {
            RemoveReplayed(emitted, records);
            (_recoveryFollowUps ??= []).AddRange(emitted);
        }
    }

    /// <summary>Ends the recovery: current values from the state module, <c>OnRecoveryCompleted</c>, then the follow-ups kept during the replay.</summary>
    public async Task CompleteRecoveryAsync(long lastSequence, IEnumerable<ILastValueSource> sources, CancellationToken ct)
    {
        _context.IsRecovering = false;
        foreach (var source in sources)
        {
            source.ProvideLastValues(Partition, Cache);
        }

        Sequence = Math.Max(Sequence, lastSequence);
        _context.CurrentSequence = Sequence;
        Invoke(null, Guid.Empty, s => s.OnRecoveryCompleted(Partition, lastSequence));
        if (_recoveryFollowUps is { Count: > 0 } followUps)
        {
            _recoveryFollowUps = null;
            await AppendFollowUpsAsync(followUps, 1, ct).ConfigureAwait(false);
        }
    }

    // ---- Lifecycle ----

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _timer = _services.Time.CreateTimer(
            _ =>
            {
                Volatile.Write(ref _tickDue, 1);
                Volatile.Read(ref _tickSignal).TrySetResult();
            },
            null,
            _options.TickInterval,
            _options.TickInterval);
        StartedAt = _services.Time.GetTimestamp();
        _loop = Task.Run(RunAsync);
    }

    /// <summary>No more input: the worker finishes what is queued, then ends.</summary>
    public void CompleteInput()
    {
        _input.Writer.TryComplete();
        _control.Writer.TryComplete();
    }

    /// <summary>Runs work on the worker's loop, before the observations that wait.</summary>
    /// <exception cref="ChannelClosedException">The worker takes no more work.</exception>
    public async ValueTask<T> InvokeAsync<T>(Func<PartitionContext, ValueTask<T>> work, CancellationToken ct)
    {
        var item = new ControlItem<T>(work);
        await _control.Writer.WriteAsync(item, ct).ConfigureAwait(false);
        return await item.Completion.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Cancelled when the worker is given up: nothing more is to expect from it, even if a subscriber still holds it.</summary>
    public CancellationToken Stopped => _stopped.Token;

    /// <summary>Gives the worker up (see <see cref="Stopped"/>).</summary>
    public Task GiveUpAsync() => _stopped.CancelAsync();

    /// <summary>Stops the worker at once; what is still queued is rejected.</summary>
    public void Abort() => _abort.Cancel();

    public Task Completion => _loop ?? Task.CompletedTask;

    /// <summary>
    /// Rejects what is still queued (after the worker was stopped, or when it never started). Safe while the loop is
    /// still inside a subscriber: the loop rejects the batch it holds itself when it ends.
    /// </summary>
    public int RejectBacklog()
    {
        var count = 0;
        var error = PipelineErrors.LogUnavailable("The pipeline stopped before the observation was processed.");
        while (_input.Reader.TryRead(out var item))
        {
            item.Reject(error);
            count++;
        }

        while (_control.Reader.TryRead(out var work))
        {
            work.Cancel();
        }

        return count;
    }

    public async ValueTask DisposeAsync()
    {
        CompleteInput();
        Abort();
        RejectBacklog();
        await GiveUpAsync().ConfigureAwait(false);
        if (_timer is not null)
        {
            await _timer.DisposeAsync().ConfigureAwait(false);
        }

        // A loop held by a subscriber that never returns is not waited for: it ends when the subscriber does.
        if (_loop is null || _loop.IsCompleted)
        {
            _abort.Dispose();
        }
    }

    // ---- The loop ----

    private async Task RunAsync()
    {
        var ct = _abort.Token;
        Task<bool>? inputWait = null;
        Task<bool>? controlWait = null;
        var inputOpen = true;
        var controlOpen = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Posted work first: the control queue has priority over the input.
                while (_control.Reader.TryRead(out var work))
                {
                    await RunPostedAsync(work, ct).ConfigureAwait(false);
                }

                if (Volatile.Read(ref _tickSignal).Task.IsCompleted)
                {
                    Volatile.Write(ref _tickSignal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                }

                if (Interlocked.Exchange(ref _tickDue, 0) == 1)
                {
                    await TickAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (_input.Reader.TryRead(out var first))
                {
                    _batch.Add(first);
                    await FillBatchAsync(ct).ConfigureAwait(false);
                    await ProcessBatchGuardedAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (inputWait is { IsCompleted: true })
                {
                    inputOpen = await inputWait.ConfigureAwait(false);
                    inputWait = null;
                    continue;
                }

                if (controlWait is { IsCompleted: true })
                {
                    controlOpen = await controlWait.ConfigureAwait(false);
                    controlWait = null;
                    continue;
                }

                if (!inputOpen && !controlOpen)
                {
                    break;
                }

                if (inputOpen)
                {
                    inputWait ??= _input.Reader.WaitToReadAsync(ct).AsTask();
                }

                if (controlOpen)
                {
                    controlWait ??= _control.Reader.WaitToReadAsync(ct).AsTask();
                }

                var tick = Volatile.Read(ref _tickSignal).Task;
                if (inputWait is not null && controlWait is not null)
                {
                    await Task.WhenAny(inputWait, controlWait, tick).ConfigureAwait(false);
                }
                else
                {
                    await Task.WhenAny(inputWait ?? controlWait!, tick).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Aborted: what is queued is rejected by the owner.
        }
        finally
        {
            var error = PipelineErrors.LogUnavailable("The pipeline stopped before the observation was processed.");
            foreach (var item in _batch)
            {
                item.Reject(error);
            }

            _batch.Clear();
        }
    }

    /// <summary>Reads up to <c>Ingest:MaxBatch</c> observations, waiting at most <c>Ingest:Linger</c> after the first.</summary>
    private async ValueTask FillBatchAsync(CancellationToken ct)
    {
        var max = _options.MaxBatch;
        while (_batch.Count < max && _input.Reader.TryRead(out var item))
        {
            _batch.Add(item);
        }

        if (_batch.Count >= max || _options.Linger <= TimeSpan.Zero)
        {
            return;
        }

        using var lingerTime = new CancellationTokenSource(_options.Linger, _services.Time);
        using var linger = CancellationTokenSource.CreateLinkedTokenSource(ct, lingerTime.Token);
        try
        {
            while (_batch.Count < max && await _input.Reader.WaitToReadAsync(linger.Token).ConfigureAwait(false))
            {
                while (_batch.Count < max && _input.Reader.TryRead(out var item))
                {
                    _batch.Add(item);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The linger time is over.
        }
    }

    private async ValueTask ProcessBatchGuardedAsync(CancellationToken ct)
    {
        try
        {
            await ProcessBatchAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A bug in one batch must not stop the partition: the batch is rejected and the worker goes on.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            var pending = 0;
            var error = Error.Internal("The partition worker failed on the batch: " + ex.GetType().Name);
            foreach (var item in _batch)
            {
                if (!item.Settled)
                {
                    item.Reject(error);
                    pending++;
                }
            }

            _context.TakeFollowUps();
            PipelineLog.WorkerFailed(_services.Logger, ex, Partition, pending);
        }

        if (!ct.IsCancellationRequested)
        {
            _batch.Clear();
        }
    }

    /// <summary>
    /// Change detection, append, subscribers, then the callers (spec PIP §7.3). When the log does not take a record,
    /// what was stored before it is settled, the record is rejected, and the rest of the batch is planned again against
    /// the cache — so the cache, the subscribers and the callers always agree with the log.
    /// </summary>
    private async ValueTask ProcessBatchAsync(CancellationToken ct)
    {
        var items = _batch;
        var start = 0;
        items.RemoveAll(static item =>
        {
            if (item.Call.IsBroken)
            {
                item.Reject(PipelineErrors.LogUnavailable("An earlier observation of the same delivery was not taken."));
            }

            return item.Settled;
        });
        while (start < items.Count)
        {
            _envelopes.Clear();
            _envelopeItems.Clear();
            _stagedProperties.Clear();
            _stagedHealth.Clear();
            for (var i = start; i < items.Count; i++)
            {
                Plan(items[i], i);
            }

            IReadOnlyList<long> sequences = [];
            _held.Clear();
            var stored = 0;
            Error? failure = null;
            if (_envelopes.Count > 0)
            {
                (sequences, stored, failure) = await AppendInputAsync(_envelopes, ct).ConfigureAwait(false);
            }

            var end = failure is null ? items.Count : _envelopeItems[stored];
            await SettleAsync(items, start, end, sequences, ct).ConfigureAwait(false);
            if (failure is null)
            {
                return;
            }

            items[end].Reject(failure);
            if (StopsPartition(failure))
            {
                // The log is not reachable, or the partition moved to another node: nothing after the failed record was appended either.
                for (var i = end + 1; i < items.Count; i++)
                {
                    items[i].Reject(failure);
                }

                return;
            }

            start = end + 1;
        }
    }

    /// <summary>Decides whether an observation changes something and, if so, builds its record (spec PIP §7.2).</summary>
    private void Plan(IngestItem item, int index)
    {
        string kind;
        System.Text.Json.JsonElement body;
        switch (item.Kind)
        {
            case ObservationKind.Property:
                var key = (item.Target, item.Property);
                bool known;
                WpValue previous;
                Quality previousQuality;
                if (_stagedProperties.TryGetValue(key, out var staged))
                {
                    known = true;
                    (previous, previousQuality) = staged;
                }
                else
                {
                    known = Cache.TryGetProperty(item.Target, item.Property, out previous, out previousQuality);
                }

                if (_services.Personal is { } personal && personal.IsPast(item, Cache.ClearedUpTo(item.Target, item.Property), _services.Time.GetUtcNow()))
                {
                    item.Value = personal.Clear(item, item.Value);

                    // The name that is still there is no difference: the state clears it soon, and nobody takes that for a change (spec STA §6.7).
                    if (known && previousQuality == item.Quality && personal.Clear(item, previous).Equals(item.Value))
                    {
                        _isRecord[index] = false;
                        return;
                    }
                }

                if (known && previousQuality == item.Quality && previous.Equals(item.Value))
                {
                    _isRecord[index] = false;
                    return;
                }

                _stagedProperties[key] = (item.Value, item.Quality);
                kind = RecordKinds.Property;
                body = _services.Registry.SerializeBody(kind, new PropertyRecordBody(item.Property.Value, item.Value, item.Quality, known ? previous : null));
                break;

            case ObservationKind.Health:
                var current = _stagedHealth.GetValueOrDefault(item.Target) ?? Cache.GetHealth(item.Target);
                if (current is not null && LastValueCache.SameHealth(current, item.Health!))
                {
                    _isRecord[index] = false;
                    return;
                }

                _stagedHealth[item.Target] = item.Health!;
                kind = RecordKinds.Health;
                body = _services.Registry.SerializeBody(kind, item.Health!);
                break;

            default:
                // Events are facts: never compared with earlier ones (a resend is deduplicated by its id in the log).
                kind = RecordKinds.Event;
                body = _services.Registry.SerializeBody(kind, new EventRecordBody(item.Event.Value, item.Payload!, item.Severity, item.Replayed));
                break;
        }

        _isRecord[index] = true;
        _envelopeItems.Add(index);
        _envelopes.Add(new LogEnvelope(
            item.Id,
            kind,
            item.ReceivedTime,
            item.SourceTime,
            Partition,
            item.Device,
            item.Server,
            item.Script is { } script ? new RecordOrigin(RecordOriginType.Script, script.Id.Value) : new RecordOrigin(RecordOriginType.Connection, item.Connection.Value),
            item.Command is null && item.Script is null ? RecordCorrelation.None : new RecordCorrelation(Command: item.Command, Script: item.Script),
            body));
    }

    /// <summary>Items [start, end) are final: their records are in the log. Cache, subscribers, then the callers.</summary>
    private async ValueTask SettleAsync(List<IngestItem> items, int start, int end, IReadOnlyList<long> sequences, CancellationToken ct)
    {
        if (end == start)
        {
            return;
        }

        List<LogRecord>? records = null;
        await FollowLogAsync(sequences.Where(s => s > 0).DefaultIfEmpty(long.MaxValue).Min(), ct).ConfigureAwait(false);
        var applied = Sequence;
        var next = 0;
        for (var i = start; i < end; i++)
        {
            if (!_isRecord[i])
            {
                continue;
            }

            var item = items[i];
            var envelope = _envelopes[next];
            var sequence = sequences[next];
            next++;
            if (sequence <= applied && _held.Contains(envelope.Id))
            {
                // Sent again with the same id (a remote host's resend, IHO §10): the log says it has it already, so the
                // subscribers do too. Its old sequence must not move the partition back.
                continue;
            }

            applied = sequence;
            (records ??= []).Add(Record(sequence, envelope));
            if (item.Kind == ObservationKind.Property)
            {
                Cache.SetProperty(item.Target, item.Property, item.Value, item.Quality);
            }
            else if (item.Kind == ObservationKind.Health)
            {
                Cache.SetHealth(item.Target, item.Health!);
            }
        }

        if (records is not null)
        {
            await DispatchAsync(records, 0, ct).ConfigureAwait(false);
        }

        _context.Now = _services.Time.GetUtcNow();
        for (var i = start; i < end; i++)
        {
            var item = items[i];
            if (!_isRecord[i])
            {
                var touch = new TouchInfo(item.Device, item.Server, item.Kind == ObservationKind.Property ? item.Property : null, item.ReceivedTime, item.SourceTime);
                Invoke(null, item.Id, s => s.OnTouched(_context, touch));
            }

            if (item.DriftedSourceTime is { } drifted)
            {
                var hint = new ClockDriftHint(item.Device, item.Server, item.Connection, drifted, item.ReceivedTime);
                Invoke(null, item.Id, s => s.OnClockDrift(_context, hint));
            }
        }

        await FlushFollowUpsAsync(ct).ConfigureAwait(false);
        var now = _services.Time.GetTimestamp();
        for (var i = start; i < end; i++)
        {
            var item = items[i];
            if (item.Call.StartedTimestamp is { } received)
            {
                _services.Metrics.IngestCompleted(_services.Time.GetElapsedTime(received, now));
            }

            item.Settle(_isRecord[i] ? IngestOutcome.Accepted : IngestOutcome.Unchanged);
        }
    }

    /// <summary>
    /// Appends the records of observations. Returns how many leading records the log holds and why the next one is
    /// not in it. While the log cannot even be read the worker waits here: the partition does not move on with an
    /// unknown log state.
    /// </summary>
    private async ValueTask<(IReadOnlyList<long> Sequences, int Stored, Error? Failure)> AppendInputAsync(List<LogEnvelope> envelopes, CancellationToken ct)
    {
        try
        {
            var sequences = _services.Writer is EventLogWriter writer
                ? await writer.AppendAsync(envelopes, _held, ct).ConfigureAwait(false)
                : await _services.Writer.AppendAsync(envelopes, ct).ConfigureAwait(false);
            return (sequences, envelopes.Count, null);
        }
        catch (PipelineException ex) when (IsUnavailable(ex.Error))
        {
            // Per partition a prefix of the records is stored: read it back instead of guessing.
            var found = await FindStoredAsync(envelopes, ct).ConfigureAwait(false);
            var stored = 0;
            while (stored < found.Length && found[stored] > 0)
            {
                stored++;
            }

            return (found, stored, stored == found.Length ? null : ex.Error);
        }
        catch (PipelineException ex)
        {
            // Invalid or too large: nothing of the batch was appended. Find the record by appending one at a time.
            if (envelopes.Count == 1)
            {
                return ([], 0, ex.Error);
            }

            var sequences = new long[envelopes.Count];
            for (var i = 0; i < envelopes.Count; i++)
            {
                var (one, stored, failure) = await AppendInputAsync([envelopes[i]], ct).ConfigureAwait(false);
                if (stored == 0)
                {
                    return (sequences, i, failure);
                }

                sequences[i] = one[0];
            }

            return (sequences, envelopes.Count, null);
        }
    }

    /// <summary>Looks for records in the log after the last known sequence; 0 for a record the log does not hold.</summary>
#pragma warning disable CA1859 // Called with lists and arrays.
    private ValueTask<long[]> FindStoredAsync(IReadOnlyList<LogEnvelope> envelopes, CancellationToken ct) =>
        FindStoredAsync([.. envelopes.Select(e => e.Id)], Sequence + 1, ct);
#pragma warning restore CA1859

    private async ValueTask<long[]> FindStoredAsync(Guid[] ids, long from, CancellationToken ct)
    {
        var index = new Dictionary<Guid, int>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            index[ids[i]] = i;
        }

        var delay = _services.LogOptions.RetryDelayMin;
        while (true)
        {
            var found = new long[ids.Length];
            try
            {
                // The partition stands still until it is known what is stored.
                var end = await _services.Reader.GetRecoverySequenceAsync(LogStream.Log, ct).ConfigureAwait(false);
                await foreach (var record in _services.Reader.ReadPartitionsAsync(new HashSet<int> { Partition }, from, end, ct).ConfigureAwait(false))
                {
                    if (index.TryGetValue(record.Envelope.Id, out var i))
                    {
                        found[i] = record.Sequence;
                    }
                }

                return found;
            }
            catch (PipelineException)
            {
                await Task.Delay(delay, _services.Time, ct).ConfigureAwait(false);
                delay = delay + delay < _services.LogOptions.RetryDelayMax ? delay + delay : _services.LogOptions.RetryDelayMax;
            }
        }
    }

    /// <summary>
    /// What an earlier attempt already did with the observations of a delivery (spec PIP §8.1), read from the log after
    /// <paramref name="after"/>: a delivery is processed in its order, so everything before its last stored record is done, also
    /// what changed nothing. <see langword="null"/>: still to process. Runs on the worker's loop, as posted work.
    /// </summary>
    public async ValueTask<IngestOutcome?[]> FindProcessedAsync(IReadOnlyList<IngestItem> items, long after)
    {
        // A record after Sequence was not dispatched here yet: it is processed again, and the log keeps it once.
        var stored = await FindStoredAsync([.. items.Select(i => i.Id)], after + 1, _abort.Token).ConfigureAwait(false);
        var last = Array.FindLastIndex(stored, s => s > 0 && s <= Sequence);
        var outcomes = new IngestOutcome?[items.Count];
        for (var i = 0; i <= last; i++)
        {
            outcomes[i] = stored[i] > 0 ? IngestOutcome.Accepted
                : items[i].Kind == ObservationKind.Event ? null
                : IngestOutcome.Unchanged;
        }

        return outcomes;
    }

    /// <summary>Calls the subscribers with durable records, then appends what they emitted before anything else happens.</summary>
    private async ValueTask DispatchAsync(List<LogRecord> records, int depth, CancellationToken ct)
    {
        Sequence = records[^1].Sequence;
        _applied = new LogAnchor(Sequence, records[^1].Envelope.Id);
        _context.CurrentSequence = Sequence;
        _context.Now = _services.Time.GetUtcNow();

        foreach (var record in records)
        {
            if (record.Envelope.Kind == RecordKinds.PropertyCleared)
            {
                Cache.Apply(record, _services.Registry);
            }
        }

        // What the subscribers emitted is of targets they know; what was observed may be of a device another node just created (spec PIP §7.6).
        var ready = depth == 0 && _services.Aside is { } aside ? aside.Known(Partition, records) : records;
        if (ready.Count > 0)
        {
            Invoke(null, ready[0].Envelope.Id, s => s.OnRecords(_context, ready));
        }

        if (_context.TakeFollowUps() is { } followUps)
        {
            await AppendFollowUpsAsync(followUps, depth + 1, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Hands out the records of this partition that waited for the registry (spec PIP §7.6). Runs on the worker's loop, as posted work.</summary>
    public void DispatchAside()
    {
        if (_services.Aside is not { } aside)
        {
            return;
        }

        var (withPosition, without) = aside.Take(Partition);
        foreach (var subscriber in _services.Subscribers)
        {
            var records = subscriber.GetRecoveryCheckpoint(Partition) is null ? without : withPosition;
            if (records.Count > 0)
            {
                Invoke(subscriber, records[0].Envelope.Id, s => s.OnRecords(_context, records));
            }
        }
    }

    private async ValueTask FlushFollowUpsAsync(CancellationToken ct)
    {
        if (_context.TakeFollowUps() is { } followUps)
        {
            await AppendFollowUpsAsync(followUps, 1, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Appends follow-up records as a new batch and dispatches them (spec PIP §7.3). Subscribers already changed their
    /// state when they emitted them, so the worker does not give up while the log is unreachable.
    /// </summary>
    private async ValueTask AppendFollowUpsAsync(List<LogEnvelope> followUps, int depth, CancellationToken ct)
    {
        if (depth > _options.MaxFollowUpDepth)
        {
            DroppedRecords += followUps.Count;
            PipelineLog.FollowUpDepthExceeded(_services.Logger, Partition, followUps[0].Id);
            return;
        }

        var records = new List<LogRecord>(followUps.Count);
        try
        {
            var sequences = await _services.Writer.AppendAsync(followUps, ct).ConfigureAwait(false);
            for (var i = 0; i < followUps.Count; i++)
            {
                records.Add(Record(sequences[i], followUps[i]));
            }
        }
        catch (PipelineException)
        {
            // One at a time: an invalid record is dropped alone, an unreachable log is waited for.
            foreach (var followUp in followUps)
            {
                var sequence = await AppendOneAsync(followUp, ct).ConfigureAwait(false);
                if (sequence > 0)
                {
                    records.Add(Record(sequence, followUp));
                }
            }
        }

        if (records.Count > 0)
        {
            await FollowLogAsync(records.Min(r => r.Sequence), ct).ConfigureAwait(false);
            await DispatchAsync(records, depth, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask<long> AppendOneAsync(LogEnvelope envelope, CancellationToken ct)
    {
        LogEnvelope[] one = [envelope];
        while (true)
        {
            // An earlier attempt may have stored it although its acknowledgement was lost.
            var found = await FindStoredAsync(one, ct).ConfigureAwait(false);
            if (found[0] > 0)
            {
                return found[0];
            }

            try
            {
                return (await _services.Writer.AppendAsync(one, ct).ConfigureAwait(false))[0];
            }
            catch (PipelineException ex) when (IsUnavailable(ex.Error))
            {
                // Try again: the writer already waited for Log:AppendTimeout.
            }
            catch (PipelineException ex)
            {
                DroppedRecords++;
                PipelineLog.FollowUpDropped(_services.Logger, envelope.Id, envelope.Kind, Partition, ex.Error.Code.Value);
                return 0;
            }
        }
    }

    private async ValueTask RunPostedAsync(ControlItem work, CancellationToken ct)
    {
        _context.Now = _services.Time.GetUtcNow();
        try
        {
            await work.RunAsync(_context).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The exception belongs to the poster (it is set on its task); the worker goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            PipelineLog.PostedWorkFailed(_services.Logger, ex, Partition);
        }

        await FlushFollowUpsAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask TickAsync(CancellationToken ct)
    {
        _context.Now = _services.Time.GetUtcNow();
        FollowGeneration();
        Invoke(null, Guid.Empty, s => s.OnTick(_context));
        await FlushFollowUpsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Before records appended just now are applied (spec PIP §5.6). A number the partition is already past belongs to a record sent
    /// again, or to a log that was replaced and that nobody has looked at since: the latter is looked for, so that it is not skipped.
    /// </summary>
    private async ValueTask FollowLogAsync(long appended, CancellationToken ct)
    {
        FollowGeneration();
        if (appended <= Sequence && _services.Identity is { } identity)
        {
            await identity.CheckAsync(LogStream.Log, _applied, ct).ConfigureAwait(false);
            FollowGeneration();
        }
    }

    /// <summary>The log was replaced (spec PIP §5.6): no position of this partition stays past where the new stream is new.</summary>
    private void FollowGeneration()
    {
        if (_services.Identity is not { } identity || identity.Generation(LogStream.Log) is var generation && generation == _generation)
        {
            return;
        }

        _generation = generation;
        _applied = null;
        var position = identity.ResumeFrom(LogStream.Log) - 1;
        Sequence = Math.Min(Sequence, position);
        _context.CurrentSequence = Sequence;
        Invoke(null, Guid.Empty, s => s.OnLogReplaced(Partition, position));
    }

    /// <summary>Calls one subscriber, or all of them in order; a subscriber that throws is logged and skipped (spec PIP §7.3).</summary>
    private void Invoke(IPartitionSubscriber? only, Guid recordId, Action<IPartitionSubscriber> call)
    {
        if (only is not null)
        {
            InvokeOne(only, recordId, call);
            return;
        }

        foreach (var subscriber in _services.Subscribers)
        {
            InvokeOne(subscriber, recordId, call);
        }
    }

    private void InvokeOne(IPartitionSubscriber subscriber, Guid recordId, Action<IPartitionSubscriber> call)
    {
        var started = _services.Time.GetTimestamp();
        try
        {
            call(subscriber);
        }
#pragma warning disable CA1031 // One faulty module must not stop supervision (spec PIP §7.3).
        catch (Exception ex)
#pragma warning restore CA1031
        {
            PipelineLog.SubscriberFailed(_services.Logger, ex, subscriber.Name, recordId);
            _services.Metrics.SubscriberFailed(subscriber.Name);
        }

        var elapsed = _services.Time.GetElapsedTime(started);
        _services.Metrics.SubscriberCalled(subscriber.Name, elapsed);
        if (_services.Budget.ShouldLog(subscriber.Name, elapsed))
        {
            PipelineLog.SubscriberOverBudget(_services.Logger, subscriber.Name, elapsed.TotalMilliseconds, Partition, _services.Budget.Limit.TotalMilliseconds);
        }
    }

    private LogRecord Record(long sequence, LogEnvelope envelope) =>
        new(sequence, envelope)
        {
            SchemaVersion = _services.Registry.TryGetSchemaVersion(envelope.Kind, out var version) ? version : 1,
        };

    private static void RemoveReplayed(List<LogEnvelope> followUps, IReadOnlyList<LogRecord> records)
    {
        var replayed = new HashSet<Guid>(records.Count);
        foreach (var record in records)
        {
            replayed.Add(record.Envelope.Id);
        }

        followUps.RemoveAll(f => replayed.Contains(f.Id));
    }

    private static bool IsUnavailable(Error error) => error.Code.Value == PipelineErrors.LogUnavailableCode;

    /// <summary>Whether no later record of the partition can be written by this worker either.</summary>
    internal static bool StopsPartition(Error error) =>
        IsUnavailable(error) || error.Code.Value is PipelineErrors.PartitionNotOwnedCode or PipelineErrors.FencedOutCode;
}

/// <summary>Work posted to a partition worker (spec PIP §7.3, <see cref="IPartitionDispatcher"/>).</summary>
internal abstract class ControlItem
{
    public abstract ValueTask RunAsync(PartitionContext context);

    public abstract void Cancel();
}

/// <summary>Posted work with a result.</summary>
internal sealed class ControlItem<T>(Func<PartitionContext, ValueTask<T>> work) : ControlItem
{
    private readonly TaskCompletionSource<T> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<T> Completion => _done.Task;

    public override async ValueTask RunAsync(PartitionContext context)
    {
        try
        {
            _done.TrySetResult(await work(context).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _done.TrySetException(ex);
            throw;
        }
    }

    public override void Cancel() => _done.TrySetCanceled();
}
