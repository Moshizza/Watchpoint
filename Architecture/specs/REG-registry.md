# REG — Registry (Servers, Devices, Locations, Tags, Links)

| | |
|---|---|
| Spec id | REG |
| Projects | `src/service/Watchpoint.Registry` |
| Milestone | M1 |
| Tasks | T1.07 (§4–§7), T1.08 (§8) |
| Design docs | [Servers and devices](../../docs/modules/servers-and-devices.md) |

## 1. Purpose and scope

The Registry owns the **configuration of what is supervised**: the site, the location tree,
tags, servers, devices, links between devices, and custom field definitions. It answers
fast in-memory queries and reconciles inventories reported by connections.

Not in scope: current values (STA), connection settings (IRT), drafts and publishing (CFG
wraps registry change batches from M3), rights filtering (RGT applies scopes on top of
registry queries).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, STO, MOD, PIP (publishes change records; from T1.09) | PIP (enrichment), STA, IRT, CMD, ALM, RGT, API, SYN, LIC (device units) |

## 3. Project layout

```
Watchpoint.Registry/
├── Contracts/
│   ├── Site.cs, Location.cs, Tag.cs, TagFamily.cs, Server.cs, Device.cs, DeviceLink.cs, CustomFieldDefinition.cs
│   ├── IRegistryReader.cs, IRegistryWriter.cs
│   ├── RegistryChangeBatch.cs, ChangeContext.cs
│   ├── IInventoryReconciler.cs, InventoryReport.cs, ReconciliationResult.cs
│   ├── RegistryQueries.cs        (filter records)
│   └── RegistryErrors.cs
├── Internal/
│   ├── RegistrySnapshot.cs        immutable in-memory model + indexes
│   ├── RegistrySnapshotStore.cs   current snapshot, loaded once at start-up
│   ├── RegistryReader.cs
│   ├── RegistryWriter.cs          validation + persistence + snapshot rebuild
│   ├── LocationPaths.cs
│   ├── InventoryReconciler.cs
│   └── Storage/RegistryDbContext.cs (+ Postgres subclass, migrations)
├── RegistryModule.cs
└── RegistryLog.cs                 event ids 1500–1599
```

## 4. Domain model

All entities are immutable records in the contract; the writer produces new versions.

```csharp
public sealed record Site(SiteId Id, LocalizedName Name, string TimeZone /* IANA */, long Version)
{ public string? Address { get; init; } public GeoPoint? Coordinates { get; init; } }   // T1.26

public enum LocationKind { Organisation, Site, Building, Floor, Room, Zone, Outdoor, Other }

public sealed record Location(LocationId Id, LocationId? ParentId, LocalizedName Name, LocationKind Kind,
    string Path /* "/<id>/<id>/" from root, ids lowercase */, int Depth, string? TimeZone /* override */,
    string? Address, string? Notes, int SortOrder, long Version)
{   // CustomFields: T3.12e; null in UpsertLocation leaves them as they are. Coordinates: T1.26, the location's own
    public IReadOnlyDictionary<CustomFieldId, WpValue>? CustomFields { get; init; }
    public GeoPoint? Coordinates { get; init; }
}

public sealed record TagFamily(TagFamilyId Id, LocalizedName Name, bool Exclusive /* one tag per object */, long Version);
public sealed record Tag(TagId Id, string Key /* ^[a-z0-9][a-z0-9-]{0,63}$, unique */, LocalizedName Name,
    TagFamilyId? FamilyId, string? Color /* #RRGGBB */, long Version);

public sealed record Server(ServerId Id, TypeRef Type, ConnectionId ConnectionId, ServerId? ParentId,
    string? NativeId, LocalizedName? Name /* user override */, string VendorName, LocationId LocationId,
    IReadOnlyList<TagId> Tags, IReadOnlyDictionary<string, WpValue> Attributes, bool Enabled,
    bool Orphaned, long Version)
{ public string DisplayName(string culture); }   // Name?.Resolve(culture) ?? VendorName

public sealed record Device(DeviceId Id, TypeRef Type, ServerId ServerId, DeviceId? ParentId,
    string NativeId, LocalizedName? Name, string VendorName, LocationId LocationId,
    IReadOnlyList<TagId> Tags, IReadOnlyDictionary<string, WpValue> Attributes,
    IReadOnlyDictionary<CustomFieldId, WpValue> CustomFields, IReadOnlySet<CapabilityId> UnsupportedOptionalCapabilities,
    DeviceGeometry? Geometry, bool Enabled, bool Maintenance, bool Orphaned,
    DateTimeOffset CreatedAt, long Version)
{ public string DisplayName(string culture); }

public sealed record DeviceGeometry(double? Latitude, double? Longitude /* only together */, double? Azimuth /* deg, 0 to < 360 */,
    double? FieldOfView /* deg, > 0 to 360 */, double? Range /* m, > 0 to 10,000 */);   // no member set = no geometry

public enum LinkKind { CameraViews, MemberOf, Controls, Powers, PartOf }
public sealed record DeviceLink(LinkId Id, LinkKind Kind, DeviceId From, DeviceId To, long Version);

public enum CustomFieldTarget { Device, Server, Location }
public sealed record CustomFieldDefinition(CustomFieldId Id, CustomFieldTarget Target, string Key,
    LocalizedName Label, CustomFieldKind Kind, bool Required, IReadOnlyList<string> Options /* Enum only */, long Version);
public enum CustomFieldKind { String, Int, Decimal, Bool, Date, Enum }
```

**Coordinates (T1.26).** Latitude and longitude of the site and of a location, both or none, in the bounds of a device's geometry, without an altitude. The point
of a place is its own; without, that of the nearest location around it that has one; without any, that of the site; else there is none. A deleted or cleared
point changes nothing in what was published with a copy of it (AUT §6). The address stays text: nothing looks it up.

**Look (#937).** `Site.Appearance` names the skin of the site (UIC §9.1); null is the standard look. The names are those of `src/ui/packages/ui/src/skins.json`,
which is part of the module, so that the server and the clients know the same ones. A write with a name that is not among them is refused, but only when it is new:
one that is stored already stays, and the clients show the standard look for it. What cannot be read in the column is no look, never a reason not to start.

**Colours of the site (#937).** On top of its skin a site can choose 19 colours, each for dark and for light: `ground`, `side`, `bar`, `list` and `panel`
(the areas of the screen, UIC §9.1), `state-<state>` and `prio-<band>`. There are no others, and only `#rrggbb`. `SiteColours` checks what is new: text on an
area, and the text of states, needs a contrast of 4.5 : 1, signs and borders of controls 3 : 1, on everything they can lie on under that skin; else
`registry.site.colour_unreadable` at the colour. It is checked in a draft, and again by the write against what is published then. Another skin makes every
colour new. A colour that was published already and cannot be used any more (an update has changed the skin) is not refused; the clients and the reports show
the colour of the skin in its place. The clients judge by the same rules (`colours.ts`); `own-colours.json` has the cases that both sides are tested with.
The colours have a column of their own, so a node of the version before them, which writes only what it knows, does not delete them.

**Custom fields** (T3.12b; locations T3.12e). Definitions are for the whole site, not per device type; devices and locations carry values, nothing
carries those of the target `Server` yet. Values are kept by definition id, so a key can be
renamed; documents and the API name a field by its key. The registry checks what a change writes:

| Kind | Value | Rule |
|---|---|---|
| `String` | `str` | not blank, at most 1,000 characters |
| `Int`, `Decimal`, `Bool` | `int`, `dec`, `bool` | |
| `Date` | `str` | a calendar date `yyyy-MM-dd`, without a time zone |
| `Enum` | `str` | one of `Options`: 1 to 200, unique, at most 100 characters each |

A value stored before and not written by the change is not checked, so nothing old blocks a reconcile. `Required` is a rule for people: the
publish of a device document asks for the value (CFG §4), the registry never does, because an integration that discovers a device cannot know it.
There are no default values. The values count as configuration; without configuration rights those of a device are seen where the
device itself is shown, those of a location not at all.
Custom fields are no place for personal data. `Server.CustomFields` holds what an integration reports about a server, by its own keys: another thing.

Invariants (validated by the writer, each with an error code in §9):

| # | Invariant |
|---|---|
| R1 | Exactly one `Site`, whose id is the installation's `Site:Id` (HST §4); created at first start from settings or the dev seed (see *Site identity* below) |
| R2 | Location tree: one root (kind `Organisation` or `Site`), no cycles, depth ≤ 10, sibling names unique (NameRules comparison) |
| R3 | `Tag.Key` unique; tag in an exclusive family → an object holds at most one tag of that family |
| R4 | `Server.Type` and `Device.Type` resolve in MOD with role `server` / `device` |
| R5 | `(ServerId, NativeId)` unique among devices of a server; `(ConnectionId, NativeId)` unique among servers |
| R6 | Device parent belongs to the same server; parent type's `AllowedChildTypes` admits the child type; no cycles; depth ≤ 4 |
| R7 | Server parent belongs to the same connection; depth ≤ 3 |
| R8 | Attributes valid for the type (MOD `ValidateAttributes`); custom fields valid for their definitions |
| R9 | Link endpoints exist; `CameraViews.From` has capability `videoSource` (from M6; until then any device); no duplicate (kind, from, to) |
| R10 | Every device/server has a location |

**Site identity (R1).** The host passes `Site:Id` (a v7 uuid generated at first start and written back to
`watchpoint.json`, HST §4) to `AddWatchpointRegistry(SiteId)`. Without a site row the snapshot holds the default
site (`Default Site`, `UTC`) with that id, and the first `UpdateSite` (the dev seed's `site` section, HST §9, or the
API) writes the row with it; the Identity token issuer `urn:watchpoint:site:<Site:Id>` (IDN §6.2) and the
site row therefore name the same id. When a row already exists with another id (installations created before
`Site:Id` existed, or a node whose `watchpoint.json` was edited), **the stored row wins**: it is the id the
installation's data and the other nodes of the site refer to, and a single node's settings file must not rewrite
the shared database. The Registry keeps the row, logs event 1504 once at load naming both ids, and the operator
sets `Site:Id` to the stored id (every node of the site carries the same `Site:Id`). Because the node would
issue tokens for a site the other nodes do not recognise, the mismatch is **not** silent: the Registry's `ready`
health check stays unhealthy with reason `siteId` (the node serves no traffic and, in a cluster, does not join,
CLU-U-081), and System health shows the item `configuration.site.<node>` with both ids and what to do (HLT §5), until `Site:Id` is corrected and the node restarted (2026-11 review, D12; implemented in T1.07c).

## 5. Public contract — reading

```csharp
public interface IRegistryReader
{
    long Revision { get; }                                     // increments with every applied batch
    Site Site { get; }
    Result<Location> GetLocation(LocationId id);
    IReadOnlyList<Location> GetLocationTree();                 // ordered by Path, SortOrder
    IReadOnlyList<Location> GetAncestors(LocationId id);       // root first
    Result<Server> GetServer(ServerId id);
    Result<Device> GetDevice(DeviceId id);
    Result<Device> FindDeviceByNativeId(ServerId server, string nativeId);
    IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection);
    IReadOnlyList<Device> GetChildren(DeviceId parent);
    IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both);
    Result<DeviceLink> GetLink(LinkId id);
    Page<Device> QueryDevices(DeviceQuery query, PageRequest page);
    Page<Server> QueryServers(ServerQuery query, PageRequest page);
    IReadOnlyList<Tag> GetTags();
    Result<Tag> GetTag(TagId id);
    IReadOnlyList<TagFamily> GetTagFamilies();
    IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target);
    DeviceEnrichment GetEnrichment(DeviceId id);               // used by PIP (cached, see §7.2)
    event EventHandler<RegistryChangedEventArgs>? Changed;
}

public enum LinkDirection { Both, Outgoing, Incoming }         // Outgoing: device is From; Incoming: device is To

public sealed record DeviceQuery(
    IReadOnlyList<ServerId>? Servers = null, IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<TypeId>? Types = null /* includes descendants via IsA */, IReadOnlyList<Category>? Categories = null,
    IReadOnlyList<CapabilityId>? Capabilities = null, IReadOnlyList<TagId>? TagsAll = null,
    IReadOnlyList<TagId>? TagsAny = null, string? Text = null /* name, vendor name, native id; case/diacritic-insensitive contains */,
    bool? Enabled = null, bool? Maintenance = null, bool? Orphaned = null, DeviceId? Parent = null,
    bool RootsOnly = false, IReadOnlySet<DeviceId>? Within = null /* RGT visible set */, SortSpec? Sort = null);
// Sort fields: name (display name in culture), type, location, createdAt. Default name asc.
// Types match descendants through the type catalog's lineage (exact id without a catalog); Categories and
// Capabilities need the catalog (no match without one). Within is applied by callers from RGT (M3); M1 passes null.
// Aligned in T1.19 (the code's ServerQuery keeps its single-value T1.07 shape).
```

**Pages of devices.** The order of all devices is worked out once for a revision and a sort, and kept with the snapshot (the default one, and at most three
others); a first page that holds all that match sorts only those. The cursor holds the place in the order: the sort keys and the id of the last device. The
next page goes on there, also when that device was renamed or deleted meanwhile. A cursor that cannot be read begins at the beginning.
100,000 devices in pages of 1,000: 0.2 s for the first reading of a revision, 15 ms for the next.

## 6. Public contract — writing

```csharp
public interface IRegistryWriter
{
    Task<Result> ApplyAsync(RegistryChangeBatch batch, ChangeContext context, CancellationToken ct);
    event EventHandler<RegistryChangedEventArgs>? Changed;   // in-process, after the snapshot swap
}

public sealed record ChangeContext(UserId? Actor, string Origin /* "api", "integration:<connId>", "import:<connId>", "seed", "publish:<changeSetId>" */,
    ChangeSetId? ChangeSet, string? Comment);

public sealed record RegistryChangeBatch(IReadOnlyList<RegistryChange> Changes);

public abstract record RegistryChange
{
    public sealed record UpsertLocation(Location Location, long? ExpectedVersion) : RegistryChange;   // Path/Depth computed by writer
    public sealed record DeleteLocation(LocationId Id, LocationId? ReassignTo, long? ExpectedVersion) : RegistryChange;
    public sealed record UpsertTag(Tag Tag, long? ExpectedVersion) : RegistryChange;
    public sealed record DeleteTag(TagId Id) : RegistryChange;
    public sealed record UpsertTagFamily(TagFamily Family, long? ExpectedVersion) : RegistryChange;
    public sealed record UpsertServer(Server Server, long? ExpectedVersion) : RegistryChange;
    public sealed record DeleteServer(ServerId Id, bool DeleteDevices) : RegistryChange;
    public sealed record UpsertDevice(Device Device, long? ExpectedVersion) : RegistryChange;
    public sealed record PatchDevice(DeviceId Id, DevicePatch Patch, long? ExpectedVersion) : RegistryChange;  // bulk edits
    public sealed record DeleteDevice(DeviceId Id, bool DeleteChildren) : RegistryChange;
    public sealed record UpsertLink(DeviceLink Link) : RegistryChange;
    public sealed record DeleteLink(LinkId Id) : RegistryChange;
    public sealed record UpsertCustomField(CustomFieldDefinition Definition, long? ExpectedVersion) : RegistryChange;
    public sealed record DeleteCustomField(CustomFieldId Id, long? ExpectedVersion) : RegistryChange;
    public sealed record UpdateSite(Site Site, long? ExpectedVersion) : RegistryChange;
}

public sealed record DevicePatch(Optional<LocalizedName?> Name, Optional<LocationId> Location,
    Optional<IReadOnlyList<TagId>> TagsSet, IReadOnlyList<TagId>? TagsAdd, IReadOnlyList<TagId>? TagsRemove,
    Optional<bool> Enabled, Optional<bool> Maintenance, Optional<IReadOnlyDictionary<string, WpValue>> AttributesMerge,
    Optional<IReadOnlyDictionary<string, WpValue>> CustomFieldsMerge /* by key */, Optional<DeviceGeometryPatch?> GeometryMerge);
public sealed record DeviceGeometryPatch(Optional<double?> Latitude, Optional<double?> Longitude, Optional<double?> Azimuth,
    Optional<double?> FieldOfView, Optional<double?> Range);
// Optional<T> is a Kernel-style "set or not set" wrapper defined in this module (HasValue + Value).
// Name: a null value clears the user override. Tags: TagsSet first, then TagsAdd, then TagsRemove.
// AttributesMerge, CustomFieldsMerge: WpValue.Null removes the key (JSON Merge Patch null), a key left out stays. GeometryMerge: the same
// per member; a null value clears the geometry. Unsupported capabilities change through UpsertDevice. Aligned in T1.19, T3.12b.

public sealed record EntityChange(string Entity /* "device" … */, Guid Id, ChangeKind Kind /* Created, Updated, Deleted */);

// The transactional outbox (T1.09b): written by the writer in the batch transaction, read by PIP's outbox publisher (PIP §5.5).
public interface IRegistryOutbox
{
    Task<IReadOnlyList<RegistryOutboxRecord>> ReadUnsentAsync(int limit, CancellationToken ct);   // oldest first, revision order
    Task MarkSentAsync(long revision, CancellationToken ct);                                      // after the log acknowledged
    Task<int> DeleteSentBeforeAsync(DateTimeOffset threshold, CancellationToken ct);              // bounded retention; never unsent rows
    Task WaitForRecordsAsync(CancellationToken ct);   // completes when this node committed a record since the previous wait (signal, not queue)
}
public sealed record RegistryOutboxRecord(long Revision, DateTimeOffset CreatedAt, ChangeContext Context, IReadOnlyList<EntityChange> Changes);
```

`ApplyAsync` semantics:

0. **Take the revision** (T9.02n): the row of table `revision` is locked first, until the transaction ends, so the writes of all nodes come
   one after the other. When it is not the revision of this node's snapshot, another node wrote: its changes are read in the same
   transaction and put in force (§7.1) before anything is checked, so nothing is decided or written on top of old data. A node that
   waits longer than 10 s for the row, or whose transaction the database ends because of another one at any later step (STO §7.5), gets `registry.write.busy`; nothing is written and the same request can be sent again
   (how long a publish holds it: below).
1. Validate the whole batch against the **current snapshot plus earlier changes of the same
   batch** (so a batch can create a location and a device in it). Collect all errors
   (Validation error with field errors whose paths are `/changes/<index>/…`).
   - 1a. **The connection of a new server or device must be stored** (#893). `IRegistryConnectionCheck` (below; the integration runtime implements it)
     is asked in the transaction, after step 0. A deletion of a connection takes the revision too, so it is either committed and seen here, or it comes
     later and takes what is written here with it. No other lock is needed. If the connection is gone: `registry.connection.not_found`, nothing is written.
     What exists already can still be changed. Asked for the origins that create servers and devices: `integration:`, `import:`, `publish:` and `api`
     (`POST /registry/batch`), and for `script:`. Whoever else begins to create them is added to the list in `RegistryWriter` and here.
   - 1b. **The servers of scripts belong to their script** (T8.04, SCR §8). The origin of what a script writes is `script:<its id>`, and the connection of its server, of the type `virtual.server`, is the script.
     Only that origin makes such a server and puts devices there, and only while the script is published (scripting answers 1a for it; without an answer it is refused). A script changes nothing but that server
     and its devices. Everybody else may give them names, tags and the like or switch them off, and moves no device into or out of such a server. What breaks this is refused with `registry.connection.not_found`.
2. Optimistic concurrency: `ExpectedVersion` (when given) must equal the current version,
   else `common.version.conflict` (args `entity`, `id`, `expected`, `actual`). A server or device written with an expected
   version above 0 that is deleted meanwhile is not brought back: `registry.server.not_found`, `registry.device.not_found` (#872).
3. Persist in **one database transaction** (registry schema). Versions incremented by one
   per modified entity. In the same transaction the persisted **revision** (§10, table
   `revision`) is incremented by one and the `registry.changed` record of the batch — revision,
   commit time, `ChangeContext` and the `EntityChange` list — is written to the **outbox** table
   (§10). `EntityChange` lists the entities named by the batch (for a link: its source device).
   A rejected batch takes no revision and writes no record. The revision therefore increases by
   one per committed batch, survives restarts and is never reused. The outbox row also says **everything the batch wrote** (`touched`,
   ids by kind), what it named and what followed from it: that is what the other nodes read again. It is `null` above 2,000 ids.
4. Build a new snapshot (incremental: copy-on-write of changed indexes), swap atomically.
5. Signal the outbox (`IRegistryOutbox.WaitForRecordsAsync` completes) and raise `Changed`
   in-process. The record reaches the event log (stream `WP_CFG`, PIP §5.3) through the pipeline
   module's **outbox publisher** (PIP §5.5), in revision order, at least once: the caller never
   waits for the log, and a node stop or a log outage after the commit loses nothing. Without the
   pipeline module the records stay in the outbox (unsent rows are never deleted).
6. Deleting a location with children or objects: requires `ReassignTo` (objects and child
   locations move there) else `registry.location.not_empty`.
7. Deleting a server: `DeleteDevices=false` and devices exist → `registry.server.not_empty`.
8. Deleting a device with children: `DeleteChildren=false` → `registry.device.has_children`.
   Links of deleted devices are deleted.
9. A custom field definition: key, name, `Required`, the order of the options and new options are free. Another kind or target while
   devices or locations keep a value, or without an option that they still have → `registry.custom_field.in_use` with their number; the batch may
   change those values itself. Deleting a definition deletes its values on all devices and locations in the same transaction (their versions go up).

**A draft document and a direct patch differ:** in a `registry.device` document the member `customFields` is the whole set (a key left out is
removed; a document without the member changes nothing). In a direct patch only `null` removes, a key left out stays.

Size limits, checked before the transaction commits: 10,000 changes per batch, and the serialised
`registry.changed` record of the batch (PIP §5.3) must fit the log's record limit (`Log` max message size
minus the envelope headers, 1 MB by default). Either breach rejects the whole batch with
`registry.batch.too_large` (args `max`, and `bytes` for the record size); nothing is written (T1.09c).
The record size is exact, not estimated: inside the transaction, once the revision is taken and before any
row is written, the writer measures the record through `IRegistryRecordLimit` (below), which the pipeline
module implements with the publisher's own envelope and codec (header block with the optional `traceparent`
header included, so the largest message the publisher can send). A refused batch is rolled back and takes no
revision. Without the pipeline module nothing implements the limit and nothing is checked (records are never
published then).

```csharp
// Implemented by PIP (PIP §5.5); REG never references PIP.
public interface IRegistryRecordLimit
{
    int MaxBytes { get; }                          // Log:MaxMessageSize
    int Measure(RegistryOutboxRecord record);      // exact size of the message the publisher would append
}
```

```csharp
// Implemented by IRT, which owns the connections, and by SCR for what scripts create; REG never references them. Without the first nothing is asked.
public interface IRegistryConnectionCheck
{
    bool Answers(string origin);   // not for scripts unless an implementation says so
    Task<ConnectionId?> FindMissingAsync(IReadOnlyCollection<ConnectionId> ids, DbConnection connection, DbTransaction transaction, CancellationToken ct);
}
```

Writes are serialised by a single async lock per node (writes are rare; correctness first), and between nodes by the revision row (step 0).

**Publish transaction (CFG §7.1, T3.02).** The writer also implements `IRegistryTransactionalWriter.PrepareAsync(batch,
context, connection, transaction)`: the same staging, invariants, revision, record-size check and outbox record as
`ApplyAsync`, persisted through the caller's connection and transaction of the configuration database without committing.
The returned `IPreparedRegistryBatch` exposes the staged registry (`Staged`, for the new versions and documents);
`Complete()` after the commit swaps the snapshot, invalidates the enrichment, signals the outbox and raises `Changed`;
`Abort()` after a rollback forgets the batch. The writer's gate is held from the prepare until one of them, so other
writes wait for the publish.

**How long the others wait (#901).** Every check stays inside the hold, on the registry as it is then. What grew with the size of the site for each change was taken out: the rows a batch changes are
read together, one question for each kind (the ids go as one array, at most 10,000, so there is no limit of parameters to respect), and the base version of each row is still compared; new locations are
saved together for each level of the tree, parents first; what a deletion asks (children, devices, links) is looked up once for the batch (`StagedTree`) and
again after any change that can alter the answer, so a change always sees those before it. Measured with 100,000 devices and 10,000 changes in one publish, one node with its database on the same machine,
while somebody else writes all the time:

| 10,000 | Held before | Held now | Longest wait of another write now |
|---|---|---|---|
| devices created | 16.3 s | 6.9 s | 7.5 s |
| devices renamed | 16.3 s | 6.6 s | 7.0 s |
| devices deleted | 34.9 s | 2.0 s | 2.5 s |
| locations created | 279 s | 4.5 s | 4.8 s |
| locations renamed, 30,000 in the site | more than 200 s | 5.6 s | 6.3 s |
| locations deleted | not measured | 4.2 s | 4.6 s |

A write on the same node waits and then goes on. On another node it waits up to 10 s (step 0), and the answer says why and for how long; nothing of it is written, and it can be sent again. On a slower
machine a publish of this size can hold longer than that. The checks before the hold (CFG §7.1 step 2) do not make anybody wait.

**Deletion of a connection (IRT §7.1, #894).** Two more calls work in the caller's transaction. `CountOfConnectionAsync` locks the revision row (step 0) and
counts the servers and devices of a connection as the transaction sees them, so nobody adds one until it ends; it does not take the writer's gate, which the
publish that asks may hold. `DeleteDiscoveredAsync` deletes the connection's rows of `discovered_items`, locked by native id as an import by a draft does.
The page's deletion takes these rows before the revision, a publish after it. When both delete the same connection at once on two nodes, the database ends one of
them (`40P01`); like a lock that is held too long, that is `registry.write.busy`, with nothing written: the connection runs on, or the draft is open again.

## 7. Internal design

### 7.1 Snapshot

`RegistrySnapshot` holds immutable dictionaries (`System.Collections.Immutable` or frozen
collections rebuilt incrementally): by id for every entity; `(serverId, nativeId) → deviceId`;
`connectionId → servers`; `parentId → children`; `locationId → devices`, `locationId →
subtree ids` (by parent, §7.3); `tagId → devices`; `typeId → devices`; links by endpoint.
Text search uses a precomputed normalised search key per device (display names in all
cultures + vendor name + native id; lower-case, diacritics removed).

The snapshot is loaded once, asynchronously, by the start-up task `Registry: load` (phase `Schema`, order 5: after the
migrations, before the history start and every other reader), or by a write that comes first. The reads of
`IRegistryReader` are synchronous and never open a connection (STO §5: connections open asynchronously only, #369);
all its queries run in one repeatable-read transaction, so a commit of another node meanwhile is read whole or not at
all, and the writes of this node wait for the load. A read before the load throws `InvalidOperationException`, and the health check reports the node not ready (§12).

**The other nodes (T9.02n).** Every 2 s a node of a cluster compares the revision row with its snapshot (`RegistryFollower`); a node on its
own compares nothing. When another node wrote, it takes the outbox rows after its own revision, reads the rows they name in `touched` by id,
all missed batches together, swaps the snapshot once and raises `Changed` once, with a batch that names every entity that is different
(origin `node`). It reads everything again when a revision is missing (sent rows go after 24 h), when `touched` is `null` (more than
2,000 ids, or written by an older version) or when the revision went back (a restored database); an entity that kept its version is then not
told again, except after a restore. Measured with 50,000 devices: 33 to 42 ms for up to 100 changed devices, 64 ms for 1,900, 196 ms for everything;
the reads go on meanwhile (longest 1.2 ms). When the revision cannot be read, the last state stays in force (logs 1507, 1508); after 60 s health
says so (`configuration.current.<node>`, HLT §5).

A publish asks the registry the same questions as the other parts of the configuration (`ISelfRevisionedPart`, STO §7.4, CFG §7.1): it begins on a
node that has compared, and starts again when another node wrote before its own write got hold of the revision row (§6 step 0). From then on nobody
else can write until it ends.

Whoever meets something this node does not know and cannot wait for the next comparison asks `IRegistryCatchUp` (PIP §7.6, HIS §5): the
comparison begins after the call, and callers at the same time share one.

`IRegistryDeviceCounts` counts the enabled devices that are still there by type from the rows, without this memory: LIC §6 holds the two against each other.

Expected size: 50,000 devices ≈ 60 MB; start-up load ≤ 3 s for 50,000 devices (REG-I-009).

### 7.2 Enrichment cache

`GetEnrichment` returns a cached `DeviceEnrichment`, invalidated per affected device on
change (location rename invalidates all devices of the subtree). Must be O(1) on hits;
called by PIP on every observation.

### 7.3 Location paths

`Path` = `"/" + string.Join("/", ancestorNames + ownName)`, with the default names; `Depth` is the number of ancestors. Both follow from the
parents alone (#919): when all changes of a batch are staged, one walk from the root down gives every location its path and depth, and those that
changed are saved in the same transaction. Halfway through a batch two locations can have the same path (two swap their names), so nothing is
looked up by it, and a name can hold a `/`: what is below a location is found by `ParentId`, also in a query for the devices of a location.

A location that a batch does not name but whose path or depth changed goes up by **one** version, however many above it changed. One that the
batch names itself is compared with its version before the batch and goes up by one for that change: a building and a room in it, both
renamed in one draft, are no conflict. The record of the batch lists the locations it names (§6 step 3), `touched` the others too.
A path that an older version stored wrongly is put right by the next batch that changes any location.

Measured in a unit test (SQLite in memory, 30,000 locations, one batch), before and after: 10,000 locations without others in them renamed
2.3 s and 2.1 s, 10,000 with one in each 26.9 s and 5.3 s.
On PostgreSQL (container, 30,000 locations, twice): 3.3 to 3.5 s and 3.3 to 3.7 s, with one in each 13.1 to 14.3 s and 6.5 s.

## 8. Inventory reconciliation (T1.08)

Connections report what their server contains (INT `Describe` / discovery). The reconciler
compares it with the registry. Connectors report an INT `InventorySnapshot`
(`InventoryServerItem`, `InventoryDeviceItem`, `InventoryLinkItem`); the integration runtime
(IRT, T1.16) maps it to the `InventoryReport` below before calling the reconciler.

```csharp
public interface IInventoryReconciler
{
    Task<Result<ReconciliationResult>> ReconcileAsync(ConnectionId connection, InventoryReport report,
        ReconcileOptions options, CancellationToken ct);
    Task<IReadOnlyList<DiscoveredItem>> GetDiscoveredAsync(ConnectionId connection, DiscoveredStatus? status, CancellationToken ct);
    Task<Result> ImportAsync(ConnectionId connection, ImportRequest request, ChangeContext ctx, CancellationToken ct);
    Task<Result> SetIgnoredAsync(ConnectionId connection, IReadOnlyList<string> nativeIds, bool ignored, CancellationToken ct);
}

public sealed record InventoryReport(IReadOnlyList<InventoryServer> Servers, IReadOnlyList<InventoryDevice> Devices, bool IsComplete);
public sealed record InventoryServer(string NativeId, string? ParentNativeId, TypeRef Type, string VendorName,
    IReadOnlyDictionary<string, WpValue> VendorAttributes);
public sealed record InventoryDevice(string NativeId, string ServerNativeId, string? ParentNativeId, TypeRef Type,
    string VendorName, IReadOnlyDictionary<string, WpValue> VendorAttributes,
    IReadOnlySet<CapabilityId> UnsupportedOptionalCapabilities,
    IReadOnlyList<InventoryLink> Links /* by native ids */);
public sealed record InventoryLink(LinkKind Kind, string ToNativeId, string? ToServerNativeId);

public sealed record ReconcileOptions(bool AutoImportNew, LocationId DefaultLocation)
{
    public IProgress<InventoryProgress>? Progress { get; init; }   // told at the start and after each part (#872)
}
public sealed record InventoryProgress(int Devices, int DevicesTotal, int Links, int LinksTotal)   // what is in already counts as done
{
    public InventoryLeftOut? LeftOut { get; init; }   // so far; also of a report that ends with a failure
}
public sealed record ReconciliationResult(int Unchanged, int Updated, int Orphaned, int Restored,
    int NewDiscovered, int Imported, IReadOnlyList<ReconcileWarning> Warnings)
{
    public InventoryLeftOut? LeftOut { get; init; }   // null when nothing was refused (#872)
}
public sealed record InventoryLeftOut(int Refused, int Dependent, IReadOnlyList<InventoryRefusal> First /* at most 10 */);
public sealed record InventoryRefusal(string NativeId, string Name, Error Reason);
```

Algorithm (per connection):

1. Servers: match by `(connectionId, nativeId)`. New → created automatically (servers are
   always imported; default location = connection's location). Existing → update
   `VendorName`, vendor attributes (keys declared by the type as vendor-managed: attributes
   with `x-wp-vendor: true` in the type schema), parent. Missing → it stays as it is and is never
   deleted; a complete report marks all its devices (step 2), which is what a person sees of it. A server has no `Orphaned` (#872).
2. Devices: match by `(serverId, nativeId)`.
   - Existing: update `VendorName`, vendor attributes, `UnsupportedOptionalCapabilities`,
     type **minor/patch** upgrade (same major) — a major type change produces a warning
     `registry.reconcile.type_major_change` and no change. Never changes user fields (`Name`,
     `Location`, `Tags`, `Enabled`, `Maintenance`, custom fields).
   - Was orphaned and is present again → `Orphaned = false` (counted `Restored`).
   - Missing from a complete report → `Orphaned = true`. **Never deleted automatically.**
   - New: if `AutoImportNew` → created (location = parent's location or `DefaultLocation`);
     else upserted into the **discovered items** list with status `new` (or left `ignored`
     if previously ignored). With `AutoImportNew` too, an `ignored` one is not created, nor what is under it (that stays
     `new`): the parent of a device is never set later.
3. Links reported by native ids are created/updated for imported devices; unresolved peers
   → warning. A link of a kind that the registry does not know is left out: `registry.reconcile.link_kind_unknown`, once for each
   kind with their number.
4. All registry changes go through `IRegistryWriter.ApplyAsync` in **parts** (Origin
   `integration:<connId>`, #872), so an inventory may be larger than one batch and one record of the log (§6):
   - Order: servers and then devices, each after its parent; devices that are missing; links. A circle of parents is cut.
   - A part has at most 2,000 changes, the number of ids that other nodes read one by one. One that is refused with
     `registry.batch.too_large` is halved, and the smaller size is kept for the rest of the report. One item that is
     too large alone is left out like any refused one (below), and the size is that of the beginning again.
   - Each part is made from the registry as it is then. When somebody else wrote between that and the write and the
     part is refused, it is made again, at most 5 times: their change stays, and a device they deleted
     is treated as in any report: a new one.
   - A part that is refused for what is in it (`Validation`, `Unprocessable`, `NotFound`) is halved until the refused server, device
     or link is found. That one is left out with what hangs on it (servers and devices under it, its links) and the rest goes on;
     it is `new` on the list of discovered items. After 100 of them the report ends with `registry.reconcile.too_many_refused`.
     The log names each one once (1512), not with every report. Measured on PostgreSQL: 99 refused ones spread over 20,000 new devices make
     the import 38 s long; the next report takes 5 s.
   - A part that is refused for another reason (the database, another node) ends the report. What is written stays and the next report goes on from there,
     because what is in already is no change. Missing devices come after all reported ones, so a report that ended before does not
     mark any.
   - Cancelled between two parts, it ends in the same way (IRT §7.4).
   - A part for a connection that another node deleted meanwhile (§6 step 1a) ends the report with `registry.connection.not_found` and one line in the log
     (1513). It is not tried again, and the list of discovered items is not written. An import by hand ends in the same way (#893).
   - The discovered items are written after the last part, also when one was refused: what is not in yet is `new` there.
5. Partial reports (`IsComplete=false`, e.g. incremental notifications) never orphan anything.

Discovered items table (§10) keeps `first_seen`, `last_seen`, proposed type, vendor name,
parent, and status `new | ignored | imported`. `ImportAsync` takes selected native ids with
optional name/location/tag overrides and creates devices (children follow their parent
unless excluded). It is written in the parts of step 4, with the same rules for what is refused (#885), and origin `import:<connId>`:

- Rights and approval are asked for the whole selection before the first part: who may not import all of it imports nothing. The rights are asked
  again for each part: a device goes where its parent is by then. Where the person may not write there, the import ends with `common.forbidden`.
- After each part its items are `imported` and it is recorded for who asked, so `GET …/discovered/counts` says how far an import is, on every node.
- The answer has how many are in, how many were refused with the first 10 reasons, and how many were left out with them.
- When it ends early (another node writes, the database, the page is closed) what is written stays; the same request goes on from there. A device that is
  registered already is not touched.

The list follows the registry and the last complete report (T3.02i): a device that is registered is `imported`, one that was deleted and is still reported is
`new` again, and what a complete report does not have is taken off, unless it is `ignored`. `IDiscoveredDevices` gives the discovered devices to whoever imports
them in a transaction of their own (CFG §4): `FindAsync`, and `TakeAsync`, which locks them and sets them to `imported` in that transaction.

## 9. Errors

| Code | Kind | Args | Invariant |
|---|---|---|---|
| `registry.write.busy` | Conflict | — | §6 step 0: another write was in the way, on this node or another; the same request can be sent again |
| `registry.site.not_initialised` | Unavailable | — | R1 (reserved; not reachable through `IRegistryWriter`/`IRegistryReader`, which always expose the default site per R1's note — kept for a future caller that must distinguish an uninitialised installation) |
| `registry.location.not_found` / `server.not_found` / `device.not_found` / `tag.not_found` / `link.not_found` / `custom_field.not_found` / `tag_family.not_found` | NotFound | `id` | |
| `registry.connection.not_found` | NotFound | `id` | §6 step 1a: the connection was deleted meanwhile |
| `registry.location.cycle` | Validation | | R2 |
| `registry.location.too_deep` | Validation | `max` | R2 |
| `registry.location.duplicate_name` | Validation | `name` | R2 |
| `registry.location.not_empty` | Conflict | `children`, `objects` | §6 |
| `registry.location.root_immutable` | Validation | | Root cannot be moved or deleted |
| `registry.tag.duplicate_key` | Validation | `key` | R3 |
| `registry.tag.family_exclusive` | Validation | `family` | R3 |
| `registry.type.invalid_role` | Validation | `typeId`, `expectedRole` | R4 (the type resolving is checked first; an unknown type returns MOD's own `model.type.not_found` instead, since R4 says the type "resolves in MOD") |
| `registry.device.duplicate_native_id` | Validation | `nativeId` | R5 |
| `registry.server.duplicate_native_id` | Validation | `nativeId` | R5 |
| `registry.device.parent_invalid` | Validation | `reason` (`otherServer`, `typeNotAllowed`, `cycle`, `tooDeep`) | R6 |
| `registry.server.parent_invalid` | Validation | `reason` (`otherConnection`, `cycle`, `tooDeep`) | R7 |
| `registry.device.has_children` | Conflict | `count` | §6 |
| `registry.server.not_empty` | Conflict | `devices` | §6 |
| `registry.link.invalid` | Validation | `reason` (`sourceNotFound`, `targetNotFound`, `duplicate`, `selfLink`) | R9 |
| `registry.custom_field.in_use` | Conflict | `key`, `target` (`device`, `location`), `count` | §6 step 9 |
| `registry.site.colour_unreadable` | Validation (field) | `ratio`, `needed` | §4 |
| `registry.site.time_zone_moves` | (warning) | `from`, `to` | in drafts (CFG §4) |
| `registry.custom_field.values_deleted` | (warning) | `key`, `target`, `count` | §6 step 9, in drafts (CFG §4) |
| `registry.batch.too_large` | Validation | `max` (change count, T1.07c) and `bytes` (record size, T1.09c) | §6 |
| `registry.discovered.not_found` | NotFound | `nativeId` | §8, in drafts (CFG §4) |
| `registry.discovered.ignored` / `registry.discovered.in_draft` | Conflict | `nativeId` | §8, in drafts |
| `registry.discovered.changed` | Conflict | `nativeId`, `field` (`type`, `serverId`, `parentId`) | §8, in drafts |
| `registry.discovered.parent_missing` | Unprocessable | `nativeId`, `parentNativeId` | §8, in drafts |
| `registry.reconcile.type_major_change` | (warning) | `nativeId`, `from`, `to` | §8 |
| `registry.reconcile.link_kind_unknown` | (warning) | `kind`, `count`, `nativeId` (the first) | §8 |
| `registry.reconcile.too_many_refused` | Unprocessable | `count`, `nativeId` (the first) | §8 |
| `registry.reconcile.link_unresolved` | (warning) | `nativeId`, `toNativeId` | §8 |

R1's valid-timezone check and R8's duplicate-key check have no dedicated code in this
catalogue; they return the generic Kernel codes `common.value.invalid_format` and
`common.value.duplicate`. Custom fields and geometry are reported like attributes (below), at `/changes/<i>/device/customFields/<key>` or `/changes/<i>/location/customFields/<key>`
(an unknown key: `registry.custom_field.not_found`), `/changes/<i>/device/geometry/<member>` and `/changes/<i>/definition/options`. Attribute validation errors come from MOD
(`IValueValidator.ValidateAttributes`, codes `model.value.*`): the writer validates the attributes of every
device a change creates, replaces or merges (`UpsertDevice`, `PatchDevice` with `AttributesMerge`, including
the changes of a reconcile) against the device's type, and returns one `common.validation.failed` whose field
errors carry the paths `/changes/<i>/device/attributes/<key>` of every faulty change of the batch (REG-U-014,
X-REG-MOD-C-002/003). Keys the type's schema does not declare are not rejected.

The `registry.changed` record is stored with the batch (§6 step 3, table `outbox` in §10) and
published by PIP (§5.5); a log outage or a node stop cannot lose it.

## 10. Data (`wp_registry` schema)

| Table | Columns (type) | Keys and indexes |
|---|---|---|
| `sites` | id uuid, name jsonb, time_zone text, address text null, geo_lat double null, geo_lon double null, appearance jsonb null, colours jsonb null, row_version bigint, created_at, updated_at | PK id |
| `locations` | id uuid, parent_id uuid null, name jsonb, kind text, path text, depth smallint, time_zone text null, address text null, geo_lat double null, geo_lon double null, notes text null, custom_fields jsonb null (by definition id; T3.12e), sort_order int, row_version, created_at, updated_at | PK id; FK parent_id → locations; index path (text_pattern_ops); unique (parent_id, name_key) where name_key = normalised default name |
| `tag_families` | id, name jsonb, exclusive bool, row_version, … | PK id |
| `tags` | id, key text, name jsonb, family_id uuid null, color text null, row_version, … | PK id; unique key; FK family_id |
| `servers` | id, type_id text, type_version text, connection_id uuid, parent_id uuid null, native_id text null, name jsonb null, vendor_name text, location_id uuid, attributes jsonb, enabled bool, row_version, … | PK id; unique (connection_id, native_id); FK parent_id, location_id |
| `devices` | id, type_id, type_version, server_id uuid, parent_id uuid null, native_id text, name jsonb null, vendor_name text, location_id uuid, attributes jsonb, custom_fields jsonb (by definition id), unsupported_caps text[], geometry jsonb null (a GeoJSON point of older versions is read as latitude and longitude), enabled bool, maintenance bool, orphaned bool, row_version, created_at, updated_at | PK id; unique (server_id, native_id); FK server_id, parent_id, location_id; index parent_id (#883); index location_id |
| `object_tags` | object_kind text, object_id uuid, tag_id uuid | PK (object_kind, object_id, tag_id); index tag_id |
| `device_links` | id, kind text, from_id uuid, to_id uuid, row_version, … | PK id; unique (kind, from_id, to_id); FK from_id, to_id ON DELETE CASCADE; index from_id (#883), index to_id |
| `custom_fields` | id, target text, key text, label jsonb, kind text, required bool, options jsonb null, default_value jsonb null (unused since T3.12b, dropped one release later), row_version, … | PK id; unique (target, key) |
| `discovered_items` | connection_id uuid, native_id text, kind text (`device`), server_native_id text, parent_native_id text null, type_id, type_version, vendor_name, vendor_attributes jsonb, status text, first_seen, last_seen | PK (connection_id, native_id) |
| `revision` | id int (always 1), value bigint | PK id; `value` is a concurrency token; one row inserted by the migration (value 0; created on first use where the migration did not run) |
| `outbox` | revision bigint, created_at timestamptz, actor uuid null, origin text, change_set uuid null, comment text null, changes jsonb (`[{ "entity", "id", "kind" }]`, the `changes` of the log record), touched jsonb null (everything the batch wrote, for the other nodes, §7.1; T9.02n), sent_at timestamptz null | PK revision; index sent_at. Written in the batch transaction (§6 step 3); `sent_at` set by the pipeline's publisher after the log acknowledged the record (PIP §5.5); sent rows deleted after 24 h (PIP §5.5), unsent rows never |

`connection_id` is a plain uuid (owned by IRT, no cross-schema FK). The rows of `discovered_items` go with their connection, in the same transaction (§6, #894).

Every foreign key has an index that begins with its column (IRT-I-024). Without one, PostgreSQL reads the whole table once for each row that is
deleted in the table it points to: 50,000 devices did not end within the time limit of the database (#883).

## 11. API (owned by REG, framework in API spec)

Reads (M1: any authenticated user; M3: permission `operate.devices.view` + scopes via RGT).

**What a read shows** (T1.09d). By default, what the operator's `operate.devices.view` scope covers, whatever else
the user holds; an object that is not visible answers like one that does not exist (404). With
`?view=configuration` (locations, tags, tag families, servers, children, links) everything, whatever the scope of
the configuration grant; it needs one of `config.registry.view`, `config.rights.view`, `config.alarms.view`,
`config.integrations.view` (else 403). The configuration pages and pickers ask for it, the operation side never
does. A user with only configuration permissions gets empty default lists, not 403. These answers carry
`Cache-Control: private, no-store`.

| Read | Default view |
|---|---|
| `site` | the same for everyone with `operate.devices.view` |
| `locations`, `locations/{id}` | covered by a grant or holding a visible device, and the way there; `customFields` (by key) only with `view=configuration` |
| `servers`, `servers/{id}` | servers of visible devices and their parent servers |
| `tags`, `tag-families` | tags of visible devices; families of those tags |
| `devices`, `devices/{id}` | visible devices |
| `custom-fields` | definitions, never a value: the same for everyone who sees devices or configures |
| `devices/{id}/children` | the device visible; visible children |
| `devices/{id}/links` | the device visible; links with both ends visible |
| `connections/{id}/discovered`, `…/discovered/counts` | configuration data: `config.integrations.view` |

The sets of locations, servers and tags are computed once per visible set and registry revision.
A new read must state its rule here and in `REG-I-019`.

| Method and path | Description |
|---|---|
| `GET /api/v1/site` | Site |
| `GET /api/v1/locations` | Whole tree (flat list ordered by path) |
| `GET /api/v1/locations/{id}` | One location with ancestors |
| `GET /api/v1/tags`, `GET /api/v1/tag-families` | |
| `GET /api/v1/custom-fields?target=` | Definitions of custom fields (`device`, `server`, `location`; all without `target`), ordered by target and key |
| `GET /api/v1/servers?connection=&location=&text=&limit=&cursor=` | (`type` waits for `ServerQuery` to have a type filter) |
| `GET /api/v1/servers/{id}` | |
| `GET /api/v1/devices?server=&location=&type=&category=&capability=&tag=&anyTag=&text=&enabled=&maintenance=&orphaned=&parent=&roots=&id=&sort=&limit=&cursor=` | `location` = subtree; `id` repeats (at most 100 per call) to read named devices, within the caller's scope like the rest of the list |
| `GET /api/v1/devices/{id}` | Includes `displayName` resolved in the caller's culture |
| `GET /api/v1/devices/{id}/children`, `GET /api/v1/devices/{id}/links` | |
| `GET /api/v1/connections/{id}/discovered?status=` | Discovered items |

Writes (M1–M2: permission `config.registry.edit`, administrators only; from M3 these routes
remain for **quick edits** and internally create a draft + publish through CFG):

| Method and path | Body |
|---|---|
| `POST /api/v1/registry/batch` | `RegistryChangeBatch` JSON (`{"changes":[{"op":"upsertDevice","device":{…},"expectedVersion":3}], "comment":"…"}`): each change is its `RegistryChange` record in camelCase plus `op` (the record name, camelCase); `patchDevice` is `{"op":"patchDevice","id":…,"patch":<merge patch as above>,"expectedVersion":…}`; honours `Idempotency-Key` |
| `PATCH /api/v1/devices/{id}` | JSON Merge Patch of `name` (string, `{default, translations}`, or `null` to clear), `locationId`, `tags` (replace), `tagsAdd`, `tagsRemove`, `enabled`, `maintenance`, `attributes` and `customFields` (by key; merge, `null` removes a key), `geometry` (merge per member; `null` clears it) (with `If-Match`); other members → `common.value.not_allowed` |
| `GET /api/v1/connections/{id}/discovered/counts` | `{ "new", "ignored", "imported" }`: how far an import is |
| `POST /api/v1/connections/{id}/discovered/import` | `{ "nativeIds": [...], "overrides": {...} }` → `{ "imported", "leftOut": { "refused", "dependent", "first": [{ "nativeId", "name", "reason" }] } \| null }` |
| `POST /api/v1/connections/{id}/discovered/ignore` | `{ "nativeIds": [...], "ignored": true }` |

Every write a user asks for needs `config.registry.edit` for the places it touches, checked by `IRegistryWriteAuthorizer` (implemented by RGT, rule in RGT §6.2): the batch and the direct
patch before they are applied, the import when it is known where each device goes, `ignore` where the item's server is. What the node does by itself is not asked.
With CFG on the node, a person's write is a publish too (CFG §6.4): the patch is a quick edit, and the batch takes `config.publish`, is refused where a type needs approval, and is audited.
The import of discovered items is treated like the batch; `ignore` changes no configuration and takes the edit permission only. What the node reconciles by itself is no publish.

JSON shape of a device (API):

```json
{
  "id": "0192…", "type": { "id": "ac.door", "version": "1.0.0" }, "serverId": "…", "parentId": null,
  "nativeId": "door-7", "name": { "default": "Main entrance", "translations": {} },
  "vendorName": "DOOR 7", "displayName": "Main entrance",
  "locationId": "…", "tags": ["…"], "attributes": { "heldOpenAfter": "PT60S" },
  "customFields": { "owner": { "k": "str", "v": "Security" } }, "geometry": { "latitude": 48.85, "longitude": 2.35, "azimuth": 90 }, "enabled": true, "maintenance": false, "orphaned": false,
  "createdAt": "2026-11-03T09:00:00.000Z", "version": 3
}
```

## 12. Observability

| EventId | Level | Message |
|---|---|---|
| 1501 | Information | Registry initialized with {DeviceCount} devices across {ServerCount} servers |
| 1502 | Information | Registry batch applied by {Origin}: {Created} created, {Updated} updated, {Deleted} deleted, revision {Revision} |
| 1503 | Warning | Registry optimistic concurrency conflict: {ErrorMessage} |
| 1504 | Warning | The database belongs to site {StoredSiteId}, but this node is set up for site {ConfiguredSiteId} (Site:Id): it does not become ready. … what to do |
| 1505 | Warning | Registry invariant violation: {Rule} - {ErrorMessage} |
| 1506 | Information | Registry changed by another node: revision {From} to {To}, {ChangeCount} changes, everything read: {Everything}, in {DurationMs} ms |
| 1507 | Warning | The registry changes of the other nodes cannot be read: this node goes on with what it has and tries again every 2 s |
| 1508 | Information | The registry changes of the other nodes are read again |
| 1510 | Information | Reconciled connection {ConnectionId}: {Updated} updated, {Orphaned} orphaned, {Restored} restored, {New} new, {Imported} imported |
| 1511 | Warning | Reconcile warning {Code} for {NativeId} |
| 1512 | Warning | Connection {ConnectionId}: {NativeId} ({Name}) is left out of the inventory, the registry refuses it: {Code} {Args}; with the wrong fields and their reasons |
| 1513 (#893) | Information | The import of connection {ConnectionId} ends: the connection was deleted meanwhile |

Metrics (`Watchpoint.Registry`): `watchpoint.registry.devices` (gauge, tags `category`,
`state` = enabled/disabled/orphaned), `watchpoint.registry.apply.duration` (ms),
`watchpoint.registry.revision` (gauge).

Health check (`ready`): snapshot loaded and the stored site id equals `Site:Id` (otherwise unhealthy, reason
`siteId`, §4 R1).

## 13. Security

- Write endpoints require configuration permissions; reads filtered by RGT scopes (M3).
- Text search inputs limited to 200 characters; no raw SQL built from inputs (snapshot
  queries in memory).

## 14. Tests

Unit: `tests/service/Watchpoint.Registry.Tests` (snapshot and writer with an in-memory
persistence fake). Integration: `Watchpoint.IntegrationTests/Registry`.

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| REG-U-001 | U | Site required | Empty registry → `Site` access → `registry.site.not_initialised` |
| REG-U-002 | U | Create location tree | Batch: root, building, floor → paths `/r/`, `/r/b/`, `/r/b/f/`; depths 0,1,2 |
| REG-U-003 | U | Location cycle rejected | Move building under its floor → `registry.location.cycle` |
| REG-U-004 | U | Depth limit | 11 levels → `registry.location.too_deep` |
| REG-U-005 | U | Sibling duplicate names | Two "Floor 1" under same parent (one with different case/accents) → duplicate_name |
| REG-U-006 | U | Move location rewrites descendant paths | Move building B under site 2 → all floors/rooms paths updated; devices' subtree queries follow |
| REG-U-007 | U | Delete non-empty location requires reassign | → `not_empty`; with `ReassignTo` → children and devices moved |
| REG-U-008 | U | Root immutable | Delete root → `root_immutable` |
| REG-U-009 | U | Tag key unique and pattern | Duplicate key → error; `Bad Key` → invalid format |
| REG-U-010 | U | Exclusive tag family | Device with two tags of family "Risk" → `family_exclusive` |
| REG-U-011 | U | Server type must have role server | `ac.door` as server type → `type.invalid_role` |
| REG-U-012 | U | Device native id unique per server | Two devices same server same nativeId → duplicate; same nativeId on different servers → ok |
| REG-U-013 | U | Device parent rules | Parent on other server / disallowed child type / cycle / depth 5 → respective reasons |
| REG-U-014 | U | Attributes validated via MOD | `heldOpenAfter: PT2H` (max PT1H) → field error path `/changes/0/device/attributes/heldOpenAfter` |
| REG-U-015 | U | Batch can reference earlier changes | Create location + device in it in one batch → success |
| REG-U-016 | U | All batch errors collected | Batch with 3 invalid changes → one validation error with 3 field errors |
| REG-U-017 | U | ExpectedVersion mismatch | Update device with stale version → `common.version.conflict` with expected/actual |
| REG-U-018 | U | Versions increment by one per modified entity | |
| REG-U-019 | U | Delete server with devices | `DeleteDevices=false` → `server.not_empty`; true → devices and their links deleted |
| REG-U-020 | U | Delete device with children | → `has_children`; with flag → cascade |
| REG-U-021 | U | Link validation | Missing endpoint → `link.invalid`; duplicate → `link.invalid` reason duplicate |
| REG-U-022 | U | Query by location subtree | Devices in building and floors returned for building id |
| REG-U-023 | U | Query by type includes descendants | `vendor.x.door` returned for type `ac.door` |
| REG-U-024 | U | Text search case- and diacritic-insensitive | "entree" finds "Entrée principale" and native id "ENT-1" |
| REG-U-025 | U | Tags all/any filters | |
| REG-U-026 | U | Paging stable with cursor | 250 devices sorted by name, limit 100 → 3 pages, no duplicates/gaps, even when a device is renamed between pages |
| REG-U-027 | U | `Within` restricts results | Visible set of 5 ids → only those |
| REG-U-028 | U | Display name resolution | Name override fr present → fr; no override → vendor name |
| REG-U-029 | U | Enrichment cache invalidation | Rename location → enrichment of devices in subtree updated; others untouched |
| REG-U-030 | U | Batch size limit | 10,001 changes → `batch.too_large` |
| REG-U-031 | U | Reconcile: new server auto-created | Report with server S → created at connection's location |
| REG-U-032 | U | Reconcile: existing device vendor name updated, user name untouched | |
| REG-U-033 | U | Reconcile: vendor attributes updated, user attributes untouched | attribute with `x-wp-vendor` updated; other attribute unchanged |
| REG-U-034 | U | Reconcile: missing device orphaned on complete report | |
| REG-U-035 | U | Reconcile: partial report never orphans | |
| REG-U-036 | U | Reconcile: orphan restored when back | |
| REG-U-037 | U | Reconcile: new devices go to discovered list when not auto-importing | status `new`, `first_seen` set |
| REG-U-038 | U | Reconcile: ignored items stay ignored | |
| REG-U-039 | U | Reconcile: auto-import places devices at parent's location | |
| REG-U-040 | U | Reconcile: minor type upgrade applied; major change warned | |
| REG-U-041 | U | Reconcile: links by native id created; unresolved → warning | |
| REG-U-042 | U | Reconcile: unsupported optional capabilities recorded | |
| REG-U-043 | U | Import selected discovered items with overrides | names/location/tags applied; children follow parent |
| REG-U-044 | U | Reconcile is idempotent | Same report twice → second run `Unchanged = n`, no writes |
| REG-U-045 | U | Reconcile publishes one batch with origin `integration:<id>` | |
| REG-U-046 | U | Created site carries `Site:Id` | No site row; `AddWatchpointRegistry(siteId)` → `Site.Id == siteId`; an `UpdateSite` writes the row with that id |
| REG-U-047 | U | Stored site row with another id wins | Row with id A, `Site:Id` = B → `Site.Id == A`; one warning 1504 naming A and B; no write |
| REG-U-048 | U | Revision persisted and continued after restart | Two batches → revisions 1, 2; a new writer on the same database applies one → revision 3 (no restart at 1, no reuse); `revision.value` = 3 |
| REG-U-049 | U | Rejected batch takes no revision and writes no record | Batch, stale `ExpectedVersion` batch, batch → outbox revisions 1, 2 |
| REG-U-050 | U | Outbox read in revision order, mark sent, bounded retention | 3 records; `ReadUnsentAsync(2)` → 1, 2; mark 1 and 2 sent (idempotent, unknown revision ignored) → unsent [3]; 25 h later `DeleteSentBeforeAsync(now − 24 h)` deletes 2, never the unsent one; a record sent just now is kept |
| REG-U-051 | U | Commit signals a waiting publisher once | `WaitForRecordsAsync` pending until a batch commits; two commits before the next wait complete it once, nothing more pending |
| REG-U-052 | U | Batch whose `registry.changed` record exceeds the log limit is refused before commit | Record limit set to 64 KB, batch of changes serialising to > 64 KB → `registry.batch.too_large` with `bytes`; no row, no revision, no outbox row |
| REG-U-053 | U | Site id mismatch keeps the node not ready | Row with id A, `Site:Id` = B → `ready` unhealthy, reason `siteId`; with `Site:Id` = A → healthy |
| REG-U-068 | U | Record exactly at the log limit is committed, one byte over is refused | Limit = exact size of the batch's record (revision 1) → committed; limit − 1 → `registry.batch.too_large` with `max` = limit − 1, `bytes` = size; nothing written |
| REG-U-069 | U | Query by server, category, parent, roots and sort | Server list, category via catalog, `Parent` direct children, `RootsOnly`, `-name` and `type,name` orders; unknown sort field → `common.sort.invalid_field` |
| REG-U-070 | U | Device patch incremental semantics | Name set then cleared (null); `TagsSet` → `TagsAdd` → `TagsRemove`; `AttributesMerge` with null removes a key; version +1 |
| REG-U-071 | U | Registry not loaded yet | Read before the load → `InvalidOperationException`, health check unhealthy; after `LoadAsync` → readable and healthy; a second load keeps the snapshot (T1.10c) |
| REG-U-072 | U | A write during the load is not lost | Load held open, `ApplyAsync` started → waits; load released → the write is applied to the loaded snapshot (T1.10c) |
| REG-U-073 | U | `id` filter | Only the named devices within the scope; more than 100 ids refused |
| REG-I-001 | I | Persist and reload | Apply batch; new registry instance loads same snapshot (deep equality) |
| REG-I-002 | I | Transaction atomicity | Failure injected mid-persist → nothing persisted, snapshot unchanged |
| REG-I-003 | I | Unique constraints back up validation | Direct duplicate insert (bypassing validation) → DB rejects |
| REG-I-004 | I | Location move SQL updates descendants | 3-level subtree moved → paths correct in DB |
| REG-I-005 | I | `registry.changed` record published to the log | After apply, the pipeline's outbox publisher appends the record; a consumer on the config subject receives one record per applied batch, in order, with revision and changes (nothing for a rejected batch) |
| REG-I-006 | I | Concurrent writers: version conflict surfaces | Two writers update same device → one succeeds, one conflict |
| REG-I-007 | I | Discovered items persisted | Reconcile with new items → rows; import → status imported |
| REG-I-008 | I | API device list with filters and paging | Through API test host: filters map to query; cursor works |
| REG-I-009 | I | Load time 50,000 devices | Seed 50,000 devices → snapshot load < 3 s on a developer machine or with `WATCHPOINT_STRICT_TIMING=1` (benchmark run); on shared CI runners (`CI=true`) < 10 s (TST §4.7), and the measured time is written to the test output. Memory < 150 MB is a benchmark measurement, not asserted in CI |
| REG-I-010 | I | PATCH device with If-Match | Correct ETag → 200 new ETag; stale → 412 `common.version.conflict` |
| REG-I-011 | I | Revision persisted across node restart | Node A (no pipeline) applies 2 batches, stops; node B on the same database applies one → `revision.value` = 3, outbox holds revisions 1…3 unsent with context and changes, `created_at` ascending |
| REG-I-012 | I | Snapshot loads without a pooled connection | `Pooling=false` (every access opens a connection): the start-up load works, and so does a first write on a node not loaded yet (#369) |
| REG-I-013 | I | A commit during the load is never half read | Load blocked on the servers' table; another node commits a location and its server → both visible or neither, with the matching revision (T1.10c) |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.07 | §4–§7, §9–§13 (except reconciliation) | REG-U-001…REG-U-030, REG-I-001…REG-I-004, REG-I-006, REG-I-009 |
| T1.08 | §8 | REG-U-031…REG-U-045, REG-I-007 |
| T1.07b | §4 R1 (site identity), §12 (event 1504) | REG-U-046, REG-U-047 |
| T1.09b | §6 (steps 3–5, `IRegistryOutbox`), §10 (`revision`, `outbox`) | REG-U-048…REG-U-051, REG-I-011; REG-I-005 moved onto the outbox |
| T1.07c | §5, §6, §9 (code aligned to the spec), §4 R1 (readiness `siteId`), §12 (health check) | REG-U-001…REG-U-051 adapted, REG-U-053, REG-U-054…REG-U-067 (new members and error codes) |
| T1.09c | §6 (record size before commit, `IRegistryRecordLimit`), §9 (`bytes`) | REG-U-052, REG-U-068 |
| T1.10c | §7.1 (start-up load), §12 (not loaded) | REG-U-071, REG-U-072, REG-I-012, REG-I-013 |
| T1.25i | §11 (`id` filter) | REG-U-073 |
