using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Writes the snapshots of the state module and of the snapshot participants (spec STA §8.1). For each partition, a
/// job posted to the partition worker collects the dirty set and the participants' changes together with the
/// partition sequence; the writes then run here, off the worker, in batches of at most
/// <see cref="IStateStore.MaxBatchItems"/> items where only the last batch advances the checkpoint (the others carry
/// the checkpoint already persisted). A failed write puts the unwritten part back (log 1720) and is retried on the
/// next interval. In a cluster only the partitions of this node are written, each under the lease it was collected under; what was
/// collected from a partition lost meanwhile is kept for the case that it comes back.
/// </summary>
internal sealed class Snapshotter : IAsyncDisposable, ILostRecordsStatus
{
    private readonly StateStore _store;
    private readonly IPartitionWork _work;
    private readonly IStateStore _persistence;
    private readonly IReadOnlyList<ISnapshotParticipant> _participants;
    private readonly StateOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IWorkOwnership _ownership;

    // The snapshots run while a gained partition is loaded: this guards the fields below. What was loaded (slot 0 the state,
    // slot i + 1 the participant i) has another epoch, and what was collected from it before is worth nothing.
    private readonly Lock _sync = new();
    private readonly Dictionary<(int Slot, int Partition), int> _epochs = [];

    // Which event-log stream the sequences of a slot belong to, and the stored checkpoint that is still to be lowered.
    private readonly Dictionary<(int Slot, int Partition), (long? Stream, long? ResetFrom)> _streams = [];
    private readonly long[] _checkpoints = new long[Partitioning.PartitionCount];
    private readonly Dictionary<(int Participant, int Partition), Dictionary<(string Kind, Guid Key), StateItem?>> _pendingParticipant = [];
    private readonly Dictionary<(int Participant, int Partition), long> _participantCheckpoints = [];

    // Changes that were collected and are not written, whatever the reason: the next collection of the partition takes them again.
    private readonly Dictionary<int, PartitionSnapshot> _unwritten = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IRecordsAside? _aside;
    private CancellationTokenSource? _loopCts;
    private Task? _loop;

    public Snapshotter(
        StateStore store,
        IPartitionWork work,
        IStateStore persistence,
        IEnumerable<ISnapshotParticipant> participants,
        StateOptions options,
        TimeProvider time,
        ILogger<Snapshotter> logger,
        IWorkOwnership? ownership = null,
        IRecordsAside? aside = null)
    {
        _store = store;
        _aside = aside;
        _work = work;
        _persistence = persistence;
        _participants = [.. participants];
        _options = options;
        _time = time;
        _logger = logger;
        _ownership = ownership ?? new SingleNodeWorkOwnership();
    }

    /// <summary>The records that wait for the registry (spec PIP §7.6).</summary>
    public IRecordsAside? Aside => _aside;

    /// <summary>Gets the snapshot participants, in registration order.</summary>
    public IReadOnlyList<ISnapshotParticipant> Participants => _participants;

    /// <summary>Gets the sequences between applied and snapshotted, summed over the partitions of this node (<c>watchpoint.state.snapshot.lag</c>).</summary>
    public long Lag
    {
        get
        {
            var lag = 0L;
            for (var p = 0; p < _checkpoints.Length; p++)
            {
                if (_ownership.OwnsPartition(p))
                {
                    lag += Math.Max(0, _store.PartitionStore(p).Sequence - Volatile.Read(ref _checkpoints[p]));
                }
            }

            return lag;
        }
    }

    /// <summary>Gets the last checkpoint written (or restored) for a partition.</summary>
    public long Checkpoint(int partition) => Volatile.Read(ref _checkpoints[partition]);

    /// <summary>Sets the checkpoint restored for a partition (recovery).</summary>
    public void SetCheckpoint(int partition, long sequence) => Volatile.Write(ref _checkpoints[partition], sequence);

    /// <summary>Sets the checkpoint restored for a participant and partition (recovery).</summary>
    public void SetParticipantCheckpoint(int participant, int partition, long sequence)
    {
        lock (_sync)
        {
            _participantCheckpoints[(participant, partition)] = sequence;
        }
    }

    /// <summary>The stored snapshot of a gained partition replaced its state (spec STA §8.3): changes collected before and not written are dropped.</summary>
    public void Loaded(int partition, long checkpoint)
    {
        lock (_sync)
        {
            _epochs[(0, partition)] = Epoch(0, partition) + 1;
            _unwritten.Remove(partition);
            SetCheckpoint(partition, checkpoint);
        }
    }

    /// <summary>Sets the stream of what is written for a slot (0 the state, i + 1 the participant i), and the checkpoint to lower.</summary>
    public void SetStream(int slot, int partition, long? stream, long? resetFrom)
    {
        lock (_sync)
        {
            _streams[(slot, partition)] = (stream, resetFrom);
        }
    }

    /// <summary>The stream of a slot was replaced: what is stored for it holds the position last written, which the next write lowers.</summary>
    public void Replaced(int slot, int partition, long? stream)
    {
        lock (_sync)
        {
            var written = slot == 0 ? Volatile.Read(ref _checkpoints[partition]) : _participantCheckpoints.GetValueOrDefault((slot - 1, partition));
            _streams[(slot, partition)] = (stream, written);
        }
    }

    /// <summary>Gets a value indicating whether a partition of this node still has a checkpoint of a lost stream stored.</summary>
    public bool Pending
    {
        get
        {
            lock (_sync)
            {
                return _streams.Any(s => s.Value.ResetFrom is not null && _ownership.OwnsPartition(s.Key.Partition));
            }
        }
    }

    private (long? Stream, long? ResetFrom) StreamOf(int slot, int partition)
    {
        lock (_sync)
        {
            return _streams.GetValueOrDefault((slot, partition));
        }
    }

    private void ResetDone(int slot, int partition)
    {
        if (_streams.TryGetValue((slot, partition), out var stream))
        {
            _streams[(slot, partition)] = (stream.Stream, null);
        }
    }

    /// <summary>The same for a participant whose stored snapshot replaced what it holds.</summary>
    public void ParticipantLoaded(int participant, int partition)
    {
        lock (_sync)
        {
            _epochs[(participant + 1, partition)] = Epoch(participant + 1, partition) + 1;
            _pendingParticipant.Remove((participant, partition));
        }
    }

    private int Epoch(int slot, int partition) => _epochs.GetValueOrDefault((slot, partition));

    /// <summary>Starts the periodic snapshots every <c>State:SnapshotInterval</c>.</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _loopCts = new CancellationTokenSource();
        _loop = RunAsync(_loopCts.Token);
    }

    /// <summary>Stops the periodic snapshots, then writes a final snapshot collected directly (the workers have stopped).</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        await StopLoopAsync().ConfigureAwait(false);
        await SnapshotAsync(onWorkers: false, ct).ConfigureAwait(false);
    }

    /// <summary>Writes one snapshot of every partition of this node.</summary>
    /// <param name="onWorkers">
    /// <see langword="true"/> to collect on the partition workers (while the pipeline runs);
    /// <see langword="false"/> to collect directly, only while no worker runs (shutdown, tests).
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="true"/> when every write succeeded.</returns>
    public async Task<bool> SnapshotAsync(bool onWorkers, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ok = true;
            for (var p = 0; p < Partitioning.PartitionCount; p++)
            {
                ok &= await SnapshotPartitionAsync(p, onWorkers, ct).ConfigureAwait(false);
            }

            return ok;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopLoopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task StopLoopAsync()
    {
        if (_loop is null)
        {
            return;
        }

        await _loopCts!.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _loopCts.Dispose();
        _loopCts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.SnapshotInterval, _time);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await SnapshotAsync(onWorkers: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failed interval (the pipeline stopping, an unexpected error) never ends the loop: the next interval
                // retries. That holds also when the loop is being stopped meanwhile (the pipeline stops concurrently):
                // the failure is logged, the next wait ends the loop, and StopAsync writes the final snapshot.
                StateLog.SnapshotWriteFailed(_logger, -1, ex);
            }
        }
    }

    private async Task<bool> SnapshotPartitionAsync(int partition, bool onWorkers, CancellationToken ct)
    {
        if (!_ownership.OwnsPartition(partition))
        {
            return true;
        }

        var fence = _ownership.PartitionFence(partition);
        bool Held() => _ownership.OwnsPartition(partition) && _ownership.PartitionFence(partition) == fence;
        PartitionSnapshot? snapshot = null;
        var epochs = new int[_participants.Count + 1];
        SnapshotContribution[] contributions = new SnapshotContribution[_participants.Count];
        var waits = false;
        void Collect()
        {
            // Records of a device that is not known yet were not applied: the stored position stays before them (spec PIP §7.6).
            if (waits = _aside?.Any(partition) == true)
            {
                return;
            }

            lock (_sync)
            {
                for (var slot = 0; slot < epochs.Length; slot++)
                {
                    epochs[slot] = Epoch(slot, partition);
                }

                if (_unwritten.Remove(partition, out var earlier))
                {
                    _store.PartitionStore(partition).MergeBackDirty(earlier.Changed, earlier.Deleted);
                }
            }

            snapshot = _store.CollectSnapshot(partition);
            for (var i = 0; i < _participants.Count; i++)
            {
                contributions[i] = _participants[i].Collect(partition);
            }
        }

        try
        {
            await RunAsync(partition, onWorkers, Collect, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PipelineException or OperationCanceledException && !ct.IsCancellationRequested && !Held())
        {
            // Lost while the job waited: the next owner writes the partition, and nothing was collected.
            return true;
        }

        if (waits)
        {
            return true;
        }

        // Kept until they are written.
        lock (_sync)
        {
            if (Epoch(0, partition) == epochs[0])
            {
                _unwritten[partition] = snapshot!;
            }

            for (var i = 0; i < _participants.Count; i++)
            {
                if (Epoch(i + 1, partition) == epochs[i + 1])
                {
                    Merge(i, partition, contributions[i]);
                }
            }
        }

        var ok = !Held() || !Current(0, partition, epochs[0]) || await WriteStateAsync(snapshot!, epochs[0], ct).ConfigureAwait(false);
        for (var i = 0; i < _participants.Count; i++)
        {
            ok &= !Held() || await WriteParticipantAsync(i, partition, snapshot!.Sequence, epochs[i + 1], ct).ConfigureAwait(false);
        }

        return ok;
    }

    private async Task<bool> WriteStateAsync(PartitionSnapshot snapshot, int epoch, CancellationToken ct)
    {
        var partition = snapshot.Partition;
        var previous = Checkpoint(partition);
        var (stream, resetFrom) = StreamOf(0, partition);
        if (snapshot.Upserts.Count == 0 && snapshot.Deletes.Count == 0 && snapshot.Sequence == previous && resetFrom is null)
        {
            Written(0, partition, epoch, () => _unwritten.Remove(partition));
            return true;
        }

        var batches = Split([.. snapshot.Upserts], [.. snapshot.Deletes.Select(id => new StateItemKey(StateSerializer.Kind, id))]);
        for (var b = 0; b < batches.Count; b++)
        {
            var (upserts, deletes) = batches[b];
            var last = b == batches.Count - 1;
            var batch = new StateSnapshotBatch(StateSerializer.Consumer, partition, last ? snapshot.Sequence : previous, upserts, deletes) { CollectedAt = snapshot.Sequence, Stream = stream, ResetFrom = resetFrom };
            try
            {
                if (!await _persistence.WriteSnapshotAsync(batch, ct).ConfigureAwait(false))
                {
                    StateLog.SnapshotOutdated(_logger, partition, snapshot.Sequence);
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StateLog.SnapshotWriteFailed(_logger, partition, ex);
                return false;
            }
        }

        Written(0, partition, epoch, () =>
        {
            _unwritten.Remove(partition);
            SetCheckpoint(partition, snapshot.Sequence);
            ResetDone(0, partition);
        });
        StateLog.SnapshotWritten(_logger, partition, snapshot.Upserts.Count, snapshot.Sequence);
        return true;
    }

    private bool Current(int slot, int partition, int epoch)
    {
        lock (_sync)
        {
            return Epoch(slot, partition) == epoch;
        }
    }

    /// <summary>Notes a write, unless what it wrote was loaded anew meanwhile.</summary>
    private void Written(int slot, int partition, int epoch, Action note)
    {
        lock (_sync)
        {
            if (Epoch(slot, partition) == epoch)
            {
                note();
            }
        }
    }

    /// <summary>Adds the new changes of a participant to the ones that are not written yet.</summary>
    private void Merge(int index, int partition, SnapshotContribution contribution)
    {
        var key = (index, partition);
        var merged = _pendingParticipant.TryGetValue(key, out var pending) ? pending : _pendingParticipant[key] = [];
        foreach (var item in contribution.Upserts)
        {
            merged[(item.Kind, item.Key)] = item;
        }

        foreach (var delete in contribution.Deletes)
        {
            merged[(delete.Kind, delete.Key)] = null;
        }
    }

    private async Task<bool> WriteParticipantAsync(int index, int partition, long sequence, int epoch, CancellationToken ct)
    {
        var participant = _participants[index];
        var key = (index, partition);
        Dictionary<(string Kind, Guid Key), StateItem?>? merged;
        long previous;
        lock (_sync)
        {
            if (Epoch(index + 1, partition) != epoch || !_pendingParticipant.TryGetValue(key, out merged))
            {
                return true;
            }

            previous = _participantCheckpoints.GetValueOrDefault(key);
        }

        var upserts = merged.Values.Where(v => v is not null).Select(v => v!).ToList();
        var deletes = merged.Where(kv => kv.Value is null).Select(kv => new StateItemKey(kv.Key.Kind, kv.Key.Key)).ToList();
        var (stream, resetFrom) = StreamOf(index + 1, partition);
        if (upserts.Count == 0 && deletes.Count == 0 && previous == sequence && resetFrom is null)
        {
            return true;
        }

        var batches = Split(upserts, deletes);
        for (var b = 0; b < batches.Count; b++)
        {
            var (u, d) = batches[b];
            try
            {
                var batch = new StateSnapshotBatch(participant.Consumer, partition, b == batches.Count - 1 ? sequence : previous, u, d) { CollectedAt = sequence, Stream = stream, ResetFrom = resetFrom };
                if (!await _persistence.WriteSnapshotAsync(batch, ct).ConfigureAwait(false))
                {
                    StateLog.SnapshotOutdated(_logger, partition, sequence);
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                StateLog.SnapshotWriteFailed(_logger, partition, ex);
                return false;
            }
        }

        Written(index + 1, partition, epoch, () =>
        {
            merged.Clear();
            _participantCheckpoints[key] = sequence;
            ResetDone(index + 1, partition);
        });
        return true;
    }

    private static List<(IReadOnlyList<StateItem> Upserts, IReadOnlyList<StateItemKey> Deletes)> Split(List<StateItem> upserts, List<StateItemKey> deletes)
    {
        var result = new List<(IReadOnlyList<StateItem>, IReadOnlyList<StateItemKey>)>();
        var u = 0;
        var d = 0;
        do
        {
            var take = Math.Min(IStateStore.MaxBatchItems, upserts.Count - u);
            var batchUpserts = upserts.Skip(u).Take(take).ToList();
            u += take;
            var takeDeletes = Math.Min(IStateStore.MaxBatchItems - take, deletes.Count - d);
            var batchDeletes = deletes.Skip(d).Take(takeDeletes).ToList();
            d += takeDeletes;
            result.Add((batchUpserts, batchDeletes));
        }
        while (u < upserts.Count || d < deletes.Count);

        return result;
    }

    private Task RunAsync(int partition, bool onWorkers, Action work, CancellationToken ct)
    {
        if (onWorkers)
        {
            return _work.RunOwnedAsync(partition, work, ct);
        }

        work();
        return Task.CompletedTask;
    }
}
