# HLT — System Health

| | |
|---|---|
| Spec id | HLT |
| Projects | `src/service/Watchpoint.Health`, UI `src/ui/packages/configuration/src/system/health/` (dashboard; also visible read-only on the operation side for `admin.health.view`) |
| Milestone | M9 |
| Tasks | T9.05 |
| Event id range | 3700–3749 (Health/Maintenance range; MNT uses 3750–3799) |
| Design docs | [Core runtime §6](../../docs/modules/core-runtime.md#6-system-health), [Deployment and operations](../../docs/operations/deployment-and-operations.md), [Performance and capacity §6](../../docs/operations/performance-and-capacity.md#6-capacity-monitoring) |

## 1. Purpose and scope

One **System → Health** view and API for administrators: every node, process and dependency
(database, event log, media gateway, script host, integration hosts, connections), resource
usage, backlogs and latencies, with **thresholds** that raise system events (alarm-able), a
**capacity advisor** that recommends actions (add a node, move history, raise limits) from
measured load, and a **diagnostic bundle** export for support.

Not in scope: the metrics/telemetry pipeline itself (HST OpenTelemetry), node liveness endpoints
(HST `/health/*`).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST (health checks registry, OpenTelemetry `MeterListener`), CLU (members, quorum, leases), STO (DB stats), PIP (stream/consumer info, backlogs), IRT/IHO (connections, hosts), VID (gateways), SCR (script host), FIL (disk usage), LIC (usage), AUD (chain status), EVT (system events), NOT (system notifications), FIL (bundle file) | UIF/UIO health pages, MNT/ALM (system alarms on health events), FED (child health on links), DEP (post-upgrade health check) |

## 3. Layout

Log event ids: 3700–3749 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Health/
├── Contracts/HealthSnapshot.cs, HealthItem.cs, HealthStatus.cs, ThresholdRule.cs, IHealthService.cs, IHealthReader.cs, Recommendation.cs
├── Internal/
│   ├── Collectors/ (NodeResources, Database, EventLog, Pipeline, Connections, Hosts, MediaGateway, ScriptHost, Files, Clock, Certificates, Licence, Audit, Backups)
│   ├── Aggregation/ClusterHealthAggregator.cs (each node publishes its snapshot on core NATS `wp.health.snapshot.<nodeId>` every 10 s)
│   ├── Thresholds/ThresholdEvaluator.cs (hysteresis, durations) → system events
│   ├── Capacity/CapacityAdvisor.cs (rules over 7-day metrics history)
│   ├── Bundle/DiagnosticBundleBuilder.cs (redaction, manifest, zip)
│   └── History/HealthHistory.cs (5-min aggregates, 30 days, wp_health)
├── HealthModule.cs, HealthLog.cs
```

## 4. Model

```csharp
public enum HealthStatus { Ok, Warning, Error, Unknown }
public sealed record HealthItem(string Id /* "node.<id>.cpu", "db.replication.lag", "connection.<id>" */, string Category /* node | database | eventLog | pipeline | integrations | video | scripts | files | security | licence */,
    Message Label, HealthStatus Status, IReadOnlyList<HealthMetric> Metrics, Message? Message, string? HelpKey /* docs link */, DateTimeOffset At);
public sealed record HealthMetric(string Name, decimal Value, string? Unit, decimal? Warning, decimal? Error);
public sealed record HealthSnapshot(DateTimeOffset At, HealthStatus Overall, IReadOnlyList<NodeHealth> Nodes, IReadOnlyList<HealthItem> Items, IReadOnlyList<Recommendation> Recommendations);
```

## 5. Collectors and default thresholds

| Collector | Items and metrics | Warning / Error (defaults, sustained 2 min unless noted) |
|---|---|---|
| Node resources | CPU %, memory working set, GC pause p99, thread pool queue, disk free per data volume (data, logs, and `Nats:StorePath` when it is set), open handles | CPU 80/95 %; memory 80/90 % of limit; disk free 15/5 % (or 20/5 GB) immediate |
| Load (#923) | `node.<node>.load`: the devices, connections and partitions the node owns (CLU, 0 without a cluster), and `node.webSessions`: the client sessions, web and desktop, with a live connection to this node now (`ILiveHubControl.ConnectedSessions`, API §8). A session counts once however many windows or tabs it has open; one that only calls the API and holds no live connection does not count | none; the capacity advisor reads it (§7) |
| Clock | NTP offset vs peers (cluster) and vs `GET /api/v1/time` peers | 1 s / 2 s (CLU skew limit) |
| System clock (#964) | `node.<node>.systemClock`: whether the clock of the node was changed by more than five minutes or is behind the time already reached (LIC §7), also without any peer; the message says what it shows, what was expected and what to do | changed or behind → Warning |
| Licensed devices (#964) | `node.<node>.licenceCount`: whether the node counts other device units than the database has (LIC §6); the message has both numbers and says what to do |
| Database | Reachable, latency p95, connections used/max, replication lag (HA), database size, longest transaction, table bloat estimate (weekly) | latency 50/200 ms; connections 80/95 %; lag 5/30 s |
| History jobs | TimescaleDB policy jobs: one site item each for retention, compression and the aggregates, showing its worst job. The passes a node runs itself (HIS §8–§10, event 3211), the removal of personal data (HIS §12, event 3231) and the archive (HIS §11, event 3221; it says how many days wait and shows the size of the history, and it is a warning on a node without an archive while another has one): one item per node and kind. Consecutive failures, missed runs, hours since the last success, error code | failures 3/20; missed runs 2/4 |
| Event log | NATS cluster members up, JetStream storage used, stream lag per consumer, R3 health; `log.effectiveRetention` = bytes the stream may hold (`MaxBytes` actually reserved, PIP §5.1) / ingest bytes per second, shown as a duration next to `Log:Retention` | storage 80/90 %; consumer lag 10,000/100,000 records; effective retention < `Log:Retention` → Warning, < 2 × `State:SnapshotInterval` → Error, and `ready` degraded (reason `logRetention`) while the stream is sized at its 64 MB floor |
| Pipeline | Ingest rate, latency p95 (received → subscribers done), partition backlog, coalesced and quota-dropped counts, side-effect queues depth | latency 300 ms / 1 s; backlog 5,000/50,000 |
| Records aside (T9.02n) | `pipeline.<node>.aside`, only in a cluster: records of devices this node does not know yet (PIP §7.6) | the oldest waits > 60 s → Warning; values given up, until nothing waits any more → Error |
| Leader of the event log (#886) | `log.leader.<node>`: whether the event log servers have a leader, as this node finds them, from memory (CLU §4); only in a cluster | none for 15 s → Error, with what does not work and what to do |
| Cluster (T9.01b) | `cluster.witness`: how many servers form the majority of the event log, and which node alone has it while there are others (CLU §4.5); `cluster.removed.<node>`: a removed node that still knows the secrets of the site, until somebody acknowledges it (CLU §4.2). Site-wide, only in a cluster | two servers, or several nodes and one server with the event log → Warning; each removed node → Warning |
| Cluster (T9.03) | `cluster.pin.<connection>`: an enabled connection is pinned to a node where it cannot run now, and runs elsewhere (CLU §9). Site-wide, only in a cluster | each → Warning |
| Drained node (T9.03) | `cluster.drained.<node>`: the node is drained; whether another active node does the work of the partitions and connections (CLU §10) | nobody else → Error |
| Node without a licence (T9.01b) | `cluster.standby.<node>`: a node on standby and until when it has time (CLU §4.6), site-wide | Warning; after the 14 days Error |
| Writing of the event log (#868) | `log.disk.<node>`: whether the event log takes the records of this node, from memory (HST §7.5): a full disk, another write error with the words of the server, a log that takes nothing although the server is well (no majority), a server that is not the node's own; how many reports were not recorded; no space kept for a full disk | does not write → Error; reports not recorded, or no space kept → Warning |
| Stopping a drained node (#838) | `cluster.stop.<node>`: the node is drained or being drained and must not be stopped yet, with the reason of `stop` in `GET /api/v1/cluster` (CLU §10). Site-wide, only in a cluster; gone when it may be stopped or works again | each → Warning |
| Copies and first node (T9.01c) | `cluster.versions`: nodes of different versions, a warning with their names (CLU §10, T9.03); `cluster.copies`: the fewest complete copies any stream of the event log has, from the node's count every 10 s, the same as `GET /api/v1/cluster` answers from (CLU §4.4), only in a cluster; `cluster.firstNode.<node>`: the event log could not be prepared for the cluster (with the disk space it needs), or the size of the log of before while it is kept (CLU §4.3) | one copy or none → Warning, each with its own text (none: no server that answers has all of some part of the log); the event log does not answer, so that nobody can count → Unknown; not prepared → Error |
| Integrations | Per connection state, reasons, flooding, silent connector, lost reports (IRT §8.4); per host state, restarts | state Faulted → Error; Degraded/Reconnecting > 5 min → Warning; reports lost within the last hour → Warning; flooding, or a silent connector → Warning, until it is over (#918): `ConnectionStatus.Flooding` and `Silent` of the node that runs the connection (IRT §7.3). The other nodes of a cluster have it as `Configured` and list nothing for it. A connection that is down says that first |
| Video | Gateways up, streams, WebRTC failures rate, forced restarts (VID §4) | gateway down → Error |
| Links to other sites (T9.06) | `federation.<link>`, site-wide: each link that should be connected (FED §5), with why it is not | not connected > 5 min, or clocks 30 s apart → Warning |
| Scripts | Script host up, suspended scripts, limit breaches/h | suspended → Warning |
| PDF | Per node with the browser of PDF reports (RPT §6.3): whether it starts | does not start, or not in its sandbox → Warning |
| Export folders (#943) | `node.<id>.export.<name>`: each export folder of reports in the settings of the node, and each a schedule names and the node does not have (RPT §8.6) | not in the settings, gone, not writable, full, too slow → Warning |
| Files | Disk usage per category, quota usage, integrity issues, copies that running nodes lack; per node in a cluster whether it takes copies; files on one node only, files over 1 GB, content without a file, deleted files still on a node (FIL §7–§8) | quota 80/95 %; integrity → Error; no copies, files on one node only, content without a file, deleted files on a removed node → Warning |
| Security | Certificates expiry (node, CA, SMTP/LDAP pins), audit chain status, audit records not written yet, failed sign-ins rate | cert 30/7 days; chain failure → Error; audit records waiting for 1 min or in a fallback file → Warning, lost → Error |
| Licence | State, grace, usage vs quotas, the end of the term or trial once it is announced (LIC §10) | Grace, an end within 7 days → Warning; an end within 30 days → Ok, its date only for who holds `config.licence` (LIC §11); Restricted → Error |
| Backups | Last successful backup age, last backup size | > 26 h / > 72 h |
| Configuration (T3.02f) | `configuration.calendars`: calendars that are used and do not exist, with how many alarm rules and users with scheduled grants use them (SCH §8; which ones: log 2356) | any → Error |
| Automations (T8.01) | `configuration.automations`: automations that are on and cannot run, and those for safety that lost their priority; how many, not which (AUT §11, log 2912, 2930) | cannot run → Error; priority lost → Warning |
| Configuration of a node (T9.02m) | `configuration.current.<node>`, only in a cluster: parts of the configuration that this node could not bring up to date for 60 s after another node changed them (STO §7.4; which ones: log 1223, the registry 1507) | any → Error |
| Site of a node (#953) | `configuration.site.<node>`, only while the database of the node belongs to another site than its `Site:Id` (REG §4 R1): both ids and what to do. The node never becomes ready | listed → Error |
| Notifications (T5.05) | `notifications.unreached`: messages about alarms that reached nobody in the last 24 h, and when the latest was (NOT §7; site-wide, from the database). `notifications.rosters`: the on-call rosters whose fallback reaches nobody any more (NOT §10; red). `notifications.quotas`: Critical messages that a quota stopped in the last 24 h (red), channels beyond their quota of the day and messages that wait for room (warning; NOT §11). `notifications.modem.<channel>`: a GSM modem that cannot send, and why (red), a signal below 20 % (warning; NOT §9.2). `notifications.alarms`: how far the alarm records are read for messages (ALM §14.1; from the node that reads) | any → Warning; behind > 1 min → Warning |

History jobs: **missed runs** is how long a job is behind, divided by its own schedule, so one rule fits a 15-minute
refresh and a daily retention. A job that does not fail is behind once its next start has passed; a failing one, since
its last success. For a database job the time is never counted from before the database server started, so a server that
was off for days is not late while its jobs catch up; a job not due yet (a new installation) is not behind.
The removal of personal data is behind by the age of its oldest open day, on a schedule of one day; the archive by the time since its oldest open day was due or, if later, since it last got on. Three
failures in a row are a warning (one is often a busy table or a restart). A job switched off is a warning. The database jobs are the
same on every node (scope `Site`); the passes are each node's own (scope `Node`). Without TimescaleDB only the passes
count, and compression is reported as not used. Statistics that cannot be read
(database unreachable, a user without the right) or no job of a kind in the database are Unknown, never Ok. The error is
the SQLSTATE or exception type only, never a message, which could carry row values; the database shows the code of a
policy job only to the job's owner. One query on the job views per collection, no lock on a history table.

Labels and messages are K `Message` values (key + arguments, translated by the clients). Each
collector reads a narrow source interface declared in `Watchpoint.Health` (`INodeResourceSource`,
`IVideoHealthSource`, …): the owning module registers it, and a category whose module is absent
or not installed has no source and no items. Disk free counts as breached when either measure (%
or GB) is.

The owning modules give small read-only statistics that the host turns into these sources; collecting reads memory,
server metadata or a cached value, never a table or a stream (T9.05c):

- **Event log** (PIP `IEventLogStatistics`): account and stream metadata and the durable consumers, 3 s at most. No
  answer: `log.cluster`, `log.storage`, `log.retention` and `log.positions` are Unknown. `log.positions` is Warning while a
  snapshot still holds positions of a lost or restored event log (STA §8.4). `log.replaced.<stream>` is Warning from
  the moment a stream was found replaced (PIP §5.6) until an operator acknowledges it, also while the log does not answer. Storage is held against the account limit, else
  against the bundled server's `max_file_store` on a single server; otherwise it is Unknown. The ingest rate is what the
  last sequence of `WP_LOG` moved over at most 10 min times the mean message size; before 30 s of it, retention is Unknown.
- **Pipeline** (PIP `IPipelineStatistics`, node items): counters in memory; the latency is the p95 of the newest
  observations of the last minute, 0 without any. A connection's quota coalesces and drops nothing, so no dropped count.
- **Security**: the node's server certificate (node item), the site CA and, for enabled directories with their own CA,
  the one that expires first (read every 5 min). A pinned key has no expiry. The audit chain is Unknown before the first
  verification and when the last good one is older than three intervals. Refused password sign-ins are counted by each
  node over the last hour (node item `security.signIns.<node>`, a number only, no threshold). `security.auditBacklog.<node>`: the queues of
  AUD §5 and of the modules with one of their own (`IAuditQueueStatistics`: CMD §6.1, ALM §7.6) together, the oldest record of them.
- **Scripts**: no source while the script module is not part of the product.

Thresholds editable per site: the `system.healthThresholds` document (overrides of the defaults
above, per metric) is kept in `wp_health.settings`, versioned (`ETag`/`If-Match`), validated
(`health.thresholds.invalid` with field errors `health.thresholds.unknown_metric`,
`duplicate_metric`, `direction_fixed`, `no_threshold`, `negative`, `order`, `sustain_range`
(0 to 1 h)) and audited `health.thresholdsChanged`; it moves under CFG drafts when CFG gains
site-settings documents. Status changes produce
system events `health.warning` / `health.error` / `health.recovered { item, metric, value, from, to, threshold, unit }`
(severity warning/fault) with hysteresis (recover below 90 % of the threshold for 2 min),
so default alarm rule templates (`std.system.health.error`) can alarm on them and NOT can notify
the IT group. The kinds are declared at composition (`AddSystemEvents`, EVT §6). A transition happens
once, so its event waits (in order, at most 1,000, in memory) until the log has it; beyond the limit the oldest is dropped
and logged (3704), as is one the publisher refuses. The events are published beside the health loop (§6).

Each collector declares its `Scope` (a reading can name its own): `Site` for items that every node measures alike (Database,
Event log, Files, Security, Licence, Backups), `Node` (the default) for items that one node alone reports (its resources),
`Roaming` for work that runs on one node at a time and moves between them (the connections, the sessions of the remote hosts). The
events of node items are raised by their node, those of site and roaming items by one node of the cluster (§6). `Site` is only right when
every node sees the item: what the reporting node does not see raises no event. So a database that one *other* node cannot
reach raises none; the dashboard shows it on that node.

## 6. Aggregation and history

- The loops start at the end of the node's start-up (phase `Edge`, after the licence's first
  validation). Earlier the streams, the tables, the thresholds and the licence are not ready: a snapshot
  would raise system events for faults that do not exist. Until then the other nodes show the node as Unknown.
- Each node computes its snapshot every 10 s and publishes it on core NATS (not JetStream)
  `wp.health.snapshot.<nodeId>`: a 10-second heartbeat of every node would fill the durable
  `WP_SYS` stream (30 days / 2 GB) and reach its HIS/ALM consumers for nothing; a missed snapshot
  is replaced 10 s later. `ClusterHealthAggregator` on every front node merges the latest
  snapshots (stale node snapshot > 30 s → node and its items Unknown; a member that never
  published → Unknown; site-wide items reported by several nodes are kept once, freshest first,
  roaming items with their best status).
  A collector that throws keeps its previous items, marked Unknown. A receiver of the snapshot
  (system events, history) that throws is logged (3706) and stops neither the others nor the loop.
- **Site-wide items raise their events once per site** (T9.05e). Every node measures them and keeps its own thresholds state;
  the node that holds the singleton lease `site-health` (CLU §6; without a cluster it is always held) reports them:
  - It compares its statuses with what was reported last and adds the events of the differences to its `SiteHealthReport`:
    the reported status of each metric, the events waiting for the log, a revision. The report leaves with the snapshot,
    **before** the events are published. The other nodes keep the latest report and pass it on with their own snapshots, so it
    lives as long as any node runs.
  - The node that takes over continues from that report: it publishes the waiting events again, then the changes it saw itself
    since the last snapshot of the former node (also a fault that came and went), then the difference to the present status. A
    metric that it still measures below the reported status recovers through the hysteresis, not at once: a node that has just
    started has not seen the fault for long enough.
  - The record id of such an event is derived from the chain of reports, the item, the metric, the status and how many events it
    had. Two nodes give the same event the same id, and the log stores an id once within its duplicate window (2 min).
  - A node that knows no report while the cluster has other members listens for 15 s before it starts a new chain. When all
    nodes restarted, the faults present raise their events again, like those of node items.
- **Roaming items raise their events once per site too** (T9.02g), wherever the work runs. Otherwise a connection fault never
  recovers after a failover (the node that raised it is gone, the next one never saw it), and is raised again when the
  connection fails on the next node as well.
  - Each node sends the statuses of the roaming items it has with its snapshot (`Roaming`). The `site-health` node compares
    them with the same `SiteHealthReport`, so ids, waiting events and the takeover work as above. While an item moves, two
    nodes can list it: the best status counts. Snapshots older than 30 s do not count.
  - A **remote host** is paired with the site and has its session with one node, but every node lists it, `Unavailable` where the
    session is not (IHO §7). The best status counts here too: it is in error once no node has its session. The dashboard shows
    the same: a node is not in error for a remote host that is connected to another one. Isolated hosts belong to their node.
  - While a member is silent (its last snapshot is older than 30 s), a status gets worse only after 15 s: the silent node may
    have the session, and after a NATS outage this node's snapshot can come just before the others.
  - A state can be **undecided**: it is shown on the dashboard, but neither raises nor ends a fault. A connection is undecided
    while it starts, reconnects (for at most 5 min, then it is a warning) or stops, so a connector that fails at every
    restart is one fault, not one per attempt.
  - An item that no node lists keeps its reported status, because a connection that moves is on no node for a while. Once every
    member has sent a snapshot in the last 30 s and none has listed the item for 2 min, its fault is over: the connection was
    disabled or deleted, or no node can run it. The nodes know a change of another node within seconds (IRT §7.6), but the
    time stays: a connection between two owners, or gained while the database hangs, is on no node either. While a member is
    silent, the fault stays.
  - The statuses are compared once per snapshot: a fault that begins and ends while no node holds the lease raises no event.
- Publishing a snapshot never waits for NATS: the client holds a send when the connection is lost just before it, or takes
  no more data, and that would stop the node's health loop. One send runs at a time; meanwhile only the latest snapshot is
  kept for the next, and the node's own subscribers get every one at once. While the connection is not open nothing is sent.
- **The health loop never waits for the event log** (T9.05i): an append can last `Log:AppendTimeout` while NATS is away,
  and a snapshot is stale after 30 s. One pass per queue (node events, site events) publishes beside the loop, in order,
  and the next snapshot starts it again when the log was unavailable. An event keeps its id at every attempt. A pass
  publishes only the site events of a snapshot that has left, and gives up a send when the lease is lost. A stopping node
  makes one last pass of at most 5 s and logs how many events it could not publish (3711): its node events are then lost
  (they are only in memory); its site events are in the report, which the other nodes have.
- History: 5-minute aggregates (min/avg/max per metric) stored in `wp_health.metrics_5m` for 30
  days (sparkline charts and the capacity advisor).

## 7. Capacity advisor

Rules evaluated hourly over 7 days of history (and the load model of the performance doc):

| Rule | Recommendation |
|---|---|
| Pipeline p95 latency > 200 ms for > 10 % of busy hours, CPU > 70 % on pipeline nodes | Add a pipeline node or move roles |
| Devices per integration node > 80 % of measured capacity (P-tests results table shipped with the release) | Add an integration node / rebalance |
| DB write latency rising and history tables > 70 % of disk | Move history to a dedicated server; adjust retention |
| Client sessions of a front node (`node.webSessions`, §5): the most of the last day ≥ 80 % of the target of one node (50, performance-and-capacity §2, until it is measured), so from 40 on; an error from 50 on | Add a front node |
| Media gateway CPU > 70 % | Use sub-streams by default / add a media node |
| Disk free trend reaching 10 % within 30 days | Extend storage or reduce retention |

Each recommendation: severity, evidence (metrics, charts link), action text with docs link.

## 8. Diagnostic bundle

`POST /api/v1/health/bundles { include: [logs, metrics, config, health, versions, connections, cluster], from, to, redactIps }`
(`admin.diagnostics.export`):

1. Preview list of contents (files and sizes) returned first, with a preview id valid 15 min; the
   admin confirms with `POST /api/v1/health/bundles/{id}/confirm`, which only the same admin can
   do, once (otherwise `health.bundle.not_found`), and which starts the build as a job
   (`health.bundle`, result: the bundle info).
2. Builds a zip: manifest (site id hash, versions, nodes), logs (filtered by time, all nodes via
   cluster request), health history, metrics snapshot, configuration **export without secrets**
   (CFG bundle with secret refs removed), connection diagnostics, cluster state.
3. **Redaction** pass: values of secret names masked, from **one list** shared by the log redaction and
   the configuration export (compared ignoring case and `_`/`-`/`.`): fragments `password`, `passwd`,
   `pwd`, `passphrase`, `secret`, `token`, `apikey`, `authorization`, `authkey`, `privkey`, `privatekey`,
   `credential`, `cookie`, `community` (SNMP), `connectionstring`, `bearer`, `sessionid`, `sessionkey`;
   whole words `pin` and `sid` (so `spinning` stays readable). JSON members are masked quoted or not
   (`"pin": 1234`), `name=value` / `name: value` pairs too (so connection strings in messages and stack
   traces), PEM private key blocks over several lines, bearer tokens, `Authorization:` headers and
   `rtsp://user:pass@`; strings of the configuration export get the same secret masking. E-mail
   addresses and phone numbers are replaced by keyed hashes; IP addresses kept (needed for support)
   unless `redactIps`. The writer redacts whole lines only: a flush never writes an unfinished line,
   so a secret is never split in two halves.
4. Stored in FIL `diagnostics.bundle` (7 days), download link; audit `health.bundleExported`.
   Until FIL exists, an `IDiagnosticBundleStore` keeps them in the node data directory
   (`diagnostics/`, purged hourly after 7 days); FIL replaces the implementation, not the interface.

## 9. API and UI

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/health` | `admin.health.view` | Current cluster snapshot |
| `GET /api/v1/health/history?item=&from=&to=` | `admin.health.view` | 5-min series of an item. The id is a query parameter: ids hold volume paths and names with `/` (T9.05j) |
| `GET /api/v1/health/recommendations` | `admin.health.view` | Capacity advisor |
| `GET/PUT /api/v1/health/thresholds` | `config.system.health` | Thresholds document |
| `POST /api/v1/health/bundles` | `admin.diagnostics.export` | Bundle preview (§8 step 1) |
| `POST /api/v1/health/bundles/{id}/confirm` | `admin.diagnostics.export` | Builds the previewed bundle (job) |
| `POST /api/v1/health/log-replacements/{stream}/acknowledge` | `config.system.health` | `{ generation }`: the operator has seen that the event log was lost or restored (PIP §5.6); `health.log_replacement.not_found` when there is none of that generation left; audit `health.eventLogLossAcknowledged` (stream, generation) |
| `GET /api/v1/health/bundles/{id}` / `GET …/{id}/download` | `admin.diagnostics.export` | Bundle info / zip |

Live topic `health` (`admin.health.view`): the cluster snapshot, then deltas every 10 s
`{ at, overall, nodes, changed: [items], removed: [ids], recommendations }`, sent only when
something changed; coalescable (a slow client gets the merged delta). Each item is one
MessagePack field with the JSON of the REST shape (`HealthLiveItem`, as `events` does), so the
client reads one shape for both.

Dashboard: overall status banner; nodes cards (roles, CPU/memory/disk sparklines, owned
partitions/connections); categories grid with items (status icon + colour + text), click → detail
drawer (metrics, thresholds, history chart, help link, related system events); recommendations
panel; bundle wizard. RTL, accessibility as UIC. `GET /api/v1/health`, the item history and the topic are reads of the operation
side: they go on when a node cannot reach the database (IDN §6.2, API §5.1).

- **Sparklines** (CPU, memory, the fullest data volume) show the last six hours of the item history.
- **History charts** draw a series of one point as a point. A history that cannot be read says so; it is not shown as
  empty (T9.05j).
- **Related events**: the `health.*` system events of the item over seven days (of the newest 200), for users who may
  read the event journal; without that right the section is not shown.
- **Operation side**: `/system-health` (`/health` is the server's own path), a top bar link for `admin.health.view`;
  no thresholds editor and no bundle there.
- **Threshold names and units** (T9.05j): the thresholds answer gives the `unit` of each metric that has one, shown
  beside the warning and error fields; no two metrics share a name.
- **Thresholds editor** (`config.system.health`): one row per default; a row that differs from the default is saved as
  an override, an empty field removes that threshold.

`config.system.health` added to RGT catalogue.

## 10. Errors, observability

Errors: `health.log_replacement.not_found`, `health.item.not_found`, `health.bundle.not_found` (unknown, lapsed or someone else's
preview; unknown or expired bundle), `health.bundle.too_large` (> 2 GB → narrow the time range),
`health.thresholds.invalid`.

| EventId | Level | Message |
|---|---|---|
| 3700 | Warning | Health {Item} {Status}: {Metric}={Value}{Unit} (threshold {Threshold}) |
| 3701 | Information | Health {Item} recovered |
| 3702 | Warning | Health collector {Collector} failed; its items are Unknown |
| 3703 | Warning | Health snapshot could not be published |
| 3704 | Warning | Health event {Kind} for {Item} could not be published |
| 3705 | Warning | Health loop failed |
| 3706 | Warning | Health receiver {Receiver} failed |
| 3707 | Warning | Event log unavailable: {Count} health events wait for it (once per outage) |
| 3708 | Information | This node now reports the site-wide health items |
| 3709 | Information | This node no longer reports the site-wide health items |
| 3710 | Information | Capacity recommendation: {Rule} |
| 3711 | Warning | {Count} health events were not published before this node stopped |
| 3720 | Information | Diagnostic bundle {BundleId} created ({Bytes} bytes) by {User} |

## 11. Tests

| Id | Test |
|---|---|
| HLT-U-001…012 | Each collector with fakes produces items/metrics and statuses per default thresholds |
| HLT-U-013 | Threshold evaluator: sustained duration, immediate thresholds, hysteresis recovery |
| HLT-U-014 | System events emitted on transitions only |
| HLT-U-015 | Thresholds document validation and per-site override |
| HLT-U-016 | Node snapshot publication and aggregation; stale node → Unknown |
| HLT-U-017 | 5-min history aggregation and 30-day retention |
| HLT-U-018…023 | Capacity advisor rules with synthetic 7-day histories |
| HLT-U-024 | Bundle preview lists contents before build |
| HLT-U-025 | Bundle redaction (secrets names, RTSP credentials, auth headers, e-mails, phones; IPs option) — fixture logs |
| HLT-U-026 | Bundle config export contains no secrets or secret refs |
| HLT-U-027 | Bundle stored (FIL, or the node `diagnostics/` store until FIL exists) with 7-day retention and audit |
| HLT-U-028 | API permissions and live topic |
| HLT-U-029 | Dashboard rendering: statuses with colour + icon + text, drawer history chart |
| HLT-U-030 | Translations coverage of labels, messages and recommendations |
| HLT-U-031 | `log.effectiveRetention`: reserved bytes / ingest rate; Warning below `Log:Retention`, Error below 2 × snapshot interval, readiness degraded at the 64 MB floor |
| HLT-U-032 | The `health.*` kinds are in the catalogue from its creation, before any start-up task |
| HLT-U-033 | No snapshot before the node has started |
| HLT-U-034 | A failing sink or observer stops neither the others nor the snapshot |
| HLT-U-035 | Events wait in order while the event log is unavailable; a refused event is dropped; limit of 1,000 |
| HLT-U-036 | Log 3700 without unit or threshold |
| HLT-U-037 | A site-wide item raises its event once in a cluster; a node item on its own node |
| HLT-U-038 | After a change of the reporting node no event is repeated, and what changed in between is reported |
| HLT-U-039 | An event in flight when the node dies is published again under the same id; site events wait in order while the log is unavailable |
| HLT-U-040 | A node that has just started takes over without a false recovery; one that knows no report listens first |
| HLT-U-041 | The report survives the JSON of the snapshot channel; the site-wide collectors |
| HLT-I-001 | On a real cluster (lease, core NATS, `WP_SYS` R3) the events are in the log once, across the isolation and the return of the reporting node |
| HLT-I-002 | A snapshot does not wait for a lost NATS connection |
| HLT-U-052 | A send that waits holds no snapshot back; the latest one is sent after it, also when it failed |
| HLT-U-045 | Objects whose calendar does not exist (T3.02f) |
| HLT-U-042 | History jobs: thresholds on consecutive failures and missed runs |
| HLT-U-043 | History jobs: the item shows its worst job, against that job's own schedule |
| HLT-U-044 | History jobs: node passes are node items; unreadable or missing statistics are Unknown |
| HLT-U-046 | History jobs: a job not due yet, and one catching up after an outage, are fine |
| HLT-U-047 | A connection fault recovers on the node that takes the connection over |
| HLT-U-048 | A connection that is faulted on the next node too raises no second event |
| HLT-U-050 | A connection that starts, reconnects or stops neither raises nor recovers an event |
| HLT-U-051 | The fault of a connection that no node has any more ends after 2 min, but not while a member is silent |
| HLT-U-053 | An open dashboard says that access ended when the right to view it is lost (API §8.6) |
| HLT-I-003 | Real hub and node: subscribe to `health`, the snapshot, then a delta |
| HLT-I-010 | The event log statistics on a real NATS server |
| HLT-U-060 | The snapshot and the delta of the `health` topic can be serialized; a delta holds only the items that changed |
| HLT-U-061 | Deltas that wait for a slow client are merged into one |
| HLT-U-062 | The dashboard follows the `health` topic from the bytes the server writes, without a reload |
| HLT-U-078 | Node card sparklines; related system events in the drawer, by keyboard, without axe violations |
| HLT-U-079 | The operation side shows the dashboard read-only |
| HLT-U-080 | Thresholds editor: saves what differs from the defaults against the version read; needs `config.system.health` |
| HLT-U-070 | An event log that does not answer or is not measured yet is Unknown |
| HLT-U-071 | Own certificates and refused sign-ins are node items; an unread certificate is Unknown |
| HLT-U-072, 073 | Pipeline and event log statistics |
| HLT-U-074, 075 | Refused sign-ins of the last hour; audit chain Unknown until verified |
| HLT-U-076, 077 | Host sources: pipeline rates; security never throws |
| HLT-U-063 | A log that does not answer holds no snapshot back; the waiting events leave once, in order, when it does |
| HLT-U-064 | A stopping node publishes what waits, or logs how many it could not |
| HLT-U-065 | An event waiting when the `site-health` lease is lost is published once, by the next node |
| HLT-U-066 | A running pass publishes no site event before the snapshot that lists it has left |
| HLT-U-067 | A node event keeps its id when the answer of its append is lost |
| X-HLT-EVT-C-001 | The loops run from the start of a real node without failing |

## 12. Tasks

| Task | Sections | Tests |
|---|---|---|
| T9.05 | all | HLT-U-001…HLT-U-031 |
| T9.05b | §5, §6, §10 | HLT-U-032…HLT-U-036, EVT-U-030, X-EVT-ALL-C-001, X-HLT-EVT-C-001 |
| T9.05e | §5, §6 site-wide events once per site | HLT-U-037…HLT-U-041, HLT-I-001, HLT-I-002, EVT-U-031 |
| T3.02f | §5 (Configuration) | HLT-U-045 |
| T9.02g | §5, §6 roaming items | HLT-U-047, HLT-U-048, HLT-U-050, HLT-U-051 |
| T9.05d | §5 | HLT-U-042…HLT-U-044, HLT-U-046, HIS-U-057, HIS-I-025, HIS-I-026 |
| T9.05c | §5 sources, §9 | HLT-U-070…HLT-U-077, HLT-I-010 |
