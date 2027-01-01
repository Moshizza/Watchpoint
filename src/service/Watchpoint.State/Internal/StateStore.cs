using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// The live state engine (spec STA §6): the 64 partition stores, the overall-state aggregates, the change feed and
/// the queries. Every mutation method (<see cref="ApplyRecords"/>, <see cref="ApplyTouch"/>, <see cref="Tick"/>,
/// <see cref="InitializeEntity"/>, <see cref="RemoveEntity"/>, <see cref="UpdateEntity"/>,
/// <see cref="SetServerUnavailable"/>) must be called only on the worker thread of the partition it names — the
/// single writer per partition (spec STA §6.1) — so none of them takes a lock.
/// </summary>
internal sealed class StateStore : IStateReader, IScopeMembers, ILastValueSource, IPartitionStates
{
    private static readonly IReadOnlyDictionary<PropertyPath, PropertyState> _emptyProperties = new Dictionary<PropertyPath, PropertyState>();
    private static readonly IReadOnlyDictionary<EventPath, LastEvent> _emptyLastEvents = new Dictionary<EventPath, LastEvent>();
    private static readonly StateSummary _unknownSummary = new(OverallState.Unknown, OverallState.Unknown, null, new Dictionary<PropertyPath, Severity>());

    private static readonly int _overallStateCount = Enum.GetValues<OverallState>().Length;

    private readonly PartitionStateStore[] _partitions;
    private readonly ITypeCatalog _typeCatalog;
    private readonly IStateSummaryEvaluator _evaluator;
    private readonly IRegistryReader _registry;
    private readonly ILogRecordTypeRegistry _recordTypes;
    private readonly AggregateCounters _aggregates;
    private readonly RecentChangesRing _ring;
    private readonly ChangeFanout _fanout;
    private long _membershipStarted;
    private long _membershipFinished;

    public StateStore(
        ITypeCatalog typeCatalog,
        IStateSummaryEvaluator evaluator,
        IRegistryReader registry,
        ILogRecordTypeRegistry recordTypes,
        AggregateCounters aggregates,
        RecentChangesRing ring,
        ChangeFanout fanout)
    {
        _typeCatalog = typeCatalog;
        _evaluator = evaluator;
        _registry = registry;
        _recordTypes = recordTypes;
        _aggregates = aggregates;
        _ring = ring;
        _fanout = fanout;
        _partitions = new PartitionStateStore[Partitioning.PartitionCount];
        for (var p = 0; p < _partitions.Length; p++)
        {
            _partitions[p] = new PartitionStateStore(p, aggregates.CreatePartition());
        }
    }

    /// <inheritdoc />
    public long CurrentSequence
    {
        get
        {
            var max = 0L;
            foreach (var partition in _partitions)
            {
                if (partition.Sequence > max)
                {
                    max = partition.Sequence;
                }
            }

            return max;
        }
    }

    /// <inheritdoc />
    public Result<DeviceState> Get(Guid entityId) =>
        PartitionOf(entityId).TryGet(entityId, out var state) ? state : StateErrors.EntityNotFound(entityId);

    /// <inheritdoc />
    public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        var result = new List<DeviceState>(entityIds.Count);
        foreach (var id in entityIds)
        {
            if (PartitionOf(id).TryGet(id, out var state))
            {
                result.Add(state);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public AggregateCounts Get(AggregateScope scope) => _aggregates.Get(scope);

    /// <inheritdoc />
    public IReadOnlyDictionary<AggregateScope, AggregateCounts> GetMany(IReadOnlyCollection<AggregateScope> scopes) => _aggregates.GetMany(scopes);

    /// <inheritdoc />
    public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);

        if (query.Where is not null && !IsKnownPropertyPath(query.Where.Path))
        {
            return StateErrors.QueryInvalidCondition(query.Where.Path.Value);
        }

        var after = Guid.Empty;
        if (page.Cursor is { } encoded)
        {
            var decoded = CursorCodec.Decode(encoded, 1);
            if (!decoded.TryGetValue(out var value, out var error))
            {
                return error;
            }

            after = value.LastId;
        }

        var matched = new List<DeviceState>();
        foreach (var id in DevicesOf(query, after))
        {
            if (id.CompareTo(after) <= 0)
            {
                continue;
            }

            if (!PartitionOf(id).TryGet(id, out var state))
            {
                continue;
            }

            if (!Matches(state, query))
            {
                continue;
            }

            matched.Add(state);
            if (matched.Count > page.Limit)
            {
                break;
            }
        }

        var hasMore = matched.Count > page.Limit;
        if (hasMore)
        {
            matched.RemoveAt(matched.Count - 1);
        }

        var nextCursor = hasMore && matched.Count > 0 ? CursorCodec.Encode(1, [], matched[^1].EntityId) : null;
        return new Page<DeviceState>(matched, nextCursor);
    }

    /// <summary>Returns whether any known device or server type declares a property path (spec STA §6.6).</summary>
    public bool IsKnownPropertyPath(PropertyPath path)
    {
        foreach (var type in _typeCatalog.List(new TypeQuery()))
        {
            if (type.Properties.ContainsKey(path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns whether an entity is currently tracked.</summary>
    public bool HasEntity(Guid id) => PartitionOf(id).TryGet(id, out _);

    /// <summary>Returns the ids of every currently tracked entity, for the registry-change orphan sweep (spec STA §6.3).</summary>
    public IEnumerable<Guid> AllEntityIds()
    {
        foreach (var partition in _partitions)
        {
            foreach (var state in partition.Snapshot())
            {
                yield return state.EntityId;
            }
        }
    }

    /// <summary>Initialises the state of a newly created device or server (spec STA §6.3).</summary>
    public void InitializeEntity(EntityInfo info, DateTimeOffset now)
    {
        var store = PartitionOf(info.Id);
        var flags = new DeviceFlags(!info.Enabled, info.Maintenance);
        IReadOnlyDictionary<PropertyPath, PropertyState> properties;
        StateSummary summary;
        if (_typeCatalog.Get(info.Type).TryGetValue(out var type, out _))
        {
            var seeded = new Dictionary<PropertyPath, PropertyState>(type.Properties.Count);
            foreach (var (path, definition) in type.Properties)
            {
                seeded[path] = SeedProperty(path, definition);
            }

            properties = seeded;
            summary = _evaluator.Evaluate(type, new PropertyMapView(properties), flags, info.Attributes, null);
        }
        else
        {
            properties = _emptyProperties;
            summary = _unknownSummary;
        }

        var state = new DeviceState(info.Id, info.Kind, info.Type, properties, HealthState.Unknown, summary, IsInitiallyServerUnavailable(info), _emptyLastEvents, 0, now);
        store.Set(info.Id, state);
        var scopes = MembershipScopes.Compute(_registry, info);
        SetMembership(store, info.Id, new EntityMeta(scopes, flags, info.Attributes), null, null, scopes, summary.State);
    }

    /// <summary>
    /// The <c>ServerUnavailable</c> a newly created device starts with (spec STA §4, §6.3): the current classification
    /// of its hosting server's chain, exactly as <see cref="IsServerChainUnavailable"/> computes it at recovery (§8.2) —
    /// offline, or unknown <em>after it was heard from</em>. A server never heard from at all (no health record ever
    /// applied — the common case right after import, before its first health check) is not unavailable: the plain
    /// "offline or unknown" of §4 only becomes true once a health record is actually processed, which is also true of
    /// the runtime cascade (§6.1): the record that would make a server's own classification "unknown" is the same
    /// record that sets its <c>LastContact</c>. A server entity itself has no "hosting server" in this sense and
    /// always starts available.
    /// </summary>
    private bool IsInitiallyServerUnavailable(EntityInfo info) =>
        info.Kind == EntityKind.Device && IsServerChainUnavailable(info.ServerId);

    /// <summary>Removes the state of a deleted device or server and its aggregate contribution (spec STA §6.3).</summary>
    public void RemoveEntity(Guid id, DateTimeOffset now)
    {
        _ = now;
        var store = PartitionOf(id);
        var meta = store.GetMeta(id);
        Interlocked.Increment(ref _membershipStarted);
        if (store.Remove(id, out var state) && meta is not null)
        {
            AdjustAggregates(store, meta.Scopes, state.Summary.State, null, null);
        }

        Interlocked.Increment(ref _membershipFinished);
    }

    /// <summary>Refreshes the membership, flags and type of an updated device or server (spec STA §6.3).</summary>
    public void UpdateEntity(EntityInfo info, DateTimeOffset now)
    {
        var store = PartitionOf(info.Id);
        if (!store.TryGet(info.Id, out var current))
        {
            InitializeEntity(info, now);
            return;
        }

        var oldMeta = store.GetMeta(info.Id);
        var newScopes = MembershipScopes.Compute(_registry, info);
        var newFlags = new DeviceFlags(!info.Enabled, info.Maintenance);
        var properties = current.Properties;
        DeviceTypeDefinition? typeDef = null;
        if (current.Type != info.Type && _typeCatalog.Get(info.Type).TryGetValue(out var newType, out _))
        {
            typeDef = newType;
            properties = RebuildProperties(newType, current.Properties);
        }
        else
        {
            _typeCatalog.Get(current.Type).TryGetValue(out typeDef, out _);
        }

        var summary = typeDef is not null
            ? _evaluator.Evaluate(typeDef, new PropertyMapView(properties), newFlags, info.Attributes, current.Summary)
            : current.Summary;

        var stateChanged = current.Summary.State != summary.State;

        // Another name, place or tag is an edit, not a change of the device.
        var updated = stateChanged || current.Type != info.Type ? now : current.UpdatedAt;
        store.Set(info.Id, current with { Type = info.Type, Properties = properties, Summary = summary, UpdatedAt = updated });
        var oldScopes = oldMeta?.Scopes ?? [];
        var membershipChanged = !ScopesEqual(oldScopes, newScopes);
        var meta = new EntityMeta(newScopes, newFlags, info.Attributes);
        if (membershipChanged)
        {
            SetMembership(store, info.Id, meta, oldScopes, current.Summary.State, newScopes, summary.State);
        }
        else
        {
            store.SetMeta(info.Id, meta);
        }

        if (membershipChanged || stateChanged)
        {
            if (!membershipChanged)
            {
                MoveAggregates(store, newScopes, current.Summary.State, summary.State);
            }

            EmitChange(info.Id, [], false, stateChanged ? summary.State : null, now);
        }
    }

    /// <summary>
    /// Applies ingested log records to this partition in order (spec STA §6.1).
    /// </summary>
    /// <returns>
    /// The server-unavailable cascades a health record of a server caused (spec STA §6.1): the caller
    /// (<see cref="StateSubscriber"/>) runs them through <see cref="ServerAvailabilityCascade"/>, which needs this
    /// partition's work to have completed first, so it is never done here.
    /// </returns>
    public IReadOnlyList<(ServerId Server, bool Unavailable)> ApplyRecords(int partition, DateTimeOffset now, bool isRecovering, IReadOnlyList<LogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var store = _partitions[partition];
        List<(ServerId Server, bool Unavailable)>? transitions = null;
        foreach (var record in records)
        {
            if (ApplyRecord(store, record, now, isRecovering) is { } transition)
            {
                (transitions ??= []).Add(transition);
            }

            if (record.Sequence > store.Sequence)
            {
                store.Sequence = record.Sequence;
            }
        }

        return transitions ?? [];
    }

    /// <summary>Applies an observation that changed nothing: refreshes <c>LastSeen</c> and restores quality after staleness (spec STA §6.1, §6.2).</summary>
    public void ApplyTouch(int partition, DateTimeOffset now, TouchInfo touch)
    {
        ArgumentNullException.ThrowIfNull(touch);
        var store = _partitions[partition];
        var target = touch.Device?.Value ?? touch.Server!.Value.Value;
        if (!store.TryGet(target, out var current))
        {
            return;
        }

        if (touch.Property is not { } path)
        {
            store.Set(target, current with { Health = current.Health with { LastContact = touch.ReceivedTime } });
            return;
        }

        if (!current.Properties.TryGetValue(path, out var property))
        {
            return;
        }

        var restored = store.TryTakePreStaleQuality(target, path, out var preStale);
        var quality = restored ? preStale : property.Quality;
        var newProperty = property with { LastSeen = touch.ReceivedTime, Quality = quality };
        var properties = Clone(current.Properties, path, newProperty);
        RescheduleStale(store, target, current.Type, path, touch.ReceivedTime);

        var qualityChanged = restored && quality != property.Quality;
        var summary = current.Summary;
        if (qualityChanged)
        {
            summary = Recompute(store, target, current, properties) ?? current.Summary;
        }

        store.Set(target, current with { Properties = properties, Summary = summary, UpdatedAt = qualityChanged ? now : current.UpdatedAt });
        if (restored)
        {
            store.StaleChanges?.Add((target, path));
        }

        if (qualityChanged)
        {
            if (summary.State != current.Summary.State)
            {
                var meta = store.GetMeta(target);
                if (meta is not null)
                {
                    MoveAggregates(store, meta.Scopes, current.Summary.State, summary.State);
                }
            }

            EmitChange(target, [path], false, summary.State != current.Summary.State ? summary.State : null, now);
        }
    }

    /// <summary>Marks expired properties stale (spec STA §6.2); called every <c>Ingest:TickInterval</c>.</summary>
    public void Tick(int partition, DateTimeOffset now)
    {
        var store = _partitions[partition];
        foreach (var (entityId, path, scheduledDeadline) in store.StaleTracker.PopExpired(now))
        {
            if (!store.TryGet(entityId, out var current) || !current.Properties.TryGetValue(path, out var property))
            {
                continue;
            }

            if (property.LastSeen is not { } lastSeen
                || !_typeCatalog.Get(current.Type).TryGetValue(out var typeDef, out _)
                || !typeDef.Properties.TryGetValue(path, out var definition)
                || definition.StaleAfter is not { } staleAfter)
            {
                continue;
            }

            var currentDeadline = lastSeen + staleAfter;
            if (currentDeadline != scheduledDeadline || currentDeadline > now || property.Quality == Quality.Stale)
            {
                continue;
            }

            store.MarkStale(entityId, path, property.Quality);
            store.StaleChanges?.Add((entityId, path));
            var properties = Clone(current.Properties, path, property with { Quality = Quality.Stale });
            var summary = Recompute(store, entityId, current, properties) ?? current.Summary;
            store.Set(entityId, current with { Properties = properties, Summary = summary, UpdatedAt = now });

            if (summary.State != current.Summary.State)
            {
                var meta = store.GetMeta(entityId);
                if (meta is not null)
                {
                    MoveAggregates(store, meta.Scopes, current.Summary.State, summary.State);
                }
            }

            EmitChange(entityId, [path], false, summary.State != current.Summary.State ? summary.State : null, now);
        }
    }

    /// <summary>The stale marks that came or went in a partition since the last call; the first one starts the list.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The properties.</returns>
    public IReadOnlyCollection<(Guid Entity, PropertyPath Path)> TakeStaleChanges(int partition)
    {
        var store = _partitions[partition];
        var changes = store.StaleChanges;
        if (changes is null || changes.Count > 0)
        {
            store.StaleChanges = [];
        }

        return changes ?? [];
    }

    /// <summary>What the event log does not tell about the entities of a partition (spec STA §8.5). A value seen again after it was stale is always among it.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The entities with something to tell.</returns>
    public IEnumerable<SharedEntity> GetShared(int partition)
    {
        var store = _partitions[partition];
        foreach (var state in store.Snapshot())
        {
            var properties = new List<SharedProperty>();
            foreach (var (path, property) in state.Properties)
            {
                var stale = property.Quality == Quality.Stale && store.TryPeekPreStaleQuality(state.EntityId, path, out _);
                if (property.LastSeen is { } seen && (stale || seen > property.ReceivedTime))
                {
                    properties.Add(new SharedProperty(path, property.Sequence, seen, stale));
                }
            }

            var contact = state.Health.LastContact is { } last && last != state.Health.Since ? last : (DateTimeOffset?)null;
            if (contact is not null || properties.Count > 0)
            {
                yield return new SharedEntity(state.EntityId, contact, properties);
            }
        }
    }

    /// <summary>The same for some properties only.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="changed">The properties.</param>
    /// <returns>Their entities.</returns>
    public IEnumerable<SharedEntity> GetShared(int partition, IReadOnlyCollection<(Guid Entity, PropertyPath Path)> changed)
    {
        var store = _partitions[partition];
        foreach (var entity in changed.GroupBy(c => c.Entity))
        {
            if (!store.TryGet(entity.Key, out var state))
            {
                continue;
            }

            var properties = new List<SharedProperty>();
            foreach (var (_, path) in entity)
            {
                if (state.Properties.TryGetValue(path, out var property) && property.LastSeen is { } seen)
                {
                    properties.Add(new SharedProperty(path, property.Sequence, seen, property.Quality == Quality.Stale && store.TryPeekPreStaleQuality(entity.Key, path, out _)));
                }
            }

            yield return new SharedEntity(entity.Key, null, properties);
        }
    }

    /// <summary>
    /// Applies what the owner of a followed partition tells (spec STA §8.5): when things were last seen, and what is stale. A property whose
    /// value is another one here than there is left out: the records tell which one is newer.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="shared">The message.</param>
    /// <param name="now">The time.</param>
    public void ApplyShared(int partition, SharedState shared, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(shared);
        var store = _partitions[partition];
        if (!store.Followed)
        {
            return;
        }

        foreach (var entity in shared.Entities)
        {
            ApplyShared(store, entity, now);
        }
    }

    private void ApplyShared(PartitionStateStore store, SharedEntity entity, DateTimeOffset now)
    {
        if (!store.TryGet(entity.Id, out var current))
        {
            return;
        }

        Dictionary<PropertyPath, PropertyState>? properties = null;
        List<PropertyPath> changed = [];
        foreach (var shared in entity.Properties)
        {
            if (!current.Properties.TryGetValue(shared.Path, out var property) || property.Sequence != shared.Sequence)
            {
                continue;
            }

            var quality = property.Quality;
            if (!shared.Stale)
            {
                quality = store.TryTakePreStaleQuality(entity.Id, shared.Path, out var before) ? before : quality;
            }
            else if (quality != Quality.Stale)
            {
                store.MarkStale(entity.Id, shared.Path, quality);
                quality = Quality.Stale;
            }

            var seen = property.LastSeen is { } last && last > shared.LastSeen ? last : shared.LastSeen;
            if (quality != property.Quality)
            {
                changed.Add(shared.Path);
            }
            else if (seen == property.LastSeen)
            {
                continue;
            }

            (properties ??= new(current.Properties))[shared.Path] = property with { LastSeen = seen, Quality = quality };
        }

        var health = entity.LastContact is { } contact && !(current.Health.LastContact >= contact) ? current.Health with { LastContact = contact } : current.Health;
        if (properties is null && ReferenceEquals(health, current.Health))
        {
            return;
        }

        // A time alone is not announced, like a touch.
        var summary = changed.Count > 0 ? Recompute(store, entity.Id, current, properties!) ?? current.Summary : current.Summary;
        store.Set(entity.Id, current with { Properties = properties ?? current.Properties, Health = health, Summary = summary, UpdatedAt = changed.Count > 0 ? now : current.UpdatedAt });
        if (changed.Count == 0)
        {
            return;
        }

        if (summary.State != current.Summary.State && store.GetMeta(entity.Id) is { } meta)
        {
            MoveAggregates(store, meta.Scopes, current.Summary.State, summary.State);
        }

        EmitChange(entity.Id, changed, false, summary.State != current.Summary.State ? summary.State : null, now);
    }

    /// <summary>Sets whether a device's hosting server is unavailable (spec STA §6.1); the cascade's unit of work.
    /// Recomputes the summary under the new effective quality (spec STA §4) so a server going offline/unknown moves
    /// a device's overall state (typically to <see cref="OverallState.Unknown"/>) the same way staleness does
    /// elsewhere in this store, and the aggregates/fan-out follow it.</summary>
    public void SetServerUnavailable(int partition, Guid deviceId, bool unavailable, DateTimeOffset now)
    {
        var store = _partitions[partition];
        if (store.TryGet(deviceId, out var current) && current.ServerUnavailable != unavailable)
        {
            var updated = current with { ServerUnavailable = unavailable };
            var summary = Recompute(store, deviceId, updated, current.Properties) ?? current.Summary;
            store.Set(deviceId, updated with { Summary = summary, UpdatedAt = now });
            if (summary.State != current.Summary.State)
            {
                var meta = store.GetMeta(deviceId);
                if (meta is not null)
                {
                    MoveAggregates(store, meta.Scopes, current.Summary.State, summary.State);
                }
            }

            // The effective quality of every property follows the server (spec STA §4), so all of them changed for a reader:
            // a client that received them as stale during the outage gets their stored quality back.
            EmitChange(deviceId, [.. current.Properties.Keys], true, summary.State != current.Summary.State ? summary.State : null, now);
        }
    }

    /// <summary>
    /// Runs the aggregate consistency check across every partition (spec STA §6.4). Only while no partition worker
    /// runs (recovery); at runtime use <see cref="RunAggregateConsistencyCheckAsync"/>.
    /// </summary>
    /// <returns><see langword="true"/> when a drift was found and corrected.</returns>
    public bool RunAggregateConsistencyCheck(ILogger logger)
    {
        var check = new ConsistencyCheck();
        for (var p = 0; p < _partitions.Length; p++)
        {
            CheckPartition(p, check);
        }

        return Complete(check, logger);
    }

    /// <summary>
    /// The same check while the workers run (spec STA §6.4): each partition is verified on its own worker, one at a
    /// time, so its entities do not change under the check and no worker waits for another.
    /// </summary>
    /// <returns><see langword="true"/> when a drift was found and corrected.</returns>
    public async Task<bool> RunAggregateConsistencyCheckAsync(IPartitionWork work, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        var check = new ConsistencyCheck();
        for (var p = 0; p < _partitions.Length; p++)
        {
            var partition = p;
            try
            {
                await work.RunAsync(partition, () => CheckPartition(partition, check), ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A partition that cannot run it (pipeline stopping, partition not owned) is left to the next interval.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                StateLog.AggregateCheckSkipped(logger, partition, ex);
            }
        }

        return Complete(check, logger);
    }

    // On the partition's worker: recompute its contribution from its entities and compare with what it has counted.
    private void CheckPartition(int partition, ConsistencyCheck check)
    {
        var store = _partitions[partition];
        var expected = new Dictionary<AggregateScope, int[]>();
        foreach (var state in store.Snapshot())
        {
            if (store.GetMeta(state.EntityId) is not { } meta)
            {
                continue;
            }

            foreach (var scope in meta.Scopes)
            {
                if (!expected.TryGetValue(scope, out var counts))
                {
                    expected[scope] = counts = new int[_overallStateCount];
                }

                counts[(int)state.Summary.State]++;
            }
        }

        check.Drifted |= store.Aggregates.Reconcile(expected);
        store.Aggregates.AddTo(check.Total);
        check.Versions[partition] = store.Aggregates.Version;
    }

    // The shared counters must be the sum of the partitions'. That can only be judged if no partition changed them
    // since it was visited: otherwise the difference may be that change, and nothing is corrected.
    private bool Complete(ConsistencyCheck check, ILogger logger)
    {
        if (!check.Versions.Contains(-1))
        {
            var difference = _aggregates.DifferenceTo(check.Total);
            if (difference.Count > 0 && check.Versions.Select((v, p) => _partitions[p].Aggregates.Version == v).All(same => same))
            {
                _aggregates.Add(difference);
                check.Drifted = true;
            }
        }

        if (check.Drifted)
        {
            StateLog.AggregateDriftCorrected(logger, "recomputed from scratch");
        }

        return check.Drifted;
    }

    /// <summary>Gets the store of a partition (snapshotter and recovery).</summary>
    public PartitionStateStore PartitionStore(int partition) => _partitions[partition];

    /// <summary>
    /// Collects the dirty set of a partition (spec STA §8.1): the persisted form of every entity changed since the
    /// previous call, the ids removed since then, and the partition sequence they reflect. Must run on the partition
    /// worker (or while no worker runs).
    /// </summary>
    public PartitionSnapshot CollectSnapshot(int partition)
    {
        var store = _partitions[partition];
        var (changed, deleted) = store.TakeDirty();
        var upserts = new List<StateItem>(changed.Count);
        foreach (var id in changed)
        {
            if (store.TryGet(id, out var state))
            {
                var payload = StateSerializer.Serialize(state, path => store.TryPeekPreStaleQuality(id, path, out var q) ? q : null);
                upserts.Add(new StateItem(StateSerializer.Kind, id, partition, payload, state.Sequence));
            }
        }

        return new PartitionSnapshot(partition, store.Sequence, upserts, [.. deleted], changed, deleted);
    }

    /// <summary>
    /// Restores one registered entity at recovery (spec STA §8.2 step 1): from its persisted form when there is one
    /// (properties adapted when the type changed meanwhile), as a new entity otherwise. The summary is recomputed;
    /// <see cref="DeviceState.ServerUnavailable"/> is recomputed after the replay (<see cref="RecomputeServerUnavailable"/>).
    /// Runs while no partition worker runs.
    /// </summary>
    public void RestoreEntity(EntityInfo info, PersistedEntity? persisted, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (HasEntity(info.Id))
        {
            RemoveEntity(info.Id, now);
        }

        if (persisted is null || persisted.Kind != info.Kind)
        {
            InitializeEntity(info, now);
            return;
        }

        var store = PartitionOf(info.Id);
        var flags = new DeviceFlags(!info.Enabled, info.Maintenance);
        var properties = persisted.Properties;
        StateSummary summary = _unknownSummary;
        if (_typeCatalog.Get(info.Type).TryGetValue(out var type, out _))
        {
            // Always rebuilt in the type's order: the same order as an uninterrupted run (and adapted when the type changed).
            properties = RebuildProperties(type, properties);

            summary = _evaluator.Evaluate(type, new PropertyMapView(properties), flags, info.Attributes, null);
            foreach (var (path, property) in properties)
            {
                if (property.LastSeen is { } lastSeen && type.Properties.TryGetValue(path, out var definition) && definition.StaleAfter is { } staleAfter)
                {
                    store.StaleTracker.Schedule(info.Id, path, lastSeen + staleAfter);
                }
            }
        }

        var state = new DeviceState(info.Id, info.Kind, info.Type, properties, persisted.Health, summary, false, persisted.LastEvents, persisted.Sequence, persisted.UpdatedAt);
        store.Set(info.Id, state);
        var scopes = MembershipScopes.Compute(_registry, info);
        SetMembership(store, info.Id, new EntityMeta(scopes, flags, info.Attributes), null, null, scopes, summary.State);
    }

    /// <summary>Whether a partition holds a server.</summary>
    public bool HasServers(int partition) => _partitions[partition].Snapshot().Any(s => s.Kind == EntityKind.Server);

    /// <summary>
    /// Replaces the state of an entity by the stored one on a running node (spec STA §8.3) and tells the change feed what is
    /// different: views that are open here follow it. Nothing when the stored state is the older one: the replay goes past what
    /// they show, and tells them. Runs while the partition's worker does not run.
    /// </summary>
    public void ReloadEntity(EntityInfo info, PersistedEntity? persisted, DateTimeOffset now, long checkpoint)
    {
        ArgumentNullException.ThrowIfNull(info);
        var store = PartitionOf(info.Id);
        store.TryGet(info.Id, out var before);
        RestoreEntity(info, persisted, now);
        if (checkpoint <= store.Sequence || before is null || !store.TryGet(info.Id, out var after))
        {
            return;
        }

        var properties = after.Properties
            .Where(p => !before.Properties.TryGetValue(p.Key, out var old) || old.Sequence != p.Value.Sequence || old.Quality != p.Value.Quality)
            .Select(p => p.Key).ToList();
        var health = (after.Health.Connectivity, after.Health.Since, after.Health.LastContact) != (before.Health.Connectivity, before.Health.Since, before.Health.LastContact);
        var overall = after.Summary.State != before.Summary.State;
        if (properties.Count > 0 || health || overall)
        {
            EmitChange(info.Id, properties, health, overall ? after.Summary.State : null, now, checkpoint);
        }
    }

    /// <summary>
    /// Recomputes <see cref="DeviceState.ServerUnavailable"/> of every device of a partition from the health of its
    /// server chain (spec STA §8.2 step 3), after the replay of every partition. A server is unavailable when it is
    /// offline, or unknown after it was heard from (the classification the runtime cascade reaches, STA §6.1).
    /// Runs on the partition's worker, or before it starts.
    /// </summary>
    public void RecomputeServerUnavailable(int partition, DateTimeOffset now)
    {
        var store = _partitions[partition];
        foreach (var state in store.Snapshot().ToList())
        {
            if (state.Kind != EntityKind.Device || !_registry.GetDevice(DeviceId.From(state.EntityId)).TryGetValue(out var device, out _))
            {
                continue;
            }

            // With the summary, the aggregates and the change: a view that is open during a failover follows it.
            SetServerUnavailable(partition, state.EntityId, IsServerChainUnavailable(device.ServerId), now);
        }
    }

    /// <inheritdoc />
    public IEnumerable<DeviceState> OfPartition(int partition) => _partitions[partition].Snapshot();

    /// <inheritdoc />
    public void ProvideLastValues(int partition, ILastValueSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var store = _partitions[partition];
        foreach (var state in store.Snapshot())
        {
            foreach (var (path, property) in state.Properties)
            {
                if (property.Value is { } value && property.Sequence > 0)
                {
                    var quality = property.Quality == Quality.Stale && store.TryPeekPreStaleQuality(state.EntityId, path, out var stored) ? stored : property.Quality;
                    sink.SetProperty(state.EntityId, path, value, quality, property.ClearedUpTo);
                }
            }

            if (state.Health.LastContact is not null)
            {
                sink.SetHealth(state.EntityId, new HealthRecordBody(state.Health.Connectivity, state.Health.Faults, state.Health.Reason));
            }
        }
    }

    private bool IsServerChainUnavailable(ServerId server)
    {
        var visited = new HashSet<ServerId>();
        ServerId? current = server;
        while (current is { } id && visited.Add(id))
        {
            if (PartitionOf(id.Value).TryGet(id.Value, out var serverState)
                && (serverState.Health.Connectivity == Connectivity.Offline
                    || (serverState.Health.Connectivity == Connectivity.Unknown && serverState.Health.LastContact is not null)))
            {
                return true;
            }

            current = _registry.GetServer(id).TryGetValue(out var registered, out _) ? registered.ParentId : null;
        }

        return false;
    }

    private (ServerId Server, bool Unavailable)? ApplyRecord(PartitionStateStore store, LogRecord record, DateTimeOffset now, bool isRecovering)
    {
        var envelope = record.Envelope;
        var target = envelope.Dev?.Value ?? envelope.Srv!.Value.Value;
        if (!store.TryGet(target, out var current))
        {
            // The connection of a new device can report before the notice of the device reaches this partition (spec STA §6.3).
            // Dropped, the value would never come: the pipeline has it as the last one and takes its repetitions as unchanged.
            var info = envelope.Dev is { } device
                ? _registry.GetDevice(device).TryGetValue(out var d, out _) ? EntityInfo.Of(d) : null
                : _registry.GetServer(envelope.Srv!.Value).TryGetValue(out var s, out _) ? EntityInfo.Of(s) : null;
            if (info is null)
            {
                return null;
            }

            InitializeEntity(info, now);
            store.TryGet(target, out current);
        }

        var properties = current!.Properties;
        var lastEvents = current.LastEvents;
        var health = current.Health;
        PropertyPath? changedProperty = null;
        var healthChanged = false;
        (ServerId Server, bool Unavailable)? transition = null;

        switch (envelope.Kind)
        {
            case RecordKinds.Property:
                {
                    var body = record.BodyAs<PropertyRecordBody>(_recordTypes);
                    var path = PropertyPath.FromTrusted(body.Path);
                    var property = new PropertyState(path, body.Value, body.Quality, envelope.Src, envelope.Ts, envelope.Ts, record.Sequence, envelope.Corr.Command)
                    {
                        ClearedUpTo = properties.TryGetValue(path, out var before) ? before.ClearedUpTo : null,
                    };
                    properties = Clone(properties, path, property);
                    store.TryTakePreStaleQuality(target, path, out _);
                    RescheduleStale(store, target, current.Type, path, envelope.Ts);
                    changedProperty = path;
                    break;
                }

            case RecordKinds.PropertyCleared:
                {
                    var body = record.BodyAs<PropertyClearedBody>(_recordTypes);
                    var path = PropertyPath.FromTrusted(body.Path);
                    if (!properties.TryGetValue(path, out var property) || property.Value is null)
                    {
                        return null; // The type has it no more.
                    }

                    // Never back: the limit may clear more of a value after an erase, up to an earlier time.
                    var upTo = property.ClearedUpTo is { } before && before > body.UpTo ? before : body.UpTo;
                    properties = Clone(properties, path, property with { Value = body.Value, Sequence = record.Sequence, ClearedUpTo = upTo });
                    changedProperty = path;
                    break;
                }

            case RecordKinds.Event:
                {
                    var body = record.BodyAs<EventRecordBody>(_recordTypes);
                    var path = EventPath.FromTrusted(body.Path);
                    var dict = new Dictionary<EventPath, LastEvent>(lastEvents) { [path] = new LastEvent(path, envelope.Ts, body.Severity, record.Sequence) };
                    lastEvents = dict;
                    break;
                }

            case RecordKinds.Health:
                {
                    var body = record.BodyAs<HealthRecordBody>(_recordTypes);
                    var since = body.Connectivity != current.Health.Connectivity ? envelope.Ts : current.Health.Since;
                    health = new HealthState(body.Connectivity, body.Faults, body.Reason, envelope.Ts, since);
                    healthChanged = true;
                    if (envelope.Srv is not null && envelope.Dev is null && !isRecovering)
                    {
                        // Every server health record recomputes ServerUnavailable for its devices (spec STA §6.1), not
                        // only when connectivity crosses the online/unavailable boundary: SetServerUnavailable is itself
                        // idempotent, so a cascade that finds nothing to change is cheap, and a server that goes
                        // Unknown -> Offline (or stays Unknown) still needs its devices recomputed.
                        transition = (ServerId.From(target), IsUnavailable(body.Connectivity));
                    }

                    break;
                }

            default:
                return null;
        }

        var summary = Recompute(store, target, current, properties) ?? current.Summary;

        // A clearing is no change of the device: the lists show this time as "last changed".
        var updated = envelope.Kind == RecordKinds.PropertyCleared ? current.UpdatedAt : now;
        store.Set(target, current with { Properties = properties, LastEvents = lastEvents, Health = health, Summary = summary, Sequence = record.Sequence, UpdatedAt = updated });

        if (summary.State != current.Summary.State)
        {
            var meta = store.GetMeta(target);
            if (meta is not null)
            {
                MoveAggregates(store, meta.Scopes, current.Summary.State, summary.State);
            }
        }

        var changedProperties = changedProperty is { } cp ? (IReadOnlyList<PropertyPath>)[cp] : [];
        EmitChange(target, changedProperties, healthChanged, summary.State != current.Summary.State ? summary.State : null, now, record.Sequence);
        return transition;
    }

    private StateSummary? Recompute(PartitionStateStore store, Guid id, DeviceState current, IReadOnlyDictionary<PropertyPath, PropertyState> properties)
    {
        var meta = store.GetMeta(id);
        if (meta is null || !_typeCatalog.Get(current.Type).TryGetValue(out var typeDef, out _))
        {
            return null;
        }

        // Effective quality (spec STA §4): while the hosting server is unavailable, the evaluator sees every
        // property as Stale, same as a reader does (DeviceStateJson), rather than its stored quality.
        IDeviceStateView view = current.ServerUnavailable ? new EffectiveQualityView(properties) : new PropertyMapView(properties);
        return _evaluator.Evaluate(typeDef, view, meta.Flags, meta.Attributes, current.Summary);
    }

    private void RescheduleStale(PartitionStateStore store, Guid id, TypeRef type, PropertyPath path, DateTimeOffset lastSeen)
    {
        if (!store.Followed
            && _typeCatalog.Get(type).TryGetValue(out var definition, out _)
            && definition.Properties.TryGetValue(path, out var property)
            && property.StaleAfter is { } staleAfter)
        {
            store.StaleTracker.Schedule(id, path, lastSeen + staleAfter);
        }
    }

    /// <summary>Another node owns the partition from now on: only its owner sees unchanged values come in, so only it can tell what is stale.</summary>
    /// <param name="partition">The partition.</param>
    public void SetFollowed(int partition)
    {
        var store = _partitions[partition];
        store.Followed = true;
        store.StaleTracker.Clear();
    }

    /// <summary>This node owns the partition again: what it holds can become stale here.</summary>
    /// <param name="partition">The partition.</param>
    public void SetOwned(int partition)
    {
        var store = _partitions[partition];
        if (!store.Followed)
        {
            return;
        }

        store.Followed = false;
        foreach (var state in store.Snapshot())
        {
            foreach (var (path, property) in state.Properties)
            {
                if (property.LastSeen is { } lastSeen)
                {
                    RescheduleStale(store, state.EntityId, state.Type, path, lastSeen);
                }
            }
        }
    }

    /// <summary>
    /// Starts the change feed's epoch above the event log sequence the state restarts from (spec STA §6.5, §8.2 step 1),
    /// before anything is restored or replayed.
    /// </summary>
    /// <param name="logSequence">The highest checkpoint of the state's partitions.</param>
    public void StartChangeEpoch(long logSequence) => _ring.StartAbove(logSequence);

    // `floor`: the event log sequence of the record that produced the change (0 for changes no record produced, such as
    // a restore, a registry change or a stale timer); the change-feed sequence is never below it (STA §6.5).
    private void EmitChange(Guid entityId, IReadOnlyList<PropertyPath> changedProperties, bool healthChanged, OverallState? newOverallState, DateTimeOffset at, long floor = 0) =>
        _fanout.Append(entityId, changedProperties, healthChanged, newOverallState, at, floor);

    // A change of who belongs to which scope is framed by two counters, so that a reader can tell that none was under way.
    private void SetMembership(PartitionStateStore store, Guid id, EntityMeta meta, IReadOnlyList<AggregateScope>? oldScopes, OverallState? oldState, IReadOnlyList<AggregateScope> newScopes, OverallState newState)
    {
        Interlocked.Increment(ref _membershipStarted);
        store.SetMeta(id, meta);
        AdjustAggregates(store, oldScopes, oldState, newScopes, newState);
        Interlocked.Increment(ref _membershipFinished);
    }

    /// <inheritdoc />
    public long MembershipStamp
    {
        get
        {
            // Finished first: the two are equal only when no change was under way between the reads.
            var finished = Interlocked.Read(ref _membershipFinished);
            return Interlocked.Read(ref _membershipStarted) == finished ? finished : -1;
        }
    }

    /// <inheritdoc />
    public bool TryGetScopes(Guid id, out IReadOnlyList<AggregateScope> scopes)
    {
        var meta = PartitionOf(id).GetMeta(id);
        scopes = meta?.Scopes ?? [];
        return meta is not null;
    }

    /// <inheritdoc />
    public bool TryGetState(Guid id, out OverallState state)
    {
        var found = PartitionOf(id).TryGet(id, out var current);
        state = found ? current.Summary.State : default;
        return found;
    }

    private static void AdjustAggregates(PartitionStateStore store, IReadOnlyList<AggregateScope>? oldScopes, OverallState? oldState, IReadOnlyList<AggregateScope>? newScopes, OverallState? newState)
    {
        if (oldScopes is not null && oldState is { } os)
        {
            foreach (var scope in oldScopes)
            {
                store.Aggregates.Add(scope, os, -1);
            }
        }

        if (newScopes is not null && newState is { } ns)
        {
            foreach (var scope in newScopes)
            {
                store.Aggregates.Add(scope, ns, 1);
            }
        }
    }

    // A state change within the same scopes (the frequent case).
    private static void MoveAggregates(PartitionStateStore store, IReadOnlyList<AggregateScope> scopes, OverallState from, OverallState to)
    {
        foreach (var scope in scopes)
        {
            store.Aggregates.Move(scope, from, to);
        }
    }

    private PartitionStateStore PartitionOf(Guid id) => _partitions[Partitioning.Of(id)];

    /// <summary>
    /// The devices that the registry filters and the rights of a query allow, in the order of their ids (spec STA §6.6). When few states meet the condition,
    /// the registry is asked about those only and not about the whole site; it always is the one that decides which of them the caller may see.
    /// </summary>
    private List<Guid> DevicesOf(StateQuery query, Guid after)
    {
        var devices = query.Devices;
        if (devices.Ids is not { Count: > 0 } && (query.States is not null || query.Where is not null) && FewMatching(query, after) is { } few)
        {
            // No ids at all would mean every device.
            if (few.Count == 0)
            {
                return [];
            }

            devices = devices with { Ids = few };
        }

        var ids = new List<Guid>();
        var cursor = (string?)null;
        do
        {
            var devicePage = _registry.QueryDevices(devices, new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var device in devicePage.Items)
            {
                ids.Add(device.Id.Value);
            }

            cursor = devicePage.NextCursor;
        }
        while (cursor is not null);

        ids.Sort();
        return ids;
    }

    /// <summary>The entities after an id whose state meets the condition; <see langword="null"/> when they are more than one page of the registry.</summary>
    private List<DeviceId>? FewMatching(StateQuery query, Guid after)
    {
        var found = new List<DeviceId>();
        foreach (var partition in _partitions)
        {
            foreach (var (id, state) in partition.Entities)
            {
                if (!Matches(state, query) || id.CompareTo(after) <= 0)
                {
                    continue;
                }

                if (found.Count == PageRequest.MaxLimit)
                {
                    return null;
                }

                found.Add(DeviceId.From(id));
            }
        }

        return found;
    }

    private static bool Matches(DeviceState state, StateQuery query) =>
        (query.States is not { } states || states.Contains(state.Summary.State)) && (query.Where is not { } where || MatchesCondition(state, where));

    private static bool MatchesCondition(DeviceState state, PropertyCondition where) =>
        state.Properties.TryGetValue(where.Path, out var property) && property.Value is { } value && value.Equals(where.EqualsValue) && where.Readable?.Invoke(state) != false;

    private static bool ScopesEqual(IReadOnlyList<AggregateScope> a, IReadOnlyList<AggregateScope> b) =>
        a.Count == b.Count && a.ToHashSet().SetEquals(b);

    private static Dictionary<TKey, TValue> Clone<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> source, TKey key, TValue value)
        where TKey : notnull
    {
        var dict = new Dictionary<TKey, TValue>(source) { [key] = value };
        return dict;
    }

    private static PropertyState SeedProperty(PropertyPath path, PropertyDefinition definition) =>
        definition.Default is { } value
            ? new PropertyState(path, value, Quality.Uncertain, null, null, null, 0, null)
            : new PropertyState(path, null, Quality.Bad, null, null, null, 0, null);

    private static Dictionary<PropertyPath, PropertyState> RebuildProperties(DeviceTypeDefinition type, IReadOnlyDictionary<PropertyPath, PropertyState> old)
    {
        var result = new Dictionary<PropertyPath, PropertyState>(type.Properties.Count);
        foreach (var (path, definition) in type.Properties)
        {
            result[path] = old.TryGetValue(path, out var existing) ? existing : SeedProperty(path, definition);
        }

        return result;
    }

    private static bool IsUnavailable(Connectivity connectivity) => connectivity is Connectivity.Offline or Connectivity.Unknown;

    private sealed class ConsistencyCheck
    {
        public Dictionary<AggregateScope, int[]> Total { get; } = [];

        // The version of each partition when it was visited; -1 while it was not.
        public long[] Versions { get; } = [.. Enumerable.Repeat(-1L, Partitioning.PartitionCount)];

        public bool Drifted { get; set; }
    }
}
