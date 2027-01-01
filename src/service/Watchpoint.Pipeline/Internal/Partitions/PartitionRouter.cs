using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.SideEffects;

namespace Watchpoint.Pipeline.Internal.Partitions;

/// <summary>
/// Owns the 64 partition workers (spec PIP §7.3, §7.4): routes validated observations and posted work to them, runs the
/// recovery handshake and starts and stops them. In M1 one node owns all partitions. In a cluster (spec CLU §6) only the
/// partitions of <see cref="IWorkOwnership"/> run: a gained partition is recovered (subscriber checkpoints, replay of its
/// tail) and started, a lost one is stopped and its backlog rejected; observations and work for a partition this node does
/// not own are refused with <c>pipeline.partition.not_owned</c>; <see cref="ObservationLanes"/> brings observations to their owner.
/// </summary>
internal sealed class PartitionRouter : IPartitionDispatcher, IPipelineLifecycle, IAsyncDisposable
{
    private const int ReplayBatch = 500;

    private readonly PartitionWorker[] _workers = new PartitionWorker[Partitioning.PartitionCount];
    private readonly PartitionServices _services;
    private readonly IReadOnlyList<ILastValueSource> _lastValueSources;
    private readonly SideEffectQueue _sideEffects;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    // Set while a partition is handed over: this node still holds it, to write what was queued, and takes nothing more.
    private readonly bool[] _leaving = new bool[Partitioning.PartitionCount];
    private readonly Dictionary<int, long?> _left = [];
    private readonly IWorkOwnership _ownership;
    private readonly bool[] _started = new bool[Partitioning.PartitionCount];
    private readonly PartitionWorker?[] _runningWorkers = new PartitionWorker?[Partitioning.PartitionCount];

    // The lease a partition was recovered under. Under another one, another node may have had it in between.
    private readonly ulong?[] _fences = new ulong?[Partitioning.PartitionCount];
    private readonly Lock _pendingGate = new();
    private readonly Dictionary<int, bool> _pending = [];
    private readonly PartitionFollower? _follower;
    private readonly RecordsAside? _aside;
    private TaskCompletionSource _placed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _changes = Task.CompletedTask;
    private IReadOnlyCollection<int> _recoveredAtStart = [];
    private bool _recovered;
    private bool _stopped;
    private volatile bool _running;
    private int _disposed;

    public PartitionRouter(
        IngestOptions options,
        PipelineOptions logOptions,
        IEventLogWriter writer,
        IEventLogReader reader,
        ILogRecordTypeRegistry registry,
        IEnumerable<IPartitionSubscriber> subscribers,
        IEnumerable<ILastValueSource> lastValueSources,
        SideEffectQueue sideEffects,
        TimeProvider timeProvider,
        PipelineMetrics metrics,
        ILogger<PartitionRouter> logger,
        IWorkOwnership? ownership = null,
        ILogConsumerFactory? consumers = null,
        IEventLogIdentity? identity = null,
        RecordsAside? aside = null,
        PersonalValues? personal = null)
    {
        _aside = aside;
        aside?.DeliverWith(DeliverAsideAsync, identity);
        _ownership = ownership ?? new SingleNodeWorkOwnership();
        // Ascending order; registration order among equals (OrderBy is stable).
        var ordered = subscribers.OrderBy(s => s.Order).ToList();
        _services = new PartitionServices(options, logOptions, writer, reader, registry, ordered, sideEffects, timeProvider, metrics, logger, identity, aside, personal);
        _lastValueSources = lastValueSources.ToList();
        _sideEffects = sideEffects;
        for (var p = 0; p < _workers.Length; p++)
        {
            _workers[p] = new PartitionWorker(p, _services);
        }

        metrics.ObservePartitionQueues(() => _workers.Select(w => new Measurement<int>(w.Queued, new KeyValuePair<string, object?>("partition", w.Partition))));
        if (_ownership.IsClustered)
        {
            _ownership.Changed += OnOwnershipChanged;
            _ownership.OnHandover(FinishAsync);
            _follower = consumers is null ? null : new PartitionFollower(_services, consumers, identity: identity);
        }
    }

    public bool Running => _running;

    /// <summary>Observations waiting in the most loaded partition.</summary>
    internal int MaxQueued => _workers.Max(w => w.Queued);

    internal PartitionWorker Worker(int partition) => _workers[partition];

    /// <summary>The worker of a partition that runs on this node, or <see langword="null"/>.</summary>
    internal PartitionWorker? RunningWorker(int partition) => Volatile.Read(ref _runningWorkers[partition]);

    /// <summary>Raised when a partition started or stopped running on this node (see <see cref="RunningWorker"/>).</summary>
    internal event Action<int>? RunningChanged;

    /// <summary>Called first when the pipeline stops, with the time it may take: delivers the observations that wait.</summary>
    internal Func<TimeSpan, CancellationToken, Task>? BeforeStop { get; set; }

    private void StartWorker(int partition)
    {
        _workers[partition].Start();
        _started[partition] = true;
        Volatile.Write(ref _runningWorkers[partition], _workers[partition]);
        RunningChanged?.Invoke(partition);
        Placed();
    }

    /// <summary>Hands out the records of a partition that waited for the registry, where it runs now (spec PIP §7.6).</summary>
    private async Task<bool> DeliverAsideAsync(int partition)
    {
        if (RunningWorker(partition) is not { } worker)
        {
            return _follower is not null && await _follower.DeliverAsideAsync(partition).ConfigureAwait(false);
        }

        try
        {
            return await worker.InvokeAsync(
                _ =>
                {
                    worker.DispatchAside();
                    return ValueTask.FromResult(true);
                },
                worker.Stopped).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException)
        {
            // It stops here: the records wait for where it goes on.
            return false;
        }
    }

    /// <summary>A partition runs here again, or is followed again: work that waited for it goes on.</summary>
    private void Placed() => Interlocked.Exchange(ref _placed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    /// <summary>The follower of the partitions of other nodes; <see langword="null"/> on a single node.</summary>
    internal PartitionFollower? Follower => _follower;

    /// <summary>
    /// Hands an observation to its partition; waits while the partition's queue is full (back-pressure, spec PIP §8).
    /// After the pipeline stopped the observation is rejected.
    /// </summary>
    public async ValueTask RouteAsync(IngestItem item, CancellationToken ct)
    {
        if (!_ownership.OwnsPartition(item.Partition) || Volatile.Read(ref _leaving[item.Partition]))
        {
            item.Reject(PipelineErrors.PartitionNotOwned(item.Partition));
            return;
        }

        var input = _workers[item.Partition].Input;
        if (input.TryWrite(item))
        {
            return;
        }

        try
        {
            await input.WriteAsync(item, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            item.Reject(PipelineErrors.LogUnavailable("The pipeline is stopping."));
        }
    }

    public async ValueTask PostAsync(int partition, Func<PartitionContext, ValueTask> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        await InvokeAsync(
            partition,
            async context =>
            {
                await work(context).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
    }

    public async ValueTask PostLocalAsync(int partition, Func<PartitionContext, ValueTask> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_follower is null)
        {
            await PostAsync(partition, work, ct).ConfigureAwait(false);
            return;
        }

        while (true)
        {
            var placed = Volatile.Read(ref _placed).Task;
            if (_stopped)
            {
                throw new PipelineException(PipelineErrors.LogUnavailable("The pipeline is stopping."));
            }

            if (RunningWorker(partition) is { } worker)
            {
                var ran = false;
                try
                {
                    await worker.InvokeAsync(
                        async context =>
                        {
                            ran = true;
                            await work(context).ConfigureAwait(false);
                            return true;
                        },
                        ct).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (!ran && !ct.IsCancellationRequested && (ex is ChannelClosedException or OperationCanceledException))
                {
                    // The partition stopped here before the work ran.
                }
            }
            else if (_running)
            {
                try
                {
                    if (await _follower.TryPostAsync(partition, work).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (_stopped)
                {
                    continue;
                }
            }

            await placed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes the last value cache entries of deleted targets of a partition, on its worker (spec PIP §7.2): of
    /// <paramref name="targets"/>, or of every cached target when <see langword="null"/>; a target is removed only when
    /// <paramref name="exists"/> says it no longer exists.
    /// </summary>
    /// <returns>The number of targets purged.</returns>
    internal ValueTask<int> PurgeAsync(int partition, IReadOnlyCollection<Guid>? targets, Func<Guid, bool> exists, CancellationToken ct) =>
        InvokeAsync(partition, _ => ValueTask.FromResult(_workers[partition].Cache.Purge(targets, exists)), ct);

    public async ValueTask<T> InvokeAsync<T>(int partition, Func<PartitionContext, ValueTask<T>> work, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(partition, Partitioning.PartitionCount);
        if (!_ownership.OwnsPartition(partition) || Volatile.Read(ref _leaving[partition]))
        {
            throw new PipelineException(PipelineErrors.PartitionNotOwned(partition));
        }

        try
        {
            return await _workers[partition].InvokeAsync(work, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("The pipeline is stopping."));
        }
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RecoverCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            await RecoverCoreAsync(ct).ConfigureAwait(false);
            _sideEffects.Start();
            lock (_pendingGate)
            {
                // Only what was recovered and stayed here since: another node may have written to a partition that was
                // gained, or lost and gained back, after the recovery. Those changes waited and are applied next.
                foreach (var p in _recoveredAtStart)
                {
                    if (!_pending.ContainsKey(p) && _ownership.OwnsPartition(p))
                    {
                        _fences[p] = _ownership.PartitionFence(p);
                        StartWorker(p);
                    }
                }

                _running = true;
                _follower?.Start([.. Enumerable.Range(0, _workers.Length).Where(p => !_started[p])]);
                Placed();
                if (_pending.Count > 0)
                {
                    ScheduleOwnershipChanges();
                }
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_ownership.IsClustered)
        {
            _ownership.Changed -= OnOwnershipChanged;
        }

        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_stopped)
            {
                return;
            }

            // The observations that wait for a partition, here or on another node, go first, within the same limit.
            var started = _services.Time.GetTimestamp();
            if (BeforeStop is { } deliver)
            {
                await deliver(_services.Options.DrainTimeout, ct).ConfigureAwait(false);
            }

            _stopped = true;
            _running = false;
            if (_follower is not null)
            {
                await _follower.StopAsync().ConfigureAwait(false);
            }

            Placed();
            foreach (var worker in _workers)
            {
                worker.CompleteInput();
            }

            // Graceful drain, bounded: the workers finish what is queued, then they are stopped.
            var all = Task.WhenAll(_workers.Select(w => w.Completion));
            try
            {
                var left = _services.Options.DrainTimeout - _services.Time.GetElapsedTime(started);
                await all.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _services.Time, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Not waited for: a worker held by a subscriber that never returns must not hold the shutdown.
                foreach (var worker in _workers)
                {
                    worker.Abort();
                }
            }

            var backlog = 0;
            foreach (var worker in _workers)
            {
                backlog += worker.RejectBacklog();
                await worker.GiveUpAsync().ConfigureAwait(false);
            }

            if (backlog > 0)
            {
                PipelineLog.StoppedWithBacklog(_services.Logger, backlog);
            }

            await _sideEffects.StopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The container disposes the router once per registration (class and interfaces).
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
        foreach (var worker in _workers)
        {
            await worker.DisposeAsync().ConfigureAwait(false);
        }

        _lifecycle.Dispose();
    }

    /// <summary>The recovery handshake (spec PIP §7.4). Runs once, before any worker starts, for the owned partitions.</summary>
    private async Task RecoverCoreAsync(CancellationToken ct)
    {
        if (_recovered)
        {
            return;
        }

        // The changes received so far are in what is read now; the ones that follow wait for the start.
        lock (_pendingGate)
        {
            _pending.Clear();
        }

        var owned = new HashSet<int>(Enumerable.Range(0, _workers.Length).Where(_ownership.OwnsPartition));
        if (owned.Count > 0 && _aside is not null)
        {
            await _aside.CompareAsync(ct).ConfigureAwait(false);
        }

        TakeGenerations(owned);
        await RecoverPartitionsAsync(owned, ct).ConfigureAwait(false);
        _recoveredAtStart = owned;
        _recovered = true;

        // Also without partitions: the modules restored their stored snapshots, whoever owns the partitions.
        TellRecovered(owned);
    }

    /// <summary>One call per subscriber for all the partitions recovered together (spec PIP §7.4).</summary>
    private void TellRecovered(HashSet<int> partitions)
    {
        foreach (var subscriber in _services.Subscribers)
        {
            try
            {
                subscriber.OnPartitionsRecovered(partitions);
            }
#pragma warning disable CA1031 // One faulty module must not stop supervision (spec PIP §7.3).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PipelineLog.SubscriberFailed(_services.Logger, ex, subscriber.Name, Guid.Empty);
                _services.Metrics.SubscriberFailed(subscriber.Name);
            }
        }
    }

    /// <summary>The subscribers load what is stored about gained partitions (spec PIP §7.4).</summary>
    private async Task LoadGainedAsync(HashSet<int> partitions)
    {
        if (partitions.Count == 0)
        {
            return;
        }

        foreach (var subscriber in _services.Subscribers)
        {
            try
            {
                await subscriber.OnPartitionsGainedAsync(partitions, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One faulty module must not stop supervision (spec PIP §7.3).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PipelineLog.SubscriberFailed(_services.Logger, ex, subscriber.Name, Guid.Empty);
                _services.Metrics.SubscriberFailed(subscriber.Name);
            }
        }
    }

    /// <summary>Before any position of these partitions is read: what the log is replaced by from here on is told to them (spec PIP §5.6).</summary>
    private void TakeGenerations(IReadOnlyCollection<int> partitions)
    {
        foreach (var p in partitions)
        {
            _workers[p].TakeGeneration();
        }
    }

    /// <summary>The recovery handshake for some partitions: at start, or when a cluster node gains partitions.</summary>
    private async Task RecoverPartitionsAsync(HashSet<int> recovering, CancellationToken ct)
    {
        if (recovering.Count == 0)
        {
            return;
        }

        var started = _services.Time.GetTimestamp();
        var subscribers = _services.Subscribers;

        // 1–2. Subscribers restore their snapshots and report their checkpoints.
        var last = await _services.Reader.GetRecoverySequenceAsync(LogStream.Log, ct).ConfigureAwait(false);
        var checkpoints = new long?[_workers.Length][];
        var starts = new long[_workers.Length];
        var minStart = long.MaxValue;
        for (var p = 0; p < _workers.Length; p++)
        {
            if (!recovering.Contains(p))
            {
                starts[p] = long.MaxValue;
                continue;
            }

            _workers[p].BeginRecovery();
            checkpoints[p] = new long?[subscribers.Count];
            var start = last + 1;
            for (var i = 0; i < subscribers.Count; i++)
            {
                var checkpoint = subscribers[i].GetRecoveryCheckpoint(p);
                checkpoints[p][i] = checkpoint;
                if (checkpoint is { } value)
                {
                    start = Math.Min(start, Math.Max(value, 0) + 1);
                }
            }

            starts[p] = start;
            minStart = Math.Min(minStart, start);
        }

        // 3. One replay for all partitions that have something to replay, from the smallest start.
        var replayed = new long[_workers.Length];
        if (minStart <= last)
        {
            var first = await _services.Reader.GetFirstAvailableSequenceAsync(ct).ConfigureAwait(false);
            var partitions = new HashSet<int>();
            for (var p = 0; p < _workers.Length; p++)
            {
                if (!recovering.Contains(p) || starts[p] > last)
                {
                    continue;
                }

                partitions.Add(p);
                if (starts[p] < first)
                {
                    PipelineLog.ReplayAfterRetention(_services.Logger, p, starts[p], first);
                    starts[p] = first;
                }
            }

            var pending = new List<LogRecord>?[_workers.Length];
            await foreach (var record in _services.Reader.ReadPartitionsAsync(partitions, Math.Max(minStart, first), last, ct).ConfigureAwait(false))
            {
                var p = record.Envelope.P;
                if (p < 0 || p >= _workers.Length || record.Sequence < starts[p])
                {
                    continue;
                }

                var batch = pending[p] ??= new List<LogRecord>(ReplayBatch);
                batch.Add(record);
                replayed[p]++;
                if (batch.Count >= ReplayBatch)
                {
                    _workers[p].Replay(batch, checkpoints[p]);
                    pending[p] = null;
                }
            }

            for (var p = 0; p < _workers.Length; p++)
            {
                if (pending[p] is { Count: > 0 } batch)
                {
                    _workers[p].Replay(batch, checkpoints[p]);
                }
            }
        }

        // 4–5. Current values for the change detection, then the subscribers are told and the workers may start.
        var elapsed = (long)_services.Time.GetElapsedTime(started).TotalMilliseconds;
        for (var p = 0; p < _workers.Length; p++)
        {
            if (!recovering.Contains(p))
            {
                continue;
            }

            await _workers[p].CompleteRecoveryAsync(last, _lastValueSources, ct).ConfigureAwait(false);
            if (replayed[p] > 0)
            {
                PipelineLog.PartitionRecovered(_services.Logger, p, starts[p], last, replayed[p], elapsed);
            }
        }
    }

    /// <summary>Gained and lost partitions are applied one batch at a time (one replay for all partitions gained together).</summary>
    private void OnOwnershipChanged(WorkOwnershipChange change)
    {
        if (!change.Work.IsPartition)
        {
            return;
        }

        lock (_pendingGate)
        {
            _pending[change.Work.Partition] = change.Gained;
            if (change.Gained)
            {
                // Here and not when the gain is applied: a handover that began since then goes on.
                Volatile.Write(ref _leaving[change.Work.Partition], false);
            }

            ScheduleOwnershipChanges();
        }
    }

    /// <summary>Applies the pending changes after the ones being applied (called under <see cref="_pendingGate"/>).</summary>
    private void ScheduleOwnershipChanges() =>
        _changes = _changes.ContinueWith(_ => ApplyOwnershipChangesAsync(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    /// <summary>Waits until the ownership changes received so far are applied (tests).</summary>
    internal Task OwnershipChangesApplied()
    {
        lock (_pendingGate)
        {
            return _changes;
        }
    }

    private async Task ApplyOwnershipChangesAsync()
    {
        await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            // Not started yet: the changes stay pending, StartAsync applies them.
            if (!_running || _stopped)
            {
                return;
            }

            Dictionary<int, bool> pending;
            lock (_pendingGate)
            {
                pending = new Dictionary<int, bool>(_pending);
                _pending.Clear();
            }

            var stopped = new Dictionary<int, long?>();
            foreach (var p in pending.Keys)
            {
                if (_left.Remove(p, out var last))
                {
                    stopped[p] = last;
                }
            }

            foreach (var (p, gained) in pending)
            {
                // Lost and gained back since the last batch: only the gain is left of the two changes.
                if (!gained || !_ownership.OwnsPartition(p) || (_started[p] && _ownership.PartitionFence(p) != _fences[p]))
                {
                    if (await StopPartitionAsync(p).ConfigureAwait(false) is { } last)
                    {
                        stopped[p] = last;
                    }
                }
            }

            _follower?.Follow(stopped);
            Placed();

            // One that is given away already does not start: it stays followed.
            var gaining = new HashSet<int>(pending.Where(e => e.Value && !_started[e.Key] && _ownership.OwnsPartition(e.Key) && !Volatile.Read(ref _leaving[e.Key])).Select(e => e.Key));
            foreach (var p in gaining)
            {
                _fences[p] = _ownership.PartitionFence(p);
            }

            if (gaining.Count > 0 && _aside is not null)
            {
                await _aside.CompareAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (_follower is not null)
            {
                await _follower.LeaveAsync(gaining).ConfigureAwait(false);
            }

            try
            {
                TakeGenerations(gaining);
                await LoadGainedAsync(gaining).ConfigureAwait(false);
                await RecoverPartitionsAsync(gaining, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PipelineException or OperationCanceledException)
            {
                // The log is not reachable: the partitions stay stopped; the lease is given up so another node can try.
                PipelineLog.PartitionGainFailed(_services.Logger, gaining.Count, ex);
                foreach (var p in gaining)
                {
                    _ownership.ReportFencedOut(p);
                }

                _follower?.Follow(gaining.ToDictionary(p => p, _ => (long?)null));
                Placed();
                return;
            }

            if (gaining.Count > 0)
            {
                TellRecovered(gaining);
            }

            foreach (var p in gaining)
            {
                StartWorker(p);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Finishes a partition before it goes to another node (spec CLU §10): nothing more is taken, what waits in its queue is processed and written while the
    /// lease is still held. The loss that follows the release then only starts following it.
    /// </summary>
    private async Task FinishAsync(OwnedWork work, CancellationToken ct)
    {
        if (!work.IsPartition)
        {
            return;
        }

        Volatile.Write(ref _leaving[work.Partition], true);
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_running && !_stopped && await StopPartitionAsync(work.Partition, ct).ConfigureAwait(false) is { } last)
            {
                _left[work.Partition] = last;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Stops a partition's worker and puts a fresh one in its place; what it did not get to is rejected.</summary>
    /// <param name="p">The partition.</param>
    /// <param name="finish">For a partition that is handed over: how long the worker may finish its queue; otherwise <see cref="LostPartitionDrain"/>.</param>
    /// <returns>The last sequence the worker handed to the subscribers; <see langword="null"/> when it did not run.</returns>
    private async Task<long?> StopPartitionAsync(int p, CancellationToken? finish = null)
    {
        if (!_started[p])
        {
            // Observations may have waited here for the start.
            _workers[p].RejectBacklog();
            return null;
        }

        var worker = _workers[p];
        Volatile.Write(ref _runningWorkers[p], null);
        _workers[p] = new PartitionWorker(p, _services);
        _started[p] = false;
        worker.CompleteInput();
        try
        {
            await (finish is { } limit ? worker.Completion.WaitAsync(limit) : worker.Completion.WaitAsync(LostPartitionDrain, _services.Time)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            worker.Abort();
        }

        worker.RejectBacklog();
        await worker.DisposeAsync().ConfigureAwait(false);
        RunningChanged?.Invoke(p);
        return worker.Sequence;
    }

    /// <summary>How long a lost partition's worker may finish its current batch (its appends fail without the lease).</summary>
    private static readonly TimeSpan LostPartitionDrain = TimeSpan.FromSeconds(1);
}
