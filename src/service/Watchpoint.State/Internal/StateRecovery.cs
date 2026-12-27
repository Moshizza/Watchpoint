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
    private readonly IEventLogReader? _log;
    private readonly ILostRecordsReport? _report;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly bool[] _completed = new bool[Partitioning.PartitionCount];
    private int _completedCount;
    private long _replayed;
    private int _restoredEntities;
    private long _started;
    private volatile bool _restored;
    private volatile bool _recovered;

    public StateRecovery(StateStore store, Snapshotter snapshotter, IStateStore persistence, IRegistryReader registry, TimeProvider time, ILogger<StateRecovery> logger, IEventLogReader? log = null, ILostRecordsReport? report = null)
    {
        _store = store;
        _snapshotter = snapshotter;
        _persistence = persistence;
        _registry = registry;
        _time = time;
        _logger = logger;
        _log = log;
        _report = report;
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
        var persisted = stored.Entities;

        // The live change feed restarts above every sequence an earlier process can have used (STA §6.5): before the
        // restore and the replay emit their first change.
        var plan = await PlanAsync(partitions, stored, ct).ConfigureAwait(false);
        _store.StartChangeEpoch(partitions.Select(p => plan[(0, p)].Position.Log).Max());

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
            var checkpoint = plan[(0, partition)].Position.Log;
            store.Sequence = checkpoint;
            _snapshotter.SetCheckpoint(partition, checkpoint);
            Stamp(0, partition, plan);
        }

        // Entities no longer in the registry: discarded from the state and deleted from the snapshot.
        foreach (var id in persisted.Keys.Where(id => !registered.Contains(id)))
        {
            _store.PartitionStore(Partitioning.Of(id)).MarkDeleted([id]);
        }

        for (var i = 0; i < _snapshotter.Participants.Count; i++)
        {
            Restore(i, partitions, stored.Participants[i], plan);
        }

        _restored = true;
    }

    /// <inheritdoc />
    public void StartSnapshots() => _snapshotter.Start();

    /// <inheritdoc />
    public Task StopAsync(CancellationToken ct) => _restored ? _snapshotter.StopAsync(ct) : Task.CompletedTask;

    /// <summary>
    /// The checkpoint the state module reports to the pipeline for a partition (spec STA §8.2 step 2): the sequence its state
    /// reflects, which is the checkpoint of the snapshot once that is restored.
    /// </summary>
    public long GetCheckpoint(int partition) => _store.PartitionStore(partition).Sequence;

    /// <summary>
    /// A running node gains partitions (spec STA §8.3): their stored snapshots replace what this node holds of them, for the
    /// state and for every participant, and their entities follow the registry. Then the pipeline replays the log after the
    /// checkpoints. A stored snapshot that ends before the records the log still has does not replace a newer state in memory.
    /// When the database does not answer, the state in memory is kept: it is older, and right after the replay.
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
        HashSet<(int Slot, int Partition)> kept = [];
        Dictionary<(int Slot, int Partition), Planned> plan = [];
        using (var timeout = new CancellationTokenSource(_loadTimeout, _time))
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
        {
            try
            {
                var read = await ReadAsync([.. partitions], either.Token).ConfigureAwait(false);
                plan = await PlanAsync(partitions, read, either.Token).ConfigureAwait(false);
                kept = await KeptInMemoryAsync(partitions, read, either.Token).ConfigureAwait(false);
                kept.RemoveWhere(k => plan[k].Reset);
                stored = read;
            }
#pragma warning disable CA1031 // Whatever the database answers, the partitions must run.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                StateLog.GainedNotLoaded(_logger, partitions.Count, ex);
            }
        }

        var now = _time.GetUtcNow();
        void Apply(EntityInfo info)
        {
            if (stored is null || kept.Contains((0, Partitioning.Of(info.Id))))
            {
                // Changed in the registry while another node had the partition.
                _store.UpdateEntity(info, now);
            }
            else
            {
                _store.ReloadEntity(info, stored.Entities.GetValueOrDefault(info.Id), now, stored.Checkpoints.GetValueOrDefault(Partitioning.Of(info.Id)));
            }
        }

        var registered = FollowRegistry(partitions, Apply, now);

        if (stored is null)
        {
            return;
        }

        foreach (var partition in partitions)
        {
            var store = _store.PartitionStore(partition);
            var checkpoint = plan[(0, partition)].Position.Log;
            Stamp(0, partition, plan);
            if (kept.Contains((0, partition)))
            {
                // The stored snapshot is behind: the next one writes all of the partition, under the sequence of the memory.
                store.MergeBackDirty([.. store.Snapshot().Select(s => s.EntityId)], []);
                _snapshotter.SetCheckpoint(partition, checkpoint);
            }
            else
            {
                store.ClearDirty();
                store.Sequence = checkpoint;
                _snapshotter.Loaded(partition, checkpoint);
            }
        }

        foreach (var id in stored.Entities.Keys.Where(id => !registered.Contains(id)))
        {
            _store.PartitionStore(Partitioning.Of(id)).MarkDeleted([id]);
        }

        for (var i = 0; i < _snapshotter.Participants.Count; i++)
        {
            foreach (var partition in partitions)
            {
                if (kept.Contains((i + 1, partition)))
                {
                    _snapshotter.SetParticipantCheckpoint(i, partition, plan[(i + 1, partition)].Position.Log);
                    Stamp(i + 1, partition, plan);
                }
                else
                {
                    _snapshotter.ParticipantLoaded(i, partition);
                    Restore(i, [partition], stored.Participants[i], plan);
                }
            }
        }

        // Nothing in memory went past the records that wait for the registry any more: the replay gives them (spec PIP §7.6).
        foreach (var partition in partitions.Where(p => !kept.Any(k => k.Partition == p)))
        {
            _snapshotter.Aside?.Loaded(partition);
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
        _store.SetOwned(partition);
        _store.RecomputeServerUnavailable(partition, _time.GetUtcNow());
        Complete(partition, check: true);
    }

    /// <summary>
    /// Partitions of other nodes caught up with the log (spec STA §8.4): their entities follow the registry, whose changes were not
    /// applied to them while they moved, and the derived fields are recomputed.
    /// </summary>
    /// <param name="partitions">The partitions.</param>
    public void OnFollowing(IReadOnlyCollection<int> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        var now = _time.GetUtcNow();
        foreach (var partition in partitions)
        {
            _store.SetFollowed(partition);
        }

        FollowRegistry(partitions, info => _store.UpdateEntity(info, now), now);
        foreach (var partition in partitions)
        {
            _store.RecomputeServerUnavailable(partition, now);
        }

        foreach (var partition in partitions)
        {
            // The workers of the owned partitions run: the periodic check (§6.4) compares the counters on them.
            Complete(partition, check: false);
        }
    }

    /// <summary>Applies the registry to the entities of partitions and removes those it no longer has.</summary>
    private HashSet<Guid> FollowRegistry(IReadOnlyCollection<int> partitions, Action<EntityInfo> apply, DateTimeOffset now)
    {
        var registered = new HashSet<Guid>();
        foreach (var info in RegisteredEntities().Where(i => partitions.Contains(Partitioning.Of(i.Id)) && registered.Add(i.Id)))
        {
            apply(info);
        }

        foreach (var partition in partitions)
        {
            foreach (var id in _store.PartitionStore(partition).Snapshot().Select(s => s.EntityId).Where(id => !registered.Contains(id)).ToList())
            {
                _store.RemoveEntity(id, now);
            }
        }

        return registered;
    }

    private void Complete(int partition, bool check)
    {
        if (_completed[partition])
        {
            return;
        }

        _completed[partition] = true;
        if (Interlocked.Increment(ref _completedCount) != Partitioning.PartitionCount)
        {
            return;
        }

        if (check)
        {
            _store.RunAggregateConsistencyCheck(_logger);
        }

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

            participants.Add(new StoredParticipant(own, await _persistence.ReadStreamsAsync(participant.Consumer, ct).ConfigureAwait(false), items));
        }

        var streams = await _persistence.ReadStreamsAsync(StateSerializer.Consumer, ct).ConfigureAwait(false);
        return new Stored(checkpoints, streams, entities, participants);
    }

    /// <summary>
    /// The snapshots that are not loaded (spec STA §8.3): those that end before the records a stream still has while the state
    /// in memory is further, so that only the memory continues without a gap. Per partition and consumer: slot 0 is the state,
    /// slot i + 1 the participant i.
    /// </summary>
    private async Task<HashSet<(int Slot, int Partition)>> KeptInMemoryAsync(IReadOnlyCollection<int> partitions, Stored stored, CancellationToken ct)
    {
        var kept = new HashSet<(int, int)>();
        if (_log is null)
        {
            return kept;
        }

        var keptNames = new List<string>();
        var gapNames = new List<string>();
        long? first = null;
        long? firstSystem = null;
        var end = await EndAsync(LogStream.Log, ct).ConfigureAwait(false);
        LogStreamEnd? systemEnd = null;
        var participants = _snapshotter.Participants;
        var consumers = Enumerable.Range(0, participants.Count).GroupBy(i => participants[i].Consumer).ToList();
        foreach (var partition in partitions)
        {
            var positions = new List<(string Consumer, int[] Slots, SnapshotPosition Memory, SnapshotPosition Saved)>
            {
                (StateSerializer.Consumer, [0], new(_store.PartitionStore(partition).Sequence), new(stored.Checkpoints.GetValueOrDefault(partition))),
            };
            foreach (var consumer in consumers)
            {
                var memory = consumer.Select(i => participants[i].Position(partition));
                var saved = consumer.Select(i => participants[i].StoredPosition(
                    stored.Participants[i].Checkpoints.GetValueOrDefault(partition),
                    stored.Participants[i].Items.GetValueOrDefault(partition) ?? []));
                positions.Add((consumer.Key, [.. consumer.Select(i => i + 1)], Furthest(memory), Furthest(saved)));
            }

            foreach (var (consumer, slots, memory, saved) in positions)
            {
                var log = default(Gap);
                var system = default(Gap);
                if (memory.Log != saved.Log)
                {
                    first ??= await _log.GetFirstAvailableSequenceAsync(ct).ConfigureAwait(false);
                    log = Gap.Of(memory.Log, saved.Log, first.Value);
                }

                if (memory.System != saved.System)
                {
                    firstSystem ??= await FirstSystemSequenceAsync(ct).ConfigureAwait(false);
                    systemEnd ??= await EndAsync(LogStream.Sys, ct).ConfigureAwait(false);
                    system = Gap.Of(memory.System, saved.System, firstSystem.Value);
                }

                // A memory past the end is one of a log that was lost: nothing can go on from it.
                var gone = memory.Log > end?.LastSequence || memory.System > systemEnd?.LastSequence;
                if ((log.MemoryBetter || system.MemoryBetter) && !(log.StoredBetter || system.StoredBetter) && !gone)
                {
                    keptNames.Add($"{consumer}/{partition}");
                    kept.UnionWith(slots.Select(s => (s, partition)));
                }

                if (log.InBoth || system.InBoth)
                {
                    gapNames.Add($"{consumer}/{partition}");
                }
            }
        }

        if (keptNames.Count > 0 || gapNames.Count > 0)
        {
            StateLog.GainedBehindTheLog(_logger, string.Join(", ", keptNames), string.Join(", ", gapNames));
        }

        return kept;
    }

    private static SnapshotPosition Furthest(IEnumerable<SnapshotPosition> positions) =>
        positions.Aggregate(default(SnapshotPosition), (a, b) => new(Math.Max(a.Log, b.Log), Math.Max(a.System, b.System)));

    /// <summary>The first record <c>WP_SYS</c> still has; when it has none, every position before the newest has lost records.</summary>
    private async Task<long> FirstSystemSequenceAsync(CancellationToken ct)
    {
        await foreach (var record in _log!.ReadGlobalAsync(LogStream.Sys, 1, ct).ConfigureAwait(false))
        {
            return record.Sequence;
        }

        return long.MaxValue;
    }

    private void Restore(int index, IEnumerable<int> partitions, StoredParticipant stored, Dictionary<(int Slot, int Partition), Planned> plan)
    {
        var participant = _snapshotter.Participants[index];
        foreach (var partition in partitions)
        {
            var planned = plan[(index + 1, partition)];
            participant.Restore(partition, stored.Items.TryGetValue(partition, out var items) ? items : []);
            participant.RestoreCheckpoint(partition, planned.Position.Log);
            participant.GoOn(partition, planned.Position, planned.Reset);
            _snapshotter.SetParticipantCheckpoint(index, partition, planned.Position.Log);
            Stamp(index + 1, partition, plan);
        }
    }

    /// <summary>
    /// The log was replaced under a running node (spec STA §8.4): the positions of a partition it runs go back to where the new stream is
    /// new, the state stays, and the next snapshot replaces the stored positions.
    /// </summary>
    /// <param name="partition">The partition; called on its worker.</param>
    /// <param name="position">The position in the new stream of the log.</param>
    /// <param name="identity">Which streams there are now.</param>
    public void OnLogReplaced(int partition, long position, IEventLogIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var store = _store.PartitionStore(partition);
        store.Sequence = Math.Min(store.Sequence, position);
        var log = identity.Stream(LogStream.Log);
        _snapshotter.Replaced(0, partition, log);
        var systemPosition = identity.ResumeFrom(LogStream.Sys) - 1;
        var participants = _snapshotter.Participants;
        for (var i = 0; i < participants.Count; i++)
        {
            var memory = participants[i].Position(partition);
            var next = new SnapshotPosition(
                Math.Min(memory.Log, position),
                Math.Min(memory.System, systemPosition),
                memory.System > 0 ? identity.Stream(LogStream.Sys) : memory.SystemStream);
            participants[i].RestoreCheckpoint(partition, next.Log);
            participants[i].GoOn(partition, next, reset: true);
            _snapshotter.Replaced(i + 1, partition, log);
        }
    }

    private void Stamp(int slot, int partition, Dictionary<(int Slot, int Partition), Planned> plan)
    {
        var planned = plan[(slot, partition)];
        _snapshotter.SetStream(slot, partition, planned.Stream, planned.ResetFrom);
    }

    /// <summary>
    /// Where each consumer of each partition goes on (spec PIP §5.4): after its stored position, unless that one is of another
    /// stream than the log has now, or past its end: the log was lost or put back from a backup. Another stream is read from its
    /// beginning, the same one from its present end. When a stream's end cannot be read, nothing is decided.
    /// </summary>
    private async Task<Dictionary<(int Slot, int Partition), Planned>> PlanAsync(IReadOnlyCollection<int> partitions, Stored stored, CancellationToken ct)
    {
        var end = await EndAsync(LogStream.Log, ct).ConfigureAwait(false);
        LogStreamEnd? systemEnd = null;
        var systemRead = false;
        var plan = new Dictionary<(int, int), Planned>();
        var lost = new List<string>();
        var worst = new Dictionary<LogStream, (long Old, long New)>();
        void Worst(LogStream stream, long old, long now)
        {
            if (!worst.TryGetValue(stream, out var other) || old > other.Old)
            {
                worst[stream] = (old, now);
            }
        }

        var participants = _snapshotter.Participants;
        for (var slot = 0; slot <= participants.Count; slot++)
        {
            var consumer = slot == 0 ? StateSerializer.Consumer : participants[slot - 1].Consumer;
            foreach (var partition in partitions)
            {
                var saved = slot == 0
                    ? new SnapshotPosition(stored.Checkpoints.GetValueOrDefault(partition))
                    : participants[slot - 1].StoredPosition(
                        stored.Participants[slot - 1].Checkpoints.GetValueOrDefault(partition),
                        stored.Participants[slot - 1].Items.GetValueOrDefault(partition) ?? []);
                var streams = slot == 0 ? stored.Streams : stored.Participants[slot - 1].Streams;
                long? savedStream = streams.TryGetValue(partition, out var value) ? value : null;
                var log = Go(saved.Log, savedStream, end);
                var system = (Position: saved.System, Reset: false);
                if (saved.System > 0)
                {
                    if (!systemRead)
                    {
                        systemEnd = await EndAsync(LogStream.Sys, ct).ConfigureAwait(false);
                        systemRead = true;
                    }

                    system = Go(saved.System, saved.SystemStream, systemEnd);
                }

                if (log.Reset)
                {
                    lost.Add($"{consumer}/{partition} {LogStream.Log} {saved.Log}->{log.Position}");
                    Worst(LogStream.Log, saved.Log, log.Position);
                }

                if (system.Reset)
                {
                    lost.Add($"{consumer}/{partition} {LogStream.Sys} {saved.System}->{system.Position}");
                    Worst(LogStream.Sys, saved.System, system.Position);
                }

                var systemStream = saved.System > 0 ? systemEnd?.Stream ?? saved.SystemStream : null;
                plan[(slot, partition)] = new Planned(
                    new SnapshotPosition(log.Position, system.Position, systemStream),
                    end?.Stream,
                    log.Reset ? saved.Log : null,
                    log.Reset || system.Reset);
            }
        }

        if (lost.Count > 0)
        {
            StateLog.LogLostOrRestored(_logger, string.Join(", ", lost));
        }

        foreach (var (stream, (old, now)) in worst)
        {
            await ReportAsync(stream == LogStream.Log ? "WP_LOG" : "WP_SYS", old, now, ct).ConfigureAwait(false);
        }

        return plan;
    }

    private async Task ReportAsync(string stream, long old, long now, CancellationToken ct)
    {
        if (_report is null)
        {
            return;
        }

        try
        {
            await _report.ReportAsync(stream, old, now, ct).ConfigureAwait(false);
        }
        catch (PipelineException ex)
        {
            // The error in the node log is all there is when the log takes no record.
            StateLog.LostRecordsNotReported(_logger, stream, ex);
        }
    }

    private static (long Position, bool Reset) Go(long saved, long? savedStream, LogStreamEnd? end)
    {
        if (end is null)
        {
            return (saved, false);
        }

        // Another stream: what it holds from its resume point on is new to this position, what is older the state has (spec PIP §5.6).
        if (savedStream is { } stream && stream != end.Stream)
        {
            return (Math.Min(saved, end.ResumeFrom - 1), true);
        }

        return saved > end.LastSequence ? (end.LastSequence, true) : (saved, false);
    }

    private async Task<LogStreamEnd?> EndAsync(LogStream stream, CancellationToken ct)
    {
        if (_log is null)
        {
            return null;
        }

        try
        {
            return await _log.GetRecoveryEndAsync(stream, ct).ConfigureAwait(false);
        }
        catch (PipelineException ex)
        {
            StateLog.StreamEndUnknown(_logger, stream, ex);
            return null;
        }
    }

    /// <summary>Where one consumer of a partition goes on.</summary>
    /// <param name="Position">The positions.</param>
    /// <param name="Stream">The event-log stream now; <see langword="null"/> when unknown.</param>
    /// <param name="ResetFrom">The stored checkpoint that must be lowered, or <see langword="null"/>.</param>
    /// <param name="Reset">A stored position is replaced.</param>
    private readonly record struct Planned(SnapshotPosition Position, long? Stream, long? ResetFrom, bool Reset);

    /// <summary>What two positions in a stream of which the records before <c>first</c> are removed are worth.</summary>
    /// <param name="MemoryBetter">The stored one has lost records and the memory is further.</param>
    /// <param name="StoredBetter">The memory has lost records and the stored one is further.</param>
    /// <param name="InBoth">Both have lost records.</param>
    private readonly record struct Gap(bool MemoryBetter, bool StoredBetter, bool InBoth)
    {
        public static Gap Of(long memory, long stored, long first)
        {
            var memoryLost = memory < first - 1;
            var storedLost = stored < first - 1;
            return new Gap(storedLost && memory > stored, memoryLost && stored > memory, memoryLost && storedLost);
        }
    }

    private sealed record Stored(IReadOnlyDictionary<int, long> Checkpoints, IReadOnlyDictionary<int, long> Streams, Dictionary<Guid, PersistedEntity> Entities, IReadOnlyList<StoredParticipant> Participants);

    private sealed record StoredParticipant(IReadOnlyDictionary<int, long> Checkpoints, IReadOnlyDictionary<int, long> Streams, Dictionary<int, List<StateItem>> Items);
}
