using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Registry.Internal;

internal sealed class RegistryWriter : IRegistryWriter, IRegistryTransactionalWriter, IDisposable
{
    /// <summary>Maximum number of changes per batch (REG §6); the record byte size is checked against <see cref="IRegistryRecordLimit"/>.</summary>
    internal const int MaxBatchChanges = RegistryChangeBatch.MaxChanges;

    /// <summary>How long a write waits for the write of another node.</summary>
    internal static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

    private static readonly string _lockWaitSetting = $"{(int)LockWait.TotalMilliseconds}ms";

    /// <summary>The origin of what the registry's own endpoints write.</summary>
    internal const string ApiOrigin = "api";

    /// <summary>
    /// The origins that create servers and devices: an inventory, an import by hand, a publish and the batch of the API. Whoever else begins to create
    /// them has to be added here and in REG §6 step 1a, or a device can be written for a connection that is gone.
    /// What a script creates is always asked about (step 1b).
    /// </summary>
    private static readonly string[] _creators = ["integration:", InventoryReconciler.ImportOrigin, "publish:", ApiOrigin];
    private static readonly ChangeContext _otherNode = new(null, "node");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IDbContextFactory<RegistryDbContext> _dbFactory;
    private readonly ITypeCatalog _typeCatalog;
    private readonly IValueValidator _values;
    private readonly RegistryOutbox _outbox;
    private readonly TimeProvider _clock;
    private readonly ILogger<RegistryWriter> _logger;
    private readonly Action<RegistrySnapshot> _snapshotUpdater;
    private readonly Func<RegistrySnapshot> _snapshotProvider;
    private readonly DeviceEnrichmentCache? _enrichmentCache;
    private readonly RegistryChangeFeed? _feed;
    private readonly IRegistryRecordLimit? _recordLimit;
    private readonly RegistrySnapshotStore? _store;
    private readonly IReadOnlyList<IRegistryConnectionCheck> _connections;

    public RegistryWriter(
        IDbContextFactory<RegistryDbContext> dbFactory,
        ITypeCatalog typeCatalog,
        IValueValidator values,
        RegistryOutbox outbox,
        TimeProvider clock,
        ILogger<RegistryWriter> logger,
        Action<RegistrySnapshot> snapshotUpdater,
        Func<RegistrySnapshot> snapshotProvider,
        DeviceEnrichmentCache? enrichmentCache = null,
        RegistryChangeFeed? feed = null,
        IRegistryRecordLimit? recordLimit = null,
        RegistrySnapshotStore? store = null,
        IEnumerable<IRegistryConnectionCheck>? connections = null)
    {
        _dbFactory = dbFactory;
        _typeCatalog = typeCatalog;
        _values = values;
        _outbox = outbox;
        _clock = clock;
        _logger = logger;
        _snapshotUpdater = snapshotUpdater;
        _snapshotProvider = snapshotProvider;
        _enrichmentCache = enrichmentCache;
        _feed = feed;
        _recordLimit = recordLimit;
        _store = store;
        _connections = [.. connections ?? []];
    }

    /// <summary>The revision in force on this node.</summary>
    public long Revision => _snapshotProvider().Revision;

    public void Dispose()
    {
        _gate.Dispose();
    }

    public event EventHandler<RegistryChangedEventArgs>? Changed
    {
        add { if (_feed != null) _feed.Changed += value; }
        remove { if (_feed != null) _feed.Changed -= value; }
    }

    /// <summary>The entities named by the batch itself (not cascaded side effects), spec REG §6.</summary>
    private static List<EntityChange> DescribeChanges(RegistryChangeBatch batch, RegistrySnapshot before)
    {
        static ChangeKind Upsert(bool existed) => existed ? ChangeKind.Updated : ChangeKind.Created;

        var changes = new List<EntityChange>(batch.Changes.Count);
        foreach (var change in batch.Changes)
        {
            changes.Add(change switch
            {
                RegistryChange.UpdateSite c => new EntityChange("site", c.Site.Id.Value, ChangeKind.Updated),
                RegistryChange.UpsertLocation c => new EntityChange("location", c.Location.Id.Value, Upsert(before.Locations.ContainsKey(c.Location.Id))),
                RegistryChange.DeleteLocation c => new EntityChange("location", c.Id.Value, ChangeKind.Deleted),
                RegistryChange.UpsertTagFamily c => new EntityChange("tagFamily", c.Family.Id.Value, Upsert(before.TagFamilies.ContainsKey(c.Family.Id))),
                RegistryChange.DeleteTagFamily c => new EntityChange("tagFamily", c.Id.Value, ChangeKind.Deleted),
                RegistryChange.UpsertTag c => new EntityChange("tag", c.Tag.Id.Value, Upsert(before.Tags.ContainsKey(c.Tag.Id))),
                RegistryChange.DeleteTag c => new EntityChange("tag", c.Id.Value, ChangeKind.Deleted),
                RegistryChange.UpsertServer c => new EntityChange("server", c.Server.Id.Value, Upsert(before.Servers.ContainsKey(c.Server.Id))),
                RegistryChange.DeleteServer c => new EntityChange("server", c.Id.Value, ChangeKind.Deleted),
                RegistryChange.UpsertDevice c => new EntityChange("device", c.Device.Id.Value, Upsert(before.Devices.ContainsKey(c.Device.Id))),
                RegistryChange.PatchDevice c => new EntityChange("device", c.Id.Value, ChangeKind.Updated),
                RegistryChange.DeleteDevice c => new EntityChange("device", c.Id.Value, ChangeKind.Deleted),
                RegistryChange.UpsertLink c => new EntityChange("link", c.Link.From.Value, Upsert(before.LinksById.ContainsKey(c.Link.Id))),
                RegistryChange.DeleteLink c => new EntityChange("link", (before.LinksById.GetValueOrDefault(c.Id)?.From ?? default).Value, ChangeKind.Deleted),
                RegistryChange.UpsertCustomField c => new EntityChange("customField", c.Definition.Id.Value, Upsert(before.CustomFields.ContainsKey(c.Definition.Id))),
                RegistryChange.DeleteCustomField c => new EntityChange("customField", c.Id.Value, ChangeKind.Deleted),
                _ => throw new InvalidOperationException($"Unknown registry change {change.GetType().Name}."),
            });
        }

        return changes;
    }

    public async Task<Result> ApplyAsync(RegistryChangeBatch batch, ChangeContext context, CancellationToken ct = default)
    {
        if (batch.Changes.Count > MaxBatchChanges)
        {
            return RegistryErrors.BatchTooLarge(MaxBatchChanges);
        }

        var committed = false;
        await _gate.WaitAsync(ct);
        try
        {
            // A write before the start-up load loads the snapshot, on its own connection: before this write's transaction holds one.
            await EnsureLoadedAsync(ct);

            // 4. Persist to database in a single transaction
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var staged = await StageAndPersistAsync(db, batch, context, ct);
            if (!staged.TryGetValue(out var done, out var error))
            {
                return error;
            }

            await tx.CommitAsync(ct);
            committed = true;
            Publish(done, batch, context);
            return Result.Success();
        }
        catch (Exception ex) when (!committed && WriteCollision.Is(ex))
        {
            // Nothing is written, and nothing is in memory: that comes after the commit.
            return RegistryErrors.WriteBusy();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stages and persists a batch in a transaction of the configuration database owned by the caller (CFG §7.1, publish):
    /// nothing is visible in memory until <see cref="IPreparedRegistryBatch.Complete"/> after the commit. Other writes wait
    /// until the batch is completed or aborted.
    /// </summary>
    public async Task<Result<IPreparedRegistryBatch>> PrepareAsync(RegistryChangeBatch batch, ChangeContext context, DbConnection connection, DbTransaction transaction,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (batch.Changes.Count > MaxBatchChanges)
        {
            return RegistryErrors.BatchTooLarge(MaxBatchChanges);
        }

        await _gate.WaitAsync(ct);
        try
        {
            await EnsureLoadedAsync(ct); // before the caller's transaction is used (see ApplyAsync)
            Result<Staged> staged;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                db.Database.SetDbConnection(connection, contextOwnsConnection: false);
                await db.Database.UseTransactionAsync(transaction, ct);
                staged = await StageAndPersistAsync(db, batch, context, ct);
            }

            if (!staged.TryGetValue(out var done, out var error))
            {
                _gate.Release();
                return error;
            }

            return new PreparedBatch(this, done, batch, context);
        }
        catch (Exception ex) when (WriteCollision.Is(ex))
        {
            _gate.Release();
            return RegistryErrors.WriteBusy();
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    public async Task<Result<ConnectionContents>> CountOfConnectionAsync(ConnectionId id, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        // Without the gate of this node: the publish that asks may hold it with a batch prepared in the same transaction.
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct);
        if (!(await LockRevisionAsync(db, ct)).TryGetValue(out _, out var busy))
        {
            return busy;
        }

        var servers = db.Servers.AsNoTracking().Where(s => s.ConnectionId == id.Value).Select(s => s.Id);
        return new ConnectionContents(await servers.CountAsync(ct), await db.Devices.AsNoTracking().CountAsync(d => servers.Contains(d.ServerId), ct));
    }

    public async Task<Result> DeleteDiscoveredAsync(ConnectionId id, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct);

        // By native id, as DiscoveredDevices.TakeAsync does.
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                WITH locked AS (SELECT native_id FROM wp_registry.discovered_items WHERE connection_id = {id.Value} ORDER BY native_id FOR UPDATE)
                DELETE FROM wp_registry.discovered_items d USING locked WHERE d.connection_id = {id.Value} AND d.native_id = locked.native_id
                """, ct);
        }
        catch (Exception ex) when (WriteCollision.Is(ex))
        {
            return RegistryErrors.WriteBusy();
        }

        return Result.Success();
    }

    /// <summary>
    /// Brings this node to the revision of the database (REG §7.1): what other nodes wrote is read, put in force and told to the listeners. Costs one
    /// small query when nothing changed. Does nothing before the start-up load.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task CatchUpAsync(CancellationToken ct)
    {
        if (_store is { IsLoaded: false })
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (await db.Revision.AsNoTracking().Select(r => r.Value).FirstOrDefaultAsync(ct) == _snapshotProvider().Revision)
        {
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            // One database snapshot for all the queries: a commit meanwhile is read next time.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var revision = await db.Revision.AsNoTracking().Select(r => r.Value).FirstOrDefaultAsync(ct);
            var current = _snapshotProvider();
            if (revision != current.Revision)
            {
                await ReadOthersAsync(db, current, revision, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Under the gate: reads what the other nodes wrote, puts it in force and tells the listeners.</summary>
    private async Task<RegistrySnapshot> ReadOthersAsync(RegistryDbContext db, RegistrySnapshot before, long revision, CancellationToken ct)
    {
        var started = _clock.GetTimestamp();
        var (after, everything) = await RegistrySnapshotLoader.CatchUpAsync(db, before, revision, _logger, ct);
        var changes = RegistryDifference.Changes(before, after);

        // Before anyone is told of them: a device may be of a type that another node's package brought (IRT §4.6).
        await LoadTypesAsync(TypesOf(changes), ct);
        _snapshotUpdater(after);
        InvalidateEnrichment(changes);
        var duration = _clock.GetElapsedTime(started);
        RegistryLog.CaughtUp(_logger, before.Revision, revision, changes.Count, everything, duration.TotalMilliseconds);
        if (changes.Count > 0)
        {
            _feed?.Raise(this, new RegistryChangedEventArgs(new RegistryChangeBatch(changes), _otherNode));
        }

        return after;
    }

    private static IEnumerable<TypeRef> TypesOf(IReadOnlyList<RegistryChange> changes) => changes.Select(c => c switch
    {
        RegistryChange.UpsertDevice device => (TypeRef?)device.Device.Type,
        RegistryChange.UpsertServer server => server.Server.Type,
        _ => null,
    }).OfType<TypeRef>();

    private async Task LoadTypesAsync(IEnumerable<TypeRef> types, CancellationToken ct)
    {
        if (types.Distinct().Any(t => !_typeCatalog.Get(t).IsSuccess))
        {
            await _typeCatalog.LoadStoredAsync(ct);
        }
    }

    private void InvalidateEnrichment(IReadOnlyList<RegistryChange> changes)
    {
        if (changes.Any(c => c is not (RegistryChange.UpsertDevice or RegistryChange.DeleteDevice or RegistryChange.UpsertLink or RegistryChange.DeleteLink)))
        {
            _enrichmentCache?.Clear();
            return;
        }

        foreach (var change in changes)
        {
            if (change is RegistryChange.UpsertDevice upsert)
            {
                _enrichmentCache?.Remove(upsert.Device.Id);
            }
            else if (change is RegistryChange.DeleteDevice delete)
            {
                _enrichmentCache?.Remove(delete.Id);
            }
        }
    }

    private Task EnsureLoadedAsync(CancellationToken ct) => _store?.LoadAsync(ct) ?? Task.CompletedTask;

    /// <summary>Not for an inventory or an import from it: they look for what is refused by trying, and tell it once themselves (REG §8).</summary>
    private void LogRefusal(ChangeContext context, string rule, string detail)
    {
        if (!context.Origin.StartsWith(InventoryReconciler.ImportOrigin, StringComparison.Ordinal)
            && (context.Actor is not null || !context.Origin.StartsWith("integration:", StringComparison.Ordinal)))
        {
            RegistryLog.InvariantViolation(_logger, rule, detail);
        }
    }

    /// <summary>Steps 1–4 without the commit: stage, check the invariants, persist with the revision and the outbox record.</summary>
    private async Task<Result<Staged>> StageAndPersistAsync(RegistryDbContext db, RegistryChangeBatch batch, ChangeContext context, CancellationToken ct)
    {
        var startTimestamp = _clock.GetTimestamp();

        // Before the lock is taken: a change may name a type this node has not seen yet.
        await LoadTypesAsync(TypesOf(batch.Changes), ct);

        // Before anything is checked: nobody else writes until this transaction ends, and this node knows what they wrote before (REG §6 step 0).
        var locked = await LockRevisionAsync(db, ct);
        if (!locked.TryGetValue(out var revisionRow, out var busy))
        {
            return busy;
        }

        var currentSnapshot = _snapshotProvider();
        if (revisionRow.Value != currentSnapshot.Revision)
        {
            // Committed by others: in force whatever becomes of this batch.
            currentSnapshot = await ReadOthersAsync(db, currentSnapshot, revisionRow.Value, ct);
        }

        if (ScriptServerRules.Refuse(batch, context, currentSnapshot) is { } foreign)
        {
            return RegistryErrors.ConnectionNotFound(foreign);
        }

        if (await FindMissingConnectionAsync(db, batch, context, currentSnapshot, ct) is { } missing)
        {
            return RegistryErrors.ConnectionNotFound(missing);
        }

        // 1. Stage in-memory copy of current snapshot to apply mutations
        var site = currentSnapshot.Site;
        var locations = new Dictionary<LocationId, Location>(currentSnapshot.Locations);
        var tagFamilies = new Dictionary<TagFamilyId, TagFamily>(currentSnapshot.TagFamilies);
        var tags = new Dictionary<TagId, Tag>(currentSnapshot.Tags);
        var servers = new Dictionary<ServerId, Server>(currentSnapshot.Servers);
        var devices = new Dictionary<DeviceId, Device>(currentSnapshot.Devices);
        var links = new List<DeviceLink>(currentSnapshot.Links);
        var customFields = new Dictionary<CustomFieldId, CustomFieldDefinition>(currentSnapshot.CustomFields);

        var touchedServers = new Dictionary<ServerId, Server>();
        var touchedDevices = new Dictionary<DeviceId, Device>();
        var touchedLocations = new HashSet<LocationId>();

        // 2. Validate optimistic concurrency and apply to staged dictionaries
        var fieldErrors = new List<FieldError>();
        var tree = new StagedTree(locations, servers, devices, links);
        for (var index = 0; index < batch.Changes.Count; index++)
        {
            var change = batch.Changes[index];
            tree.Before(change);
            var stepResult = ApplyChangeStaged(
                change,
                ref site,
                locations,
                tagFamilies,
                tags,
                servers,
                devices,
                links,
                customFields,
                touchedServers,
                touchedDevices,
                touchedLocations,
                tree,
                fieldErrors,
                index);

            if (!stepResult.IsSuccess)
            {
                RegistryMetrics.OptimisticConflicts.Add(1);
                RegistryLog.ConcurrencyConflict(_logger, stepResult.Error.Code.Value);
                return stepResult.Error;
            }

            ValidateAttributes(change, index, devices, fieldErrors);
        }

        tree.Finish();
        var placedLocations = batch.Changes.Any(c => c is RegistryChange.UpsertLocation or RegistryChange.DeleteLocation)
            ? PlaceLocations(currentSnapshot, locations)
            : [];

        // R8: attributes valid for the device type (MOD), custom fields for their definitions, the geometry in its bounds:
        // every faulty change of the batch reported at its own path.
        DeviceFieldRules.Check(batch, currentSnapshot, devices, locations, customFields, fieldErrors);
        if (fieldErrors.Count > 0)
        {
            var invalid = CommonErrors.ValidationFailed(fieldErrors);
            LogRefusal(context, invalid.Code.Value, $"{fieldErrors.Count} invalid field(s)");
            return invalid;
        }

        if (DeviceFieldRules.FirstInUse(currentSnapshot, devices, locations, customFields) is { } inUse)
        {
            LogRefusal(context, inUse.Code.Value, "custom field definition in use");
            return inUse;
        }

        // 3. Validate business invariants R1-R10
        var invariantResult = ValidateInvariants(
            site,
            locations,
            tagFamilies,
            tags,
            servers,
            devices,
            links,
            customFields);

        if (!invariantResult.IsSuccess)
        {
            LogRefusal(context, invariantResult.Error.Code.Value, invariantResult.Error.DeveloperDetail ?? string.Empty);
            return invariantResult.Error;
        }

        // The revision and the registry.changed record are committed with the batch (transactional outbox, REG §6 step 3):
        // a node stop or a log outage after this point loses nothing, and the revision never restarts or repeats.
        var revision = ++revisionRow.Value;
        var changes = DescribeChanges(batch, currentSnapshot);
        var record = new RegistryOutboxRecord(revision, _clock.UtcNowMs(), context, changes);

        // The record must fit the log (REG §6, T1.09c): measured exactly, with the publisher's serialiser and envelope,
        // before anything is written; the transaction is rolled back, so the batch takes no revision.
        if (_recordLimit != null)
        {
            var bytes = _recordLimit.Measure(record);
            if (bytes > _recordLimit.MaxBytes)
            {
                var tooLarge = RegistryErrors.BatchRecordTooLarge(_recordLimit.MaxBytes, bytes);
                LogRefusal(context, tooLarge.Code.Value, $"registry.changed record of {bytes} bytes exceeds {_recordLimit.MaxBytes}");
                return tooLarge;
            }
        }

        await PersistChangesAsync(db, batch, currentSnapshot, site, locations, tagFamilies, tags, servers, devices, links, customFields, placedLocations, touchedServers, touchedDevices, touchedLocations, ct);
        var newSnapshot = new RegistrySnapshot(
            revision,
            site,
            locations,
            tagFamilies,
            tags,
            servers,
            devices,
            links,
            customFields);
        RegistryOutbox.Add(db, record.Revision, record.CreatedAt, record.Context, record.Changes, RegistryDifference.Touched(currentSnapshot, newSnapshot));

        await db.SaveChangesAsync(ct);
        return new Staged(newSnapshot, changes, [.. placedLocations], revision, startTimestamp);
    }

    /// <summary>Steps 5–7 after the commit: swap the snapshot, invalidate the enrichment, metrics, outbox and event.</summary>
    private void Publish(Staged staged, RegistryChangeBatch batch, ChangeContext context)
    {
        var newSnapshot = staged.Snapshot;
        var revision = staged.Revision;
        var startTimestamp = staged.StartTimestamp;
        var changes = staged.Changes;
        // 5. Atomic swap of the new immutable snapshot
        var swapStart = _clock.GetTimestamp();
        _snapshotUpdater(newSnapshot);
        var swapDuration = _clock.GetElapsedTime(swapStart);
        RegistryMetrics.SnapshotSwapDuration.Record(swapDuration.TotalSeconds);

        // 5b. Invalidate the enrichment cache of every device the batch could have affected: the entities it
        // named directly, plus every device located in the subtree of a touched location (REG §7.2).
        InvalidateEnrichment(changes, staged.TouchedLocations, newSnapshot);

        // 6. Metrics & Logging
        var duration = _clock.GetElapsedTime(startTimestamp);
        RegistryMetrics.BatchesCommitted.Add(1);
        RegistryMetrics.ChangesApplied.Add(batch.Changes.Count);
        RegistryMetrics.BatchApplyDuration.Record(duration.TotalSeconds);
        RegistryMetrics.RevisionCommitted(revision);
        RegistryLog.BatchApplied(_logger, context.Origin, batch.Changes.Count, duration.TotalMilliseconds, revision);

        // 7. Wake the outbox publisher and fire the in-process Changed event (reader and writer share it)
        _outbox.Signal();
        _feed?.Raise(this, new RegistryChangedEventArgs(batch, context));

    }

    private sealed record Staged(RegistrySnapshot Snapshot, IReadOnlyList<EntityChange> Changes, IReadOnlyList<LocationId> TouchedLocations, long Revision,
        long StartTimestamp);

    /// <summary>A batch persisted in a caller's transaction, holding the writer's gate until it is completed or aborted.</summary>
    private sealed class PreparedBatch(RegistryWriter writer, Staged staged, RegistryChangeBatch batch, ChangeContext context) : IPreparedRegistryBatch
    {
        private int _done;

        public IRegistryReader Staged { get; } = new RegistryReader(() => staged.Snapshot);

        public void Complete()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                try
                {
                    writer.Publish(staged, batch, context);
                }
                finally
                {
                    writer._gate.Release();
                }
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                writer._gate.Release();
            }
        }
    }

    /// <summary>Removes the cached enrichment of every device the batch could have changed (REG §7.2, REG-U-029).</summary>
    private void InvalidateEnrichment(IReadOnlyList<EntityChange> changes, IEnumerable<LocationId> touchedLocations, RegistrySnapshot newSnapshot)
    {
        if (_enrichmentCache == null)
        {
            return;
        }

        foreach (var change in changes.Where(c => c.Entity == "device"))
        {
            _enrichmentCache.Remove(DeviceId.From(change.Id));
        }

        // The locations at or below a touched one, once: comparing each device with each touched location takes 20 s for 10,000 of 100,000.
        var touched = touchedLocations.ToHashSet();
        if (touched.Count == 0)
        {
            return;
        }

        bool IsWithin(Location location)
        {
            for (Location? at = location; at is not null; at = at.ParentId is { } parent ? newSnapshot.Locations.GetValueOrDefault(parent) : null)
            {
                if (touched.Contains(at.Id))
                {
                    return true;
                }
            }

            return false;
        }

        var within = newSnapshot.Locations.Values.Where(IsWithin).Select(l => l.Id).ToHashSet();
        foreach (var device in newSnapshot.Devices.Values.Where(d => within.Contains(d.LocationId)))
        {
            _enrichmentCache.Remove(device.Id);
        }
    }

    private Result ApplyChangeStaged(
        RegistryChange change,
        ref Site site,
        Dictionary<LocationId, Location> locations,
        Dictionary<TagFamilyId, TagFamily> tagFamilies,
        Dictionary<TagId, Tag> tags,
        Dictionary<ServerId, Server> servers,
        Dictionary<DeviceId, Device> devices,
        List<DeviceLink> links,
        Dictionary<CustomFieldId, CustomFieldDefinition> customFields,
        Dictionary<ServerId, Server> touchedServers,
        Dictionary<DeviceId, Device> touchedDevices,
        HashSet<LocationId> touchedLocations,
        StagedTree tree,
        List<FieldError> fieldErrors,
        int index)
    {
        switch (change)
        {
            case RegistryChange.UpdateSite us:
                if (us.ExpectedVersion.HasValue && site.Version != us.ExpectedVersion.Value)
                    return RegistryErrors.VersionConflict("site", site.Id.Value.ToString(), site.Version, us.ExpectedVersion);
                site = us.Site with { Version = site.Version + 1 };
                break;

            case RegistryChange.UpsertLocation ul:
                var currentLoc = locations.GetValueOrDefault(ul.Location.Id);
                var loc = ul.Location with { CustomFields = ul.Location.CustomFields ?? currentLoc?.CustomFields ?? new Dictionary<CustomFieldId, Kernel.Values.WpValue>() };
                if (loc.ParentId is { } parentId && !locations.ContainsKey(parentId))
                    return RegistryErrors.LocationNotFound(parentId.Value.ToString());

                if (currentLoc != null)
                {
                    if (ul.ExpectedVersion.HasValue && currentLoc.Version != ul.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("location", loc.Id.Value.ToString(), currentLoc.Version, ul.ExpectedVersion);

                    if (currentLoc.ParentId == null && loc.ParentId != null)
                        return RegistryErrors.LocationRootImmutable();

                    locations[loc.Id] = loc with { Path = currentLoc.Path, Depth = currentLoc.Depth, Version = currentLoc.Version + 1 };
                }
                else
                {
                    locations[loc.Id] = loc with { Path = string.Empty, Depth = 0, Version = 1 };
                }
                break;

            case RegistryChange.DeleteLocation dl:
                var existingLoc = locations.GetValueOrDefault(dl.Id);
                if (existingLoc == null)
                    return RegistryErrors.LocationNotFound(dl.Id.Value.ToString());
                if (dl.ExpectedVersion.HasValue && existingLoc.Version != dl.ExpectedVersion.Value)
                    return RegistryErrors.VersionConflict("location", dl.Id.Value.ToString(), existingLoc.Version, dl.ExpectedVersion);
                if (existingLoc.ParentId == null)
                    return RegistryErrors.LocationRootImmutable();

                var childLocations = tree.LocationsIn(dl.Id);
                var childServers = tree.ServersIn(dl.Id);
                var childDevices = tree.DevicesIn(dl.Id);
                var objectCount = childServers.Count + childDevices.Count;

                if (childLocations.Count > 0 || objectCount > 0)
                {
                    if (dl.ReassignTo == null)
                        return RegistryErrors.LocationNotEmpty(childLocations.Count, objectCount);
                    if (!locations.TryGetValue(dl.ReassignTo.Value, out var reassignTarget))
                        return RegistryErrors.LocationNotFound(dl.ReassignTo.Value.Value.ToString());

                    foreach (var child in childLocations)
                    {
                        locations[child.Id] = child with { ParentId = dl.ReassignTo.Value, Version = child.Version + 1 };
                    }

                    foreach (var srv in childServers)
                    {
                        var moved = srv with { LocationId = reassignTarget.Id, Version = srv.Version + 1 };
                        servers[srv.Id] = moved;
                        touchedServers[srv.Id] = moved;
                    }

                    foreach (var dev in childDevices)
                    {
                        var moved = dev with { LocationId = reassignTarget.Id, Version = dev.Version + 1 };
                        devices[dev.Id] = moved;
                        touchedDevices[dev.Id] = moved;
                    }
                }

                locations.Remove(dl.Id);
                break;

            case RegistryChange.UpsertTagFamily utf:
                var tf = utf.Family;
                var currentTf = tagFamilies.GetValueOrDefault(tf.Id);
                if (currentTf != null)
                {
                    if (utf.ExpectedVersion.HasValue && currentTf.Version != utf.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("tag_family", tf.Id.Value.ToString(), currentTf.Version, utf.ExpectedVersion);
                    tagFamilies[tf.Id] = tf with { Version = currentTf.Version + 1 };
                }
                else
                {
                    tagFamilies[tf.Id] = tf with { Version = 1 };
                }
                break;

            case RegistryChange.DeleteTagFamily dtf:
                var existingTf = tagFamilies.GetValueOrDefault(dtf.Id);
                if (existingTf == null)
                    return RegistryErrors.TagFamilyNotFound(dtf.Id.Value.ToString());
                if (dtf.ExpectedVersion.HasValue && existingTf.Version != dtf.ExpectedVersion.Value)
                    return RegistryErrors.VersionConflict("tag_family", dtf.Id.Value.ToString(), existingTf.Version, dtf.ExpectedVersion);
                tagFamilies.Remove(dtf.Id);
                break;

            case RegistryChange.UpsertTag ut:
                var tag = ut.Tag;
                var currentTag = tags.GetValueOrDefault(tag.Id);
                if (currentTag != null)
                {
                    if (ut.ExpectedVersion.HasValue && currentTag.Version != ut.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("tag", tag.Id.Value.ToString(), currentTag.Version, ut.ExpectedVersion);
                    tags[tag.Id] = tag with { Version = currentTag.Version + 1 };
                }
                else
                {
                    tags[tag.Id] = tag with { Version = 1 };
                }
                break;

            case RegistryChange.DeleteTag dt:
                if (!tags.Remove(dt.Id))
                    return RegistryErrors.TagNotFound(dt.Id.Value.ToString());
                break;

            case RegistryChange.UpsertServer usrv:
                var srv2 = usrv.Server;
                var currentSrv = servers.GetValueOrDefault(srv2.Id);
                if (currentSrv != null)
                {
                    if (usrv.ExpectedVersion.HasValue && currentSrv.Version != usrv.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("server", srv2.Id.Value.ToString(), currentSrv.Version, usrv.ExpectedVersion);
                    servers[srv2.Id] = srv2 with { Version = currentSrv.Version + 1 };
                }
                else if (usrv.ExpectedVersion is > 0)
                {
                    // Deleted since: whoever names a version meant to change it, not to bring it back.
                    return RegistryErrors.ServerNotFound(srv2.Id.Value.ToString());
                }
                else
                {
                    servers[srv2.Id] = srv2 with { Version = 1 };
                }
                break;

            case RegistryChange.DeleteServer dsrv:
                if (!servers.ContainsKey(dsrv.Id))
                    return RegistryErrors.ServerNotFound(dsrv.Id.Value.ToString());

                var serverDevices = devices.Values.Where(d => d.ServerId == dsrv.Id).ToList();
                if (serverDevices.Count > 0 && !dsrv.DeleteDevices)
                    return RegistryErrors.ServerNotEmpty(serverDevices.Count);

                foreach (var dev in serverDevices)
                {
                    devices.Remove(dev.Id);
                }

                // Once for all of them: a server can have 50,000 devices.
                links.RemoveAll(l => !devices.ContainsKey(l.From) || !devices.ContainsKey(l.To));

                servers.Remove(dsrv.Id);
                break;

            case RegistryChange.UpsertDevice udev:
                var dev2 = udev.Device;
                var currentDev = devices.GetValueOrDefault(dev2.Id);
                if (currentDev != null)
                {
                    if (udev.ExpectedVersion.HasValue && currentDev.Version != udev.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("device", dev2.Id.Value.ToString(), currentDev.Version, udev.ExpectedVersion);
                    devices[dev2.Id] = dev2 with { Geometry = DeviceGeometries.Normalize(dev2.Geometry), Version = currentDev.Version + 1, CreatedAt = currentDev.CreatedAt };
                }
                else if (udev.ExpectedVersion is > 0)
                {
                    return RegistryErrors.DeviceNotFound(dev2.Id.Value.ToString());
                }
                else
                {
                    devices[dev2.Id] = dev2 with { Geometry = DeviceGeometries.Normalize(dev2.Geometry), Version = 1, CreatedAt = dev2.CreatedAt == default ? _clock.GetUtcNow() : dev2.CreatedAt };
                }
                break;

            case RegistryChange.PatchDevice pdev:
                var targetDev = devices.GetValueOrDefault(pdev.Id);
                if (targetDev == null)
                    return RegistryErrors.DeviceNotFound(pdev.Id.Value.ToString());
                if (pdev.ExpectedVersion.HasValue && targetDev.Version != pdev.ExpectedVersion.Value)
                    return RegistryErrors.VersionConflict("device", pdev.Id.Value.ToString(), targetDev.Version, pdev.ExpectedVersion);

                var p = pdev.Patch;
                var patchedTags = p.TagsSet.IsSpecified ? p.TagsSet.Value! : targetDev.Tags;
                if (p.TagsAdd is { Count: > 0 } add)
                    patchedTags = [.. patchedTags, .. add.Where(t => !patchedTags.Contains(t))];
                if (p.TagsRemove is { Count: > 0 } remove)
                    patchedTags = [.. patchedTags.Where(t => !remove.Contains(t))];
                var patchedAttributes = targetDev.Attributes;
                if (p.AttributesMerge.IsSpecified)
                {
                    var merged = new Dictionary<string, Kernel.Values.WpValue>(targetDev.Attributes, StringComparer.Ordinal);
                    foreach (var (key, value) in p.AttributesMerge.Value!)
                    {
                        if (value.IsNull)
                            merged.Remove(key);
                        else
                            merged[key] = value;
                    }

                    patchedAttributes = merged;
                }

                var patchedFields = targetDev.CustomFields;
                if (p.CustomFieldsMerge.IsSpecified)
                {
                    patchedFields = DeviceFieldRules.Merge(targetDev.CustomFields, p.CustomFieldsMerge.Value!, customFields, $"/changes/{index}/device", fieldErrors);
                }

                devices[pdev.Id] = targetDev with
                {
                    DisplayName = p.Name.IsSpecified ? p.Name.Value : targetDev.DisplayName,
                    LocationId = p.Location.IsSpecified ? p.Location.Value : targetDev.LocationId,
                    Tags = patchedTags,
                    Attributes = patchedAttributes,
                    CustomFields = patchedFields,
                    Geometry = p.GeometryMerge.IsSpecified ? DeviceGeometries.Merge(targetDev.Geometry, p.GeometryMerge.Value) : targetDev.Geometry,
                    Enabled = p.Enabled.IsSpecified ? p.Enabled.Value : targetDev.Enabled,
                    Maintenance = p.Maintenance.IsSpecified ? p.Maintenance.Value : targetDev.Maintenance,
                    Version = targetDev.Version + 1
                };
                break;

            case RegistryChange.DeleteDevice ddev:
                if (!devices.TryGetValue(ddev.Id, out var existingDev))
                    return RegistryErrors.DeviceNotFound(ddev.Id.Value.ToString());

                var childDevs = tree.DevicesUnder(ddev.Id);
                if (childDevs.Count > 0 && !ddev.DeleteChildren)
                    return RegistryErrors.DeviceHasChildren(childDevs.Count);

                var subtree = new List<Device> { existingDev };
                if (ddev.DeleteChildren)
                {
                    CollectSubtree(ddev.Id, tree, subtree);
                }

                foreach (var dev in subtree)
                {
                    tree.Remove(dev.Id);
                }
                break;

            case RegistryChange.UpsertLink ulk:
                var link = ulk.Link;
                if (!devices.ContainsKey(link.From))
                    return RegistryErrors.LinkInvalid("sourceNotFound");
                if (!devices.ContainsKey(link.To))
                    return RegistryErrors.LinkInvalid("targetNotFound");
                if (link.From == link.To)
                    return RegistryErrors.LinkInvalid("selfLink");

                var linkIndex = links.FindIndex(l => l.Id == link.Id);
                if (linkIndex >= 0)
                    links[linkIndex] = link with { Version = links[linkIndex].Version + 1 };
                else
                    links.Add(link with { Version = 1 });
                break;

            case RegistryChange.DeleteLink dlk:
                var deleteIndex = links.FindIndex(l => l.Id == dlk.Id);
                if (deleteIndex < 0)
                    return RegistryErrors.LinkNotFound(dlk.Id.Value.ToString());
                links.RemoveAt(deleteIndex);
                break;

            case RegistryChange.UpsertCustomField ucf:
                var cf = ucf.Definition;
                var curCf = customFields.GetValueOrDefault(cf.Id);
                if (curCf != null)
                {
                    if (ucf.ExpectedVersion.HasValue && curCf.Version != ucf.ExpectedVersion.Value)
                        return RegistryErrors.VersionConflict("custom_field", cf.Id.Value.ToString(), curCf.Version, ucf.ExpectedVersion);
                    customFields[cf.Id] = cf with { Version = curCf.Version + 1 };
                }
                else
                {
                    customFields[cf.Id] = cf with { Version = 1 };
                }
                break;

            case RegistryChange.DeleteCustomField dcf:
                var exCf = customFields.GetValueOrDefault(dcf.Id);
                if (exCf == null)
                    return RegistryErrors.CustomFieldNotFound(dcf.Id.Value.ToString());
                if (dcf.ExpectedVersion.HasValue && exCf.Version != dcf.ExpectedVersion.Value)
                    return RegistryErrors.VersionConflict("custom_field", dcf.Id.Value.ToString(), exCf.Version, dcf.ExpectedVersion);
                customFields.Remove(dcf.Id);

                // The values go with their definition, in the same transaction.
                foreach (var holder in devices.Values.Where(d => d.CustomFields.ContainsKey(dcf.Id)).ToList())
                {
                    var without = holder with
                    {
                        CustomFields = holder.CustomFields.Where(f => f.Key != dcf.Id).ToDictionary(),
                        Version = holder.Version + 1
                    };
                    devices[holder.Id] = without;
                    touchedDevices[holder.Id] = without;
                }

                foreach (var holder in locations.Values.Where(l => l.CustomFields?.ContainsKey(dcf.Id) == true).ToList())
                {
                    locations[holder.Id] = holder with
                    {
                        CustomFields = holder.CustomFields!.Where(f => f.Key != dcf.Id).ToDictionary(),
                        Version = holder.Version + 1
                    };
                    touchedLocations.Add(holder.Id);
                }

                break;
        }

        return Result.Success();
    }

    private static void CollectSubtree(DeviceId parentId, StagedTree tree, List<Device> into)
    {
        foreach (var child in tree.DevicesUnder(parentId))
        {
            into.Add(child);
            CollectSubtree(child.Id, tree, into);
        }
    }

    /// <summary>
    /// Path and depth of every location from its parents, once, when all changes of the batch are staged (REG §7.3): halfway through a batch two
    /// locations can have the same path. One that the batch did not name goes up by one version, however many above it changed.
    /// </summary>
    /// <returns>The locations that were there before and have another path or depth now.</returns>
    private static HashSet<LocationId> PlaceLocations(RegistrySnapshot before, Dictionary<LocationId, Location> locations)
    {
        var placed = new HashSet<LocationId>();
        var childrenOf = locations.Values.Where(l => l.ParentId is not null).ToLookup(l => l.ParentId!.Value, l => l.Id);

        // From the root down. What is not reached is in a circle or has no parent any more: R2 refuses it.
        var open = new Stack<(LocationId Id, string Path, int Depth)>(locations.Values.Where(l => l.ParentId is null).Select(l => (l.Id, "/" + l.Name.Default, 0)));
        while (open.TryPop(out var at))
        {
            var location = locations[at.Id];
            if (location.Path != at.Path || location.Depth != at.Depth)
            {
                var old = before.Locations.GetValueOrDefault(at.Id);
                if (old is not null)
                {
                    placed.Add(at.Id);
                }

                locations[at.Id] = location with { Path = at.Path, Depth = at.Depth, Version = location.Version + (location.Version == old?.Version ? 1 : 0) };
            }

            foreach (var child in childrenOf[at.Id])
            {
                open.Push((child, LocationPaths.BuildPath(at.Path, locations[child].Name.Default), at.Depth + 1));
            }
        }

        return placed;
    }

    /// <summary>
    /// R8: the attributes of a device the change writes (created, replaced or merged) are validated by MOD against the
    /// device's type; MOD's field paths (<c>/&lt;key&gt;</c>) are placed under the change, e.g.
    /// <c>/changes/0/device/attributes/heldOpenAfter</c>. A type that does not resolve is left to R4.
    /// </summary>
    private void ValidateAttributes(RegistryChange change, int index, Dictionary<DeviceId, Device> devices, List<FieldError> errors)
    {
        var id = change switch
        {
            RegistryChange.UpsertDevice upsert => upsert.Device.Id,
            RegistryChange.PatchDevice { Patch.AttributesMerge.IsSpecified: true } patch => patch.Id,
            _ => (DeviceId?)null,
        };
        if (id is null || !devices.TryGetValue(id.Value, out var device) || !_typeCatalog.Get(device.Type).TryGetValue(out var type, out _))
        {
            return;
        }

        if (_values.ValidateAttributes(type, device.Attributes).TryGetValue(out _, out var error))
        {
            return;
        }

        var prefix = $"/changes/{index}/device/attributes";
        if (error.FieldErrors.Count == 0)
        {
            errors.Add(new FieldError(prefix, error.Code, error.Args));
            return;
        }

        errors.AddRange(error.FieldErrors.Select(f => f with { Path = prefix + f.Path }));
    }

    private Result ValidateInvariants(
        Site site,
        Dictionary<LocationId, Location> locations,
        Dictionary<TagFamilyId, TagFamily> tagFamilies,
        Dictionary<TagId, Tag> tags,
        Dictionary<ServerId, Server> servers,
        Dictionary<DeviceId, Device> devices,
        List<DeviceLink> links,
        Dictionary<CustomFieldId, CustomFieldDefinition> customFields)
    {
        // R1: valid IANA time zone (site identity itself is enforced structurally: Site is a single field, not a
        // collection, and the stored row's id is reconciled against Site:Id by the readiness check, REG §4).
        if (string.IsNullOrWhiteSpace(site.DefaultTimezone))
            return CommonErrors.InvalidFormat("IANA time zone identifier");
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(site.DefaultTimezone);
        }
        catch (TimeZoneNotFoundException)
        {
            return CommonErrors.InvalidFormat("IANA time zone identifier");
        }
        catch (InvalidTimeZoneException)
        {
            return CommonErrors.InvalidFormat("IANA time zone identifier");
        }

        // R2: exactly one root location, no cycles, valid parents, max depth, unique sibling names.
        var rootCount = locations.Values.Count(l => l.ParentId == null);
        if (rootCount != 1)
            return RegistryErrors.LocationCycle();

        foreach (var siblingGroup in locations.Values.GroupBy(l => l.ParentId))
        {
            var seen = new Dictionary<string, LocationId>();
            foreach (var sibling in siblingGroup)
            {
                var normalized = TextSearchNormalizer.Normalize(sibling.Name.Default);
                if (seen.TryGetValue(normalized, out var existingId) && existingId != sibling.Id)
                    return RegistryErrors.LocationDuplicateName(sibling.Name.Default);
                seen[normalized] = sibling.Id;
            }
        }

        foreach (var loc in locations.Values)
        {
            if (loc.ParentId != null && !locations.ContainsKey(loc.ParentId.Value))
                return RegistryErrors.LocationNotFound(loc.ParentId.Value.Value.ToString());

            if (loc.Depth > 16)
                return RegistryErrors.LocationTooDeep(16);

            var curr = loc;
            var visited = new HashSet<LocationId> { curr.Id };
            while (curr.ParentId != null)
            {
                if (visited.Contains(curr.ParentId.Value))
                    return RegistryErrors.LocationCycle();
                visited.Add(curr.ParentId.Value);
                if (!locations.TryGetValue(curr.ParentId.Value, out var parent))
                    break;
                curr = parent;
            }
        }

        // R3: Tag.Key unique; tag in an exclusive family holds at most one tag of that family.
        foreach (var keyGroup in tags.Values.GroupBy(t => t.Key, StringComparer.Ordinal))
        {
            if (keyGroup.Count() > 1)
                return RegistryErrors.TagDuplicateKey(keyGroup.Key);
        }

        var exclusiveFamilies = tagFamilies.Values.Where(f => f.Cardinality == TagCardinality.ZeroOrOne).ToDictionary(f => f.Id);
        foreach (var dev in devices.Values)
        {
            var familyCounts = new Dictionary<TagFamilyId, int>();
            foreach (var tid in dev.Tags)
            {
                if (!tags.TryGetValue(tid, out var t))
                    return RegistryErrors.TagNotFound(tid.Value.ToString());

                if (exclusiveFamilies.TryGetValue(t.FamilyId, out var family))
                {
                    familyCounts[t.FamilyId] = familyCounts.GetValueOrDefault(t.FamilyId) + 1;
                    if (familyCounts[t.FamilyId] > 1)
                        return RegistryErrors.TagFamilyExclusive(family.Key);
                }
            }
        }

        // R4: Server.Type and Device.Type resolve in MOD with the matching role.
        foreach (var srv in servers.Values)
        {
            var dtRes = _typeCatalog.Get(srv.Type);
            if (!dtRes.IsSuccess)
                return dtRes.Error;
            if (dtRes.Value.Role != TypeRole.Server)
                return RegistryErrors.TypeInvalidRole(srv.Type.Id.Value, "server");
        }

        foreach (var dev in devices.Values)
        {
            var dtRes = _typeCatalog.Get(dev.Type);
            if (!dtRes.IsSuccess)
                return dtRes.Error;
            if (dtRes.Value.Role != TypeRole.Device)
                return RegistryErrors.TypeInvalidRole(dev.Type.Id.Value, "device");
        }

        // R5: (ServerId, NativeId) unique per device; (ConnectionId, NativeId) unique per server.
        var serverSeen = new HashSet<(ConnectionId, string)>();
        foreach (var srv in servers.Values)
        {
            if (!serverSeen.Add((srv.ConnectionId, srv.NativeId)))
                return RegistryErrors.ServerDuplicateNativeId(srv.NativeId);
        }

        var devSeen = new HashSet<(ServerId, string)>();
        foreach (var dev in devices.Values)
        {
            if (!devSeen.Add((dev.ServerId, dev.NativeId)))
                return RegistryErrors.DeviceDuplicateNativeId(dev.NativeId);
        }

        // R6: Device parent belongs to same server; parent AllowedChildTypes; no cycles; depth <= 4.
        foreach (var dev in devices.Values)
        {
            if (dev.ParentId == null)
                continue;

            if (!devices.TryGetValue(dev.ParentId.Value, out var parentDev))
                return RegistryErrors.DeviceNotFound(dev.ParentId.Value.Value.ToString());

            if (parentDev.ServerId != dev.ServerId)
                return RegistryErrors.DeviceParentInvalid("otherServer");

            var parentTypeResult = _typeCatalog.Get(parentDev.Type);
            if (parentTypeResult.IsSuccess && parentTypeResult.Value.AllowedChildTypes.Count > 0
                && !parentTypeResult.Value.AllowedChildTypes.Contains(dev.Type.Id.Value, StringComparer.Ordinal))
                return RegistryErrors.DeviceParentInvalid("typeNotAllowed");

            var cur = dev;
            var depth = 0;
            var visited = new HashSet<DeviceId> { cur.Id };
            while (cur.ParentId != null)
            {
                depth++;
                if (depth > 4)
                    return RegistryErrors.DeviceParentInvalid("tooDeep");
                if (visited.Contains(cur.ParentId.Value))
                    return RegistryErrors.DeviceParentInvalid("cycle");
                visited.Add(cur.ParentId.Value);
                if (!devices.TryGetValue(cur.ParentId.Value, out var nextParent))
                    break;
                cur = nextParent;
            }
        }

        // R7: Server parent belongs to same connection; depth <= 3.
        foreach (var srv in servers.Values)
        {
            if (srv.ParentId == null)
                continue;

            if (!servers.TryGetValue(srv.ParentId.Value, out var parentSrv))
                return RegistryErrors.ServerNotFound(srv.ParentId.Value.Value.ToString());

            if (parentSrv.ConnectionId != srv.ConnectionId)
                return RegistryErrors.ServerParentInvalid("otherConnection");

            var cur = srv;
            var depth = 0;
            var visited = new HashSet<ServerId> { cur.Id };
            while (cur.ParentId != null)
            {
                depth++;
                if (depth > 3)
                    return RegistryErrors.ServerParentInvalid("tooDeep");
                if (visited.Contains(cur.ParentId.Value))
                    return RegistryErrors.ServerParentInvalid("cycle");
                visited.Add(cur.ParentId.Value);
                if (!servers.TryGetValue(cur.ParentId.Value, out var nextParent))
                    break;
                cur = nextParent;
            }
        }

        // R8: Custom field target+key unique. A device without the value of a required field is never refused here: the
        // publish of its document asks people for it (CFG), an integration that discovers devices cannot know it.
        var cfSeen = new HashSet<(CustomFieldTarget, string)>();
        foreach (var cf in customFields.Values)
        {
            if (!cfSeen.Add((cf.Target, cf.Key)))
                return Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueDuplicate.Value, ("value", cf.Key));
        }

        // R9: Link endpoints exist (checked when staged); no duplicate (kind, from, to).
        var linkSeen = new HashSet<(LinkKind, DeviceId, DeviceId)>();
        foreach (var l in links)
        {
            if (!linkSeen.Add((l.Kind, l.From, l.To)))
                return RegistryErrors.LinkInvalid("duplicate");
        }

        // R10: Every device / server has a location.
        foreach (var srv in servers.Values)
        {
            if (!locations.ContainsKey(srv.LocationId))
                return RegistryErrors.LocationNotFound(srv.LocationId.Value.ToString());
        }

        foreach (var dev in devices.Values)
        {
            if (!locations.ContainsKey(dev.LocationId))
                return RegistryErrors.LocationNotFound(dev.LocationId.Value.ToString());
            if (!servers.ContainsKey(dev.ServerId))
                return RegistryErrors.ServerNotFound(dev.ServerId.Value.ToString());
        }

        return Result.Success();
    }

    /// <summary>
    /// The connection of a new server or device that is not stored any more (REG §6 step 1a). Asked while the revision is locked: a deletion of a
    /// connection locks it too, so either it is committed and seen here, or it comes later and takes what is written here with it.
    /// </summary>
    private async Task<ConnectionId?> FindMissingConnectionAsync(RegistryDbContext db, RegistryChangeBatch batch, ChangeContext context, RegistrySnapshot current, CancellationToken ct)
    {
        // For a script somebody has to answer: without scripting there is none.
        var check = _connections.FirstOrDefault(c => c.Answers(context.Origin));
        var script = ScriptServers.OwnerOf(context.Origin);
        if (script is null && (check is null || !_creators.Any(c => context.Origin.StartsWith(c, StringComparison.Ordinal))))
        {
            return null;
        }

        var servers = batch.Changes.OfType<RegistryChange.UpsertServer>().Where(c => !current.Servers.ContainsKey(c.Server.Id)).GroupBy(c => c.Server.Id)
            .ToDictionary(c => c.Key, c => c.First().Server.ConnectionId);
        HashSet<ConnectionId> creating = [.. servers.Values];
        foreach (var device in batch.Changes.OfType<RegistryChange.UpsertDevice>().Select(c => c.Device).Where(d => !current.Devices.ContainsKey(d.Id)))
        {
            // A server that does not exist is refused with the other rules.
            if (current.Servers.TryGetValue(device.ServerId, out var server))
            {
                creating.Add(server.ConnectionId);
            }
        }

        return creating.Count == 0 ? null
            : check is null ? script
            : await check.FindMissingAsync(creating, db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), ct);
    }

    /// <summary>
    /// Takes the revision row until the transaction ends: the writes of all nodes come one after the other (REG §6 step 0). A node that holds it for
    /// longer than <see cref="LockWait"/> (a large import) makes this write a conflict instead of a page that hangs.
    /// </summary>
    private static async Task<Result<RevisionRecord>> LockRevisionAsync(RegistryDbContext db, CancellationToken ct)
    {
        RevisionRecord? row;
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            try
            {
                await db.Database.ExecuteSqlAsync($"SELECT set_config('lock_timeout', {_lockWaitSetting}, true)", ct);
                row = await db.Revision.FromSqlRaw("SELECT id, value FROM wp_registry.revision WHERE id = 1 FOR UPDATE").AsTracking().SingleOrDefaultAsync(ct);
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout TO DEFAULT", ct);
            }
            catch (Exception ex) when (WriteCollision.Is(ex))
            {
                return RegistryErrors.WriteBusy();
            }
        }
        else
        {
            row = await db.Revision.AsTracking().FirstOrDefaultAsync(r => r.Id == RevisionRecord.SingletonId, ct);
        }

        if (row == null)
        {
            row = new RevisionRecord { Id = RevisionRecord.SingletonId, Value = 0 };
            db.Revision.Add(row);
        }

        return row;
    }

    private async Task PersistChangesAsync(
        RegistryDbContext db,
        RegistryChangeBatch batch,
        RegistrySnapshot before,
        Site site,
        Dictionary<LocationId, Location> locations,
        Dictionary<TagFamilyId, TagFamily> tagFamilies,
        Dictionary<TagId, Tag> tags,
        Dictionary<ServerId, Server> servers,
        Dictionary<DeviceId, Device> devices,
        List<DeviceLink> links,
        Dictionary<CustomFieldId, CustomFieldDefinition> customFields,
        HashSet<LocationId> placedLocations,
        Dictionary<ServerId, Server> touchedServers,
        Dictionary<DeviceId, Device> touchedDevices,
        HashSet<LocationId> touchedLocations,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();

        // 1. Sites
        var siteChanges = batch.Changes.OfType<RegistryChange.UpdateSite>().ToList();
        if (siteChanges.Count > 0)
        {
            var existingSite = await db.Sites.AsTracking().FirstOrDefaultAsync(ct);
            if (existingSite == null)
            {
                db.Sites.Add(new SiteRecord
                {
                    Id = site.Id.Value,
                    NameDefault = site.Name.Default,
                    NameTranslations = JsonSerializer.Serialize(site.Name.Translations),
                    DefaultTimezone = site.DefaultTimezone,
                    Address = site.Address,
                    GeoLat = site.Coordinates?.Latitude,
                    GeoLon = site.Coordinates?.Longitude,
                    Appearance = RegistryAppearance.Write(site.Appearance),
                    Colours = RegistryAppearance.WriteColours(site.Appearance),
                    RowVersion = site.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                existingSite.NameDefault = site.Name.Default;
                existingSite.NameTranslations = JsonSerializer.Serialize(site.Name.Translations);
                existingSite.DefaultTimezone = site.DefaultTimezone;
                existingSite.Address = site.Address;
                existingSite.GeoLat = site.Coordinates?.Latitude;
                existingSite.GeoLon = site.Coordinates?.Longitude;
                existingSite.Appearance = RegistryAppearance.Write(site.Appearance);
                existingSite.Colours = RegistryAppearance.WriteColours(site.Appearance);
                existingSite.RowVersion = site.Version;
                existingSite.UpdatedAt = now;
                db.Sites.Update(existingSite);
            }
        }

        // 2. Locations: explicit upserts, plus every location whose path changed (moves, renames, reassignments above it) or whose value went with its definition
        var upsertedLocationIds = batch.Changes.OfType<RegistryChange.UpsertLocation>().Select(c => c.Location.Id);
        var locationIdsToSave = upsertedLocationIds.Concat(placedLocations).Concat(touchedLocations).Distinct().Where(locations.ContainsKey).ToList();

        // Read together, here and below: one question per object is most of the time of a large batch.
        var locationKeys = locationIdsToSave.Select(id => id.Value).ToList();
        var storedLocations = locationKeys.Count == 0 ? [] : await db.Locations.AsTracking().Where(r => locationKeys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

        // One level of the tree after the other: the database wants a location before those in it.
        foreach (var level in locationIdsToSave.Select(id => locations[id]).GroupBy(l => l.Depth).OrderBy(g => g.Key))
        {
            foreach (var loc in level)
            {
                if (!storedLocations.TryGetValue(loc.Id.Value, out var el))
                {
                    db.Locations.Add(new LocationRecord
                    {
                        Id = loc.Id.Value,
                        ParentId = loc.ParentId?.Value,
                        NameDefault = loc.Name.Default,
                        NameTranslations = JsonSerializer.Serialize(loc.Name.Translations),
                        Kind = loc.Kind.ToString(),
                        Path = loc.Path,
                        Depth = loc.Depth,
                        Tz = loc.Tz,
                        Address = loc.Address,
                        GeoLat = loc.Coordinates?.Latitude,
                        GeoLon = loc.Coordinates?.Longitude,
                        Notes = loc.Notes,
                        CustomFields = JsonSerializer.Serialize(loc.CustomFields),
                        SortOrder = loc.SortOrder,
                        RowVersion = loc.Version,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                }
                else
                {
                    el.ParentId = loc.ParentId?.Value;
                    el.NameDefault = loc.Name.Default;
                    el.NameTranslations = JsonSerializer.Serialize(loc.Name.Translations);
                    el.Kind = loc.Kind.ToString();
                    el.Path = loc.Path;
                    el.Depth = loc.Depth;
                    el.Tz = loc.Tz;
                    el.Address = loc.Address;
                    el.GeoLat = loc.Coordinates?.Latitude;
                    el.GeoLon = loc.Coordinates?.Longitude;
                    el.Notes = loc.Notes;
                    el.CustomFields = JsonSerializer.Serialize(loc.CustomFields);
                    el.SortOrder = loc.SortOrder;
                    el.RowVersion = loc.Version;
                    el.UpdatedAt = now;
                    db.Locations.Update(el);
                }
            }

            await db.SaveChangesAsync(ct);
        }

        await db.SaveChangesAsync(ct);

        // 3. Tag Families & Tags
        foreach (var utf in batch.Changes.OfType<RegistryChange.UpsertTagFamily>())
        {
            var tf = tagFamilies[utf.Family.Id];
            var etf = await db.TagFamilies.AsTracking().FirstOrDefaultAsync(r => r.Id == tf.Id.Value, ct);
            if (etf == null)
            {
                db.TagFamilies.Add(new TagFamilyRecord
                {
                    Id = tf.Id.Value,
                    Key = tf.Key,
                    NameDefault = tf.Name.Default,
                    NameTranslations = JsonSerializer.Serialize(tf.Name.Translations),
                    Color = tf.Color,
                    Cardinality = tf.Cardinality.ToString(),
                    RowVersion = tf.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                etf.Key = tf.Key;
                etf.NameDefault = tf.Name.Default;
                etf.NameTranslations = JsonSerializer.Serialize(tf.Name.Translations);
                etf.Color = tf.Color;
                etf.Cardinality = tf.Cardinality.ToString();
                etf.RowVersion = tf.Version;
                etf.UpdatedAt = now;
                db.TagFamilies.Update(etf);
            }
        }
        await db.SaveChangesAsync(ct);

        var tagKeys = batch.Changes.OfType<RegistryChange.UpsertTag>().Select(c => c.Tag.Id).Distinct().Where(tags.ContainsKey).Select(id => id.Value).ToList();
        var storedTags = tagKeys.Count == 0 ? [] : await db.Tags.AsTracking().Where(r => tagKeys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var tagKey in tagKeys)
        {
            var tag = tags[TagId.From(tagKey)];
            if (!storedTags.TryGetValue(tagKey, out var et))
            {
                db.Tags.Add(new TagRecord
                {
                    Id = tag.Id.Value,
                    FamilyId = tag.FamilyId.Value,
                    Key = tag.Key,
                    NameDefault = tag.Name.Default,
                    NameTranslations = JsonSerializer.Serialize(tag.Name.Translations),
                    Color = tag.Color,
                    RowVersion = tag.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                et.FamilyId = tag.FamilyId.Value;
                et.Key = tag.Key;
                et.NameDefault = tag.Name.Default;
                et.NameTranslations = JsonSerializer.Serialize(tag.Name.Translations);
                et.Color = tag.Color;
                et.RowVersion = tag.Version;
                et.UpdatedAt = now;
                db.Tags.Update(et);
            }
        }
        await db.SaveChangesAsync(ct);

        // 4. Servers: explicit upserts plus servers reassigned to another location by a location delete.
        var serverIdsToSave = batch.Changes.OfType<RegistryChange.UpsertServer>().Select(c => c.Server.Id).Concat(touchedServers.Keys).Distinct().Where(servers.ContainsKey).ToList();
        var serverKeys = serverIdsToSave.Select(id => id.Value).ToList();
        var storedServers = serverKeys.Count == 0 ? [] : await db.Servers.AsTracking().Where(r => serverKeys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var srvId in serverIdsToSave)
        {
            var srv = servers[srvId];
            if (!storedServers.TryGetValue(srv.Id.Value, out var es))
            {
                db.Servers.Add(new ServerRecord
                {
                    Id = srv.Id.Value,
                    TypeId = srv.Type.Id.ToString(),
                    TypeVersion = srv.Type.Version.ToString(),
                    ConnectionId = srv.ConnectionId.Value,
                    ParentId = srv.ParentId?.Value,
                    NativeId = srv.NativeId,
                    DisplayName = srv.DisplayName != null ? JsonSerializer.Serialize(srv.DisplayName) : null,
                    VendorName = srv.VendorName,
                    LocationId = srv.LocationId.Value,
                    Tags = srv.Tags.Select(t => t.Value).ToArray(),
                    CustomFields = JsonSerializer.Serialize(srv.CustomFields),
                    Enabled = srv.Enabled,
                    Maintenance = srv.Maintenance,
                    RowVersion = srv.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                es.TypeId = srv.Type.Id.ToString();
                es.TypeVersion = srv.Type.Version.ToString();
                es.ConnectionId = srv.ConnectionId.Value;
                es.ParentId = srv.ParentId?.Value;
                es.NativeId = srv.NativeId;
                es.DisplayName = srv.DisplayName != null ? JsonSerializer.Serialize(srv.DisplayName) : null;
                es.VendorName = srv.VendorName;
                es.LocationId = srv.LocationId.Value;
                es.Tags = srv.Tags.Select(t => t.Value).ToArray();
                es.CustomFields = JsonSerializer.Serialize(srv.CustomFields);
                es.Enabled = srv.Enabled;
                es.Maintenance = srv.Maintenance;
                es.RowVersion = srv.Version;
                es.UpdatedAt = now;
                db.Servers.Update(es);
            }
        }
        await db.SaveChangesAsync(ct);

        // 5. Devices: explicit upserts/patches plus devices a location delete reassigned or a definition delete cleared,
        // as far as the batch did not delete them afterwards.
        var deviceIdsToSave = batch.Changes.OfType<RegistryChange.UpsertDevice>().Select(c => c.Device.Id)
            .Concat(batch.Changes.OfType<RegistryChange.PatchDevice>().Select(c => c.Id))
            .Concat(touchedDevices.Keys)
            .Distinct()
            .Where(devices.ContainsKey)
            .ToList();

        var deviceKeys = deviceIdsToSave.Select(id => id.Value).ToList();
        var storedDevices = await db.Devices.AsTracking().Where(r => deviceKeys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var devId in deviceIdsToSave)
        {
            var dev = devices[devId];
            if (!storedDevices.TryGetValue(dev.Id.Value, out var ed))
            {
                db.Devices.Add(new DeviceRecord
                {
                    Id = dev.Id.Value,
                    TypeId = dev.Type.Id.ToString(),
                    TypeVersion = dev.Type.Version.ToString(),
                    ServerId = dev.ServerId.Value,
                    ParentId = dev.ParentId?.Value,
                    NativeId = dev.NativeId,
                    DisplayName = dev.DisplayName != null ? JsonSerializer.Serialize(dev.DisplayName) : null,
                    VendorName = dev.VendorName,
                    LocationId = dev.LocationId.Value,
                    Geometry = dev.Geometry != null ? JsonSerializer.Serialize(dev.Geometry) : null,
                    Attributes = JsonSerializer.Serialize(dev.Attributes),
                    Tags = dev.Tags.Select(t => t.Value).ToArray(),
                    CustomFields = JsonSerializer.Serialize(dev.CustomFields),
                    UnsupportedCaps = dev.UnsupportedCaps.Select(c => c.ToString()).ToArray(),
                    Enabled = dev.Enabled,
                    Maintenance = dev.Maintenance,
                    Orphaned = dev.Orphaned,
                    RowVersion = dev.Version,
                    CreatedAt = dev.CreatedAt,
                    UpdatedAt = now
                });
            }
            else
            {
                ed.TypeId = dev.Type.Id.ToString();
                ed.TypeVersion = dev.Type.Version.ToString();
                ed.ServerId = dev.ServerId.Value;
                ed.ParentId = dev.ParentId?.Value;
                ed.NativeId = dev.NativeId;
                ed.DisplayName = dev.DisplayName != null ? JsonSerializer.Serialize(dev.DisplayName) : null;
                ed.VendorName = dev.VendorName;
                ed.LocationId = dev.LocationId.Value;
                ed.Geometry = dev.Geometry != null ? JsonSerializer.Serialize(dev.Geometry) : null;
                ed.Attributes = JsonSerializer.Serialize(dev.Attributes);
                ed.Tags = dev.Tags.Select(t => t.Value).ToArray();
                ed.CustomFields = JsonSerializer.Serialize(dev.CustomFields);
                ed.UnsupportedCaps = dev.UnsupportedCaps.Select(c => c.ToString()).ToArray();
                ed.Enabled = dev.Enabled;
                ed.Maintenance = dev.Maintenance;
                ed.Orphaned = dev.Orphaned;
                ed.RowVersion = dev.Version;
                ed.UpdatedAt = now;
                db.Devices.Update(ed);
            }
        }
        await db.SaveChangesAsync(ct);

        // 6. Device Links: explicit upserts.
        var linkKeys = batch.Changes.OfType<RegistryChange.UpsertLink>().Select(c => c.Link.Id.Value).ToHashSet();
        var storedLinks = linkKeys.Count == 0 ? [] : await db.DeviceLinks.AsTracking().Where(r => linkKeys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var link in links.Where(l => linkKeys.Contains(l.Id.Value)))
        {
            if (!storedLinks.TryGetValue(link.Id.Value, out var elink))
            {
                db.DeviceLinks.Add(new DeviceLinkRecord
                {
                    Id = link.Id.Value,
                    Kind = link.Kind.ToString(),
                    FromId = link.From.Value,
                    ToId = link.To.Value,
                    RowVersion = link.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                elink.Kind = link.Kind.ToString();
                elink.FromId = link.From.Value;
                elink.ToId = link.To.Value;
                elink.RowVersion = link.Version;
                elink.UpdatedAt = now;
                db.DeviceLinks.Update(elink);
            }
        }

        // 7. Custom Fields
        foreach (var ucf in batch.Changes.OfType<RegistryChange.UpsertCustomField>().Where(c => customFields.ContainsKey(c.Definition.Id)))
        {
            var cf = customFields[ucf.Definition.Id];
            var ecf = await db.CustomFields.AsTracking().FirstOrDefaultAsync(r => r.Id == cf.Id.Value, ct);
            if (ecf == null)
            {
                db.CustomFields.Add(new CustomFieldRecord
                {
                    Id = cf.Id.Value,
                    Target = cf.Target.ToString(),
                    Key = cf.Key,
                    Label = JsonSerializer.Serialize(cf.Label),
                    Kind = cf.Kind.ToString(),
                    Required = cf.Required,
                    Options = cf.Options.Count > 0 ? JsonSerializer.Serialize(cf.Options) : null,
                    RowVersion = cf.Version,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                ecf.Target = cf.Target.ToString();
                ecf.Key = cf.Key;
                ecf.Label = JsonSerializer.Serialize(cf.Label);
                ecf.Kind = cf.Kind.ToString();
                ecf.Required = cf.Required;
                ecf.Options = cf.Options.Count > 0 ? JsonSerializer.Serialize(cf.Options) : null;
                ecf.RowVersion = cf.Version;
                ecf.UpdatedAt = now;
                db.CustomFields.Update(ecf);
            }
        }

        // 8. Deletions, derived from the before/after diff so that cascades (DeleteServer DeleteDevices,
        // DeleteDevice DeleteChildren, device/location deletion dropping their links) are persisted correctly,
        // in dependency order: links, devices, servers, tags, tag families, custom fields, locations.
        var deletedLinkIds = before.Links.Select(l => l.Id).Except(links.Select(l => l.Id)).Select(id => id.Value).ToList();
        if (deletedLinkIds.Count > 0)
        {
            await db.DeviceLinks.Where(r => deletedLinkIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedDeviceIds = before.Devices.Keys.Except(devices.Keys).Select(id => id.Value).ToList();
        if (deletedDeviceIds.Count > 0)
        {
            await db.Devices.Where(r => deletedDeviceIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedServerIds = before.Servers.Keys.Except(servers.Keys).Select(id => id.Value).ToList();
        if (deletedServerIds.Count > 0)
        {
            await db.Servers.Where(r => deletedServerIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedTagIds = before.Tags.Keys.Except(tags.Keys).Select(id => id.Value).ToList();
        if (deletedTagIds.Count > 0)
        {
            await db.Tags.Where(r => deletedTagIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedTagFamilyIds = before.TagFamilies.Keys.Except(tagFamilies.Keys).Select(id => id.Value).ToList();
        if (deletedTagFamilyIds.Count > 0)
        {
            await db.TagFamilies.Where(r => deletedTagFamilyIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedCustomFieldIds = before.CustomFields.Keys.Except(customFields.Keys).Select(id => id.Value).ToList();
        if (deletedCustomFieldIds.Count > 0)
        {
            await db.CustomFields.Where(r => deletedCustomFieldIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }

        var deletedLocationIds = before.Locations.Keys.Except(locations.Keys).Select(id => id.Value).ToList();
        if (deletedLocationIds.Count > 0)
        {
            await db.Locations.Where(r => deletedLocationIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        }
    }
}
