using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Writer-thread-only bookkeeping kept alongside an entity's published <see cref="DeviceState"/> (spec STA §6.1,
/// §6.4): the aggregate scopes it currently belongs to, and the flags and attributes the state summary evaluator
/// needs on every recompute (neither is part of the published, spec-fixed <see cref="DeviceState"/> shape).
/// </summary>
/// <param name="Scopes">The aggregate scopes the entity currently belongs to.</param>
/// <param name="Flags">The administrative flags (disabled, maintenance).</param>
/// <param name="Attributes">The device attributes used by state overrides (empty for a server).</param>
internal sealed record EntityMeta(IReadOnlyList<AggregateScope> Scopes, DeviceFlags Flags, IReadOnlyDictionary<string, WpValue> Attributes);

/// <summary>
/// The state of one partition (spec STA §6.1): a map of entity id to <see cref="DeviceState"/>, mutated only by the
/// partition's own worker thread (ingest records, and registry-driven work posted through the pipeline's
/// dispatcher) so no lock is needed; readers on any thread see a complete, immutable <see cref="DeviceState"/> per
/// entity.
/// </summary>
internal sealed class PartitionStateStore(int partition, PartitionAggregates aggregates)
{
    private readonly ConcurrentDictionary<Guid, DeviceState> _entities = new();
    // Also read by VisibleAggregates on any thread (spec STA §6.4).
    private readonly ConcurrentDictionary<Guid, EntityMeta> _meta = new();
    private readonly Dictionary<(Guid Entity, PropertyPath Path), Quality> _preStaleQuality = [];
    private HashSet<Guid> _dirty = [];
    private HashSet<Guid> _deleted = [];

    /// <summary>Gets the partition number.</summary>
    public int Partition { get; } = partition;

    /// <summary>Gets what this partition has added to the overall-state counters (writer thread only).</summary>
    public PartitionAggregates Aggregates { get; } = aggregates;

    /// <summary>Gets the stale-property scheduler of this partition.</summary>
    public StaleTracker StaleTracker { get; } = new();

    /// <summary>Gets or sets a value indicating whether another node owns the partition: nothing is scheduled to become stale here.</summary>
    public bool Followed { get; set; }

    /// <summary>Gets the properties whose stale mark came or went since the last look; <see langword="null"/> when nobody asks (a single node).</summary>
    public HashSet<(Guid Entity, PropertyPath Path)>? StaleChanges { get; set; }

    /// <summary>Gets or sets the last event log sequence applied to this partition.</summary>
    public long Sequence { get; set; }

    /// <summary>Gets the number of entities currently held.</summary>
    public int Count => _entities.Count;

    /// <summary>Gets every entity, read one by one while the writer goes on: no lock and no copy, unlike <see cref="Snapshot"/>.</summary>
    public IEnumerable<KeyValuePair<Guid, DeviceState>> Entities => _entities;

    /// <summary>Attempts to get the state of an entity.</summary>
    public bool TryGet(Guid id, out DeviceState state) => _entities.TryGetValue(id, out state!);

    /// <summary>Replaces the state of an entity (the only mutation readers can observe).</summary>
    public void Set(Guid id, DeviceState state)
    {
        _entities[id] = state;
        _dirty.Add(id);
        _deleted.Remove(id);
    }

    /// <summary>Removes an entity and its bookkeeping; returns its last state, if any.</summary>
    public bool Remove(Guid id, out DeviceState state)
    {
        _meta.TryRemove(id, out _);
        foreach (var key in _preStaleQuality.Keys.Where(k => k.Entity == id).ToList())
        {
            _preStaleQuality.Remove(key);
        }

        if (!_entities.TryRemove(id, out state!))
        {
            return false;
        }

        _dirty.Remove(id);
        _deleted.Add(id);
        return true;
    }

    /// <summary>
    /// Takes the ids changed and removed since the previous call (spec STA §8.1, the dirty set), leaving both sets
    /// empty. Called on the partition worker by the snapshotter.
    /// </summary>
    public (HashSet<Guid> Changed, HashSet<Guid> Deleted) TakeDirty()
    {
        var result = (_dirty, _deleted);
        _dirty = [];
        _deleted = [];
        return result;
    }

    /// <summary>
    /// Puts back ids whose snapshot write failed (spec STA §8.1, log 1720): a removed id is put back only if the entity
    /// was not recreated meanwhile, a changed id only if it was not removed meanwhile.
    /// </summary>
    public void MergeBackDirty(IEnumerable<Guid> changed, IEnumerable<Guid> deleted)
    {
        foreach (var id in changed)
        {
            if (_entities.ContainsKey(id))
            {
                _dirty.Add(id);
            }
        }

        foreach (var id in deleted)
        {
            if (!_entities.ContainsKey(id))
            {
                _deleted.Add(id);
            }
        }
    }

    /// <summary>Marks ids to delete from the snapshot without having held them (recovery: items of entities no longer in the registry).</summary>
    public void MarkDeleted(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            _deleted.Add(id);
        }
    }

    /// <summary>Forgets the changes recorded so far (recovery: the restored entities equal what is persisted).</summary>
    public void ClearDirty() => _dirty.Clear();

    /// <summary>Gets the bookkeeping of an entity, or <see langword="null"/> when it has none (not tracked).</summary>
    public EntityMeta? GetMeta(Guid id) => _meta.GetValueOrDefault(id);

    /// <summary>Replaces the bookkeeping of an entity.</summary>
    public void SetMeta(Guid id, EntityMeta meta) => _meta[id] = meta;

    /// <summary>
    /// Remembers the quality a property had just before <see cref="StaleTracker"/> replaced it with
    /// <see cref="Quality.Stale"/>, so a later touch can restore it (spec STA §6.1, touch row).
    /// </summary>
    public void MarkStale(Guid id, PropertyPath path, Quality previousQuality) => _preStaleQuality[(id, path)] = previousQuality;

    /// <summary>Takes back the quality remembered by <see cref="MarkStale"/>, if any.</summary>
    public bool TryTakePreStaleQuality(Guid id, PropertyPath path, out Quality quality) => _preStaleQuality.Remove((id, path), out quality);

    /// <summary>Reads the quality remembered by <see cref="MarkStale"/> without taking it (the snapshot persists the stored quality, spec STA §8.1).</summary>
    public bool TryPeekPreStaleQuality(Guid id, PropertyPath path, out Quality quality) => _preStaleQuality.TryGetValue((id, path), out quality);

    /// <summary>Returns a weakly-consistent snapshot of every entity currently held, for queries and sweeps.</summary>
    public IEnumerable<DeviceState> Snapshot() => _entities.Values;
}
