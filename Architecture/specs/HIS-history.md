# HIS — History

| | |
|---|---|
| Spec id | HIS |
| Projects | `src/service/Watchpoint.History` (writer, queries, policies), history store contract (`IHistoryStore`, row and filter records) in `Watchpoint.Storage`, its PostgreSQL implementation in `Watchpoint.Storage.Postgres` |
| Milestone | M2 (part 1: writer and queries), M5 (part 2: retention, compression, aggregates, archive, privacy) |
| Tasks | T2.13 (§4–§7), T5.01 (§8–§10), T5.02 (§11–§12) |
| Design docs | [History and reports](../../docs/modules/history-and-reports.md), [Data storage](../../docs/modules/data-storage.md) |

## 1. Purpose and scope

Long-term storage of what happened: events, alarms and their timelines, commands, property
changes; queries for journals, timelines, charts and reports; retention, compression,
aggregates, archive and privacy purge.

Not in scope: audit trail tables (AUD defines them, HIS hosts the writer pattern), report
rendering (RPT).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, STO (`IHistoryStore` contract, provider), PIP (durable consumers), STA (periodic sampling), MOD (history policies), REG (enrichment already in records) | EVT, ALM (timeline), CMD (older commands), RPT, UIO charts, AUD |

## 3. Layout

Log event ids: 3200–3249 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.History/
├── Contracts/IHistoryQueries.cs (+ query and result records, SeriesPoint), HistoryRecordBodies.cs (kinds and bodies of
│             sysevent, operator.note, alarm.*, command.*), HistoryScope.cs, HistoryErrors.cs, HistorySettings.cs,
│             IPeriodicPropertySource.cs
├── Internal/
│   ├── Writers/EventRowMapper.cs, AlarmFolder.cs, CommandFolder.cs, PropertyWriter.cs, HistoryWriters.cs (the five
│   │           consumers), ConsumerRunner.cs (batch loop), HistoryValues.cs (value → column mapping)
│   ├── Policies/PropertyHistoryPolicy.cs, PolicyResolver.cs, LastStoredCache.cs, PeriodicSampler.cs
│   ├── Queries/HistoryQueries.cs, ScopeSelector.cs, HistoryCursor.cs
│   ├── Retention/RetentionManager.cs, CompressionManager.cs, AggregatesManager.cs (part 2)
│   ├── Archive/HistoryArchiver.cs (the pass), ArchiveFolder.cs (files), ParquetArchiveFormat.cs, ArchiveDigest.cs (part 2)
│   ├── Privacy/PrivacyPurger.cs, SubjectRequests.cs (part 2)
│   └── Lag/LagMonitor.cs
├── HistoryService.cs                 hosted service: schema, the consumers, the periodic sampler
└── HistoryModule.cs                  AddWatchpointHistory
Watchpoint.Storage/Contracts/IHistoryStore.cs, HistoryRows.cs, HistoryFilters.cs     store contract (provider-neutral rows)
Watchpoint.Storage.Postgres/History/
├── PostgresHistoryStore.cs, PostgresHistoryStore.Queries.cs   IHistoryStore implementation (COPY, upserts, queries)
├── Sql/history-schema.sql            tables as hypertables or as partitioned tables (probed at start)
└── Sql/continuous_aggregates.sql     (part 2)
```

## 4. Tables (PostgreSQL provider, schema `wp_history`)

All timestamps `timestamptz` (ms). With TimescaleDB each table is a **hypertable** on `time`
(chunk interval in brackets); without it, **declarative range partitions** per month: the month before the current one, the
current one and three months ahead, plus a `<table>_default` partition that takes rows outside them (so a write never fails for
want of a partition). `IHistoryStore.EnsureSchemaAsync` creates all of this idempotently under an advisory lock (several
nodes may start together); the history service repeats it every `SchemaMaintenanceInterval` (6 h) to create the partitions of the
coming months until `RetentionManager` (T5.01) takes that over. The provider's `Capabilities` are not used for the choice: the
store asks the database whether the `timescaledb` extension is installed.

```sql
-- events [1 day]
CREATE TABLE wp_history.events (
  time          timestamptz NOT NULL,          -- received time
  id            uuid        NOT NULL,
  seq           bigint      NOT NULL,          -- WP_LOG sequence or 0 for WP_SYS
  kind          text        NOT NULL,
  category      smallint    NOT NULL,          -- EventCategory
  severity      smallint    NOT NULL,          -- Severity
  source_time   timestamptz NULL,
  entity_id     uuid        NULL,
  entity_kind   smallint    NULL,
  server_id     uuid        NULL,
  location_id   uuid        NULL,
  location_ids  uuid[]      NULL,              -- ancestors incl. self, root first (subtree filters)
  type_id       text        NULL,
  tag_keys      text[]      NULL,
  origin_type   smallint    NOT NULL,
  origin_id     uuid        NULL,
  payload       jsonb       NOT NULL,          -- non-personal fields
  personal      jsonb       NULL,              -- personal fields only (privacy purge target)
  person_refs   text[]      NULL,              -- holderRef/credentialRef values for subject search (hashed after purge)
  title_key     text        NOT NULL,
  title_args    jsonb       NOT NULL,
  source_name   text        NULL,              -- display name at the time
  location_names text[]     NULL,
  correlation   jsonb       NULL,
  UNIQUE (id, time)
);
CREATE INDEX ON wp_history.events (time DESC, id DESC);   -- the journal's default order, and the keyset seek
CREATE INDEX ON wp_history.events (entity_id, time DESC);
CREATE INDEX ON wp_history.events (kind, time DESC);
CREATE INDEX ON wp_history.events USING gin (location_ids);
CREATE INDEX ON wp_history.events USING gin (person_refs);

-- alarms [7 days]  one row per alarm, updated through its life
CREATE TABLE wp_history.alarms (
  time timestamptz NOT NULL,   -- raised_at
  id uuid NOT NULL, seq bigint NOT NULL DEFAULT 0 /* newest record merged: state and priority follow it */, generation int NOT NULL DEFAULT 0, rule_id uuid NOT NULL, rule_key text NOT NULL, rule_version bigint NOT NULL,
  source_id uuid NULL, source_kind smallint NULL, source_name text NULL, location_id uuid NULL, location_ids uuid[] NULL,
  type_id text NULL, tag_keys text[] NULL,
  state smallint NOT NULL, priority_initial int NOT NULL, priority_final int NOT NULL, count int NOT NULL,
  last_occurrence_at timestamptz NOT NULL, acknowledged_at timestamptz NULL, acknowledged_by uuid NULL,
  resolved_at timestamptz NULL, closed_at timestamptz NULL, closed_by uuid NULL, report text NULL,
  owner jsonb NULL, escalation_level int NOT NULL, procedure_id uuid NULL, procedure_version bigint NULL,
  false_alarm boolean NULL,   -- from procedure answer "confirmed? no" (configurable mapping)
  UNIQUE (id, time)
);
CREATE INDEX ON wp_history.alarms (time DESC, id DESC);
CREATE INDEX ON wp_history.alarms (rule_id, time DESC);
CREATE INDEX ON wp_history.alarms (source_id, time DESC);
CREATE INDEX ON wp_history.alarms USING gin (location_ids);

-- alarm_timeline [7 days]
CREATE TABLE wp_history.alarm_timeline (
  time timestamptz NOT NULL, alarm_id uuid NOT NULL, record_id uuid NOT NULL, kind text NOT NULL,
  actor_user uuid NULL, actor_session uuid NULL, client_kind smallint NULL, body jsonb NOT NULL, -- body: state, priority, count, detail, workstation (of the actor's session, if any)
  UNIQUE (record_id, time)
);
CREATE INDEX ON wp_history.alarm_timeline (alarm_id, time);

-- commands [7 days]  one row per command, updated through its life
CREATE TABLE wp_history.commands (
  time timestamptz NOT NULL,   -- requested_at
  id uuid NOT NULL, seq bigint NOT NULL DEFAULT 0, generation int NOT NULL DEFAULT 0, group_id uuid NULL, device_id uuid NOT NULL, device_name text NULL, location_ids uuid[] NULL,
  path text NOT NULL, arguments jsonb NOT NULL, issuer jsonb NOT NULL, issuer_user uuid NULL, reason text NULL,
  risk smallint NOT NULL, priority smallint NOT NULL, state smallint NOT NULL, failure jsonb NULL,
  queued_at timestamptz NULL, dispatched_at timestamptz NULL, completed_at timestamptz NULL, verified_at timestamptz NULL,
  attempt int NOT NULL, approval jsonb NULL, correlation jsonb NULL,
  UNIQUE (id, time)
);
CREATE INDEX ON wp_history.commands (time DESC, id DESC);
CREATE INDEX ON wp_history.commands (id);                 -- request time of a command (non-request records)
CREATE INDEX ON wp_history.commands (device_id, time DESC);
CREATE INDEX ON wp_history.commands (issuer_user, time DESC);

-- property_changes [1 day]
CREATE TABLE wp_history.property_changes (
  time timestamptz NOT NULL, device_id uuid NOT NULL, path text NOT NULL,
  v_num numeric NULL, v_text text NULL, v_bool boolean NULL, v_json jsonb NULL,
  quality smallint NOT NULL, source_time timestamptz NULL, record_id uuid NOT NULL,
  UNIQUE (record_id, time)
);
CREATE INDEX ON wp_history.property_changes (device_id, path, time DESC);
```

```sql
-- policy_overrides: per device or type (written by configuration, CFG M3; read by the property writer, §6)
CREATE TABLE wp_historyconfig.policy_overrides (
  id uuid PRIMARY KEY,      -- id of the configuration document
  version bigint NOT NULL,
  scope text NOT NULL,      -- 'device' | 'type'
  key text NOT NULL,        -- device id | type id (without version)
  path text NOT NULL,
  policy jsonb NOT NULL,    -- { "mode": "deadband", "type": "absolute", "threshold": 2, "interval": "PT1M" }
  UNIQUE (scope, key, path)
);
-- settings: retention days per category (§8)
CREATE TABLE wp_historyconfig.settings (
  category text PRIMARY KEY,
  retention_days int NOT NULL,
  version bigint NOT NULL   -- version of the settings document that wrote the row
);
```

These two tables are configuration. They are in the module schema **`wp_historyconfig` of the configuration store**, written in the
transaction of the publish (CFG §7.1), because the history store (`wp_history`) may be another database. The migration takes over rows that
were written by hand in tables of the same names in `wp_history`; those tables remain and the node does not read them. The history service
starts once the migrations have run.

```sql
-- value_gaps: the times in which a value was not known (§5.1); a plain table
CREATE TABLE wp_history.value_gaps (
  entity_id uuid NOT NULL,          -- device or server; 00000000-… = everything
  path text NOT NULL,               -- '' the whole entity, not reachable; '#disabled' the same, disabled; '#moved' before it was moved; else a property
  started timestamptz NOT NULL, ended timestamptz NULL,   -- null while it lasts
  PRIMARY KEY (entity_id, path, started)
);
CREATE UNIQUE INDEX ON wp_history.value_gaps (entity_id, path) WHERE ended IS NULL;
-- recorded, one row: up to when history has recorded, when a node last ran, the place in the log up to which value_gaps is made
CREATE TABLE wp_history.recorded (only_one boolean PRIMARY KEY DEFAULT true, seen timestamptz NOT NULL, alive timestamptz NOT NULL,
  generation int NOT NULL DEFAULT 0, seq bigint NOT NULL DEFAULT 0);
-- device_homes: where a device belongs (its servers and connection as one id); null for a deleted one
CREATE TABLE wp_history.device_homes (device_id uuid PRIMARY KEY, home uuid NULL, changed timestamptz NOT NULL);
```

The privacy purge (§12) keeps three small tables in `wp_history`: `personal_fields (kind, field)`, `purged_days (table_name, day, rows,
purged_at)` and `late_days (id, table_name, day)`. None holds personal data.

Value mapping: Bool → `v_bool`; Int/Decimal → `v_num`; Enum/String → `v_text`;
Timestamp → `v_text` (ISO 8601 UTC, ms); Duration → `v_num` (seconds); Geo/List/Object → `v_json` (the WpValue JSON form); Null → no
column set. A series reads `v_num` back as a decimal and `v_text` as a string (history keeps the column, not the property type).

## 5. Writers (T2.13)

Five durable consumers (PIP `ILogConsumerFactory`), each with its own name and kind filter:

| Consumer | Stream / kinds | Table | Write method |
|---|---|---|---|
| `his-events` | WP_LOG: `event`, `sysevent`, `operator.note` | events | binary COPY into a temp table, `INSERT … SELECT … ON CONFLICT (id, time) DO NOTHING` |
| `his-events-sys` | WP_SYS: `sysevent`, `operator.note` (`seq` stored as 0) | events | same |
| `his-alarms` | WP_LOG: `alarm.*` | alarms (upsert) + alarm_timeline (insert) | Per batch: fold records per alarm id into one row; `INSERT … ON CONFLICT (id, time) DO UPDATE` with monotonic merge (below) |
| `his-alarms-sys` | WP_SYS: `alarm.*` (system alarms of rules with no device, ALM §5) | alarms (upsert) + alarm_timeline (insert) | Same fold as `his-alarms` |
| `his-commands` | WP_LOG: `command.*` | commands (upsert) | Same fold/upsert approach |
| `his-properties` | WP_LOG: `property`, `health` | property_changes, value_gaps | History policy (§6) then COPY + ON CONFLICT DO NOTHING; the gaps of §5.1 |

In a cluster a batch with a device or server this node does not know has the registry compared first (`IRegistryCatchUp`, REG §7.1; T9.02n), so that the row
gets its source; when that fails the batch is tried again like a failed write.

(`his-events` and `his-events-sys`, and `his-alarms` and `his-alarms-sys`, are two consumers because a table is fed from two streams. `commandGroup.*` records
of WP_SYS are not consumed: group rows are not stored, groups are derivable from `group_id`.)

**One node reads a consumer** (T9.02y, #732). In a cluster each consumer has a lease of its name (`ILeaseGate`, CLU §5); only its holder reads. Two readers of one durable
consumer take records from each other and rewind it again and again (log 1617), and each judges a deadband by what it stored itself. A node on its own holds them all.
- A drain gives the leases away, and a node that stops releases them; after a node died the next one reads when the lease has expired (about 17 s). The log keeps the records.
- **The one who loses a lease and the one who gains it may overlap for a moment.** What is being written is not waited for: the same record written twice changes nothing
  (below).
- **Who gains `his-properties` forgets the values it remembers** (§6) and takes the last ones from the database. While both write, a value may be judged by the row before
  the last: then one more value is stored than the deadband asks for.

**Batch.** Up to `History:BatchSize` (5,000, at most 10,000) records, or what arrived within the consumer's `MaxWait` (1 s); one
transaction per batch; the batch is acknowledged only after the commit. The runner reads **one batch at a time**: it asks the
consumer for the next batch only after the previous one was acknowledged, so a slow or stuck database holds the log back
(JetStream keeps what was not delivered) and no buffer grows. On any failure of the write the *same batch* is repeated with
back-off 1 s → 2 s → … → 60 s (`History:RetryDelay*`), for as long as it takes, never acknowledged and never dropped (the
consumer's `MaxDeliver` does not apply: the retry is inside the loop). If only the acknowledgement fails, it is repeated without
writing again. A record whose body cannot be read, or that lacks what the table needs, is skipped with a warning (3204) and
counted as skipped, so one bad record cannot stop the stream; records of kinds or schema versions this node does not know are
left out of the batch (3205). After a restart reading resumes after the last acknowledged batch.

**Lag.** Before each attempt the age of the oldest record of the batch is the consumer's lag (gauge `watchpoint.history.lag`).
Above `History:LagWarning` (5 min) a warning is logged (3202) and a `history.lagWarning` system event (`sysevent` with
`consumer`, `lagSeconds`, severity warning) is appended to WP_SYS, at most once per warning period per consumer; it is raised
from the retry loop too, so a database outage is reported while it lasts.

**Idempotent.** Re-delivery after a crash (stored, not acknowledged) produces no duplicates and no regressions: events,
timeline and property rows are unique by `(id, time)`, `(record_id, time)`; alarm and command rows merge with the rule below,
which is the same in the C# fold (a batch) and the SQL upsert (against the stored row):

The sequences of a lost or restored event log start again (PIP §5.6), so a sequence is compared within one **generation** of its stream
only: alarm and command rows keep the generation of their newest record, and "newer" means a greater `(generation, sequence)`. The durable
consumer says the generation of each record it delivers (the generation of the batch, not one asked for later); what a replaced stream
holds from before its resume point is a copy and counts as of the generation before, so reading it again takes nothing back. A late writer
of the old stream never wins over a newer generation. Existing rows are generation 0. Both columns of `generation` are added with a
constant default, which rewrites no row or compressed chunk.

A copy within 5 s of the resume point counts as new (PIP §5.6): if the restored log also lacks what closed an alarm or a command, its row
can step back to that copy.

| Field | Merge of record with sequence `s` into a row with newest sequence `r` |
|---|---|
| `state`, `priority_final`, `report`, `owner`, `procedure_*`, `false_alarm`, `failure`, `approval` | follow the newer record (greater `(generation, s)` than `(generation, r)`); an absent value never erases a stored one |
| `acknowledged_at/by`, `resolved_at`, `closed_at/by`, `queued_at`, `dispatched_at`, `completed_at`, `verified_at` | set once (the first value that arrives stays) |
| `count`, `escalation_level`, `attempt`, `last_occurrence_at` | the greater |
| `generation`, `seq` | those of the newer record |
| request fields of a command (`path`, `arguments`, `issuer`, `issuer_user`, `reason`, `risk`) | the request record's value, whenever it arrives (a row made from another record has `path = ''`, `risk = -1`, `priority = -1` until then) |

**Record bodies.** `command.*` are written and registered by CMD (T2.01): history does **not** register them and does not reference
the commands module; it reads the JSON body (`CommandRecordReader`): `command.requested` is the whole `Command` (`id`, `path`,
`arguments`, `issuer` with `userId` or `identityId`, `reason`, `effectiveRisk`, `priority`, `requestedAt`, `groupId`), the others carry
`id` and what changed (`priority`, `attempt`, `failure`, `error`, `by`, `reason`). Their request time, the row key, is not in them: it comes
from the request in the same batch, else from the stored row (`IHistoryStore.GetCommandTimesAsync`); a record whose request history
never saw is skipped with a warning (3204). The consumer therefore accepts `command.*` kinds this node has not registered
(`RequiresKnownKind = false`). `approved` keeps the command awaiting until `queued`; `approvalRejected` ends it as rejected.
`alarm.*`, `sysevent` and `operator.note` are written by ALM and EVT, which do not exist yet; their bodies are fixed here as
`Watchpoint.History.Contracts` records (`AlarmTransitionBody`, `SysEventBody`, `OperatorNoteBody`, kinds in `HistoryRecordKinds`)
and registered by the history service when it is built (`ILogRecordTypeRegistry.Register` accepts the same type again; the owning
module must reuse these types or change them here). Rules those modules must satisfy: every `alarm.*` record carries the **whole alarm
after the transition** (so that history can fold it) and `raisedAt` (the row key); `sysevent` carries optional `severity` (catalogue) and
`personalFields`.

**Mapping.** Source columns (`source_name`, `location_ids` = ancestors incl. self root first, `location_names`, `tag_keys`,
`type_id`) are the enrichment at the time of writing (REG `GetEnrichment` and ancestors; an unknown entity leaves them null).
`category` is Health for `event` paths starting with `health.`, Device for other `event`s, System for `sysevent`, Operator for
`operator.note`. Title: device event `capabilities.<cap>.events.<evt>.title` with the non-personal payload fields and `device`
(display name); system events `events.<kind>.title`; notes `events.operator.note`. **Personal data split:** payload fields
listed in the event definition's `PersonalDataFields` (system events: `SysEventBody.PersonalFields`) go to `personal`, not to
`payload` and **not to `title_args`**; the string values of `holderRef`/`credentialRef` fields (personal or not) also go to
`person_refs`. Alarm timeline `body` = `{ state, priority, count, detail }`; command `approval` = `{ decision, by, reason }`.

### 5.1 When a value was not known (T5.01e)

A value that stays the same is not in the event log at all (PIP drops a repeated value as `Unchanged`), so it can have no row for weeks, and
`MaxInterval` (§6) does not change that. History can only say that it held if it knows when it was **not** known. `value_gaps` holds these times;
where there is no gap, the last stored value held.

| Gap | From | Until |
|---|---|---|
| Device or server not reachable (path `''`) | a `health` record with `offline` or `unknown`: also what a lost, stopped or faulted connection reports for its root server (IRT §7.2) | one with `online` or `degraded` |
| A number that is not good (path = property) | a `property` record with a quality other than `good`, or without a number | a good number |
| A number that is not kept (path = property) | the first change while the policy is `none`: until then the stored one held | the first change that is kept |
| Device or server disabled (`#disabled`) | the registry says so: its reports are dropped, so no record tells | enabled or deleted |
| Device moved (`#moved`, one row a device) | the beginning of time | its server, a server above it or its connection became another one, or it was deleted and is there again with its id (a restored configuration). A value stored before **never** holds after it |
| Everything (entity `00000000-…`) | no node ran | the start of the node that records next |

The journal is no source for this: it has no event for `unknown`, which is what a lost connection is (EVT §5).

- **Made once, from the log in its order.** `his-properties` reads `property` and `health`, so values and gaps are never ahead of each other. A change of
  the gaps and the place in the log it is made up to (`recorded.generation`, `seq`) are stored in one transaction, which first compares the place it
  started from. So a record read again, or late, or by a second node during a takeover changes nothing; a node that was overtaken reads what the other
  one stored and judges again. A takeover in the middle of a gap goes on with it. Gaps are written before the rows of a batch.
- A copy of a replaced log is of a new generation and is applied again, to the same rows, in batches of any size. What it says from more than 10 s before a
  gap that lasts is passed over: that gap is newer. (Two nodes' clocks differ by less, CLU §4.7; a gap never ends before it began.) **No content of the log
  can make this write fail**, which would stop the consumer: at most one gap of an entity and path lasts, and an older one that would is left out.
- **At most one gap in 5 minutes** for a device, server or property: one that begins less than 5 min after the one before **began** goes on with that one.
  So a device that is lost and back all the time has at most 288 rows a day (315,000 or 50 MB in three years, if it never rests), and looks lost for up to
  5 min longer than it was.
- **Devices are compared with the registry** when it changes, on the node that reads the consumer. Changes are collected for 3 s and compared once, with the
  time of the first: an import makes hundreds. `device_homes` keeps for
  each device one id for its servers and connection (50,000 devices: written the first time in 0.7 s). A change made in the seconds in which no node reads has the time at which the next one begins.
- **A pause of every node.** Every 30 s the node that reads the consumer writes `recorded.alive` (now) and `recorded.seen` (up to when the log is written:
  now, or while records wait for the database the time of the oldest). It is one update of one row, 2,880 a day. After a start, and once it has read
  what the log still held, a node looks back: when `alive` and the newest record from before its start are both more than 2.5 min before it, that time is
  a gap of everything. So neither a restart nor a takeover makes a gap when a node ran on, nor does a database that was away while the log went on.
  **What stays unseen**: a crash or restart of less than 2.5 min, and the time a connection needs to come back after a crash (nothing reported it lost).
  After a longer crash the gap begins up to 30 s early.
- **First start with this table**: nobody recorded gaps before, so everything before it is one gap: a site keeps its old series as they were. Devices and
  servers whose last health event is `wentOffline` are not reachable; one that was `unknown` since before is not found. This reads the health events of the
  site and is done by the node when it begins to record, not by the schema; until then nothing is carried. It is one transaction without a time limit, for
  which `his-properties` waits: cut off, it leaves nothing and begins again with the next attempt of the batch. Measured with
  500,000 health events of 20,000 devices in 348 chunks: 2 s, once.
- **Retention**: a gap goes when it ended longer ago than the longer limit of raw values and aggregates (§8); a deleted device goes with the ones that last
  after the same time. The table holds ids and times, no personal data: the privacy purge and the requests of a person (§12) have nothing to do in it. It is
  not archived (§11): the archived rows are those that were stored, and an archive that waits does not keep gaps.
- **Not in it**: a value that became stale (`staleAfter`, STA §6.2) has no record; §7.1 limits how long it is carried. A device that a connector no
  longer hears from but does not report as offline looks reachable, here as in the state.

## 6. Property history policies

Per property definition (MOD `HistoryPolicy`), overridable per device type/device in configuration
(CFG §4 `history.policyOverride`; `wp_historyconfig.policy_overrides`, reloaded every minute and after a publish); precedence device override > type override > definition:

| Mode | Writer behaviour |
|---|---|
| `everyChange` | Every `property` record stored (the type catalogue's `all` is the same mode; a property without a definition is treated so: nothing is lost for want of one) |
| `deadband` | Stored if there is no last stored value, or `|v - lastStored| ≥ threshold` (`type: absolute`) or `≥ threshold / 100 × |lastStored|` (`type: percent`, threshold in percent), and the value changed, or quality changed, or `MaxInterval` (1 h) elapsed since last stored; non-numeric values are stored when they change |
| `periodic` | Not stored from records; `PeriodicSampler` stores current values from STA every `interval`, aligned to multiples of the interval from UTC midnight; the sample's time is the boundary and its record id is derived from (device, path, boundary), so a boundary sampled twice is one row. STA is not built yet: the sampler runs when an `IPeriodicPropertySource` is registered (seam) |
| `none` | Not stored |

`lastStored` cache per (device, path) is kept in memory and rebuilt lazily from the latest row (one `LATERAL … ORDER BY time DESC
LIMIT 1` query per batch for the keys not yet seen) the first time a key is seen after start (cache size limit 500,000 keys; when
full it is emptied and rebuilt the same way). A batch is evaluated against a local overlay of the cache and the cache is updated
only after the commit, so a repeated attempt decides exactly as the first one.

## 7. Queries (T2.13)

```csharp
public interface IHistoryQueries     // every method returns Result<…>: failures are values (HistoryErrors), not exceptions
{
    Task<Result<Page<JournalEvent>>> QueryEventsAsync(EventQuery query, PageRequest page, CancellationToken ct);
    Task<Result<IReadOnlyList<AlarmTimelineEntry>>> GetAlarmTimelineAsync(AlarmId id, CancellationToken ct);
    Task<Result<Page<AlarmHistoryRow>>> QueryAlarmsAsync(AlarmHistoryQuery query, PageRequest page, CancellationToken ct);
    Task<Result<Page<CommandHistoryRow>>> QueryCommandsAsync(CommandHistoryQuery query, PageRequest page, CancellationToken ct);
    Task<Result<IReadOnlyList<SeriesPoint>>> QuerySeriesAsync(SeriesQuery query, CancellationToken ct);
    Task<Result<IReadOnlyList<HistoryAlarmStatsRow>>> QueryAlarmStatsAsync(AlarmStatsQuery query, CancellationToken ct);   // reports
    Task<Result<IReadOnlyList<HistoryEventStatsRow>>> QueryEventStatsAsync(EventStatsQuery query, CancellationToken ct);   // reports
    Task<Result<IReadOnlyList<BucketCount>>> CountAsync(CountQuery query, CancellationToken ct);       // reports, dashboards
}
public sealed record SeriesQuery(DeviceId Device, PropertyPath Path, DateTimeOffset From, DateTimeOffset To,
    TimeSpan? Bucket /* null = raw (≤ 10,000 points), else min/avg/max per bucket */);
public sealed record SeriesPoint(DateTimeOffset Time, WpValue? Value, decimal? Min, decimal? Avg, decimal? Max, int Count);
public sealed record CountQuery(string Table /* events | alarms | commands */, DateTimeOffset From, DateTimeOffset To,
    TimeSpan Bucket, IReadOnlyList<string> GroupBy /* whitelist below */, JsonElement Filters /* whitelisted columns */,
    HistoryScope? Scope = null);
public sealed record HistoryScope(IReadOnlyList<LocationId>? VisibleLocations, IReadOnlyList<DeviceId>? VisibleDevices);
```

`EventQuery`, `JournalEvent` (with `JournalEventSource` in place of EVT's `EventSource`, and `IVisibleScope` replaced by
`HistoryScope`) and the alarm and command query and row records are declared in `Watchpoint.History.Contracts` because EVT, ALM and
CMD do not exist yet; EVT (T2.14) consumes them. `JournalEvent` carries personal fields **unmasked** (masking is the API's job,
EVT §7.1). History stores events, health events, system events and operator notes: `IncludeAlarmActivity` and
`IncludeCommandActivity` are accepted and reserved for the journal.

- **Keyset paging** on `(time, id)` in the requested direction, cursor `CursorCodec` version 1 (`[time]`, id): the query asks for
  `limit + 1` rows, the extra one only tells that another page follows. Rows arriving between two pages never shift them. A foreign
  or tampered cursor is `common.cursor.invalid`; a limit outside 1–1,000 is `common.value.out_of_range`.
- **Scope**: the caller's scope is turned into one restriction: `location_ids && @visibleLocations` or `entity_id = ANY(@visibleDevices)`
  (`source_id` for alarms, `device_id` for commands) — whichever list is smaller when both are given, locations on a tie. An empty
  chosen list means nothing is visible: no query is run and the result is empty (never "no restriction"). A tag filter that
  matches no tag is empty too.
  Alarms may have **parts** instead (`AlarmHistoryQuery.Parts`, ALM §13): each a scope with a range of the final priority, and a row is visible when one part covers it.
- **Ranges**: events and alarms/commands ranges are `From < To`, else `history.query.invalid`; events at most 31 days, counts at
  most 366 days (`history.query.range_too_large`).
- **Counts**: `Table` and every `GroupBy` and `Filters` column must be in the whitelist (checked in History and again in the store;
  values are passed as parameters, column names only from the whitelist), else `history.query.invalid` with `field` and `reason`.
  Whitelist — events: `kind`, `category`, `severity`, `entity_id`, `server_id`, `location_id`, `type_id`, `origin_type`; alarms:
  `rule_key`, `state`, `source_id`, `location_id`, `type_id`, `priority_final`, `false_alarm`; commands: `state`, `risk`,
  `priority`, `device_id`, `path`, `issuer_user`. Filter values are a value or an array of values; numbers and UUIDs are validated.
  Buckets are `date_bin` from 2000-01-01 UTC and at least one second.
- **Statistics** (T5.06): `QueryAlarmStatsAsync` and `QueryEventStatsAsync` group in the database, per hour, day, week or month **of a
  time zone** (or the whole range), and by rule, source, location, priority band, acknowledging user (alarms) or kind, category,
  severity, location, source (events). Alarms: numbers raised, acknowledged, closed, false; mean, 90th percentile and maximum of the time to
  acknowledge, mean and 90th percentile to close. They read the raw tables, so every restriction of the lists applies. Limits:
  10,000 rows, 366 days for alarms (31 per hour), 32 days for events, the statement timeout. **What retention deleted (§8) is not in these numbers**:
  reports about events of that time become empty, while alarms have a retention of their own. Open point: older numbers of events could come from
  `events_hourly` (§10), but only for who sees everything, because the aggregate knows no rights.
- **Series**: raw points are limited to 10,000, buckets to 10,000: above that `history.query.too_many_points` (`max`), "ask for a
  bucket". Bucketed numeric values: min, average, max, count.
- Statement timeout `History:QueryTimeout` (30 s; a request of a web session `History:WebQueryTimeout`, 15 s, never longer) per query (`set_config('statement_timeout', …, true)` in a transaction), a timeout
  is `history.query.timeout`.

### 7.1 REST endpoints (T5.01c)

| Endpoint | Module | Permission | Filters |
|---|---|---|---|
| `GET /api/v1/history/commands?from=&to=` | CMD | as `GET /commands`: the caller's own, to any device; others need `commands.viewAll`, within its scope | `device`, `state`, `path`, `location`, `mine` |
| `GET /api/v1/history/alarms?from=&to=` | ALM | `alarms.view` + ALM §13 | `device`, `state`, `rule`, `location`, `minPriority`, `maxPriority`, `falseAlarm` |
| `GET /api/v1/history/alarms/{id}?raisedAt=` | ALM | same | One alarm with its timeline, for alarms `GET /alarms/{id}` no longer remembers (closed for 24 h) |
| `POST /api/v1/history/series` | HIS | `operate.history.view` on each device | Body, see below |

- Commands and alarms live in CMD and ALM, which know who may read what. Events go through EVT (`/events`). `/history/counts` is not
  served yet.
- **Series** (T6.02b) takes `{ items: [{ device, property }], from, to, bucket }`: 1 to 100 items, `bucket` in seconds, at most 1,000
  buckets (`history.query.too_many_points`). It answers `{ series: [{ device, property, points: [{ time, min, avg, max, count, carried }],
  error }] }` in the order asked. A bucket in which the value was not known has no point: it is a gap, never 0. An item gets `points: null` and
  `history.series.not_found`, the same for every cause, when the device is unknown or outside the caller's `operate.history.view`, the
  type has no such property, it is not an integer or decimal, its history is not kept (mode `none`), or it is itself personal (MOD §4.6).
  The range limits below and the licence's history window hold for the request as a whole, and more than 10 items are read for at most
  2 days (`history.query.range_too_large` with `maxDays`). At most 4 series are read at a time, and `History:QueryTimeout` is the time
  limit of the whole request (`history.query.timeout`).
- **Carried values** (T5.01e). A bucket without a stored value has the one that held: `carried: true`, `count: 0`, and `min`, `avg` and `max` all
  are the last value stored before, because that is all it had. It is within the threshold of the policy (§6), like every value of history.
  - It counts whether the value was known **at the end** of the bucket (§5.1: the gaps of the device, of its server and the servers above, of the property
    and of everything): the newest state wins. A connection lost in the middle of a bucket makes that bucket a gap; one that came back in it does not.
  - An outage shorter than a bucket may not show; one as long as a bucket always does. A bucket with a stored value always has a point.
  - The value from **before the period** counts too, looked for as far back as history keeps it: a level value has its last row anywhere. First the raw
    rows (index device, path, time), then the last value of an hour of `property_hourly`, which is kept longer. Is there none, the line begins with
    the first stored value. If the last one was not good, there is none.
  - Nothing is carried past now, `to`, or `recorded.seen` + 2.5 min. When history lags, the line ends where it has got to.
  - A property with `staleAfter` holds a value for that long after it was stored, no longer.
  - **Rights** are those of the period: only items the caller may read are looked up. A value may be older than the restricted history window (LIC §10) or any
    other longest look back: it says what held inside. **The answer never says that it is older than that, or since when it holds.**
  - `IHistoryQueries.QuerySeriesAsync` gives stored values only; reports (RPT) count those.
  - **Cost**: three queries more for the whole request (values before, gaps, `recorded`), however many buckets and items. Of the gaps only those are read that
    last over the end of a bucket, so never more of a device than buckets. Medians on TimescaleDB with 2.9 million rows in 90 compressed days, of all the
    queries of one request, before → after:

    | Request | Before | After |
    |---|---|---|
    | 100 items, 1 day, 864 s | 74 ms | 288 ms |
    | 100 items, 2 days, 1 h | 42 ms | 188 ms |
    | 10 items that change every 5 min, 31 days, 1 h | 23 ms | 121 ms |
    | the same, 366 days, 12 h | 30 ms | 255 ms |
    | 10 level items (one row, 80 days ago), 31 days, 1 h | 7 ms | 60 ms |
    | 10 items of devices lost every 5 min for three years, 366 days, 12 h | 29 ms | 423 ms |

    Most of it is planning, which grows with the number of chunks of the raw table: a raw retention of years makes it slower.
- **A time range is required** (`HistoryRange`): at most 31 days, or 366 days when the request names its devices, which an index answers.
  Longer: `history.query.range_too_large` with `maxDays`. `from` in the future, or `to` not after `from`: `history.query.invalid`.
  `raisedAt` is the range of the single read.
- **Rights are part of the SQL**, never a filter over the page afterwards: pages are full, and a cursor says nothing about hidden rows.
  What the caller may not see is not found. The scope is read at every request, so a grant outside its schedule gives nothing.
  Measured with 10,000 visible devices and 3 million commands a year, 31 days: 0.1 s when they have rows; 0.3 s in the worst case, when
  none has a row and the whole range is read.
- **Without the API**: `IPropertyHistory` reads one series for a reader inside the node (scripts, SCR §7) with the same rights, time limit
  and answers as the series endpoint. With a bucket at most 1,000 points; without one the changes themselves, more than 5,000 are
  refused (`history.query.too_many_points`).
- **Names** of users and workstations as in the recent answers (CMD §11, ALM §8): as they are now, `null` for an unknown or deleted user.
- **Cursors** of these endpoints carry a mark of the user and the filters: used by another user or with other filters they are
  `common.cursor.invalid`. A change of scope between two pages does not invalidate them.
- The `state` of an alarm record: until T5.01c a closed alarm was recorded as `shelved` and a shelved one as `closed`. Records are read
  with `AlarmTransitionBody.EffectiveState`, which tells them apart by `closedAt`.

## 8. Retention (T5.01)

Settings (`wp_historyconfig.settings`, published as `history.settings`, CFG §4; a change is applied right after the publish):

| Category | Default | Min–max |
|---|---|---|
| events | 365 days | 7–3,650 |
| alarms + timeline | 1,095 days | 30–3,650 |
| commands | 365 days | 7–3,650 |
| property_changes (raw) | 90 days | 1–3,650 |
| aggregates | 1,095 days | 30–3,650 |
| personal fields (§12) | 90 days | 1–3,650 (≤ category retention) |

TimescaleDB: `add_retention_policy(table, INTERVAL)`, replaced only when the limit changed (removing a
policy stops its running job and erases its run statistics) and one node at a time (advisory lock; no
wait for a lock is longer than 2 s). With a new limit, what is too old goes at once, in the transaction that sets it: the job of a policy starts when
TimescaleDB has a background worker free, which can take minutes on a busy server. What cannot be dropped then (a lock, a dependent object) is left to the
job. A failed pass is retried with back-off (1 s to 60 s), not at the next interval. Without TimescaleDB:
`RetentionManager` drops monthly partitions entirely older than retention and creates future
partitions, on a fixed daily interval (`History:RetentionInterval` is not in `appsettings`, only
test-overridable; it does not pin to a time of day).

## 9. Compression (T5.01)

TimescaleDB: `ALTER TABLE … SET (timescaledb.compress, timescaledb.compress_segmentby =
'<entity col>', timescaledb.compress_orderby = 'time DESC')` with `add_compression_policy` after
7 days (alarms/commands after 30 days, as rows can still be updated). The `ALTER TABLE` runs only when
the parameters differ: it takes an exclusive lock, so it would wait for a running compression job and
block the table meanwhile. One pass runs before the writers start. An upgrade that changes the parameters
uses a `lock_timeout` of 2 s: a busy table is skipped (event 3211) and the pass is retried with back-off
(1 s to 60 s) next to the writers. The limit covers every lock of the pass, also the one that lets one
node at a time do it, so a start waits about 2 s per busy table at most and recording goes on. The new parameters apply to chunks compressed afterwards; chunks already compressed
keep the old ones and stay readable. An existing policy keeps its age (7 or 30 days): a version that
changes the age must replace the policy itself. Nothing may run a policy job by hand (`run_job`) while the TimescaleDB
scheduler is active: both runs pick the same chunk and the slower one fails (`22000: columnstore policy
failure`). Policy jobs that keep failing are reported by the health items of HLT §5, as are the passes of the
node itself (retention, compression, aggregates; event 3211). Without TimescaleDB: no
compression (warning shown in *System → Storage*).

## 10. Aggregates (T5.01)

| Aggregate | Content | Refresh |
|---|---|---|
| `events_hourly` | bucket (1 h), location_id, kind, severity → count | every 15 min, lag 1 h |
| `alarms_daily` | bucket (1 day), location_id, rule_key, priority_final → raised count, acknowledged count, avg/max time to ack, avg time to close, false alarms | every 1 h |
| `property_hourly` | bucket (1 h), device_id, path → min, avg, max, last, count (numeric only) | every 15 min |

HIS has no dependency on ALM, so `alarms_daily` carries the raw `priority_final`, not a priority
band (ALM's configurable bands, §4.5): a caller that needs bands (e.g. RPT) maps `priority_final`
to a band itself, from ALM's settings. TimescaleDB: continuous aggregates with refresh policies as
in the table above. Without it: `AggregatesManager` jobs compute the same into plain tables
incrementally (watermark per aggregate, margin for late updates such as an alarm acknowledged
after its bucket was first computed), all on one fixed tick (`History:AggregateRefreshInterval`,
15 min, test-overridable; not pinned per aggregate to the cadence in the table above).
`QuerySeriesAsync` with buckets of whole hours uses `property_hourly` for the hours that are 3 h old and in it. Every other hour of the period is
read from the raw table by the same statement: the last ones, which the aggregate gets later, the first or last one when the period covers it in part,
and those whose rows came after their last refresh because history was behind (T5.01e); `CountAsync` uses `events_hourly` or
`alarms_daily` when the bucket is a multiple of their width, the group-by and filter columns are
ones the aggregate carries, and the request is unrestricted (the aggregates have no ancestor
location chain or source/device id to serve a scoped request correctly; a scoped request always
reads the raw table).

## 11. Archive (T5.02)

Optional: `History:Archive:Enabled` (false) and `History:Archive:Path`, the full path of a folder, local or a mounted share; the same on every node. The folder
must exist. S3-compatible storage is T5.02b. With it, `HistoryArchiver` takes over the drop of the five tables of §4 from the retention policy
(TimescaleDB) or from `RetentionManager`; the limits stay those of §8, the aggregates are dropped as before. It looks every hour, one node at a time (advisory
lock), the oldest first, and rests after each part as long as it took (at most 30 s).

**Files.** One per table and UTC day: `events/2026/11/03.parquet`, further rows of the day in `03.2.parquet`. Parquet, zstd at the fastest level
(Parquet.Net, MIT), 20,000 rows at a time. Columns as in §4, except: no `personal` and no `person_refs`; lists and objects are JSON text; `v_num` is a floating
point number, and `v_num_exact` holds the value as text when that number is not exact. Times are UTC, in the column type and in the file metadata
(`watchpoint.timezone`, with `watchpoint.table`, `watchpoint.day`, `watchpoint.schema`).

**Steps** for a part (whole days that are dropped at once: a chunk, or a monthly partition), once all of it is past the limit:

1. **Seal**: its days go to `archived_days`. From then on the writers put rows for them into `waiting_<table>`. A lock that every write shares until it ends
   tells the archiver that no older write is on its way; a write can wait for it 2 s at most.
2. **Write** each day to a `….tmp` of its own, flush it, read it back, compare the number of rows and a hash of every column, give it its name (never over a file,
   also when two nodes write the same day at once: STO §7.6; the slower one ends with `file_exists` and leaves nothing), flush the folders, note it in `archived_files`.
3. **Drop** the part when each day still has the noted number of rows, in one transaction that waits for a lock 2 s at most.

- A pass cut at any step is repeated by the next one, on any node. Rows that a file of the day holds already are not written again, so nothing is lost
  or doubled; that also covers a database restored from a backup.
- **Recording never waits** for a file. **Late rows of a sealed day are not shown by queries**, neither before nor after the drop.
- **A file that has its name but no note** (cut in between, or a restored database) gets its note with its hash from the next pass over that day.
- Without TimescaleDB, rows of a month that had no partition when they came (the default partition) are not archived.
- **Waiting rows** are archived by the next pass: those that a file holds already are thrown away, others get a further file. So an event log that is read
  again from its start brings no archived day back. An alarm or a command that changed after its day was archived is there twice, with another `seq`: the
  greatest `(generation, seq)` counts (§5): both are columns of the alarm and command files. A file written before has no `generation` column
  and counts as generation 0; a reader of the files must not require it. If files were moved away, repeated rows cannot be recognised: a reader compares ids.
- **The folder has an identity** (`watchpoint-archive-id`) that the database knows. Without it, or with another one, nothing is written or dropped: a share that
  is not mounted looks like an empty folder. Move an archive with this file.
- **A failure keeps the data.** It is retried with back-off (1 s to 60 s), logged (3221) and shown by a health item of the node (HLT §5), whose change raises
  the system event: how many days wait, and since when nothing went on; two days are a warning. The database grows meanwhile: the item shows
  the size of the history, and the disk item warns at 15 % free, but only for disks of a node (§13, operation).
- **Nodes with different settings**: each node that archives notes itself in `archive_nodes`, renewed by every pass. While there is a note, no node drops rows of
  the five tables or ends the archive; one without the setting has a health warning that says so, and looks again every hour. A node switched off removes its note
  when it starts; one that does not come back is forgotten after 7 days, but not in the first day of the node that looks: all may have been off for long.
- **Switched off on every node**: rows that wait for a day still in the database go back there, those of dropped days are deleted (they are past the limit), and
  retention drops as before. The files stay; Watchpoint never deletes or reads back an archive.

**Personal data.** A day is archived only after its purge (§12); a table whose limit is shorter than the personal one is purged when its archive is due, and
waiting rows are cleaned at the start of each pass, also when the folder is away. So an archive holds pseudonyms, and an erase has nothing to do there. What the
purge does not reach (names that people typed, names of operators) is in the archive too. Until that pass, at most an hour, a subject search does not find a waiting row.

## 12. Privacy (T5.02)

**Purge.** `PrivacyPurger` removes the personal data of rows older than the personal data retention (§8). It looks every
hour, so a day is purged once all of it (UTC) is past the limit: personal data lives up to one day and one pass longer than the limit.

| Table | Removed | Replaced by a pseudonym |
|---|---|---|
| `events` | `personal`; the personal fields of the kind in `payload` and `title_args` (rows written for an unknown device) | `person_refs`; `holderRef` and `credentialRef` in `payload` and `title_args` |
| `alarm_timeline` | in `body.detail`, the title arguments (`titleArg.<field>`) named like any personal field, and those of the two references | – |
| `property_changes` | in an object value, the fields that are personal (MOD §4.6) | `holderRef` and `credentialRef` in an object value |

- **Which fields**: those that the types of the catalogue declare (`personalData` of an event, MOD) and those once split off into
  `personal` (system events). `personal_fields` keeps them for good: a removed package leaves its rows behind.
- **At the writing**, an object property such as `accessEvents.lastAccess` is stored without the fields its capability's events declare
  personal: a property row has no part that only readers with the right see. The event keeps the name. Which members are personal says
  MOD §4.6, also for a device or a type this node does not know. The live state is whole; it has the same limit and clears itself (STA §6.7).
- **The limit for the live state**: every node reads it with each pass, also when another one purges, and gives it to its state (`IPersonalDataLimit`).
- **Pseudonym**: `pseudonym:` + 16 hex digits of `HMAC-SHA256(key, reference)`. The key is random, one per calendar month (UTC) of the rows, in
  the vault (SEC, owner `history`, `history.pseudonyms.<yyyy-MM>`). It is destroyed once the whole month is purged: nobody can then find a
  person by computing the pseudonyms of all known references. Rows of one person can be grouped within a month, not over months. A row that
  comes for a month whose key is destroyed gets a new key, so its pseudonym differs from the others of the month.
- **Unit**: one UTC day of one table in one transaction: all of it or nothing. A stopped or failed purge goes on with that day (back-off 1 s to
  60 s). `purged_days` keeps what is done. One node purges at a time (advisory lock). It rests between two days as long as the day took (at
  most 30 s): the first purge of an existing installation goes through all old days like this.
- **Recording never waits**: rows of compressed chunks are updated in place, which locks these rows only; the chunk is compressed again in the
  same transaction. Only a write to that same old day (a late record) can wait, for the time of the compression.
- **Late rows**: a batch with rows more than 12 h old notes their days in `late_days` in its own transaction; the purge takes such a day
  again.
- **Dry run**: `IHistoryPrivacy.PreviewPurgeAsync` counts the rows per table that a purge would change now, and changes nothing.
- **Audit**: a pass that changed rows writes `privacy.personalDataPurged` with the limit, the number of days and the rows by table, never a
  reference or a pseudonym.
- **Health** (HLT §5): an item of the node; two days behind is a warning. Rows of before the first purge count from that purge on.
- **End of a pass**: the notes in `purged_days` and `late_days` of days whose rows retention has dropped are deleted.
- **What it does not reach**: names that people typed (operator notes, alarm reports, reasons of commands), names of operators (staff; their
  actions fall under the audit retention, AUD), names in notifications already sent (NOT), the event log for its window (below) and **database
  backups**. A backup made before the purge holds the data and the key until the backup is deleted: with the default schedule (DEP §9, 14 daily
  backups) 14 days more. After a restore, the purge does its days again. The disk space with the old row versions is reused by the database's own
  clean-up (autovacuum), usually within hours.

**Subject requests** are about one person, named by the reference that the access system gives: of a holder or of a credential. All need `admin.privacy`,
all are jobs (API §5.6), because each reads all history: compressed rows have no index on references.

| Method and path | Result of the job |
|---|---|
| `POST /api/v1/privacy/search { personRef }` | Rows by table, first and last time, the other references in the same events (the cards of a holder), the 20 newest events without personal data, `alarmTitlesByName`, `eventLogUntil` |
| `POST /api/v1/privacy/export { personRef }` | Rows by table, `eventLogUntil`; the rows with their personal data in a JSON file (`events`, `alarmTitles`, `propertyChanges`) |
| `GET /api/v1/privacy/export/{jobId}/file` | – (the file, for the user who asked, for one hour; then it is deleted) |
| `POST /api/v1/privacy/erase { personRef, reason, stepUpToken }` | Days and rows changed by table, `liveValues`, `otherSites`, `eventLogUntil`, `backupsUntil` |
| `POST /api/v1/privacy/purge/preview` | The dry run of the purge |

- **Results hold no name**: an administrator can read the result of any job. Names are in the export file only.
- **Erase** does to the rows of the person, however young, what the purge does to old ones. The key of its pseudonyms is random, differs by month, and is
  never stored: nobody can undo it. A day of a table is one transaction. The erase does not wait for a purge, only for the day that one is at, and rests
  between two days like it. After a passing failure (a lock, a lost connection) it goes on, five attempts; one that was cut is finished by the same request again.
- **Proof**: an erase needs a step-up proof (IDN), used once, as a critical command does (CMD §5): `identity.stepup.required`, `identity.stepup.invalid`.
- **How long the data is still elsewhere**: `eventLogUntil` is the event log window (below). `backupsUntil` is 14 days, the default schedule (DEP §9); T11.05 takes
  the setting of the site. Backups that somebody else makes are not known.
- **One reference at a time.** The events of a holder lose the references of the cards too; an event that has only a card needs a request for the card. The
  search names them (`relatedReferences`), so search first. A card can have had two holders, so nothing is followed automatically.
- **Names in alarm titles**: a title often has the name and no reference. It counts as the person's when it has a name found in the events of the
  person and nothing personal that is not in them. A namesake has the same title and loses it as well: the search counts these titles apart
  (`alarmTitlesByName`), the export leaves them out. The titles are erased before the events, from which the names are known. A name whose events are purged
  already is found no more; the purge does the titles of the same day.
- **Only what is recorded**: the person stays in the access system; a later event brings the name back. Erase there first.
- **Search and export read the history only**, not the live state: its values come from the same reports as the history.
- **The live state first**: an erase clears it on every partition (STA §6.7) before it starts with the history; `liveValues` counts the properties. When a
  partition does not take it, the request fails before the history is touched, and is asked again. While the nodes of a cluster have different versions it is
  refused (`events.erase.mixed_versions`, 409), before the step-up proof is used. The other
  limits are those of the purge above.
- **Other sites** that get data of this one are told too (FED §7): that is written down before anything is erased here, and when it cannot be, the request fails; and once more when everything is erased, for what came meanwhile. `otherSites` is how many have to confirm it.
- **Audit**: `privacy.subjectSearched`, `subjectExported`, `subjectErased` with the reference, the rows by table and the outcome, also when nothing is found
  or the request fails; `subjectEraseRequested` before an erase begins. Nothing is handed out without its record. The record keeps the reference (an id,
  AUD §13); the reason is typed by the administrator and must not name the person.

- **Event log window.** The purge and an erase act on the history tables. The same payloads also stay in
  the event log (`WP_LOG`, `WP_SYS`, and `WP_AUT` for as long as `WP_LOG`, AUT §7.1: delete and purge denied, PIP §5.1) until it expires, and a recovery
  replay re-reads them. `Log:Retention` is therefore capped at 30 days (PIP §10): a purge or an erase is
  **complete only once the log window after it has passed**, and the export of a subject request says so.
  Crypto-shredding (payload fields encrypted with a per-subject key that the erase destroys, SEC) is the
  M5 decision record that would make it immediate (2026-11 review, D11).

## 13. Settings, errors, observability

Settings: `History:BatchSize` (5,000; 1–10,000), `History:LagWarning` (`PT5M`; PT1S–P1D), `History:QueryTimeout`
(`PT30S`; PT1S–PT10M), `History:WebQueryTimeout` (`PT15S`; PT1S–PT10M), `History:Archive:Enabled` and `:Path` (§11), retention settings (§8, in `wp_historyconfig.settings`, not `appsettings`). Fixed by the
module (tests shorten them): consumer `MaxWait` 1 s, retry back-off 1 s → 60 s, policy override reload 1 min, last-stored cache
500,000 keys, schema upkeep every 6 h, retention re-applied every 24 h (a fixed interval, not pinned to 03:30 site time), privacy purge every 1 h (rest between two days at most 30 s),
fallback aggregate jobs tick every 15 min.

Errors: `history.query.too_many_points`, `history.query.timeout`, `history.query.range_too_large`
(> 366 days for counts, > 31 days for raw events), `history.query.invalid` (args `field`, `reason`: `not_whitelisted`,
`value`, `range`, `too_small`, `pattern`, `not_an_object`), `history.series.not_found` (`IPropertyHistory`, §7.1), `history.retention.invalid`,
`history.retention.shortened` (warning of a draft, args `category`, `currentDays`, `newDays`: the publish deletes older history for good).

| EventId | Level | Message |
|---|---|---|
| 3201 | Information | History consumer {Consumer} started at sequence {Sequence} |
| 3202 | Warning | History lag {LagSeconds} s for {Consumer} |
| 3203 | Error | History write failed for {Consumer}: {Error}; retrying |
| 3204 | Warning | History consumer {Consumer} skipped record {RecordId} of kind {Kind}: {Reason} |
| 3205 | Debug | History consumer {Consumer} skipped record {RecordId}: kind {Kind} (schema {Schema}) is not known to this node |
| 3206 | Warning | History consumer {Consumer} stopped unexpectedly ({Error}); restarting |
| 3207 | Warning | History schema upkeep failed ({Error}); retrying |
| 3210 | Information | Retention dropped {Chunks} chunks of {Table} older than {Limit} |
| 3211 | Warning | History retention or compression pass failed ({Error}); retrying |
| 3212 | Debug | Fallback aggregates refreshed: {Rows} rows across {Count} aggregates |
| 3213 | Warning | History retention setting {Category} '{Value}' is invalid ({Reason}); using the default |
| 3220 | Information | Archived {Rows} rows of {Table} for {Day} |
| 3221 | Warning | History archive failed ({Error}); the rows stay in the database; retrying |
| 3230 | Information | Privacy purge removed the personal data of {Rows} rows in {Days} days of history |
| 3231 | Warning | Privacy purge failed ({Error}); retrying |
| 3232 | Warning | Erasing a person from the history failed ({Error}), attempt {Attempt}; going on with what is left |

Metrics: `watchpoint.history.written` (counter by table), `watchpoint.history.lag` (gauge seconds by
consumer), `watchpoint.history.batch.duration` (histogram by consumer), `watchpoint.history.size` (gauge bytes
by table, with its chunks or partitions; T5.01). The error text of a database failure is never logged (it can carry row values): only its type.

**Operation**: Watchpoint sees the disks of its nodes, not those of a database server of its own. Whoever runs that server watches its disks; the archive item
shows the size of the history, which grows while an archive waits.

## 14. Tests

| Id | Layer | Test |
|---|---|---|
| HIS-U-001 | U | Event record → row mapping incl. personal split and person refs |
| HIS-U-002 | U | WP_SYS events mapped with seq 0 |
| HIS-U-003 | U | Alarm transitions folded into one row with monotonic merge |
| HIS-U-004 | U | Out-of-order redelivery does not regress alarm state |
| HIS-U-005 | U | Timeline entries per transition with actor |
| HIS-U-006 | U | Command lifecycle folded |
| HIS-U-007 | U | Value mapping for every WpValue kind |
| HIS-U-008 | U | everyChange policy |
| HIS-U-009 | U | Deadband absolute and percent, quality change, MaxInterval |
| HIS-U-010 | U | Periodic sampler alignment |
| HIS-U-011 | U | None policy |
| HIS-U-012 | U | Policy override precedence (device > type > definition) |
| HIS-U-013 | U | lastStored cache rebuilt lazily |
| HIS-U-014 | U | Batch boundaries (5,000 or 1 s), consumer names/filters, settings validation, unreadable records skipped |
| HIS-U-015 | U | No ack on failure; retry back-off 1 s → 60 s; no further batch read while failing or slow (back-pressure); ack failure repeated without rewriting |
| HIS-U-016 | U | Lag warning system event (once per period, also during an outage) |
| HIS-U-017 | U | Query scope filter selection (locations vs devices) |
| HIS-U-018 | U | Raw series limit → error suggesting bucket |
| HIS-U-019 | U | Count query whitelist enforcement (unknown group-by rejected) |
| HIS-U-020 | U | Keyset paging stability |
| HIS-I-001 | I | Schema created as hypertables when TimescaleDB present |
| HIS-I-002 | I | Schema created as partitioned tables without TimescaleDB (plain postgres image) |
| HIS-I-003 | I | Events written end-to-end (records appended through the log writer, as the ingest does; the simulator-driven variant is an E2E scenario); resume after the last acknowledged record on restart; idempotent after a crash between commit and acknowledgement |
| HIS-I-004 | I | Alarms and timeline end-to-end |
| HIS-I-005 | I | Commands end-to-end |
| HIS-I-006 | I | Property changes with deadband for analog |
| HIS-I-007 | I | Throughput: 5,000 records/s sustained into history on CI runner (indicative) |
| HIS-I-008 | I | Query events with filters and scope (location subtree via GIN) under 200 ms on 1 M rows |
| HIS-I-009 | I | Series raw and bucketed |
| HIS-I-010 | I | Database outage (connections refused and dropped) → lag grows and is reported, no loss, catch-up after recovery |
| HIS-U-021…030 | U | Retention settings validation and policy computation; partition creation/drop planning without Timescale |
| HIS-U-031…035 | U | Compression policy parameters per table: one test with a case for each of the five tables |
| HIS-U-036…040 | U | Aggregates: fallback incremental jobs with watermarks; query routing to aggregates |
| HIS-I-011 | I | Timescale retention policy applied and drops old chunks (time-shifted test data) |
| HIS-I-012 | I | Partition drop without Timescale |
| HIS-I-013 | I | Compression applied; queries still correct on compressed chunks |
| HIS-I-014 | I | Alarm update on compressed chunk works (Timescale DML on compressed data) |
| HIS-I-015 | I | Continuous aggregates refresh and match raw computations |
| HIS-I-016 | I | Fallback aggregates match raw computations |
| HIS-I-017 | I | Counts API on aggregates for 1 year range |
| HIS-I-018 | I | Retention change updates policies |
| HIS-I-019 | I | Size metrics reported |
| HIS-I-020 | I | Statement timeout enforced |
| HIS-I-021 | I | Several nodes apply retention together without a collision (a node that waits 2 s for a lock does its pass again); an unchanged policy keeps its job |
| HIS-I-022 | I | A node start does not wait for a running compression job, also when the parameters changed; writes go on |
| HIS-I-023 | I | A node that starts with changed compression parameters records while a compression job runs, and applies them afterwards |
| HIS-I-024 | I | A node starts and records while another node holds the locks of the compression and retention passes, and applies both afterwards |
| HIS-I-025 | I | A retention job that really fails is reported by the health item; unreadable job statistics are unknown, not an error |
| HIS-I-026 | I | A job is not late before it is due, nor for the time the database server was off |
| HIS-U-057 | U | Failing passes are counted; unreadable job statistics are part of the status |
| HIS-U-049…055 | U | Privacy purge: limit, pseudonyms per month, destroyed keys, failure, audit, lateness, dry run |
| HIS-U-056 | U | A failed retention pass is retried with back-off |

(Ranges `…` group individually numbered cases in code.)

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.13 | §4–§7 | HIS-U-001…HIS-U-020, HIS-I-001…HIS-I-010 |
| T5.01 | §8–§10 | HIS-U-021…HIS-U-040, HIS-I-011…HIS-I-020 |
| T5.02 | §11–§12 | HIS-U-041…HIS-U-055 |
| T3.02b2 | §4, §6, §8 (configuration documents and applier, CFG §4) | CFG-U-084…CFG-U-087, CFG-I-011 |
