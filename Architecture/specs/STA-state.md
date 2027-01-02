# STA — Live State

| | |
|---|---|
| Spec id | STA |
| Projects | `src/service/Watchpoint.State` |
| Milestone | M1 |
| Tasks | T1.11 (§4–§7), T1.12 (§8) |
| Design docs | [Core runtime §3](../../docs/modules/core-runtime.md#3-live-state-store) |

## 1. Purpose and scope

The live state store holds the **current value of every property** of every device and
server, their health, and their **overall state**; maintains **aggregate counters** (per
location, server, tag); answers queries; publishes **change notifications** for the live
API; and survives restarts through **snapshots + log replay**.

Not in scope: alarms (ALM), history (HIS), rights filtering (applied by callers with RGT).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, MOD (state summary evaluator), REG (devices, memberships), PIP (subscriber, dispatcher, log reader), STO (state store) | API (queries, live), CMD (verification), ALM (state-based rules), EXP (device state view), SYN, AUT, SCR, FED |

## 3. Project layout

```
Watchpoint.State/
├── Contracts/
│   ├── DeviceState.cs, PropertyState.cs, HealthState.cs
│   ├── IStateReader.cs, StateQuery.cs
│   ├── IStateChangeFeed.cs, StateChange.cs
│   ├── IAggregateReader.cs, AggregateCounts.cs, AggregateScope.cs
│   └── StateErrors.cs
├── Internal/
│   ├── PartitionStateStore.cs         per-partition map, single writer
│   ├── StateSubscriber.cs             IPartitionSubscriber (Order 100)
│   ├── StateSharing.cs, SharedState.cs  what the owner tells the other nodes (§8.5)
│   ├── StaleTracker.cs                min-heap of stale deadlines per partition
│   ├── AggregateCounters.cs, PartitionAggregates.cs, AggregateConsistencyService.cs
│   ├── MembershipTracker.cs           reacts to registry changes
│   ├── RecentChangesRing.cs
│   ├── ChangeFanout.cs
│   ├── Snapshotter.cs, StateRecovery.cs
│   └── StateSerializer.cs
├── StateModule.cs
└── StateLog.cs                        event ids 1700–1799
```

## 4. Model

```csharp
public sealed record PropertyState(PropertyPath Path, WpValue? Value, Quality Quality,
    DateTimeOffset? SourceTime, DateTimeOffset? ReceivedTime, DateTimeOffset? LastSeen,
    long Sequence, CommandId? CausedBy);
// Value null = never received (unknown)

public sealed record HealthState(Connectivity Connectivity, IReadOnlyList<string> Faults,
    string? Reason, DateTimeOffset? LastContact, DateTimeOffset? Since);

public sealed record LastEvent(EventPath Path, DateTimeOffset Time, Severity Severity, long Sequence);

public sealed record DeviceState(
    Guid EntityId,                       // DeviceId or ServerId value
    EntityKind Kind,                     // Device | Server
    TypeRef Type,
    IReadOnlyDictionary<PropertyPath, PropertyState> Properties,
    HealthState Health,
    StateSummary Summary,                // from MOD
    bool ServerUnavailable,              // the hosting server/connection is offline or unknown
    IReadOnlyDictionary<EventPath, LastEvent> LastEvents,   // last occurrence per event path
    long Sequence,                       // last log sequence applied to this entity
    DateTimeOffset UpdatedAt);
```

Effective quality seen by readers: if `ServerUnavailable` is true, every property is reported
with quality `Stale` (stored quality unchanged), so old values are never shown as current.

## 5. Public contract

```csharp
public interface IStateReader
{
    Result<DeviceState> Get(Guid entityId);
    IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds);   // missing ids omitted
    Result<Page<DeviceState>> Query(StateQuery query, PageRequest page);      // state.query.invalid_condition
    long CurrentSequence { get; }                                               // max applied over partitions
}

public interface IPartitionStates                                               // for the partition subscribers (PIP §7.4)
{
    IEnumerable<DeviceState> OfPartition(int partition);
}

public sealed record StateQuery(DeviceQuery Devices /* REG filters */, IReadOnlyList<OverallState>? States = null,
    PropertyCondition? Where = null);
public sealed record PropertyCondition(PropertyPath Path, WpValue EqualsValue);   // e.g. doorPosition.position == forced

public interface IAggregateReader
{
    AggregateCounts Get(AggregateScope scope);
    IReadOnlyDictionary<AggregateScope, AggregateCounts> GetMany(IReadOnlyCollection<AggregateScope> scopes);
}
public readonly record struct AggregateScope(AggregateScopeKind Kind, Guid Id);   // Location (subtree), Server (incl. child servers), Tag, Site
public sealed record AggregateCounts(int Total, IReadOnlyDictionary<OverallState, int> ByState);

public interface IStateChangeFeed
{
    // Non-blocking fan-out; each listener has a bounded queue (capacity given) and is told when it overflowed.
    IStateChangeListener Subscribe(string name, int capacity);
    // Changes since a sequence for resync; null if the ring no longer contains that sequence.
    IReadOnlyList<StateChange>? GetChangesSince(long sequence, int max);
}
public interface IStateChangeListener : IDisposable
{
    ChannelReader<StateChange> Changes { get; }
    bool Overflowed { get; }            // reset when read after overflow; listener must resync
}
public sealed record StateChange(Guid EntityId, long Sequence, IReadOnlyList<PropertyPath> ChangedProperties,
    bool HealthChanged, OverallState? NewOverallState /* when changed */, DateTimeOffset At);
```

## 6. Internal design

### 6.1 Single writer per partition

- One `PartitionStateStore` per partition: `ConcurrentDictionary<Guid, DeviceState>` (readers on
  any thread, writer only the partition worker). `DeviceState` instances are immutable;
  updates replace the entry. Readers always see a complete state of one entity.
- `StateSubscriber` (`IPartitionSubscriber`, Order 100) applies records:

| Record kind | Effect |
|---|---|
| `property` | Replace `PropertyState` (value, quality, times, sequence, causedBy from `corr.command`). The last to arrive wins, whatever its source time (INT §6.1) |
| `event` | Update `LastEvents[path]` |
| `health` | Replace `Health`; `Since` set when connectivity changes; for **servers**: recompute `ServerUnavailable` of all devices of that server (and child servers) — work posted to each affected device's partition through `IPartitionDispatcher`. The devices of the servers are read with one query: page by page, each page sorts all of them again, and 50,000 devices held the partition of the server for 2 to 3 s (#884) |
| touch (`OnTouched`) | Update `LastSeen`, not `UpdatedAt`; if quality was `Stale` because of `staleAfter`, restore stored quality |

  After applying a batch, recompute the summary (MOD `IStateSummaryEvaluator`) for each entity
  touched, update aggregates if the overall state changed, push changes to the fan-out and the
  recent-changes ring.

### 6.2 Staleness

- `StaleTracker` per partition: min-heap of `(deadline, entity, path)` for properties whose
  definition has `StaleAfter`; deadline = `LastSeen + StaleAfter`.
- `OnTick` pops expired entries; if still expired (not refreshed), set quality `Stale`,
  recompute summary, emit `StateChange`. Staleness is **not** logged as a record (derived
  state; reproducible from times after recovery: recovery recomputes it on first tick).
- In a cluster only the node that runs a partition decides on staleness: a value that comes in unchanged is not in the log, so the other nodes
  cannot know: it tells them (§8.5). A node that gains the partition schedules its deadlines again.
- A new record replaces the stored quality too: the one from before the staleness does not come back with the next touch.

### 6.3 New and deleted entities

- STA listens to `IRegistryReader.Changed`. For each created device/server: post to its
  partition an initialisation (all properties unknown — or the definition's `Default` — health
  `Unknown`, summary computed). For deleted ones: remove state, adjust aggregates.
- The connection of a new device can report before that initialisation runs. A record of an entity that has no state yet but is in
  REG initialises it first, then applies; an entity that is not in REG gets no state. The posted work decides on the
  partition whether the entity is new, never before: an entity is initialised once and keeps what came since. A value dropped here
  would not come again, because PIP takes its repetitions as unchanged (PIP §7.2).
- PIP's last value cache is not STA's: PIP purges the entries of deleted devices/servers itself on the
  same registry changes (PIP §7.2, T1.10b). STA discards entities no longer in REG only from its own
  state (here and at recovery, §8.2).
- Type version changes: properties no longer in the type are dropped; new ones initialised.
- Flags (`Enabled`, `Maintenance`) and memberships (location, tags, server) changes: posted
  to the partition; summary recomputed (flags) and aggregates moved (memberships).
- Membership changes the batch does not name (T1.11b): a `DeleteLocation(…, ReassignTo)` moves
  the location's devices and servers, and an `UpsertLocation` that re-parents a location gives
  its whole subtree new ancestors. On either change STA walks the membership of every tracked
  entity again, posted to each entity's partition: scopes are recomputed and aggregates move only
  for entities whose scopes changed (a `StateChange` is emitted for those only). Location changes
  are rare, so the walk over all entities is acceptable.

### 6.4 Aggregates

- Aggregates count **devices only**: a server entity is in no scope, so a count means the same
  as the device list (a lost server already shows on its devices).
- Each device remembers its current **membership set** (location ancestors incl. self
  location, server and its ancestors, tags, site) and current overall state.
- **Within rights** (RGT §6): REST `/aggregates` and the live topic count only what the user may
  see (`VisibleAggregates`). A user who sees everything gets the counters. For others, a scope
  whose devices are all visible gets the counter too; else its visible devices are counted. A
  scope without a visible device counts zero, like one that does not exist. The members per scope
  are derived once per distinct visible set, shared by the open views of that set, rebuilt when
  a membership changes and dropped with the last view (a REST call keeps nothing).
- On overall-state change A → B: for each scope in the membership set, `Interlocked`
  decrement counter A, increment B.
- On membership change: decrement all old scopes for the current state, increment new ones.
- Counters: `ConcurrentDictionary<AggregateScope, int[]>` (index = `OverallState`). `Total`
  = sum.
- Consistency check: a background job every 10 minutes recomputes all counters from scratch
  and logs 1730 if a drift is found (then corrects it). Must never happen; it is a safety net.
  It runs while the partition workers write, so it never compares a walk over the entities with
  counters that changed meanwhile:
  - Each partition records what it added to the counters (`PartitionAggregates`, written only
    by its worker). The job posts one work item per partition, one at a time (PIP §7.3); on the
    worker it recomputes the partition's counts from its entities, compares them with that
    record and applies the difference. No lock, and no partition waits for another.
  - The shared counters must equal the sum of the records. That is judged only if no partition
    changed them since it was visited (each record has a version) and every partition was
    visited; otherwise nothing is concluded. A partition that cannot run the work (pipeline
    stopping) is skipped (1731).
  - Corrections are added to the counters, never written over them, so no concurrent update is
    lost.
  - At recovery no worker runs: the same steps run directly.

### 6.5 Change fan-out and resync ring

- `ChangeFanout`: listeners registered with bounded channels (`DropOldest` is **not** used —
  instead, when full, the listener is marked `Overflowed` and new changes are discarded for it
  until it drains; the listener then resyncs via queries). This keeps the writer non-blocking.
- `RecentChangesRing`: lock-free ring of the last `State:RecentChanges` (default 200,000)
  `StateChange`s ordered by sequence; `GetChangesSince(s)` returns changes with sequence > s
  if s ≥ oldest retained, else null.
- **Change-feed sequence** (T1.25b): the ring assigns the one sequence domain of the live
  `devices` and `aggregates` topics (snapshot stamps, deltas, resume; API §8.4), distinct from
  the event log sequence of `DeviceState.Sequence` and `IStateReader.CurrentSequence`. A single
  strictly increasing counter: a change gets `max(previous + 1, floor)`, where the floor is the
  event log sequence of the record that produced it (0 for a restore, registry change or stale
  timer), so a lagging partition never numbers a change below a snapshot already stamped. The
  ring is in memory: at recovery (§8.2 step 1, before restore and replay) the epoch starts
  above the highest checkpoint (`StartAbove`), and with the record floor the counter follows
  the log across restarts, so a client's sequence from an earlier process is answered with a
  snapshot rather than a wrong resume (residual case: after a crash, a client that resumes from
  a sequence the replay has already passed again is treated as resumed; its missed changes are
  replays of records it had seen). `IStateChangeFeed.LastSequence` is the snapshot stamp, read
  before the states, so every later change arrives as a greater delta.
- **Numbering and publishing are one step** (T1.25d; the mechanism is shared by every live topic, `LiveFanout<T>`, API §8.4): partitions change in parallel (a lost server updates its devices on
  up to 64 workers at once), and a client ignores a delta at or below the last sequence it applied (API §8.4). A change is
  therefore numbered, written to the ring and queued for delivery under one short lock (`ChangeFanout.Append`), whatever
  the number of listeners. One worker at a time then offers the queued changes to every listener, outside that lock; the
  others leave theirs to it, and wait only when more than 10,000 are pending. Listeners register under the first lock, so
  each one receives every later change, in sequence order. Without it a
  change overtaken by a later one was lost, and an open page showed old values as current after a lost connection.
- A change of `ServerUnavailable` names every property of the device: the effective quality (§4) of all of them changed.

### 6.6 Queries

- `Query` returns the devices whose state meets `States`/`Where` and that REG finds for `Devices` (with `Within` for rights), in the order of their
  ids. It looks at the states first. When at most 1,000 entities meet the condition, REG is asked about those only (`DeviceQuery.Ids`); when more do, or
  when there is no condition, REG is asked for all ids matching `Devices` and the states are looked up until the page is full. REG applies the filters
  and the rights in both cases, so the way chosen never changes the result. A query over 50,000 entities that none of them meets takes < 20 ms, reads
  no device and allocates nothing for each entity (STA-U-031, STA-U-102, #641). A narrow filter (one server) with a rare condition also
  looks at every state: about 16 ms, where asking REG first would take less; that is accepted.
- `Query` returns `Result<Page<DeviceState>>`, not a bare `Page` (fixed in T1.11: §5's sketch
  returned a bare `Page<DeviceState>`, but `state.query.invalid_condition` — raised when `Where`
  names a property no known type declares — has nowhere else to surface from an `IStateReader`
  call; the REST endpoint (§7) maps the error the same way as every other module. T1.11 does not
  validate `Where`'s value against the property's declared type, only that the path is known;
  a future task may tighten this when the API layer needs it).

### 6.7 Personal data leaves the state (#986)

No property keeps a personal member (MOD §4.6) longer than the limit of the site (HIS §8, §12), nor after the person was erased. Clearing takes out the
personal members and the references to a person (`holderRef`, `credentialRef`): the history puts a pseudonym there, the state has no use for one.

- **The record** `property.cleared` `{ path, upTo, value }` (PIP §5.3) is written by the owner of the partition. It has the value as it is from now on, so
  every node gets the same, whatever its catalogue knows, and it names nobody. It is no `property` record: nothing happened at the device, so triggers,
  alarm rules and the history do not see a change. Quality and times of the property stay. The change feed tells open screens.
- **`ClearedUpTo`** of the property stays with it, also behind newer values, in snapshots and at a change of the owner. It only moves forward: a later clearing
  up to an earlier time (an erase, then the limit for a member declared personal since) leaves it. It is a time and no personal data, and
  no API shows it. The change detection gets it at recovery (PIP §7.2): a value with a source time not later, or without one, comes in without its person.
- **The limit**: the owner looks through a partition at its first tick, then every hour, and at once when the limit changed. What counts is the source time; of a
  value without one, the time of receipt. `upTo` is the time of the look minus the limit. Until this node has read the limit (`IPersonalDataLimit`, from
  HIS) nothing is cleared. So a name lives at most an hour longer than the limit.
- **A type this node does not know** counts as in MOD §4.6: what nobody declares is cleared too. Once the type is known, the next report brings back what is
  not personal.
- **A device without source times**: its values keep the person until something of the property is cleared for the first time; after that they come in without
  it, because nobody can tell a repeated old report from a new one. The events of the device show the name to those with the right. No
  connector of ours sends such a property.
- **An erase** (`IStatePrivacy`, HIS §12) is an operation on every partition (PIP §8.3). It clears the properties whose value has the reference of the person;
  `upTo` is now, or the source time of the value when that clock runs ahead. When it ran far ahead, the property shows no person until that time has passed:
  nobody can tell earlier whether a report is new. Repeating it is harmless. A value that has only a name, and no reference, is not found.
- **Complete or not done**: an erase ends well only when every partition confirmed it. When one has no owner at that moment, or does not confirm, the request
  fails (`pipeline.operation.not_taken`, `.not_confirmed`) although others are cleared already; asked again, it does what is left.
- **Two versions side by side**: a node of an older version skips the record, so it would keep the name. Therefore an erase is refused before it starts while the
  nodes have different versions (`events.erase.mixed_versions`, the nodes as in the health item `cluster.versions`, CLU §10). The limit needs no refusal: what an
  older node kept or handed on is cleared at the next look of a newer one.
- **No change for anybody who waits for one**: `changedAgo`, the times of the property, its quality and `updatedAt` of the device (the lists' "last changed") stay, no trigger and no alarm rule gets it. An open
  screen gets the new value through the topic `devices`.
- **Old snapshots**: the stored state has the name until the next snapshot (`State:SnapshotInterval`, 5 s), longer only while writing it fails or the
  partition is left out because records wait for the registry (§8.1); it
  is one row per device that is replaced, so no older one remains beside it. A recovery from a snapshot of before the clearing reads the record from the log
  after it and ends cleared. When the log is lost in between, the limit clears again at the first look; an erase has to be repeated, as after a restore.
- **What still has the name**: the event log for its window and backups, as HIS §12 says for all personal data.

## 7. API (owned by STA)

| Method and path | Permission (M3) | Description |
|---|---|---|
| `GET /api/v1/devices/{id}/state` | `operate.devices.view` + scope | Device state (JSON §7.1) |
| `POST /api/v1/states/batch` | same | Body `{ "ids": [...] }` (≤ 1,000) → states |
| `GET /api/v1/states?…REG filters…&state=alarm,fault&where=doorPosition.position:forced` | same | Paged states with device summaries |
| `POST /api/v1/aggregates` | same | Body `{ "scopes": [{ "kind": "location", "id": "…" }] }` (≤ 500) → counts |

Live stream topics `devices` and `aggregates` are served by API using `IStateChangeFeed`
(API §8).

### 7.1 JSON form

```json
{
  "id": "0192…", "kind": "device", "type": { "id": "ac.door", "version": "1.0.0" },
  "overall": "alarm", "underlying": "alarm", "cause": "doorPosition.position",
  "serverUnavailable": false,
  "health": { "connectivity": "online", "faults": [], "lastContact": "…", "since": "…" },
  "properties": {
    "doorPosition.position": { "value": { "k": "enum", "v": "forced" }, "quality": "good",
                               "sourceTime": "…", "receivedTime": "…", "lastSeen": "…", "sequence": 1234 }
  },
  "lastEvents": { "doorPosition.forced": { "time": "…", "severity": "alarm" } },
  "sequence": 1234, "updatedAt": "…"
}
```

**`updatedAt` is when the state last changed** (#994), the "last change" of the device list. It moves with a new record of a value, an event or the health, with a value that becomes
stale or is heard again after that, with a server that goes or returns, with another type and with another overall state (into maintenance, disabled). It stays when the same
value or health is only reported again: that is `lastSeen` of the property and `lastContact` of the health. It stays too with a clearing of personal data (§6.7) and with an edit
that leaves the state as it was, such as another name or place. The topic `devices` sends it with every change (API §8.5), so an open list shows the same time as a new one. After
a restart without the last snapshot, and for the devices of a server that is away, it can be the time of the restart.

## 8. Snapshots and recovery (T1.12)

### 8.1 Snapshotter

- Every `State:SnapshotInterval` (default 5 s, started in phase Runtime after the partition
  workers) and at shutdown (`IShutdownTask`, phase Recovery — shutdown runs phases in
  descending order, so this is after the workers drained in phase Runtime; the final snapshot
  is then collected directly, no worker running), for each owned partition: post to the partition worker a job that collects the
  **dirty set** (entities changed since the last snapshot) and serialises them
  (`StateSerializer`, compact JSON) together with the partition's current sequence; then a
  background writer calls `IStateStore.WriteSnapshotAsync` (consumer `state`, kind `device`,
  batches of ≤ 5,000, checkpoint in the last batch: the earlier batches carry the checkpoint
  already persisted, so a crash between batches only leaves newer items, which the replay
  overwrites).
- A partition with records that wait for the registry (`IRecordsAside.Any`, PIP §7.6) is left out until nothing waits, also in the final snapshot (T9.02n).
- A node that stops before it read the stored state (its start failed earlier, e.g. its address is in use) writes nothing: what it holds is no state (T1.26).
- If writing fails (log 1720) or is cancelled at shutdown, the next collection, the final one included, takes the dirty set again.
- **In a cluster** (#447) a node writes the partitions it holds, also in the final snapshot, and goes past the others. What it collected is
  written only under the lease it was collected under. When the partition is lost meanwhile, the changes are kept and written if it comes back
  to this node: the next owner replays them from the log, but it may stop before it wrote them. A node that was paused right before a write cannot
  replace the snapshot of the next owner: the store refuses one older than the stored checkpoint (STO §7.3, log 1721).
- Other modules with per-partition in-memory state (CMD pending commands, ALM active alarms
  and rule windows) plug into the same cadence through:

```csharp
public interface ISnapshotParticipant
{
    string Consumer { get; }                      // "commands", "alarms"
    string Kind { get; }                          // state item kind
    // Called on the partition worker: return dirty items since the last call (serialised) and deletions.
    SnapshotContribution Collect(int partition);
    void Restore(int partition, IReadOnlyList<StateItem> items);   // during recovery, before replay: replaces what it holds (§8.3)
    // During recovery, after Restore: the persisted checkpoint of Consumer (0 if none), for the
    // participant's own subscriber to report through GetRecoveryCheckpoint (default: no-op).
    void RestoreCheckpoint(int partition, long checkpoint) { }
}
public sealed record SnapshotContribution(IReadOnlyList<StateItem> Upserts, IReadOnlyList<StateItemKey> Deletes);
```

  Each participant writes its own checkpoint (consumer name) in the same transaction pattern, with the last batch;
  the checkpoint is the partition sequence at collection (all subscribers of the partition
  have applied the same records between two worker calls). A failed participant write is
  kept and merged into the next one.
- Persisted payload excludes derived fields (`Summary`, `ServerUnavailable`, stale-derived
  quality) — they are recomputed at recovery.

### 8.2 Recovery (startup phase `Recovery`)

Start-up task `StateRestore` (phase `Recovery`, order 50, before `PipelineRecovery` at order 100, PIP §13);
other snapshot participants (`ISnapshotParticipant`: CMD, ALM) restore inside it.

1. Read checkpoints (`consumer = state`) and all `device` items for owned partitions →
   rebuild `PartitionStateStore`s from every server and device of REG (entities no longer in
   REG are discarded and deleted from the snapshot; entities in REG without a snapshot are
   initialised as new; a persisted entity whose type changed meanwhile gets its properties
   adapted as on a type change, §6.3).
2. Report checkpoints to PIP (`IPartitionSubscriber.GetRecoveryCheckpoint`); PIP replays records after them (PIP §7.4); STA applies them.
3. Recompute summaries (at step 1 and on every replayed record), `ServerUnavailable` (in
   `OnRecoveryCompleted`, once every partition is replayed: a device is unavailable when a
   server of its chain is offline, or unknown after it was heard from — the classification the
   runtime cascade of §6.1 reaches; a value that changes also recomputes the summary, moves the
   aggregates and publishes the change, as at run time), aggregates (built at step 1, kept by the replay, checked
   from scratch by the consistency check after the last partition).
4. Provide current values to PIP's last value cache (`ILastValueSource.ProvideLastValues`, called by PIP after the replay, just before `OnRecoveryCompleted`).
5. Mark readiness for the State module.

A running node that gains partitions (failover, CLU §7) does steps 2 to 4 for these. A replayed record
starts no cascade (§6.1), and a gained partition can hold servers whose devices are in partitions that
already run here: once all gained partitions are complete (`OnPartitionsRecovered`, PIP §7.4), the
`ServerUnavailable` of those devices is recomputed too, on the workers of their partitions.

Target: 25,000 devices with 10 properties each recovered in < 60 s including replay of
1 million records (STA-I-005).

### 8.3 A running node gains partitions (T9.02g, #447)

What a node holds of a partition it does not own is old: another node had it. When it gains partitions, `StateSubscriber`
(`OnPartitionsGainedAsync`, PIP §7.4) loads their stored snapshots before the replay, as at the start:

1. Everything is read before anything changes: the checkpoints first, then the items, for the state and for every participant.
2. The stored state **replaces** the one in memory, also when it is the older of the two; the replay from its checkpoint brings the rest.
   Entities follow the registry: registered and not stored → new, no longer registered → removed. An alarm or a command that is not stored
   was closed elsewhere and goes. Changes collected here before and not written yet are dropped.
3. The change feed gets a change for each entity that is different, when the stored state is the newer one: open views follow it.
4. The partitions of the node that run go on meanwhile, their snapshots too.

**A stored snapshot behind the log.** A stored snapshot can end before the first record a stream still has: the partition was never written,
or the database was away for long. Loaded and replayed, it would miss the removed records, while the memory of this node, when it is
further, does not. Then the memory is kept, and the next snapshot writes the partition again. Stored checkpoint, position in memory and
first available sequence are compared for each partition and each consumer on its own (state, `alarms`, `commands`; `alarms` in both
`WP_LOG` and, for the system alarms, `WP_SYS`), so one can be kept and another loaded; each is replayed from its own position. When both
positions are behind the log, the newer one is taken. One line for all of it (log 1724). A consumer of which one stream says memory and
the other says stored is loaded. The stored alarms and commands of a kept partition get only what this node has not written yet and what
changes afterwards; this matters only if the database itself lost data.

If the database does not answer within 10 s, or fails, the partitions go on from the state in memory (log 1723): it is older, so the replay is
longer, but a failover does not need PostgreSQL. Only the registry is followed then.

For a partition of which every consumer was loaded, `IRecordsAside.Loaded` is called: what waits for the registry comes from the replay (PIP §7.6).

### 8.4 The event log was lost or restored (T9.02k, #469)

The stream can be emptied, lost or put back from an older backup while the database is not. A stored position is then not in it, and the node
would skip every record up to the old number. Every snapshot therefore stores which stream it belongs to (its creation time; `NULL` in a
database of an older version) plus its generation (PIP §5.6), and at every recovery, the start and a gained partition, each stored position is compared with the end of its
stream as the leader gives it, `WP_LOG` and, for system alarms, `WP_SYS`:

| Found | Goes on from |
|---|---|
| Another stream than the stored one | The record before its resume point (PIP §5.6), or the stored position if that is lower: what is older the state has |
| The same stream (or an unknown one), position past its end | Its present end |
| The end cannot be read | The stored position: nothing is decided on doubt |

A memory past the end of its stream is not kept for a gained partition (§8.3). Keeping the state raises nothing twice: a new stream holds nothing the snapshot already has, and a rolled-back one is gone on from its end. The state of the snapshot is **kept**. What was written after it and is no longer in the log is **lost**. One error (log 1725). The lower
checkpoint is written only from the one that was read (STO §7.3), so a former owner of the partition cannot do it.

A running node does the same without a restart, as soon as it sees the new generation (PIP §5.6): its positions go back to the resume
point, the state stays, and the next snapshot replaces the stored positions.

The operator gets one system event per recovery and stream (`eventLog.recordsLost`: stream, old and new position; log 1727 when it cannot
be written), and the health item `log.positions` is Warning until every affected partition of the node has written a snapshot against the
new stream.

### 8.5 The partitions of other nodes (T9.02b)

A node also holds the state of the partitions that run elsewhere, read from the log (PIP §7.5). Queries, aggregates and the change feed
cover every device on every node.

- `StateSubscriber.OnFollowed` applies the records like those of its own partitions, the server cascade of §6.1 included.
- `OnFollowing` brings the entities in line with REG and `ServerUnavailable` with the servers, as at a recovery. The restore of §8.2 is complete
  when every partition is recovered or followed, so a node without partitions gets ready too.
- Snapshots are written for the partitions of the node only (§8.1).
- Work that changes what a node shows (registry changes, the cascade) runs on what it holds (`PostLocalAsync`), on every node.
- **What is not in the log** (`StateSharing`, PIP §8.2, topic `state`): the owner tells per partition what is `Stale` because of `StaleAfter`,
  and the `LastSeen` and `LastContact` that are later than their record. All of it at once when it takes the partition and then every 10 s,
  spread over the partitions; a stale mark that comes or goes also at the next tick. A follower applies it like a tick or a touch: a stale mark
  is announced in the change feed, a time alone is not.
- A property is only touched when both nodes hold the value of the same record. After a lost message the next complete one is right again: a value
  seen again after it was stale has a later `LastSeen` than its record, so it is always in it.
- Of two owners the one with the higher lease token is right. When nothing with it came for 30 s, a lower one counts again: the tokens start
  lower after the lease store was lost or restored.
- A node that takes a partition over goes on from the times it was told, so a value that came in unchanged does not become stale by the move,
  also when the database is away.
- **Not covered yet**: devices registered on another node since the start (#386): a node shows the devices it knows.

## 9. Settings

| Key | Default | Range |
|---|---|---|
| `State:SnapshotInterval` | `PT5S` | PT1S–PT5M |
| `State:RecentChanges` | 200000 | 10,000–5,000,000 |
| `State:ListenerDefaultCapacity` | 10000 | |

## 10. Errors

| Code | Kind | When |
|---|---|---|
| `state.entity.not_found` | NotFound | No state for id (unknown or deleted) |
| `state.query.too_many_ids` | Validation | Batch over limit |
| `state.query.invalid_condition` | Validation | `where` path unknown or value invalid |

## 11. Observability

| EventId | Level | Message |
|---|---|---|
| 1701 | Information | State recovered: {Entities} entities from snapshot, {Replayed} records replayed in {DurationMs} ms |
| 1710 | Debug | Snapshot partition {Partition}: {Count} entities at sequence {Sequence} |
| 1720 | Warning | Snapshot write failed for partition {Partition}; will retry |
| 1721 | Information | Snapshot of partition {Partition} at sequence {Sequence} not written: another node wrote a newer one |
| 1722 | Information | Loaded the stored snapshots of {Partitions} gained partitions in {DurationMs} ms |
| 1723 | Warning | The stored snapshots of {Partitions} gained partitions cannot be read: they go on from the state this node has, with a longer replay |
| 1724 | Warning | Stored snapshots of gained partitions end before the records the log still has. Kept from memory: {Kept}. Records lost to both, the newer state taken: {Lost} |
| 1725 | Error | The event log was lost or restored from a backup: stored positions are not in it, records may be missing. Gone on from: {Positions} |
| 1726 | Warning | The end of {Stream} cannot be read: the stored positions are not checked against it |
| 1727 | Warning | The journal entry about records missing from {Stream} could not be written |
| 1728 | Debug | The other nodes were not told what is stale in partition {Partition}; the next message says it again |
| 1729 | Debug | What the owner of partition {Partition} told was not applied; the next message says it again |
| 1730 | Error | Aggregate drift detected for {Scope}: {Details}; corrected |
| 1731 | Debug | Aggregate check skipped partition {Partition} |
| 1740 | Warning | Listener {Listener} overflowed |
| 1750 | Warning | The counts of a live subscription cannot be read; nothing is sent until they can |

Metrics: `watchpoint.state.entities` (gauge by `kind`), `watchpoint.state.apply.duration`
(histogram ms), `watchpoint.state.stale` (gauge: number of stale properties),
`watchpoint.state.snapshot.lag` (gauge: sequences between applied and snapshotted),
`watchpoint.state.listener.overflows` (counter, tag `listener`).

Note: events 1701, 1710 and 1720 and the `snapshot.lag` metric (meter `Watchpoint.State`) are
produced by the snapshotter and the recovery (§8, T1.12); T1.11 implements 1730 and 1740.

Health check `ready` (`state-recovery`): recovery completed (every partition replayed, §8.2).

## 12. Security

Readers filter with RGT visible sets before returning data (API layer). Event payloads are not
kept in state (only `LastEvents` metadata), but a **property** can hold personal data, such as the holder in `accessEvents.lastAccess`: the state and its
snapshots have it whole. It leaves the node masked, by the right `operate.personalData.view` for the device (MOD §4.6): over REST and in the topic
`devices`, which asks for the covered devices when it resolves its set and again when rights change. After the
limit for personal data, and when a person is erased, it is cleared (§6.7).

## 13. Tests

Unit: `tests/service/Watchpoint.State.Tests` (fake registry, fake log, `TestClock`).
Integration: `Watchpoint.IntegrationTests/State`.

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| STA-U-001 | U | New device initialised unknown | REG creates door → state with all properties null value, health unknown, overall `Unknown` |
| STA-U-002 | U | Default values used | Property with `default` → initial value set, quality uncertain |
| STA-U-080 | U | A value before the notice of its new device (#492) | Record, then the posted initialisation → value kept, counted once |
| STA-U-081 | U | Two changes of a new device posted together (#492) | Record between them → value kept, counted once |
| STA-U-082 | U | Server health before the new server; record of an unknown device (#492) | Health kept; no state for a device not in REG |
| STA-U-003 | U | Property record applied | `doorPosition.position=open` → state updated with times and sequence |
| STA-U-004 | U | Summary recomputed | forced → overall `Alarm`, cause `doorPosition.position` |
| STA-U-005 | U | Event record updates last events only | `doorPosition.forced` event → `LastEvents` entry; properties unchanged |
| STA-U-006 | U | Health record replaces health and sets Since | connectivity online → offline → `Since` = record time |
| STA-U-007 | U | Server offline marks devices server-unavailable | Server health offline → devices of server (in other partitions) get `ServerUnavailable=true`; readers see quality `Stale` |
| STA-U-008 | U | Child servers propagate | Offline parent server → devices of child servers unavailable |
| STA-U-009 | U | Server back online clears flag | |
| STA-U-010 | U | Touch updates LastSeen | |
| STA-U-011 | U | Staleness after StaleAfter | `staleAfter` PT10M, no touch for 11 min (TestClock + ticks) → quality `Stale`, StateChange emitted |
| STA-U-012 | U | Touch restores from stale | |
| STA-U-013 | U | Stale tracker rescheduled on refresh | Refresh at 9 min → not stale at 11 min, stale at 19 min |
| STA-U-014 | U | CausedBy from correlation | Record with `corr.command` → `PropertyState.CausedBy` set |
| STA-U-015 | U | Deleted device removed | REG delete → `Get` → `state.entity.not_found`; aggregates decremented |
| STA-U-016 | U | Type change drops/initialises properties | |
| STA-U-017 | U | Disabled flag → overall `Disabled` | |
| STA-U-018 | U | Maintenance flag → `Maintenance`, underlying kept | |
| STA-U-019 | U | Aggregates per location subtree | 3 doors in floor F of building B: one forced → B and F counts `Alarm=1`, `Normal=2` |
| STA-U-020 | U | Aggregates move on location change | Move device to another building → counts move |
| STA-U-021 | U | Aggregates per tag and server | |
| STA-U-022 | U | Aggregates consistency job finds no drift | Random operations ×10,000 → recompute equals incremental |
| STA-U-023 | U | Aggregates drift corrected | Corrupt a counter in test → job logs 1730 and fixes |
| STA-U-024 | U | Fan-out delivers changes in sequence order | |
| STA-U-025 | U | Slow listener overflows without blocking writer | Capacity 10, 100 changes → writer not blocked; `Overflowed=true` |
| STA-U-026 | U | Changes since sequence | Ring has 1…1000 → since 900 → 100 changes; since 0 with ring starting at 500 → null |
| STA-U-027 | U | GetMany omits unknown ids | |
| STA-U-028 | U | Query by state | 5 forced among 100 → `States=[alarm]` returns 5 |
| STA-U-029 | U | Query by property condition | `doorPosition.position == forced` |
| STA-U-030 | U | Query invalid condition | Unknown path → `state.query.invalid_condition` |
| STA-U-031 | U | Query performance | 50,000 entities, query with a condition none of them meets → < 1 byte allocated for each entity; < 20 ms with `WATCHPOINT_STRICT_TIMING=1` only (TST §4.7) |
| STA-U-032 | U | Concurrent reads during writes are consistent | Readers on 4 threads while writer updates → every read state internally consistent (sequence matches property sequences) |
| STA-U-033 | U | JSON form | State → JSON matches §7.1 snapshot |
| STA-U-034 | U | Effective quality stale when server unavailable | Stored good, server offline → JSON quality `stale` |
| STA-U-035 | U | Membership change and state change in same batch | Both applied; counts correct |
| STA-U-036 | U | Snapshot collects only dirty entities | 100 entities, 3 changed → batch of 3 |
| STA-U-037 | U | Snapshot checkpoint = partition sequence at collection | |
| STA-U-038 | U | Snapshot split into batches with checkpoint in last | 12,000 dirty → 3 batches, checkpoint only in the 3rd |
| STA-U-039 | U | Failed snapshot retried with merged dirty set | |
| STA-U-040 | U | Snapshot payload excludes derived fields | |
| STA-U-041 | U | Shutdown writes final snapshot | |
| STA-U-042 | U | Recovery from snapshot + replay | Snapshot at 100, records 101…150 → final state equals uninterrupted run |
| STA-U-043 | U | Recovery discards entities removed from REG | |
| STA-U-044 | U | Recovery initialises entities missing from snapshot | |
| STA-U-045 | U | Recovery provides last values to PIP cache | |
| STA-U-046 | U | Snapshot participant collected and written with own checkpoint | Participant item, first write fails → written on the next interval with consumer checkpoint = partition sequence |
| STA-U-047 | U | Recovery restores snapshot participants | Persisted participant item and checkpoint → `Restore` and `RestoreCheckpoint` called per partition |
| STA-U-048 | U | Aggregates move with devices reassigned by a location delete | Building A (one forced, one closed door) deleted with `ReassignTo` B → A counts 0, B `Total=3`, `Alarm=1`; changes only for the two moved doors; no drift |
| STA-U-049 | U | Aggregates move with a location subtree | Floor with a door re-parented from building A to B → A 0, B 1, floor 1 |
| STA-U-055 | U | Change-feed epoch and record floor | `StartAbove(500)` → stamp 500, since 499 or 67 → null; appends with floors 0, 600, 550, 0 → 501, 600, 601, 602; base never lowers; 20,000 concurrent appends → distinct, last = max |
| STA-U-056 | U | Pipeline stopping during a periodic snapshot | the interval's partition job fails with `pipeline.log.unavailable` after the loop was asked to stop → `StopAsync` completes without error (failure logged) and writes the final snapshot (checkpoint = last applied sequence) |
| STA-U-057 | U | Changes of concurrent partitions reach a listener in sequence order | 32 workers append 2,000 changes each at the same time → the listener reads all 64,000, each sequence above the previous one |
| STA-U-058 | U | Consistency check during writes | Doors change state between the partition visits → no drift, nothing changed, counts follow the writes |
| STA-U-059 | U | Drift of a partition corrected during writes | A scope lost from an entity's membership without its counters, other partitions changing → corrected, the other changes kept |
| STA-U-060 | U | Shared counters judged only when unchanged | A corrupted shared counter and a partition changing after its visit → left alone; next quiet check corrects it |
| STA-U-061 | U | Partition that cannot run the check | One partition refuses the work → the others are verified, the shared counters are not judged |
| STA-U-062 | U | Periodic job runs on the partition workers | After `ConsistencyCheckInterval` the job posts work to all 64 partitions |
| STA-U-063 | U | A failover updates the devices of a server | Node gains the partition of a server (or of its devices and the server) with a replayed health record, offline then online → devices also in partitions already running here: `ServerUnavailable`, summary, aggregates right, one change each to an open view |
| STA-U-064 | U | Restart while a server is lost | Snapshot with a server offline → restart → summaries and aggregates of its devices as before |
| STA-U-065 | U | A partition lost before its snapshot is written (#447) | Lost, or lost and gained again, between collection and write → nothing written; when it is back, the changes of the state and of a participant are written |
| STA-U-066 | U | A snapshot older than the one of the next owner (#447) | The next owner writes just before the paused node → its items and checkpoints stay |
| STA-U-067 | U | A job cancelled because its partition was lost (#447) | The next partition is written, the periodic snapshots go on |
| STA-U-068 | U | Large snapshot of a participant (#447) | 12,000 items → three batches, the checkpoint moves with the last one |
| STA-U-069 | U | A write cancelled at shutdown (#447) | The final snapshot has the changes of the state and of the participant |
| STA-U-070 | U | A gained partition continues from the other node's snapshot (#447) | Value changed, device added and device deleted elsewhere → states, counts, participant items and checkpoints equal the other node's; the change feed tells it |
| STA-U-071 | U | Changes collected before a load (#447) | A failed write waits, then the partition is loaded → it is never written |
| STA-U-072 | U | A gained partition without the database (#447) | Reads fail → values and checkpoint from memory; devices added and deleted meanwhile are followed |
| STA-U-073 | U | A stored snapshot behind the log, memory further (#447) | Never written and old → value and checkpoint stay, participant not replaced; the next snapshot writes them |
| STA-U-074 | U | Each consumer and stream on its own (#447) | Participant further in `WP_LOG` or `WP_SYS` with records removed → kept, the state loaded; behind the stored one → replaced |
| STA-U-075 | U | Aggregates count devices, not servers | |
| STA-U-076 | U | A partly visible scope counts only the visible devices | |
| STA-U-077 | U | A scope without a visible device counts like an unknown one | |
| STA-I-001 | I | Snapshot persisted to PostgreSQL | After interval, `wp_state.items` has rows with JSON payloads; checkpoint rows per partition |
| STA-I-002 | I | Restart restores state | Ingest, stop node gracefully, start → same states (excluding derived timestamps) |
| STA-I-003 | I | Crash restores state | Kill node without shutdown snapshot → restart → state equals last acknowledged ingest (replay) |
| STA-I-004 | I | API state endpoints | GET state, batch, query and aggregates through the API test host (with T1.19: needs the API) |
| STA-I-005 | I | Recovery time target | 25,000 devices × 10 properties, 1 M records after snapshot → recovered < 60 s (nightly; CI scaled down ×10 with proportional target) |
| STA-I-006 | I | Server offline end-to-end | Simulator connection stopped → devices served with quality stale via API: tested as X-SIM-IRT-C-002 and, with the API, as E-004 |
| STA-I-007 | I | Snapshots of two nodes (#447) | Two nodes on three `nats-server` processes: each writes all its partitions and no other, in a periodic and in the final snapshot |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.11 | §4–§7, §9–§12 | STA-U-001…STA-U-035 |
| T1.11b | §6.3 (membership changes not named by the batch) | STA-U-048, STA-U-049 |
| T1.11d | §6.4 (consistency check while the workers write) | STA-U-058…STA-U-062 |
| T1.11e | §6.3 (reports before the initialisation, #492) | STA-U-080…STA-U-082 |
| T1.12 | §8 | STA-U-036…STA-U-047, STA-I-001…STA-I-003, STA-I-005, CMD-I-007 (STA-I-004 and STA-I-006 need the API: with T1.19) |
| T9.02g | §8.1 (snapshots in a cluster, #447), §8.3, §11 (1721…1724) | STA-U-065…STA-U-074, STA-I-007 |
| T1.25d | §6.5 (numbering and publishing in one step) | STA-U-057 |
| T9.02h | §8.2 (availability of servers after a failover or restart) | STA-U-063, STA-U-064 |
