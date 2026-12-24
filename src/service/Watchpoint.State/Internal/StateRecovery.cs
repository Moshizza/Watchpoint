using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Paging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// The recovery of the state module (spec STA §8.2) and its snapshot lifecycle (<see cref="IStateLifecycle"/>).
/// <see cref="RestoreAsync"/> (start-up task <c>StateRestore</c>, before the pipeline recovery) rebuilds the
/// partition stores from the snapshot and the registry and restores the snapshot participants; the pipeline then
/// replays the log after the checkpoints (<see cref="StateSubscriber.GetRecoveryCheckpoint"/>); when every partition
/// completed (<see cref="OnPartitionRecovered"/>) the derived fields are recomputed and the module is ready.
/// </summary>
internal sealed class StateRecovery : IStateLifecycle
{
    /// <summary>How long the stored snapshots of gained partitions may take: the partitions stand still meanwhile.</summary>
    private static readonly TimeSpan _loadTimeout = TimeSpan.FromSeconds(10);

    private readonly StateStore _store;
    private readonly Snapshotter _snapshotter;
    private readonly IStateStore _persistence;
    private readonly IRegistryReader _registry;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly bool[] _completed = new bool[Partitioning.PartitionCount];
    private int _completedCount;
    private long _replayed;
    private int _restoredEntities;
    private long _started;
    private volatile bool _restored;
    private volatile bool _recovered;

    public StateRecovery(StateStore store, Snapshotter snapshotter, IStateStore persistence, IRegistryReader registry, TimeProvider time, ILogger<StateRecovery> logger)
    {
        _store = store;
        _snapshotter = snapshotter;
        _persistence = persistence;
        _registry = registry;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool Recovered => _recovered;

    /// <summary>Gets a value indicating whether <see cref="RestoreAsync"/> ran.</summary>
    public bool Restored => _restored;

    /// <inheritdoc />
    public async Task RestoreAsync(CancellationToken ct)
    {
        if (_restored)
        {
            return;
        }

        _started = _time.GetTimestamp();
        var partitions = Enumerable.Range(0, Partitioning.PartitionCount).ToArray();
        var stored = await ReadAsync(partitions, ct).ConfigureAwait(false);
        var (checkpoints, persisted) = (stored.Checkpoints, stored.Entities);

        // The live change feed restarts above every sequence an earlier process can have used (STA §6.5): before the
        // restore and the replay emit their first change.
        _store.StartChangeEpoch(checkpoints.Count == 0 ? 0 : checkpoints.Values.Max());

        // Servers first, so their state exists when the devices are restored.
        var now = _time.GetUtcNow();
        var registered = new HashSet<Guid>();
        foreach (var info in RegisteredEntities())
        {
            if (!registered.Add(info.Id))
            {
                continue;
            }

            _store.RestoreEntity(info, persisted.GetValueOrDefault(info.Id), now);
            if (persisted.ContainsKey(info.Id))
            {
                _restoredEntities++;
            }
        }

        foreach (var partition in partitions)
        {
            var store = _store.PartitionStore(partition);
            store.ClearDirty();
            var checkpoint = checkpoints.GetValueOrDefault(partition);
            store.Sequence = Math.Max(store.Sequence, checkpoint);
            _snapshotter.SetCheckpoint(partition, checkpoint);
        }

        // Entities no longer in the registry: discarded from the state and deleted from the snapshot.
        foreach (var id in persisted.Keys.Where(id => !registered.Contains(id)))
        {
            _store.PartitionStore(Partitioning.Of(id)).MarkDeleted([id]);
        }

        for (var i = 0; i < _snapshotter.Participants.Count; i++)
        {
            Restore(i, partitions, stored.Participants[i]);
        }

        _restored = true;
    }

    /// <inheritdoc />
    public void StartSnapshots() => _snapshotter.Start();

    /// <inheritdoc />
    public Task StopAsync(CancellationToken ct) => _snapshotter.StopAsync(ct);

    /// <summary>
    /// The checkpoint the state module reports to the pipeline for a partition (spec STA §8.2 step 2): the sequence its state
    /// reflects, which is the checkpoint of the snapshot once that is restored.
    /// </summary>
    public long GetCheckpoint(int partition) => _store.PartitionStore(partition).Sequence;

    /// <summary>
    /// A running node gains partitions (spec STA §8.3): their stored snapshots replace what this node holds of them, for the
    /// state and for every participant, and their entities follow the registry. Then the pipeline replays the log after the
    /// checkpoints. When the database does not answer, the state in memory is kept: it is older, and right after the replay.
    /// </summary>
    /// <param name="partitions">The partitions; their workers do not run.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the partitions can be recovered.</returns>
    public async Task LoadGainedAsync(IReadOnlyCollection<int> partitions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        if (!_restored || partitions.Count == 0)
        {
            return;
        }

        var started = _time.GetTimestamp();
        Stored? stored = null;
        using (var timeout = new CancellationTokenSource(_loadTimeout, _time))
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
        {
            try
            {
                stored = await ReadAsync([.. partitions], either.Token).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever the database answers, the partitions must run.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                StateLog.GainedNotLoaded(_logger, partitions.Count, ex);
            }
        }

        var now = _time.GetUtcNow();
        var registered = new HashSet<Guid>();
        foreach (var info in RegisteredEntities().Where(i => partitions.Contains(Partitioning.Of(i.Id)) && registered.Add(i.Id)))
        {
            if (stored is null)
            {
                // Changed in the registry while another node had the partition.
                _store.UpdateEntity(info, now);
            }
            else
            {
                _store.ReloadEntity(info, stored.Entities.GetValueOrDefault(info.Id), now, stored.Checkpoints.GetValueOrDefault(Partitioning.Of(info.Id)));
            }
        }

        foreach (var partition in partitions)
        {
            foreach (var id in _store.PartitionStore(partition).Snapshot().Select(s => s.EntityId).Where(id => !registered.Contains(id)).ToList())
            {
                _store.RemoveEntity(id, now);
            }
        }

        if (stored is null)
        {
            return;
        }

        foreach (var partition in partitions)
        {
            var store = _store.PartitionStore(partition);
            store.ClearDirty();
            store.Sequence = stored.Checkpoints.GetValueOrDefault(partition);
            _snapshotter.Loaded(partition, store.Sequence);
        }

        foreach (var id in stored.Entities.Keys.Where(id => !registered.Contains(id)))
        {
            _store.PartitionStore(Partitioning.Of(id)).MarkDeleted([id]);
        }

        for (var i = 0; i < _snapshotter.Participants.Count; i++)
        {
            Restore(i, partitions, stored.Participants[i]);
        }

        var duration = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        StateLog.GainedLoaded(_logger, partitions.Count, duration);
    }

    /// <summary>Counts records replayed during the recovery (log 1701).</summary>
    public void CountReplayed(int records) => Interlocked.Add(ref _replayed, records);

    /// <summary>
    /// A partition completed its replay (spec STA §8.2 step 3): <see cref="DeviceState.ServerUnavailable"/> is
    /// recomputed for its devices (the pipeline completes partitions only after every replay, so the server states of
    /// the other partitions are final); after the last partition the aggregates are checked from scratch and the
    /// module is ready (step 5, log 1701).
    /// </summary>
    public void OnPartitionRecovered(int partition)
    {
        _store.RecomputeServerUnavailable(partition, _time.GetUtcNow());
        if (_completed[partition])
        {
            return;
        }

        _completed[partition] = true;
        if (Interlocked.Increment(ref _completedCount) != Partitioning.PartitionCount)
        {
            return;
        }

        _store.RunAggregateConsistencyCheck(_logger);
        var duration = (long)_time.GetElapsedTime(_started).TotalMilliseconds;
        var replayed = Interlocked.Read(ref _replayed);
        StateLog.StateRecovered(_logger, _restoredEntities, replayed, duration);
        _recovered = true;
    }

    /// <summary>Whether a partition completed a recovery on this node (it may have been lost since).</summary>
    public bool Completed(int partition) => _completed[partition];

    private IEnumerable<EntityInfo> RegisteredEntities()
    {
        string? cursor = null;
        do
        {
            var page = _registry.QueryServers(new ServerQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var server in page.Items)
            {
                yield return EntityInfo.Of(server);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        do
        {
            var page = _registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in page.Items)
            {
                yield return EntityInfo.Of(device);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    /// <summary>Reads all that is stored about partitions, before anything in memory changes. The checkpoints first: an item may be newer than them, never older.</summary>
    private async Task<Stored> ReadAsync(int[] partitions, CancellationToken ct)
    {
        var checkpoints = await _persistence.ReadCheckpointsAsync(StateSerializer.Consumer, ct).ConfigureAwait(false);
        var entities = new Dictionary<Guid, PersistedEntity>();
        await foreach (var item in _persistence.ReadItemsAsync(StateSerializer.Kind, partitions, ct).ConfigureAwait(false))
        {
            try
            {
                entities[item.Key] = StateSerializer.Deserialize(item.PayloadJson.Span);
            }
            catch (JsonException)
            {
                // An unreadable item is treated as missing: the entity is initialised as new and the replay fills it.
            }
        }

        var participants = new List<StoredParticipant>();
        foreach (var participant in _snapshotter.Participants)
        {
            var own = await _persistence.ReadCheckpointsAsync(participant.Consumer, ct).ConfigureAwait(false);
            var items = new Dictionary<int, List<StateItem>>();
            await foreach (var item in _persistence.ReadItemsAsync(participant.Kind, partitions, ct).ConfigureAwait(false))
            {
                (items.TryGetValue(item.Partition, out var list) ? list : items[item.Partition] = []).Add(item);
            }

            participants.Add(new StoredParticipant(own, items));
        }

        return new Stored(checkpoints, entities, participants);
    }

    private void Restore(int index, IEnumerable<int> partitions, StoredParticipant stored)
    {
        var participant = _snapshotter.Participants[index];
        foreach (var partition in partitions)
        {
            participant.Restore(partition, stored.Items.TryGetValue(partition, out var items) ? items : []);
            var checkpoint = stored.Checkpoints.GetValueOrDefault(partition);
            participant.RestoreCheckpoint(partition, checkpoint);
            _snapshotter.SetParticipantCheckpoint(index, partition, checkpoint);
        }
    }

    private sealed record Stored(IReadOnlyDictionary<int, long> Checkpoints, Dictionary<Guid, PersistedEntity> Entities, IReadOnlyList<StoredParticipant> Participants);

    private sealed record StoredParticipant(IReadOnlyDictionary<int, long> Checkpoints, Dictionary<int, List<StateItem>> Items);
}
