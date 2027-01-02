# PIP — Pipeline (Event Log, Partitions, Ingest)

| | |
|---|---|
| Spec id | PIP |
| Projects | `src/service/Watchpoint.Pipeline` |
| Milestone | M1 |
| Tasks | T1.09 (§4–§6), T1.10 (§7–§9) |
| Design docs | [Core runtime §2](../../docs/modules/core-runtime.md#2-event-pipeline), [Technology stack §2.3](../../docs/architecture/technology-stack.md#23-why-nats-jetstream-as-event-log) |

## 1. Purpose and scope

The pipeline is the single entry point of everything that happens, and the **event log**
that makes it durable:

- receives **observations** from connections (property values, device events, health);
- validates and enriches them, drops unchanged values, partitions by device;
- appends accepted records to the **event log** (NATS JetStream) **before** any effect;
- hands records, in order per device, to in-process **partition subscribers** (STA, ALM,
  CMD…) and makes them available to **log consumers** (history, other nodes, federation);
- applies back-pressure and quotas; runs a **side-effect queue** for slow work.

Not in scope: what subscribers do with records (STA, ALM, CMD…); cluster ownership of
partitions (CLU — in M1 one node owns all partitions).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, MOD, REG, NATS.Net v2 client (`NATS.Client.JetStream`, Apache-2), System.IO.Hashing (XxHash32) | IRT (ingest), STA, CMD, EVT, ALM, HIS, CFG, AUT, CLU, FED, API (live fan-out through STA/ALM notifications) |

## 3. Project layout

```
Watchpoint.Pipeline/
├── Contracts/
│   ├── Observation.cs (Observation, ObservationKind), IObservationIngest.cs (with IngestResult)
│   ├── LogRecord.cs, LogEnvelope.cs, LogStream.cs, RecordKinds.cs, RecordBodies.cs, RecordCorrelation.cs, RecordOrigin.cs
│   ├── ILogRecordTypeRegistry.cs
│   ├── IPartitionSubscriber.cs (subscriber, IPartitionDispatcher, ILastValueSource, IIngestFloodingListener, IPipelineLifecycle), PartitionContext.cs
│   ├── IPartitionFollower.cs (partitions of other nodes, §7.5)
│   ├── IPartitionOperations.cs, OperationError.cs (what people ask of a partition, §8.3)
│   ├── IEventLogWriter.cs, IEventLogReader.cs, ILogConsumerFactory.cs, IEventLogSetup.cs, EventLogEndpoint.cs
│   ├── LogConsumerExtensions.cs (consumer helper), ISideEffectQueue.cs, Partitioning.cs
│   └── PipelineErrors.cs, PipelineException.cs
├── Internal/
│   ├── Log/EventLogWriter.cs, EventLogReader.cs, LogConsumer.cs, LogConsumerFactory.cs   (log logic, broker-agnostic)
│   ├── Log/ILogBroker.cs, LogEnvelopeJson.cs, LogMessageCodec.cs, LogNaming.cs, LogRecordTypeRegistry.cs, BrokerRetry.cs, Deadline.cs
│   ├── Nats/NatsConnectionProvider.cs, NatsLogBroker.cs (JetStream behind ILogBroker), NatsObservationTransport.cs (§8.1), StreamProvisioner.cs
│   ├── Ingest/IngestService.cs, ObservationValidator.cs, ConnectionQuota.cs, CoalescingBuffer.cs, IngestItem.cs, IIngestDirectory.cs (REG + MOD lookups)
│   ├── Ingest/ObservationLanes.cs (sender), ObservationIntake.cs (owner), ObservationDelivery.cs, ForwardedObservations.cs, IObservationTransport.cs, PartitionListeners.cs (§8.1)
│   ├── Operations/PartitionOperations.cs, OperationMessages.cs (§8.3)
│   ├── Nats/NatsPartitionBroadcast.cs (§8.2)
│   ├── Partitions/PartitionRouter.cs (workers, dispatcher, recovery, lifecycle), PartitionWorker.cs, PartitionFollower.cs (§7.5), LastValueCache.cs
│   ├── SideEffects/SideEffectQueue.cs
│   ├── RegistryOutboxPublisher.cs (§5.5), PipelineMetrics.cs, PipelineLogHealthCheck.cs, PipelineJsonContext.cs
│   └── PipelineOptions.cs (Log), IngestOptions.cs (Ingest, SideEffects)
├── PipelineModule.cs
└── PipelineLog.cs                 event ids 1600–1699
```

## 4. Partitioning

```csharp
public static class Partitioning
{
    public const int PartitionCount = 64;                    // fixed forever (changing it = data migration)
    public static int Of(Guid entityId);                     // XXH32(entityId bytes, seed 0) % 64
    public static int Of(DeviceId id) => Of(id.Value);
    public static int Of(ServerId id) => Of(id.Value);       // servers are partitioned like devices
}
```

The function is part of the stored data format and never changes. `entityId bytes` are the 16
bytes of the UUID in RFC 9562 network order (the order of the hexadecimal digits in the text
form; **not** the mixed-endian layout of .NET `Guid.ToByteArray()`), so any language computes the
same partition. PIP-U-001 pins golden values computed with an independent XXH32 implementation,
e.g. `00000000-0000-7000-8000-000000000001` → 53, `ffffffff-ffff-ffff-ffff-ffffffffffff` → 42.

All records about a device (or server) go to its partition. Records about alarms and
commands use the partition of their **source device** (so they are ordered with the device's
observations). Records with no device (system events, configuration) go to separate global
streams (§5.1).

## 5. Event log

### 5.1 Streams (JetStream)

| Stream | Subjects | Ordering | Retention | Content |
|---|---|---|---|---|
| `WP_LOG` | `wp.log.<pp>.<kind>` (`pp` = 00…63) | Per subject filter `wp.log.<pp>.>` | `MaxAge` = `Log:Retention` (default 7 days), `MaxBytes` = `Log:MaxBytes` (default 20 GB), discard old | Device-bound records |
| `WP_CFG` | `wp.cfg.<kind>` | Global | 30 days, 2 GB | Configuration and registry changes |
| `WP_AUT` | `wp.aut.<kind>` | Global | as `WP_LOG` (`Log:Retention`), 1 GB | Runs of automations (AUT §7.1) |
| `WP_SYS` | `wp.sys.<kind>` | Global | 30 days, 2 GB | System records (node, licence, health events not bound to a device) |

Common stream settings: file storage, `Duplicates` window 2 minutes (dedup by
`Nats-Msg-Id`), `MaxMsgSize` 1 MB, `AllowDirect` true, replicas 1 (3 in clusters, CLU),
`DenyDelete`/`DenyPurge` true. Subjects and stream names get the configured prefixes
(`Log:SubjectPrefix` default `wp`, `Log:StreamPrefix` default empty) so tests can isolate.

`StreamProvisioner` (contract `IEventLogSetup.EnsureStreamsAsync`, run by the host in startup
phase `Infrastructure`, order 20) creates or updates the streams idempotently, `WP_LOG` last:

- missing streams → created, all planned together (below);
- settings that drifted from the configuration (max age, max bytes, duplicate window, max message
  size, replicas, direct access, discard policy) → stream updated (log 1603);
- a difference JetStream cannot change — other subjects, storage type, retention policy, delete or
  purge protection off — → start-up fails with `pipeline.stream.incompatible`; the stream is not
  touched;
- JetStream **reserves** `MaxBytes` of every stream against its file store limit (`10047
  insufficient storage`; the bundled server's limit is 20 % of the free disk, min 10 GB, HST §7.4,
  less than the 25 GB the defaults ask for on most machines). How much is free cannot be asked for; a size is refused or not. So
  **the sizes of all missing streams are planned before the first one is made** (#865): the node reserves their sum with one empty
  stream (`WP_ROOM`, deleted at once) and lowers a common limit by a quarter and a third in turn until it fits, floor 64 MB. The largest
  stream gives way first (15 GB: `WP_LOG` 10 GB, the others as asked; 4 GB: all four 960 MB). Then the real ones are made; each
  smaller one is a warning (1604). When not even the floors fit **nothing is made**: `pipeline.stream.no_room` with the bytes needed, in the
  log and in the readiness check;
- one node at a time plans: it holds the empty stream `WP_SETUP`, which reserves nothing. A second node waits and then finds the
  streams. Both streams are deleted at the end; what a node left that stopped in between is taken away by the next start, after the
  same holder was there for 30 s. Who took over like that waits 2 s and plans only when the stream is still its own, because several nodes may have waited (log 1686 when a node could not delete its own);
- **what is there keeps its size**. An update that raises it is halved until it fits, never below the current size. When a server that
  joins has no room for its copies, its start fails with `pipeline.stream.no_room` and the size of all streams together; the streams stay as they were,
  except that small ones that did fit may already have their copies;
- **a disk that is really full** (measured with the pinned server): the bundled server takes at least 10 GB as its limit, also with less
  free, so the streams are made and the disk fills later. Then the server stops accepting: a write gets no answer (`pipeline.log.unavailable`), also after
  space is there again, until the server is restarted: the node does that by itself for the bundled server (HST §7.5). Every acknowledged record is kept. Health warns long before: free space of the
  data, log and event-log folders below 15 % or 20 GB is a warning, 5 % or 5 GB an error (HLT);
- NATS not reachable → retried for `Log:AppendTimeout` (log 1602), then `pipeline.log.unavailable`;
- **the server cannot write its store** (a full disk, an error of the disk): JetStream answers the creation of a stream with `10049 error creating
  store for stream` and says why only in its own log. That is no conflict of settings: it is treated like NATS not reachable. 10049 with another text is a refusal.
  The same holds for what the server says about itself: `10008` and `10009` (no leader, or not the leader), `10039` and `10076` (JetStream not running yet), `10118`
  and `10194` (the stream is offline);
- **the name is in use** (`10058`): says nothing about the settings. A cluster refuses a name as soon as another node's creation of it is proposed, but a read
  still answers "not found", or nothing, until the stream is made (measured, 2.15.2: after 28 of 301 refusals). So the node reads the stream, and creates again
  when it is gone, with a growing delay for `Log:AppendTimeout` (log 1602), then `pipeline.log.unavailable` with the text of the server. Only a stream that **was read** and
  differs in a setting that cannot change is `pipeline.stream.incompatible`. A full server says `10047` before `10058`: a node that wants the turn takes the
  lack of storage as final only when nobody holds the turn at three looks, 2 s apart;
- **where the codes come from**: from the source of `nats-server` 2.15.2, the pinned version (`server/jetstream_errors_generated.go`; that a name is refused before the
  stream can be read: `jsClusteredStreamRequest` and `jsStreamInfoRequest`). An upgrade of the server checks them again. A code that is not named here is refused
  at once, and the error carries its number and the words of the server. A wait is logged when it begins, with the reason (1602), and when it is over (1687); a stop ends it at once;
- **cluster still forming** (CLU §5): JetStream answers `10005 no suitable peers for placement` to
  the creation or update of a stream until the meta leader has heard from enough peers. The node
  waits, with a delay doubling up to 5 s (log 1616, at most once per 5 s), for **5 minutes**
  counted from the first refusal, one budget for all streams, then fails with
  `pipeline.stream.too_few_peers`. A shutdown ends the wait (HST §5.3). Five minutes is the default
  of `Database:StartupWait` (STO §8): the other wait of start-up for a dependency that another
  machine provides, long enough to start the other servers by hand. It is fixed, not a setting. A
  cluster too small for `Log:Replicas` answers the same and fails after the same time. Every other
  refusal fails at once (`pipeline.stream.incompatible`);
- **lack of storage in a cluster**: an update answers 10047, a creation 10005. 10005 is treated like
  10047 (smaller sizes down to the floor, then `pipeline.stream.no_room`) only when its
  description names `insufficient storage` and neither `peer offline` nor `miscellaneous issue`
  (compared ignoring case). A server counts a peer it has not heard from under one of those two,
  never as short of storage, so a forming cluster never reduces the size. Any other text is waited
  for. PIP-I-021 pins the wording of the pinned `nats-server`;
- **reservations in a cluster** (T9.02j, #461): the meta leader places a stream by what each server last reported, and a server reports
  a changed reservation at most once a second. Streams created faster than that together reserved more than there is; nothing in
  JetStream refuses it, and it does not go away: then `WP_LOG` fits at no size (10005 `insufficient storage`), the node does not start,
  and an update to a smaller size is refused too (10047). So with copies the node waits 2 s before it plans beside
  streams that are there, 2 s after the reservation of the plan is gone, and 2 s before existing streams grow. Only a start that makes streams waits. The wait is fixed because the
  state cannot be asked for: a client without the system account sees neither the limit of a server nor what the meta leader knows of it.
  **A cluster that already has too much reserved** does not recover by waiting. The operator raises `max_file_store` on every NATS server
  above the sum of the reservations (`reserved_storage` in `/jsz`) and restarts the servers; the streams and their records stay. The
  bundled server takes its limit from the free disk at every start (20 %, HST §7.4): there the operator frees or adds disk space. The
  error of the start says both;

Tests use small streams for the same reason (many scopes share one server).

The **sequence** used everywhere is the JetStream **stream sequence** of `WP_LOG`
(`ulong`, exposed as `long`). Checkpoints are per partition: "last WP_LOG sequence applied
for partition p".

### 5.2 Envelope

Every record is a NATS message with headers and a JSON body:

| Header | Value |
|---|---|
| `Nats-Msg-Id` | record id (UUID v7; for an event with a key a UUID v8 derived from it, INT S7; for `registry.changed` a UUID v8 derived from the revision, §5.5) — dedup |
| `Wp-Kind` | record kind, e.g. `property`, `event`, `health`, `alarm.raised` |
| `Wp-Schema` | body schema version, integer (`1`) |
| `Wp-Envelope` | envelope format version, integer (`1`) |
| `traceparent` | W3C trace context, if any |

Body (`LogEnvelope`, JSON profile `Log`):

```json
{
  "id": "0192…",
  "kind": "property",
  "ts": "2026-11-03T09:00:00.123Z",
  "src": "2026-11-03T09:00:00.100Z",
  "p": 17,
  "dev": "0192…",
  "srv": "0192…",
  "origin": { "type": "connection", "id": "0192…" },
  "corr": { "command": null, "alarm": null, "automationRun": null },
  "body": { … kind-specific … }
}
```

| Field | Meaning |
|---|---|
| `ts` | Received time (node clock, UTC ms) |
| `src` | Source time from the integrated system, if known |
| `p` | Partition |
| `dev` / `srv` | Device id / server id (one of them for device-bound records) |
| `origin.type` | `connection`, `user`, `system`, `automation`, `script`, `federation` |

Rules:

- **Deterministic serialisation**: every member is written, in the order above, without
  whitespace (only `corr.script` `{ id, run, depth }` is left out when no script caused the record, SCR §7); absent values are `null`; ids are lowercase UUIDs; times are UTC with milliseconds.
- **Forward compatibility**: readers ignore members they do not know and accept missing optional
  ones (`src`, `p`, `dev`, `srv`, `origin`, `corr`), so members can be added without a version
  change. A change readers cannot ignore increments `Wp-Envelope`; a record with a newer envelope
  version, or one that cannot be decoded (no `id`, `kind`, `ts` or `body`), is logged (1605) and
  skipped by readers and consumers — it never blocks a partition.
- **Validation before publish** (`LogEnvelope.Validate`, error `pipeline.record.invalid`): `id`,
  `kind`, `ts` present; kind = 1–4 dot-separated tokens of ASCII letters and digits, each starting
  with a lowercase letter, ≤ 64 characters, and **registered** (§5.3); `body` a JSON object; in
  `WP_LOG` a `dev` or `srv` and `p` = `Partitioning.Of(dev ?? srv)`; in the global streams `p` = 0.
- **Size**: header block + body ≤ 1 MB, checked before publish (`pipeline.record.too_large`). A
  batch is validated as a whole: one bad record and nothing of the batch is appended.

```csharp
public sealed record LogEnvelope(Guid Id, string Kind, DateTimeOffset Ts, DateTimeOffset? Src, int P,
    DeviceId? Dev, ServerId? Srv, RecordOrigin Origin, RecordCorrelation Corr, JsonElement Body);

public sealed record LogRecord(long Sequence, LogEnvelope Envelope)
{
    public int SchemaVersion { get; init; }                  // Wp-Schema
    public string? TraceParent { get; init; }                // traceparent header
    public ActivityContext? GetTraceContext();
    public T BodyAs<T>(ILogRecordTypeRegistry registry);    // deserialise with the registered type info
}
```

### 5.3 Record kinds (M1)

| Kind | Body | Produced by |
|---|---|---|
| `property` | `{ "path": "doorPosition.position", "value": WpValue, "quality": "good", "prev": WpValue? }` | PIP ingest |
| `property.cleared` | `{ "path": "accessEvents.lastAccess", "upTo": time, "value": WpValue }`: the personal data of the property was cleared, no change of the value (STA §6.7) | STA |
| `event` | `{ "path": "doorPosition.forced", "payload": { field: WpValue }, "severity": "alarm" }`; `"replayed": true` only for an event a remote host replayed from its buffer later than `Hosts:ReplayAlarmCutoff` (IHO §10; ALM raises no event-type alarm for it) | PIP ingest |
| `health` | `{ "connectivity": "online", "faults": ["batteryLow"], "reason": "…"? }` (full health state) | PIP ingest |
| `registry.changed` (WP_CFG) | `{ "revision": 42, "context": {…}, "changes": [{ "entity": "device", "id": "…", "kind": "updated" }] }` | REG |

Modules register further kinds (`alarm.*`, `command.*`, `config.published`…) through
`ILogRecordTypeRegistry.Register<TBody>(kind, schemaVersion, JsonTypeInfo<TBody>)`. A record can
only be **appended** with a registered kind (its schema version becomes `Wp-Schema`). Kinds, or
schema versions newer than the registered one, encountered when reading are yielded by the reader
and **skipped** by the consumer helper with a debug log (1606) — forward compatibility in
mixed-version clusters (`ILogRecordTypeRegistry.CanRead`).

`registry.changed` (REG §6): one record per committed batch, in revision order. REG stores the
record in its outbox table in the transaction of the batch; the **outbox publisher** (§5.5) appends
it to `WP_CFG` with a record id derived from the revision, so a publish repeated after a crash is a
duplicate for the log. Delivery is at least once: a consumer treats `revision` as its idempotency
key (a record whose revision is at or below the last one applied is skipped). A gap in the
revisions means a record the log refused (§5.5): the consumer reads the registry again.

### 5.4 Writer and reader contracts

```csharp
public interface IEventLogWriter
{
    // Appends in order; completes when JetStream acknowledged all (durable). Same-partition order preserved.
    ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct);
    ValueTask<long> AppendGlobalAsync(LogStream stream /* Cfg | Sys */, LogEnvelope record, CancellationToken ct);
    // Both throw PipelineException: pipeline.record.invalid / pipeline.record.too_large (nothing appended),
    // pipeline.log.unavailable (per partition a prefix of the records is stored; repeat with the same records).
}

public interface IEventLogReader
{
    // Ordered replay of one partition from a sequence (inclusive), until the current end.
    IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct);
    // Ordered replay (global sequence order) of several partitions with ONE consumer: used by recovery (§7.4).
    IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct);
    // The same up to an end the caller already has from GetRecoverySequenceAsync (§5.4: a cluster proves an end once only); also
    // ReadGlobalAsync and FindSequenceAsync.
    IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, long toSequence, CancellationToken ct);
    IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct);
    ValueTask<long> GetLastSequenceAsync(CancellationToken ct);
    // A sequence not after the end, at once: where a later search begins (§8.1), never whether there is more.
    ValueTask<long> GetKnownSequenceAsync(CancellationToken ct);
    // The end for a recovery only: does not wait for a quiet stream of a cluster, which gets a mark instead. Also GetRecoveryEndAsync.
    ValueTask<long> GetRecoverySequenceAsync(LogStream stream, CancellationToken ct);
    ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct);   // after retention
}

public interface ILogConsumerFactory
{
    // Durable pull consumer (survives restarts), at-least-once, explicit ack, used by HIS and other nodes.
    ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter,
                               LogConsumerOptions options);
    // Follower: every caller gets every record, nothing is stored in JetStream (T9.02g).
    IAsyncEnumerable<LogFollowerBatch> FollowAsync(LogStream stream, IReadOnlyList<string> kindFilter,
        long? fromSequence /* null = only new records */, int maxBatch, TimeSpan pollInterval, CancellationToken ct);
}
public sealed record LogFollowerBatch(IReadOnlyList<LogRecord> Records, long Position);
public interface ILogConsumer : IAsyncDisposable
{
    IAsyncEnumerable<LogRecordBatch> ReadBatchesAsync(CancellationToken ct);   // up to MaxBatch records or MaxWait
}
public sealed record LogRecordBatch(IReadOnlyList<LogRecord> Records, Func<CancellationToken, ValueTask> AckAsync)
{
    public int Delivery { get; init; }          // 1 for the first delivery of the batch
    public bool IsLastDelivery { get; init; }   // dropped if not acknowledged this time
}
public sealed record LogConsumerOptions(int MaxBatch = 1000, TimeSpan? MaxWait = null /* 1 s */,
    TimeSpan? AckWait = null /* 60 s */, int MaxDeliver = 10);

public enum LogStream { Log, Cfg, Sys }

public static class LogConsumerExtensions   // consumer helper
{
    public static Task ProcessAsync(this ILogConsumer consumer, LogProcessingOptions options,
        LogRecordHandler handler, CancellationToken ct);
}
```

Durable consumer rules (at-least-once, **in stream order**):

- JetStream consumer: durable, pull, explicit ack, `DeliverPolicy.All`, created or updated on the
  first read (idempotent; a consumer deleted meanwhile is created again). Kind filters become
  subject filters (`wp.log.*.<kind>`; `*` = one token, trailing `>` = the rest, e.g. `alarm.*`).
- A batch is returned as soon as records are available (up to `MaxBatch`); an idle consumer long-polls
  for `MaxWait` (JetStream's minimum is just above 1 s).
- `AckAsync` acknowledges every record of the batch and completes when JetStream confirmed the
  last one. **Asking for the next batch without acknowledging yields the same batch again**
  (`Delivery` + 1) from memory: nothing newer is fetched while a batch is open, so later records are
  never delivered before earlier ones. JetStream's own redelivery (`nak`, `AckWait`) is not used for
  this, because JetStream delivers newer messages before redelivered ones.
- After `MaxDeliver` deliveries without acknowledgement the batch is dropped: logged as an error
  with its sequence range (1609) and acknowledged. `MaxDeliver` is enforced by the client; the
  JetStream consumer has no delivery limit, so the server never drops a record silently.
- **Restart**: when a consumer is opened and JetStream still holds deliveries that were never
  acknowledged, the consumer is rewound to its acknowledgement floor (consumer reset API; on servers
  without it the consumer is re-created at floor + 1). Reading resumes right after the last
  acknowledged batch, in order. Records acknowledged by a lost ack may come again and are dropped by
  sequence.
- **Records lost on the way**: a pull request the client gives up (no heartbeat for about a second) may
  still have been answered, and JetStream then holds records nobody received until `AckWait`. The
  consumer notices it by a gap in JetStream's delivery numbers, or on an idle poll by deliveries it
  never saw; it is opened again (log 1617) and rewound as after a restart, once per loss: the count starts over with the
  rewound consumer, so a record that has left the stream meanwhile is not waited for. Otherwise newer records
  would be acknowledged first, and the late ones dropped by sequence. Nothing handled is handled again: a rewind
  happens only while no batch is open, and records up to the last acknowledged one are dropped by sequence.
- **Another reader's last request** (T9.02y2). A durable consumer has one reader at a time, held by a lease (CLU §5). The one that loses the lease stops asking
  before the next one can hold it, but a request of it may still wait at the server and take a record nobody receives. The next reader notices it as any
  record lost on the way, because it counts from the number of deliveries that the server gives **in the answer to the rewind**. Until T9.02y2 it asked for that
  number afterwards: a record taken in between was counted, never missed, and dropped by sequence when it came again. That could lose a record for good, without
  a log line, for the readers of a durable consumer: the six of the history (HIS §5) and the two of the alarm notifications (ALM). Followers
  (automations, group commands, live events) and the partitions keep their own position and were not concerned.
- A NATS outage is retried with back-off (log 1602); the consumer resumes by itself.

Follower rules (T9.02g), for work that **every** node of a cluster does with the whole stream. A durable consumer is shared by the nodes
that open it under one name, so each record reaches one of them; a durable per node would stay behind when a node leaves for good.

- The caller keeps the position. The first batch is empty and says where the follower starts; every later one carries the position up to
  which the stream was read, also when the last records were of other kinds. Nothing is acknowledged: a caller that failed follows
  again from its last position, and may see records again.
- Every `pollInterval` the follower asks for the end of the stream and reads up to it, as a replay does. A read that breaks off resumes after
  the last record; without an answer for `Log:AppendTimeout` the follower ends with `pipeline.log.unavailable`.
- **Behind the retention**: when records it did not read yet were removed by the retention (a node was away, or too slow, for longer than the
  stream keeps them), it goes on with the oldest record there is and says so (log 1618). The records between are lost for this caller; waiting would
  not bring them back. A start below 1 means the oldest record there is: nothing is missing then and nothing is logged.

`ProcessAsync` (the way modules consume): calls the handler once per record in sequence order;
skips records at or below the last applied sequence (`LogProcessingOptions.LastAppliedSequence`:
a handler that stores `LogRecord.Sequence` with its effect is idempotent across restarts) and
records this node cannot read (1606); a failing handler makes the batch come again after a
back-off, starting at the failed record (1607); a record still failing on the last delivery is
logged (1608) and skipped; the batch is acknowledged only after every record was handled, and the
acknowledgement is repeated until the log confirms it. The handler runs inside an activity that
continues the trace of the append (`traceparent`).

Replay of a partition uses an **ordered consumer** with filter `wp.log.<pp>.>` and
`DeliverPolicy.ByStartSequence`. `ReadPartitionsAsync` uses one ordered consumer with filter
`wp.log.>` when all 64 partitions are requested, otherwise one filter per partition.
A replay covers the sequences up to the last one present when it started. **It ends without an error only when it is complete.**
JetStream saying that nothing is pending is only the view of the server the consumer runs on; in a cluster that one may have just come
back and still be catching up, and a single question may be answered by a former leader (#419). So for a stream with copies on other
servers (the stream itself says so, their number grows with the cluster):

- **The reading proves its end itself.** A server has a stream without gaps up to some point. When nothing is pending before the last
  sequence, the rest is read again with the subject of the last message there is as one more filter: a server that delivers that
  message had everything before it, and one that ends without it is behind, so the replay goes on elsewhere. When the last
  messages are gone (retention, a damaged file), the list of the deleted sequences names the last one there is.
- **The end is the one of the majority** (`GetConfirmedStateAsync`). The answer must come from a leader that heard from more than half of
  the replicas within 4 s: a former leader that was cut off answers too until it hears of its successor (the others elect one
  after at least 4 s). That alone is no proof: a former leader notes the contact before it reads that there is a new one. So the
  leader is asked again until it heard from the majority after its first answer, and once more after that; it must be the same leader all the
  time. The others answer it at least once a second, so this takes up to about a second.
- **A message that is found is true from any server; "none" is not.** A search by time (`FindSequenceAsync`) or a question for a message
  (§5.6) that finds nothing is confirmed in the same way before it counts.
- **A follower** looks at the end again and again; it asks once, and reads up to there with the same proof.

- **A recovery does not wait for a quiet stream: it writes a mark** (`GetRecoverySequenceAsync`, `GetRecoveryEndAsync`). When the leader has
  heard from nobody 50 ms after its first answer, or it is not the leader any more, one empty message goes to `wp.<stream>._end`. The majority confirms
  it as every record, so its number is an end, and everything acknowledged before the question is in front of it. Without a confirmation there is no
  end: the recovery waits and asks again. One mark serves all who wait at that moment on a node; who asks while it is written shares the next.

Only what nobody can work without asks in this way: the recovery of partitions and of the state (§7.4), the follower after a change of the owner
(§7.5), a worker that looks for its records after a failed append (§7.3), the first operation of a new owner (§8.3) and the node that
begins to write the groups of commands (CMD §8.1). Every other question
(live lists, the watcher, automations) waits up to the second, because it comes again and again. One place asks simply
(`GetKnownSequenceAsync`): a node that sends observations to the owner of their partition (§8.1) notes a sequence that is not after the present end.
An older one is right too, it only makes a later search longer, and the first event of a quiet site must not wait. A recovery asks once and replays up to
that end; the first available sequence is a lower bound and needs no proof. Measured with three servers: an end takes about 55 ms in a log in use;
in a quiet one up to 1 s (1.8 s highest) without a mark and about 70 ms with one. With one server nothing of this is asked and no mark is written for it (only the one that tries a quiet log, §7.3). The first operation
of a new owner in a partition takes about 0.3 s in a quiet cluster, 0.2 s of them for reading the log as before: a search up to a known end reads once,
together with the last message, and not once for each mark.

**A mark is no record, and nothing is missing where it stands.** It has a sequence and stays until the retention takes it; it is never deleted, so the
numbers have no gap. Its kind begins with an underscore, which no record's can. Everything that reads the streams goes through the replay, the durable consumer or
the search of the broker, and these three step over it: no record, not "unknown" (1606), not lost. A durable consumer acknowledges it. The
statistics count marks apart: they are in no rate and in no average size of a record.

After a
connection loss the replay resumes after the last record it yielded (no gap, no duplicate), and
fails with `pipeline.log.unavailable` after `Log:AppendTimeout` without progress.
Measured ([ADR-001](../decisions/ADR-001-nats-jetstream-event-log-and-leases.md)): whole-log
replay ≈ 180k records/s; a filtered replay costs about the same as scanning the whole log range
(one partition ≈ 16k records/s delivered), so recovery never runs 64 filtered consumers.

Writer rules (ADR-001, amended by T1.09):

- **One lane per partition** (and per global stream): at most one publish of a lane is in flight;
  the next record of a partition is sent only after the previous one was acknowledged. Lanes run
  concurrently (≤ 66 publishes in flight, one NATS connection for the writer). This replaces the
  window of 1,024 in-flight acks of ADR-001: with several unacknowledged publishes of **one**
  partition in flight, a lost first publish and a stored second one end up in the wrong order after
  the retry, and the log cannot be corrected (`DenyDelete`). Measured (4 vCPU, nats-server 2.15.2
  in Docker): ≈ 41,000 records/s over 64 partitions, ≈ 4,000 records/s on one partition (raw
  JetStream: 50,000 and 4,700; the unsafe window: 89,000). The 20,000 records/s budget holds as
  soon as about six partitions are active; one device is limited to 2,000/s by its quota (§8).
  These figures are R1. At R3 (clusters, CLU §4: majority acknowledgement) each lane waits for a
  replicated ack, so per-partition throughput is expected to fall to roughly half or a third
  (≈ 1,300–2,000 records/s). T9.01 measures it; below 2,000 records/s per partition, atomic batches
  per worker batch (ADR-001 decision 2) are implemented before T9.02. **Measured (CLU-U-082, T9.01)**: three
  nats-server 2.15.2 on one 4 vCPU machine, R3, appends of 100 records: fenced lane 1,250–1,950 records/s on one
  partition (unfenced 1,600–2,150), 15,000–19,000 records/s over 64 partitions. Below 2,000: the atomic-batch path is
  required before T9.02.
- After a timeout (2 s per attempt) or a connection loss the writer **re-sends the same envelope
  with the same `Nats-Msg-Id`** with back-off (50 ms doubling to 1 s) until acked (the 2 min
  duplicate window makes this exactly-once in the log; a duplicate ack carries the sequence of the
  stored record); callers are completed only on ack.
- **Nothing is buffered** in the writer: callers wait for their lane. While the log is unreachable
  an append waits at most `Log:AppendTimeout` (30 s), then fails with `pipeline.log.unavailable`.
  A caller that repeats the call must use the same record ids and do so within the duplicate
  window (`AppendTimeout` ≤ 90 s keeps the writer's own retries inside it).
- A batch is validated and encoded before the first publish (§5.2).
- M1 sends no expected-sequence headers (one owner). Fenced appends (CLU T9.01) use
  `Nats-Expected-Last-Subject-Sequence` **with** `Nats-Expected-Last-Subject-Sequence-Subject =
  wp.log.<pp>.>` (CLU §5); the lanes are what fencing needs (one awaited publish per partition).
  As built: the writer fences when `IWorkOwnership` (K §6.1) is clustered. Each partition lane reads the last
  sequence of `wp.log.<pp>.>` once (`ILogBroker.GetLastAsync`), then publishes with that expected sequence and the
  header `Wp-Fence: <token>` (from `IWorkOwnership.PartitionFence`). A partition not owned here is refused before any
  publish (`pipeline.partition.not_owned`). On "wrong last sequence" (10071/10164) it reads the last record again:
  its own message id → adopt that sequence (an earlier attempt was stored); same sequence as expected → retry;
  otherwise another writer appended → `cluster.fence.stale_token` (Conflict), `IWorkOwnership.ReportFencedOut`
  (the lease is dropped, the worker stops) and the lane re-reads on its next gain.

**A lost or restored stream** (T9.02k, #469). `GetEndAsync` gives a stream's identity (the ticks of its creation time) and its last
sequence, as the leader says. A recovery compares the stored positions with it (STA §8.4); when the leader cannot be read, nothing is
decided.

### 5.5 Registry outbox publisher (T1.09b)

`RegistryOutboxPublisher` (a hosted service of the module, exactly one per node) publishes the
registry's transactional outbox (REG §6, §10, `IRegistryOutbox`) to `WP_CFG`:

- **Loop**: read the oldest unsent records (at most 100, revision order); for each, in order:
  append it with `IEventLogWriter.AppendGlobalAsync(Cfg)`, then mark it sent. A record is marked
  sent **only after the log acknowledged it**. When nothing is unsent, sent rows are pruned (below)
  and the publisher waits for the registry's signal (`IRegistryOutbox.WaitForRecordsAsync`, a commit
  on this node) or the poll interval of 5 s (records of another node, a missed signal).
- **Record**: id = `RecordId(revision)`, a UUID v8 (RFC 9562) whose last eight bytes carry the
  revision (prefix `REGCHG`), so a repeated publish carries the same `Nats-Msg-Id`; kind
  `registry.changed`; `ts` = the commit time of the batch (`created_at`); `p` 0; origin `user`
  when the context's user id is a UUID, else `system`; body §5.3.
- **Log down**: `AppendGlobalAsync` fails after `Log:AppendTimeout` with `pipeline.log.unavailable`;
  the publisher logs 1611, waits (1 s doubling to 30 s, `TimeProvider`) and repeats the **same**
  record; nothing later is sent before it. Callers of `IRegistryWriter.ApplyAsync` are not affected.
  When the backlog is published, or after failed attempts, 1612 is logged.
- **Restart**: the publisher starts from the oldest unsent record. A node that stopped between the
  acknowledgement and the mark publishes the record again: within the 2 min duplicate window the
  log stores it once; later it is stored twice, which the revision-based consumer rule (§5.3) absorbs.
- **Refused record**: a record the log cannot store (`pipeline.record.too_large`: a batch of
  thousands of changes exceeds 1 MB; `pipeline.record.invalid`) is logged (1613), skipped and
  marked sent; consumers see the gap and resynchronise from the registry. Since T1.09c the registry
  refuses, before commit, a batch whose record would exceed the log's limit (`registry.batch.too_large`,
  arg `bytes`, REG §6), so this path is defence in depth (a hand-built or legacy row). The module registers
  `RegistryRecordLimit`, the `IRegistryRecordLimit` (REG §6) the writer measures with: the envelope built by the
  publisher, encoded by the log codec with a `traceparent` header, against `Log:MaxMessageSize`.
- **Database down**: a failed outbox read or mark is logged (1614) and retried with the same
  back-off; a mark that fails after a successful publish leads to a repeated publish (above).
- **Retention**: sent rows are deleted 24 h after they were sent, checked at most once an hour
  while idle; unsent rows are never deleted, so a log outage of any length loses nothing (the
  outbox grows by one row per batch meanwhile).
- These values (poll 5 s, back-off 1–30 s, batch 100, retention 24 h, prune hourly) are fixed in
  `PipelineOptions`, not configurable in M1; tests shorten them.
- **Several nodes (M9)**: one database must have one publisher. The publisher receives the Kernel
  `ILeaseGate` (K) and awaits `WaitUntilHeldAsync("registry-outbox", ct)` before each run of its loop,
  stopping when the lease is lost (the returned token is cancelled: 1615, the run ends without marking more and
  the publisher waits for the lease again; a record appended but not yet marked is published again by the next
  holder, which the revision dedup id absorbs). The module registers `AlwaysHeldLeaseGate` unless one is registered. CLU (T9.01) implements the gate with its lease manager (CLU §5); the
  M1 implementation is always held. PIP never references CLU and CLU never reaches PIP internals.
  Until M9 the revision-derived ids make an accidental double publisher harmless within the duplicate
  window.

### 5.6 A lost or restored log (T9.02o, #511)

A stream can be emptied, lost or put back from an older backup under a running node. Each node looks at the four streams every 2 s
(`IEventLogIdentity`) and keeps what it saw of each in the database (`wp_state.log_streams`, STO §7.3): the generation, the creation
time, and the sequence, message id and time of the newest record. A node that was off reads the same row at its start, before anything
goes on from a position (start-up phase `Recovery`, before the handshake of §7.4).

The stream was **replaced** when its creation time differs, when it ends before the stored sequence, or when it holds another message id
at it (a restore of the server's files keeps the creation time, and the stream may already have passed the old number). The same is asked
of a record a reader saw, before it drops a delivery as already acknowledged. A record that retention removed proves nothing, nor does a
hole. Before a stream counts as replaced, its state is confirmed (§5.4): a former leader has less for a moment. No answer decides nothing,
so an outage is never taken for a replaced log.

A stream that was **moved** is the same one (CLU §4.3): `IEventLogMoves` knows the creation times before and after the copy. The row then holds the new
time, and in `known_as` the one positions were stored with, so every node, also one that joined later, goes on from them.

The first node to see it raises the generation, and one system event is written (`eventLog.replaced`: stream, time of the newest record
known, time of the newest one there is now). The health item `log.replaced.<stream>` (HLT §5) says the same on every node until an
operator acknowledges it. A **durable consumer** carries the generation of its stream (consumer metadata `wp.generation`); one of an
earlier generation is deleted and reads the stream from its start. History writes by record id, so a record read again adds no row.

**Reading again, consumer by consumer.** The durable consumers are the six of history (HIS §5), which only write history
tables, and the two of the alarm messages (ALM §14.1).

| Consumer | Reading a record a second time |
|---|---|
| `his-events`, `his-events-sys` | The row of that id and time stays as it is, purged or erased names included; a row that is gone comes back, its day is noted and the privacy purge takes it again (HIS §12); retention drops it again |
| `his-alarms`, `his-alarms-sys` | Timeline rows by record id; an occurrence only moves to a newer `(generation, sequence)` (HIS §5) |
| `his-commands` | As the alarms |
| `his-properties` | Rows by record id; a deadband property may keep a sample it left out the first time. Gaps (HIS §5.1) begin and end again, by the time they began |
| `alm-notify`, `alm-notify-sys` | One request per notification id, kept longer than the log keeps records: no message is sent twice. One that was never sent goes out, as late or not at all when its alarm is closed |

A record of a day that the archive already holds (HIS §11) waits and is dropped by id when the day is taken again: no second row and no
second file (HIS-I-038).

None sends a message a second time or a command, or raises an alarm. A record received before the replacement raises no `history.lagWarning`
(a system event that rules act on). The lag metric of the consumers shows the re-reading.

**Followers.** A follower (`ILogConsumerFactory.FollowAsync`) keeps a sequence, so it would drop the new records of a replaced stream. It goes
on instead from the first record of the new stream that is newer than the newest one known before, compared by the time the **log server**
gave each message (never the time inside a record), less 5 s for the difference between the clocks of two servers. What it handed out
already it recognises by record id. What is older is not handed out, so a restored log shows no old alarm, popup or command; the node that
writes the replacement says once how many records that leaves out, and which (1680). In a recreated stream everything is newer. Each batch
says the generation of its position; the positions of followed partitions and of the system alarms start again with it
(`IPartitionFollower.OnLogReplaced`), and what is shown is kept. A stream of its own (`WP_AUT`) gets the same by following it.

The ids are remembered by the running follower only. One that starts anew at a replacement hands out the records of the margin (5 s, plus up
to 2 s by which the stored newest record lags) once more: a view shows a line twice, and a system alarm that counts events may count those
few twice, which raises too early rather than not at all.

**A node's own partitions.** When the generation changes, each partition worker tells its subscribers on the worker
(`IPartitionSubscriber.OnLogReplaced(partition, position)`, position = the record before the resume point): no position of the partition,
in memory or in a snapshot, stays past it; the state stays, nothing is emitted and no command is sent. STA moves its own positions and
those of the snapshot participants and replaces the stored ones at the next snapshot (STA §8.4). A command that waited for its result
ends by its time limit as always. A worker takes the generation before the positions of its partition are read, so a replacement it recovered
from is not told again. At the start of a node the state restores its snapshots before the pipeline does this: a replacement seen in that
moment is found by the next recovery only. A worker does not wait for the tick: before it applies records appended just now it takes the
generation, and when one of them has a number the partition is already past, it looks at the log itself, with the last record it applied.
Such a record is skipped only when the log also answers that it already held it (a resend, IHO §10): a record stored now is applied
whatever its number, so none is lost while the look cannot be made (the database does not answer). The positions then move at the tick
that sees the generation.

**The owner's writes.** A fenced partition write that finds the partition's end behind what the node wrote last goes on from that end: another
writer only moves it forward, so the log was put back.

**`WP_AUT`** (runs of automations): the engine starts again when `WP_AUT` or `WP_LOG` was replaced. Runs from before that are ended and named, and
requests from before that start nothing (AUT §7.1): no action of a run is performed again. A stream added to the log is watched like these.

**A missing stream.** A node creates the streams at its start (§5.1). A running node creates a stream it knew again only after the leader
has said without a break for `Log:RecreateMissingAfter` that it does not exist, and only one node of a cluster does it.

**Restoring a backup of the log** (operations): stop the nodes, restore, start them. A stream restored while nodes run must be back within
`Log:RecreateMissingAfter` of its removal. A restore that comes after a node created the stream again is refused by the server (the
stream exists): delete the new stream and restore, which is noticed as another replacement; what was written to the deleted one is lost.

## 6. Ingest contract (used by IRT)

```csharp
public enum ObservationKind { Property, Event, Health }

public sealed record Observation
{
    public required Guid Id { get; init; }                     // generated by the sink (v7); dedup key
    public required ObservationKind Kind { get; init; }
    public DeviceId? Device { get; init; }                     // exactly one of Device/Server
    public ServerId? Server { get; init; }
    public PropertyPath? Property { get; init; }               // Kind=Property
    public WpValue Value { get; init; }                        // Kind=Property
    public string? ReportedUnit { get; init; }
    public Quality Quality { get; init; } = Quality.Good;
    public EventPath? Event { get; init; }                     // Kind=Event
    public IReadOnlyDictionary<string, WpValue>? Payload { get; init; }
    public HealthReport? Health { get; init; }                 // Kind=Health
    public DateTimeOffset? SourceTime { get; init; }
    public required ConnectionId Connection { get; init; }
    public CommandId? CorrelatedCommand { get; init; }
}
public sealed record HealthReport(Connectivity Connectivity, IReadOnlyList<string> Faults, string? Reason);
// Connectivity and Quality are defined in the Kernel (K §10).

public interface IObservationIngest
{
    // Completes when every accepted observation is durable in the log (or coalesced/unchanged).
    ValueTask<IngestResult> IngestAsync(IReadOnlyList<Observation> batch, CancellationToken ct);
}

public sealed record IngestResult(int Accepted, int Unchanged, int Coalesced,
    IReadOnlyList<RejectedObservation> Rejected);
public sealed record RejectedObservation(Guid ObservationId, Error Error);
```

Batch size limit: 5,000 observations (`pipeline.batch.too_large`, `IngestLimits.CheckBatchSize`).

Rules of `IngestAsync` (T1.10):

- **Bad input is never thrown.** Every observation ends in exactly one outcome: accepted, unchanged,
  coalesced, rejected (in `Rejected`, with the error) or dropped because its target is disabled
  (counted in no field). A batch above the limit rejects **all** its observations with
  `pipeline.batch.too_large`. Only cancellation throws (`OperationCanceledException`); observations
  already handed to a partition are then still processed.
- **Completion = durability.** The call completes when every observation has its outcome, i.e. when
  the accepted ones are in the log and the subscribers saw them. An observation waiting for the
  connection quota (§8) keeps its call open until it is appended or replaced by a newer value, so a
  connector that awaits its calls is slowed down to its quota.
- **Order.** Observations of one call reach their partition in the order of the batch, also when part
  of the batch waited for the quota. Calls of one connection that run concurrently have no order
  between them (the IRT sink sends one batch at a time per connection).
- The record id of an accepted observation is `Observation.Id`: a connector that sends an observation
  again after an error does not create a second record (JetStream duplicate window).
- After `IPipelineLifecycle.StopAsync` observations are rejected with `pipeline.log.unavailable`.

## 7. Ingest processing (T1.10)

```mermaid
flowchart LR
    S["IngestAsync(batch)"] --> V["Validate + normalise<br/>(MOD, REG)"]
    V --> Q["Connection quota<br/>(token bucket)"]
    Q -- within quota --> R["Route to partition channel<br/>(bounded)"]
    Q -- over quota --> CB["Coalescing buffer<br/>properties: latest per path<br/>events/health: FIFO"]
    CB -- drained as tokens refill --> R
    R --> W["Partition worker"]
    W --> D{"Changed?<br/>(last value cache)"}
    D -- no --> T["Touch: refresh lastSeen<br/>(subscribers notified, no log)"]
    D -- yes --> A["Append batch to WP_LOG"]
    A --> SUB["Partition subscribers<br/>in order (STA, ALM, CMD…)"]
    SUB -- follow-up records --> A
```

### 7.1 Validation and normalisation (`ObservationValidator`)

For each observation, in this order; the first failure rejects it:

| Step | Rule | Error |
|---|---|---|
| 1 | Exactly one of `Device`/`Server`; fields required by `Kind` present | `pipeline.observation.malformed` |
| 2 | Target exists in REG and belongs to `Connection` (device's server's connection) | `pipeline.target.unknown` / `pipeline.target.foreign` |
| 3 | Target enabled; disabled → **dropped silently** (counted `disabled`, not an error) | — |
| 4 | Property/event exists in the type (and capability not in `UnsupportedOptionalCapabilities`) | `model.property.not_found` / `model.event.not_found` |
| 5 | Value / payload validated and normalised by MOD (incl. unit conversion; a number whose type declares no unit is converted to the device's `unit` attribute, SCM §5 `measurement`) | `model.value.*` |
| 6 | `SourceTime` not more than `Ingest:MaxFutureSkew` (default 5 min) in the future; else replaced by received time and a `clockDrift` hint passed to STA (health fault raised by STA if persistent) | — |
| 7 | Health faults are known codes (MOD `health.faults` enum) | `model.value.enum_unknown` |

Rejected observations are returned in `IngestResult.Rejected`, counted per connection and
error code (metric `watchpoint.pipeline.observations`, `outcome=rejected`, `code`), and logged at
most once per minute per (connection, code) (log 1620 with the count since the last line and a
sample id).

Notes (T1.10):

- **Validation runs before the quota.** It is in-memory and cheap (registry snapshot, type
  catalogue), so a rejected observation consumes no token and — more important — can never replace a
  valid value in the coalescing buffer.
- Step 1 also rejects an empty id, an undefined `Quality` or `Connectivity`, and fields of another
  kind (a property observation carrying an event path or a health report).
- Step 4: a target whose type is not in the catalogue has no properties and no events.
- Step 5 is entirely MOD's (`IValueValidator`): decimal arithmetic, culture-invariant; the pipeline
  adds nothing to it. The severity of an `event` record is the event's severity in the type.
- Step 7: the health faults are a **set**: duplicates are removed and the codes are stored in ordinal
  order, so the same state always compares equal (§7.2). A type without `health.faults` accepts no
  fault. An empty `Reason` is stored as `null`.
- The registry lookups are behind `IIngestDirectory` (device → its server's connection, enabled, type,
  unsupported capabilities), implemented on `IRegistryReader` and `ITypeCatalog`.

### 7.2 Change detection (`LastValueCache`, per partition worker)

- Key `(target, propertyPath)` → last appended value + quality. Initialised from STA at
  recovery (STA provides the current values to the worker before it starts).
- Property observation equal to cached value **and** quality → `Unchanged`: no log record;
  subscribers receive `OnTouched(target, path, receivedTime)` (STA updates `lastSeen`,
  clears `stale`).
- Health observation equal to current health → `Unchanged` (touch).
- **Personal data that is past** (#986, STA §6.7): a value whose source time is not later than what was cleared of the property, one without a source time
  after something was cleared, and one older than the limit of the site come in without their personal members. If only those differ from the last value,
  it is `Unchanged`, also when the last value still has them: an old report is no news, and the state clears itself.
- Events are never deduplicated by value (each is a fact), but by `Observation.Id`
  (JetStream duplicate window) in case of resend.
- A copy the log already has (same `Observation.Id`, e.g. a remote host's resend, IHO §10) comes back with its old
  sequence: it is accepted, but not dispatched again and does not move the partition's sequence back (T1.16f).
- Equality is `WpValue` equality of the **normalised** value (after MOD: canonical unit, enum code)
  plus the quality. A value seen for the first time is always a change (`prev` = `null`).
- **The cache holds what the log holds.** It is written only for records that are durable (or
  replayed at recovery), never before the append succeeded; within a batch later observations are
  compared with the earlier ones of the same batch. The consequence that matters: there is never a
  false "unchanged" — after a restart without restored values the cache is empty and the first
  observation of every property is appended again (a harmless extra record).
- **No deadband in the pipeline.** Every change of a normalised value is appended, so STA, ALM and
  AUT see the real value. Deadband is a **history** policy of the property (`history.mode =
  deadband`, absolute or percent, SCM §4, applied by the HIS writer, HIS §6) and a reporting option of
  connectors (e.g. C-MODBUS `deadband`); applying it here would hide values from alarm conditions.
- **Purge of deleted targets (PIP owns it, T1.10b).** PIP subscribes to the registry's `Changed`
  event; for each device or server delete it posts, through the partition dispatcher, a work item
  to the target's partition that removes every cache entry (properties and health) of that target.
  The in-process event carries the request batch, not the resolved deletions (REG §6), so a target
  is removed only once the registry no longer finds it, and a delete that can remove unnamed targets
  (`DeleteDevice` with `DeleteChildren`, `DeleteServer` with `DeleteDevices`) sweeps every partition
  for cached targets the registry no longer has. A record of a deleted target that is still in flight
  is rejected at validation (`pipeline.target.unknown`), so no entry comes back. STA does not purge
  PIP's cache (STA §6.3).

### 7.3 Partition workers

- One `PartitionWorker` per owned partition (M1: all 64), each with a bounded channel
  (`Ingest:PartitionQueueCapacity`, default 10,000; `BoundedChannelFullMode.Wait`).
- Worker loop: read up to `Ingest:MaxBatch` (500) items or wait `Ingest:Linger` (2 ms) after
  the first; process change detection; build envelopes; `AppendAsync` (awaits ack); then
  call subscribers for each record **in order**; then complete the ingest callers' awaits.
- **Subscribers** (`IPartitionSubscriber`), registered by modules with an `Order`. Each module has its own
  order (list in the comment below; a new subscriber takes a free value); subscribers with an equal order would
  run in registration order, so specs never share one (PIP-U-166 looks at all modules of the product):

```csharp
public interface IPartitionSubscriber
{
    int Order { get; }                                            // STA 100, EVT 150, CMD 200, ALM 300, EVT live 350, AUT 400, SCR 450, NOT 500
    string Name { get; }
    // Called on the partition worker thread; must not do I/O; must be fast (< 1 ms typical).
    void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records);
    void OnTouched(PartitionContext context, TouchInfo touch) { }
    void OnClockDrift(PartitionContext context, ClockDriftHint hint) { }   // §7.1 step 6
    ValueTask OnPartitionsGainedAsync(IReadOnlyCollection<int> partitions, CancellationToken ct) => default;  // running node, before the recovery (§7.4); may do I/O
    void OnRecoveryStarting(int partition) { }
    long? GetRecoveryCheckpoint(int partition) => null;         // last sequence applied; null = no replay needed (§7.4)
    void OnRecoveryCompleted(int partition, long lastSequence) { }
    void OnPartitionsRecovered(IReadOnlyCollection<int> partitions) { }   // once for all partitions recovered together (§7.4)
    void OnTick(PartitionContext context) { }                     // every Ingest:TickInterval (1 s), on the worker thread
}

// Runs work on a partition's worker thread, serialised with record processing.
// Used for registry changes (STA membership updates), snapshots, timers of modules.
public interface IPartitionDispatcher
{
    ValueTask PostAsync(int partition, Func<PartitionContext, ValueTask> work, CancellationToken ct);         // the partition runs here, else pipeline.partition.not_owned
    ValueTask PostLocalAsync(int partition, Func<PartitionContext, ValueTask> work, CancellationToken ct);    // what this node holds of it, whichever node runs it (§7.5)
    ValueTask<T> InvokeAsync<T>(int partition, Func<PartitionContext, ValueTask<T>> work, CancellationToken ct);
}

public sealed class PartitionContext
{
    public int Partition { get; }
    public long CurrentSequence { get; }
    public DateTimeOffset Now { get; }
    public bool IsRecovering { get; }                            // replay at recovery (§7.4)
    // Follow-up records (e.g. alarm.raised) appended after this batch, in the same partition:
    public void Emit(LogEnvelope followUp);
    public void EnqueueSideEffect(SideEffect effect);
}
```

- **One instance serves all partitions**, and their workers call it at once: one call at a time holds per partition only. What a
  subscriber, a follower or a snapshot participant remembers about a partition is kept per partition; what all of them use is
  thread-safe (#953).
- Follow-up records emitted during a batch are appended as a new batch **before** the worker
  reads new input, so causality is preserved; follow-up depth limited to 4 (a 5th level is
  dropped with log 1640 Error — indicates a rule loop).
- Posted work items (`IPartitionDispatcher`) are queued in the worker's control queue (bounded,
  1,024 items; `PostAsync` waits when it is full), which has priority over the input channel: it is
  emptied before every batch. They may emit follow-up records like subscribers. An exception of the
  work is the poster's (its task faults; log 1645); the worker goes on.
- `OnTick` is called every `Ingest:TickInterval` (default 1 s) when no batch is in progress
  for longer than the interval, so modules can run time-based logic (staleness, delays)
  without their own threads. Intervals that pass during a long batch give **one** tick after it.
- A subscriber throwing is a bug: the exception is logged (1641 Error) with the record id, the
  subscriber is skipped for that batch, processing continues (one faulty module must not stop
  supervision); metric `watchpoint.pipeline.subscriber.errors`.
- **Subscriber budget.** Each `OnRecords`/`OnTouched`/`OnTick` call is timed
  (`watchpoint.pipeline.subscriber.duration`). A call longer than `Ingest:SubscriberBudget` (5 ms) is
  logged (1646 Warning, at most once per minute per subscriber) and never interrupted: it is a soft
  budget against which M2 modules (ALM, AUT expressions) are measured from the start.

Worker rules (T1.10):

- **Isolation.** A worker owns its channel, its last value cache, its `PartitionContext` and its
  sequence; nothing mutable is shared between workers, and "the worker thread" means its loop: one
  call at a time per partition, on a pool thread. A partition that is slow, blocked in a subscriber or
  waiting for the log does not delay the others. An unexpected exception while a batch is processed
  rejects the observations of that batch that have no outcome yet (log 1643) and the worker continues.
- **Order of a batch**: change detection → append → `OnRecords` (all subscribers, then the follow-ups
  they emitted, level by level) → `OnTouched` and `OnClockDrift` for the observations of the batch →
  the callers. A follow-up must belong to the worker's partition (`Emit` throws otherwise).
- `IEventLogWriteStatus` (#868) knows from memory which streams refuse records now, and counts the observations rejected with `pipeline.log.unavailable`
  on the node that took them from the connection; the host tells the journal (HST §7.5).
  - **A stream refuses** when an append gave up, or when it took nothing for **15 s** although something was on its way all the time. An election of a leader
    takes up to 9 s, a restart of the server about 1 s (CLU §4): neither is an outage. `Log:AppendTimeout` is not touched by it: what waits goes on waiting.
  - **It refuses until it takes a message again.** That nobody asks it any more proves nothing (#1014).
  - **The node tries itself** (`LogWriteProbe`), because nothing may be written just then: one mark (§5.4) into `WP_LOG` when that took nothing from any node for 5 s,
    and every 5 s at most one into each stream that has not taken what was sent to it. Only a message that is taken counts: a server whose disk is full
    still answers questions. So an outage is known 15 s after something was sent, and at most 22 s after it began when
    nobody writes: the node sees the end of the log grow by its own mark up to 2 s later and takes that for a sign of life of another node, then 5 s and 15 s.
- **When the log does not take a record.** `pipeline.log.unavailable` (after `Log:AppendTimeout`): the
  worker reads the partition back from its last sequence to learn which records of the batch were
  stored (a prefix, §5.4). Those are accepted and dispatched; the first missing one and everything
  after it in the batch is rejected with `pipeline.log.unavailable`. While the log cannot be read
  either, the worker waits (back-off 50 ms…1 s): it never continues with an unknown log state, and the
  full channel holds the producers back. `pipeline.record.invalid` / `pipeline.record.too_large`
  (nothing of the batch appended): the records are appended one at a time, the offending one is
  rejected, and the rest of the batch is planned again — so cache, subscribers and callers always
  agree with the log. Follow-up records are retried until they are stored (their subscriber already
  changed its state); an invalid one is dropped alone (log 1642).
- **Shutdown** (`IPipelineLifecycle.StopAsync`): the channels are closed for writers, the workers
  finish what is queued, for at most 10 s in total; then they are stopped and what is still queued is
  rejected with `pipeline.log.unavailable` (log 1644 with the count) — never dropped silently. A
  worker held by a subscriber that does not return is not waited for.
- **In a cluster** (§8.1) an observation that the log did not take, or that waits when the partition stops here, is given back to its
  sender instead of being rejected. A refused publish (`cluster.fence.stale_token`, `pipeline.partition.not_owned`) stops the
  partition here: the rest of the batch goes back too.

### 7.4 Recovery handshake (with STA, startup phase `Recovery`)

The host runs `IPipelineLifecycle.RecoverAsync` in phase `Recovery` (order 100, after the modules
restored their snapshots) and `StartAsync` in phase `Runtime`; `StartAsync` recovers first if that was
not done.

1. Workers are created but not started. Observations ingested meanwhile wait in the partition
   channels (bounded).
2. Each subscriber's module restores its own snapshot (STA §8) and reports checkpoints:
   `OnRecoveryStarting(p)`, then `GetRecoveryCheckpoint(p)` = last `WP_LOG` sequence it applied for
   `p` (0 = everything available; `null` = the subscriber keeps no state and gets no replay).
3. PIP replays each partition from `min(checkpoints of all subscribers for p) + 1` to the end,
   calling `OnRecords` only for subscribers whose checkpoint is below the record sequence. All
   recovered partitions are read with one `ReadPartitionsAsync` from the smallest start sequence
   (records below a partition's own start are skipped) and dispatched to the partition workers.
4. `LastValueCache` follows every replayed `property` and `health` record, then takes the current
   values of the registered `ILastValueSource`s (STA: `ProvideLastValues(partition, sink)`), which
   also cover what was not replayed.
5. `OnRecoveryCompleted` for all subscribers, partition by partition; then `OnPartitionsRecovered` once per subscriber
   with all the partitions recovered together (T1.25g), for what concerns the node and not one partition (one fresh
   snapshot of the open live lists, not 64); workers start consuming new input. In a cluster the same steps run for the
   partitions a node gains, while its other partitions work. Before step 2 it then awaits `OnPartitionsGainedAsync` of every
   subscriber, once for the partitions gained together (T9.02g): their modules load the stored snapshots again, because another node
   had the partitions since the start (STA §8.3). One that fails keeps the state it has. A partition that was lost and gained
   back before the changes were applied, seen by its other lease, is stopped and recovered like any other. At the start of a node the call also comes when it owns no
   partition: the modules restored their stored snapshots. It does not come for a recovery that failed.
6. In a cluster the partitions of the node can change between `RecoverAsync` and `StartAsync`. `StartAsync` starts only
   the partitions that were recovered and stayed here since. One gained in between, or lost and gained back, is recovered
   first (another node may have written to it), as in step 5; for one that is lost, the observations that wait
   go to its next owner (§8.1).

During the replay `PartitionContext.IsRecovering` is true:

- **Side effects are not enqueued** (`EnqueueSideEffect` is ignored): an effect may have run before
  the node stopped, and §9 guarantees at most once.
- **Follow-up records** emitted by a subscriber are kept until the replay of the partition ends and
  then appended, **unless a record with the same id was replayed** (it was appended before the stop).
  Subscribers therefore derive the id of a follow-up from its cause (e.g. UUID v5 of the cause record
  id and the rule), not from a random generator.

A subscriber without a checkpoint that compares with what was before (`events.health`) takes it in `OnRecoveryCompleted` from STA's
`IPartitionStates`: what it remembers itself is empty after a start, and old when another node had the partition meanwhile.

Log 1610 is written per partition that replayed at least one record.

If the replay start sequence is older than `GetFirstAvailableSequenceAsync` (log retention
passed), PIP logs 1650 Error and continues from the first available sequence; STA marks all
values `uncertain` until refreshed (connections resync anyway on start).

### 7.5 The partitions of other nodes (T9.02b)

In a cluster every node shows every device, whichever node runs its partition. Each node therefore follows the whole `WP_LOG`
(`PartitionFollower`): it looks for new records every 50 ms and gives those of the partitions it does not run to the
subscribers that also implement `IPartitionFollower`. A single node has no follower and reads nothing.

```csharp
public interface IPartitionFollower : IPartitionSubscriber
{
    void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records);   // in order, each record once
    void OnFollowing(IReadOnlyCollection<int> partitions);                         // they are up to date and followed from here
    long? GetFollowedPosition(int partition);                                      // default: GetRecoveryCheckpoint
    void OnFollowedTick(PartitionContext context);                                 // every Ingest:TickInterval, only to forget what is too old
}
```

- **Showing only.** Follow-up records and side effects of a follower are ignored: the node that runs the partition does the work.
- **One writer.** One loop serves all followed partitions, in turn with the work posted by `PostLocalAsync`. A partition is either in this
  loop or at its worker, never both. While it changes over, `PostLocalAsync` waits; after the stop it fails.
- **Two positions.** `GetFollowedPosition` is the last record that what the subscriber shows reflects. `GetRecoveryCheckpoint` can be older,
  when a part of its state is not kept while it follows (the evaluation of the alarm rules, ALM §9.1): a recovery starts there.
- **Start.** A follower with a position (`GetFollowedPosition`) gets the records after it. Those older than the start of the node have
  `IsRecovering = true`. A follower without a checkpoint gets only what comes after the start.
- **A partition is gained.** The loop first hands out what the log has of it, then lets it go; then its recovery begins (§7.4). A live view
  misses nothing of the time between.
- **A partition is lost.** It is followed from the last record its worker handed out.
- **The log does not answer.** Log 1675, again after 1 s, on from the same position: late, never with a gap.

Followed today: the state of the devices (STA §8.5), the live events (EVT §8), the alarms (ALM §9.1) and the commands (CMD §8.1). Measured with 10,000 devices, three NATS servers and up to
2,000 records/s: 1 to 5 % of one core and 2 MB more per node; from the owner's time stamp to the state on the other node p50 55 ms, p95 84 ms.

### 7.6 Records of a device this node does not know yet (T9.02n)

A device is created on one node, and the partition of its records may run on another, which learns of it up to 2 s later (REG §7.1). Its subscribers
would drop the first values, and since the last value cache has them, their repetitions would change nothing: they would never come.

- **The partition does not wait.** The observation is written and answered as always. Before the subscribers get it, `RecordsAside` puts a record
  whose device or server is unknown beside the partition, with every later record of the same target; all others go on. The same on a node that
  only shows the partition (§7.5). Records that subscribers emit themselves are not looked at. A node on its own puts nothing aside: what it does
  not know does not exist.
- **One comparison** of the registry (`IRegistryCatchUp`, REG §7.1) then serves all that waits at that moment. After it the records go on, in their
  order: of a device that is known now, and of one that does not exist, which the subscribers leave out as always. A flood of a deleted device
  therefore costs one small query after the other, not one per record.
- **Without the database** they wait and the comparison is tried every 2 s. At most 10,000 records wait per node, each in its order. Beyond that
  the value gives way that a newer one of the same property replaces, else the oldest value, and an event only when no value is left (log 1683
  once, 1684 when nothing waits any more). Health shows both (HLT §5).
- **Nothing is lost by a stop.** While records of a partition wait, no position and no snapshot of it is stored (`IRecordsAside.Any`, STA §8.1): the
  next recovery reads them from the log again.
- **Before a partition is recovered**, at the start or gained, and before a followed one is read again, the registry is compared first, for at most
  5 s: what the log holds is of devices that existed then. When that fails the partition runs all the same (log 1685); a record of a device created in
  the last seconds may then be missed.
- **A partition that is recovered or read again while records of it wait** gives each of them once. When the stored snapshots replaced the memory
  (`IRecordsAside.Loaded`, STA §8.3), the replay gives them from the log, and only a subscriber without a recovery position still gets the one that
  waited. When the memory was kept (the database does not answer), its position went past them and the log does not give them again: they stay
  aside, the replay leaves them out, and what follows of the same target goes behind them. The same for a followed partition that is read again.
  Not covered: when only some consumers of a partition were loaded, it counts as kept; a loaded one whose snapshot has the record already can get it
  a second time.
- **The log is replaced while records wait** (§5.6): they are handed out with a number before what is new in the new log, so no position goes past it.

## 8. Back-pressure, quotas, coalescing

| Mechanism | Rule | Default |
|---|---|---|
| Partition queue | Bounded; when full, `IngestAsync` waits (back-pressure into the connector's sink) | 10,000 per partition |
| Connection quota | Token bucket per connection: rate `Ingest:ConnectionRate`, burst `Ingest:ConnectionBurst` | 2,000/s, burst 20,000 |
| Coalescing buffer | When the quota is exhausted: property observations stored as **latest per (target, path)** (older replaced, counted `Coalesced`); events and health appended FIFO | — |
| Flooding fault | Over quota for more than 10 s (short breaks included, see below), or FIFO part > 100,000 items → the connection gets health fault `flooding` (via IRT) and `IngestAsync` waits until the FIFO falls below 50,000 | — |
| Events never dropped | Events and health observations are never discarded by the pipeline | — |

Details (T1.10):

- **First states** (`Observation.FirstState`, set by the sink: IRT §8.3, #884) take no token, do not wait in the buffer and are never flooding: there is one for
  each property since the connect, and the sink has 500 under way at most. Only while something of the same device waits in the buffer does its first state go behind
  it, so the order of a device is kept.
- One token per valid observation. While something of a connection waits in the buffer, everything
  of that connection but first states goes through the buffer, so the order of the connection is kept.
- The buffer is one queue in arrival order. A property observation that replaces a waiting one
  **keeps the place of the one it replaces** (a property that changes all the time is not starved);
  the replaced observation completes as `Coalesced` in the call that sent it. A buffered observation
  is appended when a token is available (drained in chunks of ≤ 500, as fast as tokens refill).
- The call that sent a waiting observation stays open (§6), so the memory is bounded: properties by
  the number of distinct (target, path), events and health by the flooding limit plus one batch per
  concurrent call. Every queue of the pipeline is bounded: partition channels, control queues,
  coalescing buffers, side-effect queues.
- Flooding is signalled to `IIngestFloodingListener.OnFloodingChanged(connection, flooding, pending)`
  (implemented by IRT, IRT §8; calls for one connection arrive in order): raised once (log 1631),
  cleared when the connection is back within its quota (log 1632). While a connection is flooding
  and its FIFO part is at or above 50,000, a new `IngestAsync` of that connection waits before it adds
  anything.
- **One flood is one signal** (T2.03e). A connection is over its quota from the first observation that has to wait (log 1630)
  until none has waited for 2 s (log 1632); the 10 s of the fault count from the beginning and go on over shorter breaks. The
  buffer itself is empty much earlier and more often: updates of 20 doors leave it in 10 ms at 2,000/s, so at every flush of the
  source. Meanwhile observations pass directly and no call waits. So 1630 and 1632 come once per flood, a source that floods
  without end is reported, a single burst is not, and the fault is cleared 2 s after the last observation that waited. That
  is also so when the connection sends no more because it was removed or moved to another node; when the pipeline stops, the
  flood ends at once.
- When the pipeline stops, what still waits in a buffer is rejected with `pipeline.log.unavailable`.

### 8.1 Observations in a cluster (T9.02b)

A connection and the partitions of its devices can be on different nodes. The node that runs the connection does §7.1 and the quota
(§8); then every observation goes to the worker of its partition, on the node that has the partition's lease. A node that owns no
partition (drain) does the same. A single node has none of this: `IngestService` writes into the worker's channel.

- **Lanes** (`ObservationLanes`, sender): one per connection and partition, bounded (`Ingest:PartitionQueueCapacity`; when full,
  `IngestAsync` waits). A lane has **one delivery at a time**, at most 500 observations and 512 KB, so the order of a connection's
  observations in a partition is kept. Delivery: directly to the worker when the partition is owned here, else a NATS request on
  `<prefix>.ingest.<pp>` (core NATS, its own connection), answered by the owner after its log has the records.
- **Owner** (`ObservationIntake`): subscribes for exactly the partitions that run on it. Its worker processes the observations as any
  other (§7.2, §7.3) and the answer carries one outcome per observation: accepted, unchanged, rejected with its error, or *again*.
- **Not taken is not rejected.** No owner, a partition on the move, a log that does not answer, a fenced-out owner: the observations
  that were not taken are sent again **with the same ids**, 100 ms doubling to 1 s, at once when the partition starts here. After one
  that was not taken, no later one of the same delivery is taken. Meanwhile the callers wait: the bounds and the counting of the
  connection's sink (IRT) apply as on a single node, so a loss is always counted and shown on the connection. Logs 1671, 1672.
- **An attempt whose result is not known** (no answer within 5 s, a node killed between the write and its answer). The same attempt
  number at the same owner joins the running attempt or gets its answer again (kept 10 min; after that the ids in the log decide). For another owner the number says
  nothing: **the ids in the log decide**. The request then carries `after`, a sequence of the log known before the first attempt; the
  owner's worker reads its partition after it. An id found there was accepted; a value before the last id found was unchanged. So
  this does not depend on the duplicate window of JetStream (2 min).
- **The partition comes here while a request waits for its former owner** (T9.03): the sender gives the request up at once instead of waiting 5 s, and
  delivers to its own worker, with the same number. The request can arrive at this node too: whichever of the two is second gets the answer of the first.
- **A request that arrives late is refused, never applied**: its values would come after newer ones. The owner knows the last number of each lane as long as
  the partition runs there without a break, whatever way the attempt came, and refuses a lower one. A request belongs to the worker that ran when it reached
  the node: once the partition was lost, it is refused, also when the partition is back. And it names the lease of the partition it was made for (`lease`), and is refused
  under another one: a server that stands still for a while delivers requests whose senders gave up long ago (measured), also to a node that never heard of the lane.
  While no node is known to have the partition nothing is sent. The sender of a late request waits for it no more, so nothing is lost. A node of an earlier version
  sends no `lease`; its requests are taken as before, for as long as the update lasts.
- **The connection moved.** A request carries the lease token under which the observation was read. A property or health value with an
  older token than the present one is rejected (`pipeline.observation.superseded`): the new node read the present values itself. An
  event is recorded all the same, never lost. The connector saves its cursor after its events are recorded, so an event recorded
  just before the move can come a second time from the new node's catch-up, as after any failover (at least once).
- **Stop** (§7.3): the lanes deliver what they hold within the same 10 s as the workers; the rest is rejected and counted (log 1644).
- `watchpoint.pipeline.observations` and `ingest.latency` are measured once, by the sender.

While one partition has no owner (after the loss of a node until its leases are taken), the sink of a connection holds back only the
observations of that partition (IRT §8). Limit: a connection over its quota (§8) sends in one order, so there the others can wait too when
the lane is full. An owner of a version without this section does not listen: the observations wait until it is updated.

### 8.2 What the owner of a partition tells the other nodes (T9.02b)

Some of what the owner knows is not in the log and need not be: the next message says it again. `IPartitionBroadcast` sends it to every node:
topic, partition and at most 512 KB, on `<prefix>.nodes.<topic>.<pp>` (core NATS, the connection of §8.1). A message can get lost; those of one
node arrive in order. The sender puts the fencing token of its lease into the message, and a receiver ignores a lower one than it has seen.
Used by the state (STA §8.5). A single node opens no connection for it.

### 8.3 Operations on a partition (T9.02b)

What a person asks for is decided by the owner of the partition, whichever node the person is signed in on.
`IPartitionOperations.InvokeAsync(partition, name, id, request)` runs it on the worker of the partition: here, or with a NATS request to the owner on
`<prefix>.ops.<pp>`. A module registers an `IPartitionOperationHandler` per name. A single node is the owner of every partition: all of this holds there too
(#997), only that nothing is sent and, when its worker does not run, `not_taken` is the answer.

- **Rights are checked where the person is signed in**, and who did it travels with the request. The owner checks the state; a handler may ask for the rights
  again, as the actions on alarms do (ALM §7.3). It takes requests from the nodes of the cluster, over their authenticated NATS connection (§13).
- **The answer comes when the records are in the log.** For records in another stream the handler gives a `Written` task. The caller is never told "done" for a
  record that is not kept, on one server as in a cluster.
- **The log does not answer.** The worker holds the records and writes them when it can, so the caller gets `not_confirmed` after 5 s. What is asked for meanwhile waits
  behind them and is not begun later. The same id after the log is back gets the answer of the first time.
- **The log refuses a record for good** (§7.3: it is too large or invalid). It never will be there. The handler is told so on the worker (`Refused`) and takes back what it
  changed; the caller gets `not_confirmed`, also for the same id again, and a new operation begins from what the log says.
- **No late operation.** The caller waits 5 s (attempts of 2 s, 100 ms apart). The owner does not start one that was asked for more than 3 s ago: 5 s
  less 2 s that the clocks of the nodes may differ.
- **What may not wait for the log** (`AtOnce`, #997). On a single node such an operation runs without the reading below and its answer comes when it ran; the record follows.
  For an alarm that an automation raises (ALM §9.1). It runs at once as long as the worker of the partition does not already hold records for a log that is away; otherwise as
  soon as the log is back. It is never too late and its caller waits, without the 5 s: an alarm that is late is better than none. The same id still runs once.
- **The same in a cluster** (#1012). The owner runs it at once too, right after a takeover as well: without the reading and however old the request is. Its handler knows from the
  state of the partition, which was replayed to the end of the log before the worker began, what earlier owners did. Where it does not (`Knows`), the operation is read for and is too
  late after 3 s like every other one. The answer still waits for the record, 5 s at most, because this node may lose the partition before the log has it. Who asks gets
  `not_confirmed` and asks again with the same id: this owner joins the attempt, the next one does what the log never got.
- **Refused for good** (§7.3): what may not wait for the log counts as done all the same, on one server and in a cluster, as long as the partition and its lease are still the same. No
  node will ever have the record, and asking again would not change it. The handler is told (`Refused`) and logs it. A handler that fails answers `not_confirmed` with the
  argument `failed`: it is not worth asking again.
- **Worth asking again** is one list for everybody who repeats (automations, scripts): `PipelineErrors.IsPassing`. In it are `not_taken`, `not_yet`, `not_confirmed` without `failed`,
  `pipeline.log.unavailable`, `pipeline.partition.not_owned` and `cluster.fence.stale_token`. Every other error of the pipeline stays as it is.
- **Cost** (#997). One server, log on the same machine, median before → after: an action on an alarm 1.7 → 1.9 ms (400 actions); a command 5.3 → 5.0 ms (200), which
  waited for its record before too. The first operation after a start waits for the reading: 0.04 s with 20,000 records in the last 11 min, 1.0 s with the 3.3 million of a busy
  site (5,000 a second); an alarm raised meanwhile was shown after 8 ms. A longer reading is not waited for: after 5 s the answer is `not_taken`, nothing was changed, and the
  reading goes on for the next one. With three servers nothing changed.
- **Two outcomes without an answer.** `pipeline.operation.not_taken`: no node has begun it. `pipeline.operation.not_confirmed`: it may
  have been done, or its handler failed (1682); asked again **with the same id** it is not done twice.
- **The same id again** within 10 min joins the running operation or gets its answer at the same owner. At another owner the log decides: the ids of its
  records come from the id of the operation (`PartitionOperation.RecordId`), and an owner that has run the partition for less than 10 min reads the
  last 11 min of it once before the first operation. A single node began all partitions together: it reads once for all of them, and only the kinds its operations
  write (`RepeatedKinds`: `alarm.*`, `command.*`), outside the workers, so no alarm waits for it. Where they begin is a search by time (`FindSequenceAsync`); that it
  finds nothing counts only when that is proven (§5.4), otherwise it is asked again. `IsRecorded` tells the
  handler that it is done. A worker never runs the same operation twice, also
  when its record was refused: what the handler changed in memory is still there.
- **Not yet** (#916). A handler that does not know enough so far answers nothing (`null`) and changes nothing. That counts as not taken: in a cluster it is asked again
  within the 5 s, then the caller gets `pipeline.operation.not_yet`: it did not run. A single node says it at once. On the wire it is "not taken" with a body, which a
  node of an earlier version does not look at. Used by the commands (CMD §8.2).

### 8.4 Questions to one node (T6.05)

`INodeCalls` asks the node that listens for a key, e.g. the one that runs a connection: a NATS request on `<prefix>.calls.<topic>.<key>` (core NATS, the connection of
§8.1), at most 1 MB each way. It is asked once and nothing keeps it: for reads and for what is worth nothing later; what must be done exactly once is an operation
(§8.3). `pipeline.operation.not_taken`: no node listens. `pipeline.operation.not_confirmed`: no answer came. A question on its way while the listener closes is one of these: it
is not refused, because the next node may listen already and carry it out, and the first answer counts. Used by the video calls (IRT §7.7). A single node opens
no connection for it.

## 9. Side-effect queue

```csharp
public enum SideEffectClass { AlarmAction = 0, Notification = 1, Snapshot = 2, Script = 3, Webhook = 4, Background = 5 }

public sealed record SideEffect(Guid Id, SideEffectClass Class, string Kind, Func<CancellationToken, Task> Run,
    TimeSpan Timeout, int MaxAttempts = 1);

public interface ISideEffectQueue
{
    bool TryEnqueue(SideEffect effect);              // false if the class queue is full or stopped (counted, logged 1661)
    SideEffectQueueStats GetStats();                 // per class: queued, running, completed, failed, rejected, duplicates
}
```

- One bounded queue per class (`SideEffects:Capacity:<Class>`, default 10,000) with
  `SideEffects:Workers:<Class>` workers (AlarmAction 4, Notification 4, Snapshot 4,
  Script 4, Webhook 4, Background 2). No class is blocked by another. `Snapshot` runs the pictures and
  bookmarks of alarms (ALM §14), which wait for cameras; `AlarmAction` their other actions.
- Each run has its timeout: the token is cancelled, and a run that ignores it is abandoned so that it
  cannot hold a worker. Failures (exception, timeout) are retried up to `MaxAttempts` with exponential
  back-off (1 s, 2 s, 4 s…, at most 1 min); the final failure is logged (1660) and counted
  (`watchpoint.pipeline.sideeffects.failed`), and the effect is dropped: a poison effect never blocks
  its queue.
- **`SideEffect.Id` is the idempotency key**: an effect whose id was already enqueued on this node
  (the last 65,536 ids per class are remembered) is not run again; `TryEnqueue` returns `true` and
  counts a duplicate. Modules derive the id from the record that causes the effect, so a record
  processed twice does not run its effect twice.
- Guarantee: **at-most-once after durability** — effects are lost if the node stops before
  running them, and effects enqueued during a recovery replay are ignored (§7.4). Modules needing
  stronger guarantees persist their own work (NOT persists its delivery queue; CMD persists commands
  in the log).
- Shutdown: no new effects; the workers finish what is queued for at most 10 s, then they are
  cancelled.

## 10. Settings

| Key | Default | Range |
|---|---|---|
| `Log:Retention` | `P7D` | P1D–P30D (privacy purge completes after this window, HIS §12) |
| `Log:MaxBytes` | 20 GB | ≥ 1 GB (bytes, or a number with `MB`, `GB`, `TB`) |
| `Log:RecreateMissingAfter` | `PT30S` | PT0S–PT1H (§5.6) |
| `Log:SubjectPrefix` | `wp` | `^[a-z0-9]{1,16}(\.[a-z0-9]{1,16})?$` |
| `Log:StreamPrefix` | empty | `^[A-Z0-9_]{0,16}$` |
| `Log:Replicas` | 1; in a cluster that grows by itself 3 | 1, 3, 5; follows the servers there (CLU §4.4) |
| `Log:AppendTimeout` | `PT30S` | PT1S–PT90S (below the 2 min duplicate window) |
| `Log:AllowInsecureRemote` | `false` | `true` allows a NATS server off loopback without TLS (§13); development and tests only |
| `Ingest:PartitionQueueCapacity` | 10000 | 100–1,000,000 |
| `Ingest:MaxBatch` | 500 | 1–5,000 |
| `Ingest:Linger` | `PT0.002S` | 0–PT0.1S |
| `Ingest:ConnectionRate` / `ConnectionBurst` | 2000 / 20000 | ≥ 1 |
| `Ingest:MaxFutureSkew` | `PT5M` | ≥ 0 |
| `Ingest:TickInterval` | `PT1S` | PT0.1S–PT10S |
| `Ingest:SubscriberBudget` | `PT0.005S` | PT0.001S–PT1S |
| `SideEffects:Capacity:<Class>`, `SideEffects:Workers:<Class>` | see §9 | ≥ 1 / 1–64 |

A setting out of range stops the start (exit code 78, HST §4).

## 11. Errors

| Code | Kind | When |
|---|---|---|
| `pipeline.batch.too_large` | Validation | > 5,000 observations |
| `pipeline.observation.malformed` | Validation | Missing/contradictory fields |
| `pipeline.target.unknown` | NotFound | Device/server unknown |
| `pipeline.target.foreign` | Forbidden | Target belongs to another connection |
| `pipeline.log.unavailable` | Unavailable | JetStream not reachable / publish timeout (the log writer retries for `Log:AppendTimeout`, 30 s, before surfacing); also the rejection of observations not processed when the pipeline stops |
| `pipeline.record.invalid` | Validation | Envelope incomplete or contradictory, or kind not registered (§5.2); nothing appended |
| `pipeline.record.too_large` | Validation | Record larger than 1 MB (headers + body); nothing appended |
| `pipeline.partition.not_owned` | Unavailable | Cluster (CLU §6): the partition is owned by another node; the append or invocation is refused. Observations go to the owner (§8.1) |
| `pipeline.operation.not_confirmed` | Unavailable | The owner did not answer in time (§8.3): it may be done; repeat it with the same id |
| `pipeline.operation.not_taken` | Unavailable | No node could begin the operation in time (§8.3): nothing was changed |
| `pipeline.operation.not_yet` | Unavailable | The node that has to do it started a moment ago and does not know enough yet (§8.3): nothing was changed |
| `pipeline.observation.superseded` | Conflict | Cluster (§8.1): the connection runs on another node now, which reads the present values itself |
| `cluster.fence.stale_token` | Conflict | Cluster (CLU §5): another writer appended to the partition; this node is fenced out |
| `pipeline.stream.incompatible` | Internal | Existing stream conflicts in a setting that cannot be changed, or JetStream has no storage for it (start-up, §5.1) |
| `pipeline.stream.no_room` | Internal | JetStream has less room than the streams need at least: args `needed` (bytes), `neededGb` (rounded up to 0.1), `streams` (start-up, §5.1) |
| `pipeline.stream.too_few_peers` | Unavailable | The NATS cluster could not place a stream on its replicas for 5 minutes (start-up, §5.1) |

Log errors are raised as `PipelineException` (carrying the `Error`): the writer and reader
contracts return values, not `Result`.

## 12. Observability

| EventId | Level | Message |
|---|---|---|
| 1601 | Information | Streams ready: {Streams} |
| 1602 | Warning | Event log unavailable, retrying: {Reason} |
| 1603 | Information | Stream {Stream} configuration updated: {Changes} |
| 1604 | Warning | Stream {Stream} limited to {Bytes} bytes instead of {Wanted}: JetStream has no more storage to reserve |
| 1605 | Error | Record at sequence {Sequence} of {Stream} cannot be decoded and is skipped: {Reason} |
| 1606 | Debug | Record {RecordId} at sequence {Sequence} skipped by {Consumer}: kind {Kind} (schema {Schema}) is not known to this node |
| 1607 | Warning | Consumer {Consumer} failed on record {RecordId} at sequence {Sequence} (delivery {Delivery}); the batch is delivered again |
| 1608 | Error | Consumer {Consumer} dropped record {RecordId} of kind {Kind} at sequence {Sequence} after {Deliveries} deliveries |
| 1609 | Error | Consumer {Consumer} dropped an unacknowledged batch of {Records} records, sequences {First} to {Last}, after {Deliveries} deliveries |
| 1610 | Information | Partition {Partition} recovered from sequence {From} to {To} ({Records} records) in {DurationMs} ms |
| 1611 | Warning | registry.changed revision {Revision} could not be appended to the log: {Reason}; the outbox retries in {Delay} |
| 1612 | Information | Registry outbox published revisions {First} to {Last} ({Records} records) after {FailedAttempts} failed attempts |
| 1613 | Error | registry.changed revision {Revision} was refused by the log ({Code}) and is skipped; log consumers must resynchronise |
| 1614 | Warning | Registry outbox database call failed: {Reason}; retrying in {Delay} |
| 1615 | Information | Registry outbox publisher lost the lease {Lease}; publishing stops until it is held again |
| 1616 | Warning | Waiting for the NATS cluster: stream {Stream} needs {Replicas} peers and cannot be placed yet ({Reason}); giving up in {Remaining} |
| 1617 | Warning | Consumer {Consumer} did not receive all records the log delivered to it, up to sequence {Last}; it is rewound and reads again after sequence {Acknowledged} |
| 1618 | Warning | A follower of stream {Stream} is behind the retention: wanted {Wanted}, first available {First}; the records between are lost for it |
| 1620 | Warning | Connection {ConnectionId} rejected {Count} observations with {Code} in the last minute; sample {Sample} |
| 1630 | Warning | Connection {ConnectionId} over quota; coalescing active |
| 1631 | Error | Connection {ConnectionId} flooding: {Pending} pending events |
| 1632 | Information | Connection {ConnectionId} back within quota after {Coalesced} coalesced observations |
| 1633 | Error | Flooding listener {Listener} failed |
| 1640 | Error | Follow-up depth exceeded in partition {Partition} for record {RecordId} |
| 1641 | Error | Subscriber {Subscriber} failed on record {RecordId} |
| 1642 | Error | Follow-up record {RecordId} of kind {Kind} in partition {Partition} cannot be appended and is dropped: {Reason} |
| 1643 | Error | Worker of partition {Partition} failed; {Count} observations are rejected |
| 1644 | Warning | Pipeline stopped before {Count} queued observations were processed; they are rejected |
| 1645 | Error | Posted work failed in partition {Partition} |
| 1646 | Warning | Subscriber {Subscriber} took {Duration} ms in partition {Partition} (budget {Budget} ms; at most once per minute per subscriber) |
| 1647 | Debug | Purge of deleted targets skipped in partition {Partition}: the pipeline is stopping |
| 1650 | Error | Replay for partition {Partition} starts after retention: wanted {Wanted}, first available {First} |
| 1660 | Warning | Side effect {Kind} ({Class}) failed after {Attempts} attempts |
| 1661 | Warning | Side-effect queue {Class} is full or stopped; {Count} effects were refused, last {Kind} (at most once per minute per class) |
| 1670 | Error | {Count} gained partitions could not be recovered; their leases are given up |
| 1671 | Warning | Observations of connection {ConnectionId} have been waiting for {Seconds} s for a node that takes partition {Partition}: {Reason} |
| 1672 | Information | Observations of connection {ConnectionId} are taken again by partition {Partition} after {Seconds} s |
| 1673 | Warning | Observations of another node could not be answered; that node asks again |
| 1674 | Warning | This node cannot listen for requests about partition {Partition} yet: {Reason} |
| 1675 | Warning | The partitions of the other nodes cannot be followed at the moment; this node shows them late |
| 1676 | Warning | The NATS {Name} connection did not close cleanly: {Reason} |
| 1677 | Warning | Stream {Stream} of the event log has been missing for {Missing}; it is created again |
| 1678 | Warning | The replacement of stream {Stream} could not be written to the journal |
| 1679 | Error | Stream {Stream} of the event log was lost or restored (generation {Generation}): the newest record known was of {NewestHad}, the newest one now is of {NewestNow}; records may be missing and readers start again |
| 1680 | Warning | Followers of stream {Stream} do not show up to {Count} records of the replaced stream, sequences {First} to {Last}: they are no newer than what was shown before |
| 1681 | Warning | A message of another node on {Subject} could not be handled |
| 1683 | Warning | {Capacity} records of devices this node does not know wait for the registry; older values give way from now on |
| 1684 | Information | No record waits for the registry any more; {Dropped} older values were given up since the node started |
| 1685 | Warning | The registry could not be compared with the database before partitions were read again: records of a device created meanwhile may be missed |
| 1686 | Warning | The empty stream {Stream} of the start could not be deleted; the next start does it (§5.1) |
| 1687 | Information | The event log answers again after {DurationMs} ms; the preparation of the streams goes on (§5.1) |
| 1682 | Error | Operation {Name} ({OperationId}) failed on partition {Partition} (§8.3) |

Closing never fails a stop: a client that cannot write its last messages (the server does not keep up, or is gone,
with writes waiting) throws after it closed the socket; that is logged (1676) and the other connections are closed.

Metrics (`Watchpoint.Pipeline`):

| Instrument | Type | Unit | Tags |
|---|---|---|---|
| `watchpoint.pipeline.observations` | counter | `{observations}` | `connection`, `outcome` (accepted, unchanged, coalesced, rejected, disabled), `code` (rejected only) |
| `watchpoint.pipeline.records` | counter | `{records}` | `kind` |
| `watchpoint.pipeline.append.duration` | histogram | ms | — |
| `watchpoint.pipeline.outbox.pending` | observable gauge | `{records}` | — (unsent registry records, as last read by the publisher) |
| `watchpoint.pipeline.outbox.retries` | counter | `{attempts}` | — (failed appends of registry records) |
| `watchpoint.pipeline.partition.queue` | observable gauge | `{items}` | `partition` |
| `watchpoint.pipeline.ingest.latency` | histogram | ms | — (received → subscribers done) |
| `watchpoint.pipeline.subscriber.duration` | histogram | ms | `subscriber` |
| `watchpoint.pipeline.subscriber.errors` | counter | | `subscriber` |
| `watchpoint.pipeline.sideeffects.queue` | gauge | | `class` |
| `watchpoint.pipeline.sideeffects.failed` | counter | | `class`, `kind` |

Health check (`ready`, name `pipeline-log`): NATS connected and streams present. Traces: activity
source `Watchpoint.Pipeline`.

## 13. Security

- NATS connection uses the token from SEC (`bootstrap:nats.token`), TLS when not loopback: unless
  every server of the URL is a loopback address (`localhost`, `127.0.0.0/8`, `::1` — the bundled
  server), the client **requires** TLS and does not connect to a server that offers none. On loopback
  TLS is used when the server offers it. `Log:AllowInsecureRemote=true` lifts the requirement
  (development and tests). The host hands URL and token to the module as `EventLogEndpoint` (modules
  do not reference `Watchpoint.Hosting`, architecture rule ARCH-3).
- Host wiring (HST §5.2): the `Registry` and `Pipeline` modules are in the host's module catalogue.
  Start-up tasks: `EventLogStreams` (Infrastructure, 20), `PipelineRecovery` (Recovery, 100),
  `PipelineWorkers` (Runtime, 0); shutdown task `PipelineDrain` (Runtime).
- Only the service writes the streams, marks (§5.4) included: the servers accept its account alone, and no part of the API takes a subject.
- Connections can only report for their own devices (step 2 in §7.1).
- Envelope bodies may contain personal data (event payloads): log retention is bounded (≤ 30 days,
  `DenyDelete`/`DenyPurge` keep records until then, so a privacy purge completes only when the window
  has passed, HIS §12); logs never print bodies (only ids and kinds). Crypto-shredding of payload
  fields (per-subject keys destroyed by the purge) is an M5 decision record.

## 14. Tests

Unit: `tests/service/Watchpoint.Pipeline.Tests` (the real writer, reader and consumers on an
in-memory broker fake with sequences, deduplication and injected failures). Integration: `Watchpoint.IntegrationTests/Pipeline`
with real NATS (Testcontainers, scoped prefixes).

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| PIP-U-001 | U | Partition function stable | Known UUIDs → known partitions (golden values committed in test) |
| PIP-U-002 | U | Partition distribution | 100,000 v7 ids → each partition within ±10 % of mean |
| PIP-U-003 | U | Subject naming with prefix | partition 7, kind `property`, prefix `t1.wp` → `t1.wp.log.07.property` |
| PIP-U-004 | U | Envelope JSON round-trip | All fields → same envelope |
| PIP-U-005 | U | Envelope rejects missing id/kind/ts | |
| PIP-U-006 | U | Record kind registry | Register `alarm.raised` v1 → `BodyAs` returns typed body |
| PIP-U-007 | U | Unknown kind skipped on read | Reader yields record; consumer helper skips with debug log |
| PIP-U-008 | U | Writer preserves order within partition | 100 records → sequences strictly increasing in input order |
| PIP-U-009 | U | Append completes only after ack | Fake log delays ack → AppendAsync not complete until ack |
| PIP-U-010 | U | Replay from sequence | Records 1…10 in p3, 11…20 in p5 → replay p3 from 4 yields 4…10 only |
| PIP-U-011 | U | First available sequence after retention | Fake log purges 1…5 → reports 6 |
| PIP-U-012 | U | Global streams separate | `registry.changed` via `AppendGlobalAsync(Cfg)` not visible in partition replay |
| PIP-U-013 | U | Durable consumer batch and ack | Fake: 2,500 records, MaxBatch 1,000 → 3 batches; unacked batch redelivered |
| PIP-U-014 | U | Consumer kind filter | Filter `alarm.*` receives only alarm records |
| PIP-U-015 | U | Batch size limit | 5,001 observations → `pipeline.batch.too_large` |
| PIP-U-016 | U | Stream provisioner creates three streams with settings | Fake NATS management API → expected configs |
| PIP-U-017 | U | Incompatible stream detected | Existing `WP_LOG` with other subjects → `pipeline.stream.incompatible` |
| PIP-U-018 | U | Retention and size settings applied | `Log:Retention=P3D` → MaxAge 3 days |
| PIP-U-019 | U | Dedup id header set | Envelope id = `Nats-Msg-Id` |
| PIP-U-020 | U | Trace context propagated | Activity current → `traceparent` header written and restored on read |
| PIP-U-021 | U | Malformed observation rejected | Both Device and Server set → malformed |
| PIP-U-022 | U | Unknown target rejected | → `pipeline.target.unknown` |
| PIP-U-023 | U | Foreign target rejected | Device of connection B reported by A → `pipeline.target.foreign` |
| PIP-U-024 | U | Disabled device dropped silently | Not in Rejected; counter `disabled` +1; no record |
| PIP-U-025 | U | Unknown property rejected | → `model.property.not_found` |
| PIP-U-026 | U | Unsupported optional capability rejected | Device declares `tamper` unsupported → tamper property rejected |
| PIP-U-027 | U | Value normalised by MOD | `String("open")` for enum → record body `Enum(open)`; °F converted |
| PIP-U-028 | U | Future source time replaced | Source time now+10 min → `src` = received time; clock-drift hint passed |
| PIP-U-029 | U | Unchanged property → touch only | Same value twice → one record, one `OnTouched` |
| PIP-U-030 | U | Quality change counts as change | Same value, quality good → uncertain → second record |
| PIP-U-031 | U | `prev` value included | Second change → body `prev` = first value |
| PIP-U-032 | U | Events not deduplicated by value | Two identical forced events → two records |
| PIP-U-033 | U | Health unchanged → touch | Same health twice → one record |
| PIP-U-034 | U | Subscribers called in order with records in sequence order | Two subscribers orders 100, 300 → call order, records ordered |
| PIP-U-035 | U | Follow-up records appended before new input | Subscriber emits follow-up on record 1; next input record appended after follow-up |
| PIP-U-036 | U | Follow-up depth limit | Subscriber emitting recursively → 4 levels appended, 5th dropped, log 1640 |
| PIP-U-037 | U | Faulty subscriber isolated | Subscriber throws → others still called; log 1641; metric +1 |
| PIP-U-038 | U | Partition queue back-pressure | Capacity 10, worker paused → 11th ingest awaits until worker resumes |
| PIP-U-039 | U | Quota: coalescing keeps latest per property | Rate 1/s burst 1; 100 updates of same property in one batch → first and last value appended; `Accepted` = 2, `Coalesced` = 98 |
| PIP-U-040 | U | Quota: events never coalesced | 100 events over quota → all 100 appended eventually in order |
| PIP-U-041 | U | Flooding fault | FIFO > 100,000 (scaled down via options in test) → flooding fault reported to IRT hook; ingest waits until < half |
| PIP-U-042 | U | Recovery replays from minimum checkpoint | Checkpoints STA 50, ALM 40 → replay from 41; STA receives only > 50 |
| PIP-U-043 | U | Recovery after retention | Checkpoint older than first available → log 1650, continue |
| PIP-U-044 | U | Side-effect classes isolated | Background queue full and blocked → AlarmAction effects still run |
| PIP-U-045 | U | Side-effect timeout and retry | Effect hanging → cancelled at timeout; MaxAttempts 3 → 3 runs with back-off (TestClock) |
| PIP-U-046 | U | Posted work runs on the partition worker, before queued input | Post work while 100 inputs queued → work runs before them; serialised with records |
| PIP-U-047 | U | `OnTick` cadence | TestClock advancing 5 s with idle worker → 5 ticks; during a long batch ticks are not concurrent |
| PIP-U-048 | U | TLS required for non-loopback NATS | Loopback URLs → TLS optional; any other server → TLS required unless `Log:AllowInsecureRemote`; the token never appears in `ToString` |
| PIP-U-049 | U | Log failure keeps cache, subscribers and callers consistent with the log | The log stores the first record of a batch and stops answering → that one accepted, the rest rejected with `pipeline.log.unavailable`; the rejected value is a change when sent again (no false "unchanged") |
| PIP-U-050 | U | Shutdown drains within a bounded time | One partition blocked in a subscriber → the others drain; after the drain time the blocked partition's queue is rejected, logged 1644 |
| PIP-U-051 | U | Outbox published in revision order with revision dedup id | Fake outbox with revisions 3, 1, 2 unsent → `WP_CFG` holds 1, 2, 3 with `Nats-Msg-Id` = `RecordId(revision)` (UUID v8, deterministic), body §5.3, origin from the context; a record committed later wakes the idle publisher without the poll; 1612 for the backlog |
| PIP-U-052 | U | Outbox retries with back-off while the log is down, then catches up | Broker losing every publish → 1611 with delays 1, 2, 4, 8 s (TestClock), nothing marked, nothing stored; broker back → both records stored in order once, 1612 with the failed attempts |
| PIP-U-053 | U | Outbox publisher resumes from the oldest unsent record | Revisions 1…3 sent, 4 and 5 unsent → only 4 and 5 published, two publish attempts |
| PIP-U-054 | U | Outbox record marked sent only after ack; duplicate after crash stored once | Ack held back → record in the log but unsent until the ack; revision 2 appended then unmarked (crash before the mark) → new publisher sends the same id, log keeps one copy |
| PIP-U-055 | U | Outbox record refused by the log is skipped and logged | Hand-built outbox row whose record exceeds 1 MB (the registry refuses such batches since T1.09c) → 1613 `pipeline.record.too_large`, marked sent, next record published |
| PIP-U-056 | U | Outbox sent records pruned after retention once per interval; database faults retried | Idle publisher prunes at start then not before 1 h; a record sent 25 h ago is deleted; outbox throwing → 1614 with delays 1, 2 s, then publishes when the database is back |
| PIP-U-057 | U | Deleted targets are purged from the last value cache | Device with cached property and health; registry `Changed` (`deleted`) → posted work removes both entries; the next observation for it is rejected `pipeline.target.unknown` |
| PIP-U-058 | U | Slow subscriber logged against the budget | Subscriber that advances the test clock by 8 ms per call, budget 5 ms → one 1646 per minute, records still processed |
| PIP-U-059 | U | Outbox publisher runs only while the lease is held and stops cleanly when it is lost | Gate not granted → no read, no publish after 3 poll intervals; granted → record 1 published; revoked → 1615, waits again, record 2 not read; granted again → record 2 published; node stop ends the run without error |
| PIP-U-060 | U | Record limit measures the published message exactly | Under a W3C activity: `Log:MaxMessageSize` = `Measure(record)` − 1 → refused (1613 `pipeline.record.too_large`); = `Measure(record)` → stored with `traceparent` |
| PIP-U-061 | U | Cascading delete sweeps every partition | `DeleteServer` with `DeleteDevices` names only the server → the cached door of another partition that the registry no longer has is purged; a door that still exists keeps its entries |
| PIP-U-062 | U | Number converted to the device unit | A `decimal` property without unit in its type takes the device's `unit` attribute (SCM §5, `measurement`): 212 `[degF]` for a `Cel` device → 100; incompatible unit rejected; no attribute → kept as reported |
| PIP-U-063 | U | Placement refused while the cluster forms is retried | 10005 on creation (three times) and on update (once) → streams created / updated; log 1616 once per 5 s |
| PIP-U-064 | U | Too few peers after the placement timeout | 10005 for ever → `pipeline.stream.too_few_peers` after 5 min (fake time), not ready; a cancellation ends the wait at once |
| PIP-U-065 | U | Other refusals fail at once | 10005 is a storage shortage only for `insufficient storage` without `peer offline` / `miscellaneous issue`, else placement; another refusal → `pipeline.stream.incompatible` after one call, no 1616 |
| PIP-U-066 | U | An observation sent again with its id (T1.16f) | The log answers with the old sequence → accepted, dispatched once, the partition's sequence does not go back, also inside a batch |
| PIP-U-067 | U | Which answers about a stream count (#419) | One server or one replica → yes; leader in contact with more than half of the replicas → yes; no leader, no contact for 4 s (a former leader), or nobody heard yet → no |
| PIP-U-068 | U | Subscribers told once per recovery (T1.25g) | At the start, and for partitions gained together: one `OnPartitionsRecovered` after the last `OnRecoveryCompleted`; one that throws does not stop the partitions; none for a lost partition |
| PIP-U-069 | U | Partition gained between recovery and start (T9.02i) | Another node wrote to it → its records are replayed, once, before the first new observation is processed |
| PIP-U-070 | U | Partition lost between recovery and start (T9.02i) | Gained back → recovered again before it runs; not gained back → not started, observations that waited are rejected |
| PIP-U-071 | U | A follower gives every record once, from its position on (T9.02g) | Three followers of one stream (from 1, from 4, only new) → each gets its records and then the new ones, also when a read breaks off; records of other kinds move the position; no durable consumer |
| PIP-U-072 | U | A follower behind the retention, or without a log (T9.02g) | Records 1…3 removed, wanted from 2 → goes on with 4, one 1618; wanted from 4 → none; no answer for `Log:AppendTimeout` → error |
| PIP-U-073 | U | Subscribers load a gained partition first (T9.02g) | The checkpoint loaded in `OnPartitionsGainedAsync` counts for the replay; one that throws does not stop the partition; not called at the start |
| PIP-U-074 | U | Partition lost and gained back in one batch of changes (T9.02g) | Another node wrote to it meanwhile → recovered again, its record is replayed |
| PIP-I-001 | I | Streams provisioned on real NATS | Start module → three streams with expected subjects/retention |
| PIP-I-002 | I | Provisioning idempotent | Restart → no error, configs unchanged |
| PIP-I-003 | I | Append and replay one or several partitions | 1,000 records over 4 partitions → replay of p returns its records in order; `ReadPartitionsAsync({p, q})` returns the records of p and q in global sequence order, nothing else |
| PIP-I-004 | I | Dedup within window | Same envelope id appended twice → one message |
| PIP-I-005 | I | Durable consumer survives restart | Consume 500 of 1,000, ack, dispose; new consumer with same name → starts at 501 |
| PIP-I-006 | I | NATS restart during append | Stop NATS container 3 s during load → appends retried, no loss, no duplicates (dedup) |
| PIP-I-007 | I | Ordering under concurrency | 64 partitions × 1,000 records ingested concurrently → per-partition order preserved |
| PIP-I-008 | I | Max message size enforced | 2 MB body → error, nothing appended |
| PIP-I-009 | I | End-to-end ingest to subscriber | Registry with 10 devices; ingest 1,000 observations → subscriber received accepted records; IngestResult counts correct |
| PIP-I-010 | I | Throughput target (CI indicative) | 50,000 property observations over 1,000 devices → ≥ 5,000/s sustained on CI runner (warn below, fail below 1,000/s) |
| PIP-I-011 | I | Latency target | p95 received → subscribers done < 50 ms at 1,000 obs/s |
| PIP-I-012 | I | Crash before ack loses nothing that was acknowledged | Eight producers ingest; the node's connections to the log are cut mid-batch without flush (in-process stand-in for a killed process) → after restart, every observation whose IngestAsync completed is in the log, once |
| PIP-I-013 | I | Recovery handshake with real state module | Ingest, snapshot, ingest more, restart node → values restored and replay applied once; change detection continues from the restored values. Uses a stand-in for STA (snapshot, checkpoints, `ILastValueSource`) until T1.11; STA-I covers the real module |
| PIP-I-014 | I | Coalescing under real load | One connection at 10× quota (quota scaled to 200/s by options) for 5 s; the quota runs on a clock of the test (T0.20o), NATS is real → events complete and in order, properties coalesced with the latest value in the log, quota respected, over quota once, flooding fault raised after 2 s, cleared 2 s after the last one that waited |
| PIP-I-015 | I | Global config stream consumer | REG publishes `registry.changed` → consumer receives in order with revision |
| PIP-I-016 | I | Host runs the pipeline | Host process with Registry and Pipeline modules on PostgreSQL and NATS → ready; the three streams exist |
| PIP-I-017 | I | Log down during commits: everything published in order once it is back | Dedicated NATS; publisher running; NATS stopped; 5 registry batches commit at once (callers never wait for the log); 1611 logged; NATS back → consumer receives revisions 1…6 in order, all rows sent, 1612 logged (`IntegrationTests/Registry`) |
| PIP-I-018 | I | Node restart with unsent records resumes from the oldest | Node without pipeline commits 3 batches; next node with the pipeline publishes them, then a 4th → consumer receives 1…4 in order; no unsent row |
| PIP-I-019 | I | Duplicate publish after a crash between publish and mark deduplicated | Revision 1 published; `sent_at` reset (crash before the mark); new node publishes again → `WP_CFG` holds one message, row sent |
| PIP-I-020 | I | Start-up waits while the cluster is forming | Three `nats-server` processes, two back after a stop: provisioning with 3 replicas waits (log 1616); third server starts → streams ready |
| PIP-I-021 | I | Lack of storage in a cluster | Two up, a size that fits not even at the floor → waits (log 1616); third up → `pipeline.stream.incompatible` (cannot reserve); with a floor that fits → size halved (log 1604), streams ready |
| PIP-I-022 | I | A record lost between the server and a consumer comes again, in order | Relay holds the server's data until the client gives its request up, `AckWait` 10 min; with a newer record following and without → all received once, in order, and one 1617 per loss (both rewind modes) |
| PIP-I-023 | I | A lost record that has left the stream does not hold the consumer up | As PIP-I-022, but retention removes the lost record before the connection is back → the records still in the stream arrive once, in order; one rewind |
| PIP-I-024 | I | A replay is complete while a server that came back catches up (#419) | Three servers; one is cut off while 1,000 records are appended and comes back, three times; replays one after the other for 6 s → every one has all the records |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.09 | §4, §5, §6 (contracts), §10 (log settings), §11, §12 (log part) | PIP-U-001…PIP-U-020, PIP-I-001…PIP-I-008 (REG-I-005 moved to T1.09b) |
| T1.10 | §6 (rules), §7, §8, §9, §10 (ingest settings), §12 (ingest part), §13 | PIP-U-021…PIP-U-050, PIP-I-009…PIP-I-016 |
| T1.09b | §5.3 (`registry.changed`), §5.5, §12 (outbox events and metrics) | PIP-U-051…PIP-U-056, PIP-I-017…PIP-I-019 |
| T1.09c | §5.5 (refused record as defence in depth; `RegistryRecordLimit`; `ILeaseGate` in the publisher, always held in M1), §12 (1615) | PIP-U-055 (adjusted), PIP-U-059, PIP-U-060 |
| T1.10b | §7.2 (purge of deleted targets), §7.3 (subscriber budget), §10 (`Log:Retention` ≤ P30D, `Ingest:SubscriberBudget`), §12 (1646, 1647) | PIP-U-057, PIP-U-058, PIP-U-061 |
| T9.02d | §5.1 (cluster still forming), §11 (`pipeline.stream.too_few_peers`), §12 (1616) | PIP-U-063…PIP-U-065, PIP-I-020, PIP-I-021 |
| T1.25g | §7.3, §7.4 (`OnPartitionsRecovered`) | PIP-U-068 |
| T0.20f | §5.4 (records lost on the way), §12 (1617) | PIP-I-022, PIP-I-023 |
| T9.05f | §5.4 (end of a replay in a cluster) | PIP-U-067, PIP-I-024 |
| T9.02g | §5.4 (follower), §7.4 (`OnPartitionsGainedAsync`), §12 (1618) | PIP-U-071…PIP-U-074 |
| T9.02i | §7.4 (ownership changes between recovery and start) | PIP-U-069, PIP-U-070 |
