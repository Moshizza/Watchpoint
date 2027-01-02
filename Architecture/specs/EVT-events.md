# EVT — Events and Event Journal

| | |
|---|---|
| Spec id | EVT |
| Projects | `src/service/Watchpoint.Events` |
| Milestone | M2 |
| Tasks | T2.05 |
| Design docs | [Events and alarms §1](../../docs/modules/events-and-alarms.md#1-events) |

## 1. Purpose and scope

- One **event model** for the journal: device events (from connectors), health events (derived
  from health changes), system events (from modules), operator notes, and optionally alarm and
  command activity.
- A **system event catalogue** modules register into, and a publisher.
- **Journal** queries (history through HIS) and the live `events` topic, with personal-data
  masking.

Not in scope: storage tables (HIS), alarm rules (ALM).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, MOD (event definitions, translations), REG (source snapshot), PIP (subscriber, records, consumers), HIS (`IHistoryStore` event queries), API | ALM (triggers on events), AUT, SCR, UIO, RPT, NOT, all modules publishing system events |

## 3. Project layout

```
Watchpoint.Events/
├── Contracts/
│   ├── JournalEvent.cs, EventSource.cs, EventSeverity.cs
│   ├── ISystemEventCatalogue.cs, SystemEventDefinition.cs
│   ├── ISystemEventPublisher.cs
│   ├── IEventJournal.cs, EventQuery.cs
│   └── EventErrors.cs
├── Internal/
│   ├── HealthEventDeriver.cs        IPartitionSubscriber (Order 150)
│   ├── JournalProjector.cs          records → JournalEvent DTOs (enrichment snapshot, title message)
│   ├── PersonalDataMasker.cs
│   ├── OperatorNotes.cs
│   ├── Live/EventsTopic.cs
│   └── Export/EventExportJob.cs
├── EventsModule.cs
└── EventsLog.cs                     event ids 2500–2549
```

## 4. Model

```csharp
public enum EventCategory { Device, Health, System, Operator, Alarm, Command }

public sealed record JournalEvent(
    Guid Id,                          // envelope id
    long Sequence,                    // log sequence (WP_LOG) or 0 + stream marker for WP_SYS
    string Kind,                      // "doorPosition.forced", "health.wentOffline", "identity.accountLocked", "operator.note", "alarm.raised"…
    EventCategory Category,
    Severity Severity,
    DateTimeOffset? SourceTime,
    DateTimeOffset ReceivedTime,
    EventSource? Source,              // device/server snapshot at the time
    RecordOrigin Origin,
    IReadOnlyDictionary<string, WpValue> Payload,
    Message Title,                    // translatable title with args
    RecordCorrelation Correlation,
    IReadOnlyList<string> PersonalDataFields);

public sealed record EventSource(Guid EntityId, EntityKind Kind, string DisplayName, TypeRef Type,
    LocationId LocationId, IReadOnlyList<string> LocationNames, ServerId? ServerId, IReadOnlyList<string> TagKeys);
```

Title rules: device events use the capability event title key
`capabilities.<cap>.events.<evt>.title` with payload fields and `device` (display name) as
arguments; system events use their registered key; operator notes use `events.operator.note`
with `text`. When a field that the title names has no value, the title is the text `<key>Plain` (`titlePlain`, SCM §3.2);
where there is none (an older package), the name of the event type, and without a name the value is "…". The record keeps the key of the title, so nothing stored changes.

## 5. Health events (derived)

`HealthEventDeriver` (partition subscriber, Order 150) watches `health` records and emits
follow-up `event` records:

| Transition | Event |
|---|---|
| connectivity → `offline` (from anything else) | `health.wentOffline` (severity offline; payload `reason`) |
| `offline`/`unknown` → `online`/`degraded` | `health.cameOnline` (info; payload `downtime` duration if known) |
| fault code added | `health.faultRaised` (fault; payload `fault`) |
| fault code removed | `health.faultCleared` (info; payload `fault`) |

**A server that goes, and one that returns, is one event** (#970): `health.wentOffline` and later `health.cameOnline` of the server, and none of the devices that went and
returned with it (`ServerUnavailable`, STA §6.1). What counts for a device is whether its outage was **told**:

- Told offline → its return is always told, with the whole `downtime`, also when the server went away meanwhile or still counts as away. So an alarm or a flow that waits for the
  end of a told outage always gets it, and a report finds both ends.
- Went offline or unknown together with its server → no event, and none when it returns.
- Still offline one minute after the server is back → `health.wentOffline` then, with the time at which the server was seen back; its return is told like any other.
- Faults that come or clear while the server is away: what is different from what was told is told with the next health record after the outage, or after the same minute. What
  came and cleared again meanwhile stays silent.
- The fault events follow the state, also of a device that nobody reaches: when it goes `offline` or `unknown` and its health no longer names a fault, that is `health.faultCleared`
  (at once, or after the minute), although nobody repaired anything; when the device is back with the fault, it is `health.faultRaised` again.
- A device that was never heard from, or was unknown by itself, still gets `health.cameOnline`.

The minute is looked at on the tick of the partition (`OnTick`, PIP §7.3). A device that says `offline` in the very moment in which its server does can be told before its partition has heard
of the server; then both ends are told. A connector reports the devices of a server it cannot reach as `unknown`, as SNMP does, or says nothing about them.

What was before is remembered per partition (PIP §7.3) and taken from the state (`IPartitionStates`, STA §5) when a partition is
recovered: at a start, and when a node gains it. The last events of a device (`LastEvents`) say what was told. So a restart or a change of the node is no transition of its own:
nothing goes offline a second time, and what comes online afterwards says since when it was offline. Whether the server of a device is away is taken from the
state too (`ServerUnavailable`), before the first record and the first tick: a server that returns right after the restart brings its devices back without an event (#996).
Not kept is that a device went with a server that is already back: when the node stops between the return of a server and that of its `unknown` devices, each still gets `health.cameOnline`. An event whose node stopped between the `health` record and
the event is told by the next owner: `cameOnline` at once, `wentOffline` after the minute, both with the time of the health. Not repeated are `faultRaised` and `faultCleared`, lost in
that way or hidden by a server when the partition moved: the state keeps the last event of each kind, not one for each fault.

## 6. System events

```csharp
public sealed record SystemEventDefinition(string Kind /* "<module>.<name>" lowercase camel */, Severity Severity,
    ParameterSchema Payload, string TitleKey, IReadOnlyList<string> PersonalDataFields, bool DeviceBound)
{
    // The payload fields that name what the event is about (NOT §4 notifies each subject). Checked against the payload.
    public IReadOnlyList<string> SubjectFields { get; init; } = [];
    public SystemEventDefinition About(params string[] fields);
}

public interface ISystemEventCatalogue
{
    void Register(SystemEventDefinition definition);           // later additions; modules use AddSystemEvents
    IReadOnlyList<SystemEventDefinition> All { get; }
}

// A module declares its events when it is composed: they are in the catalogue from its creation, so nothing can
// publish them too early. Title key: `events.<kind>.title` (as the journal and HIS build it), in the UI's app bundle.
services.AddSystemEvents(SystemEventDefinition.Create("maintenance.ended", Severity.Normal, [], ("id", "string"), ("endReason", "string")));
// An event that can concern several things and has no related entity says which fields name them:
SystemEventDefinition.Create("health.error", Severity.Fault, [], ("item", "string"), ("metric", "string"), …).About("item", "metric");

public interface ISystemEventPublisher
{
    // Device-bound events go to the device's partition (WP_LOG); others to WP_SYS.
    ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity,
        RecordOrigin origin, CancellationToken ct);

    // Same, under a record id chosen by the caller. The log stores an id once within its duplicate window: an event
    // that may already be stored can be published again, also by another node (HLT §6).
    ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity,
        RecordOrigin origin, CancellationToken ct);
}
```

Record kind for system events: `sysevent` with body `{ kind, payload, severity?, personalFields?, title? }` (the catalogue's severity and `PersonalDataFields`, so that HIS can split personal data without the catalogue; body type `SysEventBody`, HIS §5). Initial catalogue
(registered by the owning modules; translations in their bundles):

| Kind | Module | Severity |
|---|---|---|
| `identity.signedIn`, `identity.signInFailed`, `identity.accountLocked`, `identity.breakGlassUsed` | IDN | info / warning / warning / alarm |
| `integrations.connectionStateChanged`, `integrations.connectionFaulted`, `integrations.packageInstalled` | IRT | info / fault / info |
| `pipeline.flooding` | PIP | warning |
| `host.childProcessFailed` | HST | fault |
| `configuration.published`, `configuration.rolledBack` | CFG (M3) | info |
| `maintenance.started`, `maintenance.ended`, `maintenance.overdue`, `maintenance.reminder` | MNT (M3) | warning / info / warning / info |
| `integrations.hostCrashLoop` | IHO | fault |
| `history.lagWarning` | HIS | warning |
| `eventLog.recordsLost` | STA (T9.02k) | fault |
| `eventLog.replaced` | PIP (T9.02o) | fault |
| `eventLog.notRecorded` | HST (#868) | fault |
| `automations.runsInterrupted` | AUT (T8.01) | fault |
| `automations.runNotResumed` | AUT (T8.01) | warning |
| `notifications.nobodyReached` | NOT (T5.05) | fault |
| `notifications.quotaReached` | NOT (T5.05) | warning |
| `notifications.modemFault` | NOT (T5.05) | warning |
| `rights.changed` | RGT | info |
| `scripts.suspended`, `scripts.notDeployed` | SCR | fault |
| `health.warning`, `health.error`, `health.recovered` | HLT (M9) | warning / fault / info |
| `licence.clockChanged` | LIC (#964) | warning |
| `licence.*` | LIC (M7) | various |
| `cluster.*` | CLU (M9) | various |
| `script.<key>.<name>` | the scripts of the site (SCR §7) | as declared |

**Events of scripts** are not registered by a module: `IScriptEventCatalogue.Replace` gives the catalogue those of all published scripts at once, and says with `Changed` when the kinds are others
than before. The prefix `script.` is theirs alone: `Register` refuses it, `Replace` refuses everything else. `IScriptEvents.EmitAsync` writes them to `WP_SYS` with origin `Script` and the cause (`corr.script`).
Their title is the text of the author (`title` in the record and in `GET /api/v1/event-types`), shown through the one key `events.script.title` with the argument `title`; no field of the payload is in it.

## 7. Journal

```csharp
public sealed record EventQuery(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<EventCategory>? Categories,
    IReadOnlyList<string>? Kinds /* exact or prefix "doorPosition.*" */, Severity? MinSeverity,
    IReadOnlyList<LocationId>? LocationsSubtree, IReadOnlyList<ServerId>? Servers, IReadOnlyList<Guid>? Entities,
    IReadOnlyList<TagId>? Tags, string? PersonRef /* holderRef / credentialRef */, UserId? Operator,
    string? Text /* payload text search, notes */, bool IncludeAlarmActivity, bool IncludeCommandActivity,
    IVisibleScope Scope, bool Descending = true);

public interface IEventJournal
{
    Task<Page<JournalEvent>> QueryAsync(EventQuery query, PageRequest page, CancellationToken ct);   // via HIS
    Task<Result<JournalEvent>> GetAsync(Guid eventId, CancellationToken ct);
    Task<Result<Guid>> AddOperatorNoteAsync(OperatorNoteRequest request, CancellationToken ct);
}
public sealed record OperatorNoteRequest(UserId Author, string Text /* 1–2,000 */, DeviceId? Device, LocationId? Location,
    IReadOnlyList<FileId>? Attachments /* M5 */);
```

- Query range limit: 31 days per request (`events.query.range_too_large`), cursor paging,
  `heavy` rate limit; results ordered by received time.
- Scope: the caller's visible scope restricts sources (events without source — system events —
  require `admin.systemEvents.view` or are filtered).
- Operator note → record `operator.note` (body `{ text, location?, attachments? }`) appended to the
  device partition if a device is given, else WP_SYS.

- `IEventReader` (T5.06) is the journal **for one person** (scope, system events, personal data masked): the endpoints and the
  reports use it, for lists and for numbers per period and group (HIS §7, at most 32 days). The test of an automation reads one event with it
  (AUT §8). A filter on categories the person may
  not see gives nothing.

### 7.1 Personal data masking

`PersonalDataMasker` replaces fields listed in `PersonalDataFields` with
`{ "k":"str","v":"•••" }` in the payload and in the title arguments of the same name, and adds `"masked": true`, unless the caller holds
`operate.personalData.view` **for the device of the event**; an event without a device (also one of a server) needs the right for the whole site.
Masking happens in the API layer (journal DTO, live topic, exports, and through `IEventReader` the reports); the right is asked once per page or live
event, as the set of devices it covers. Which fields are personal when the type is not known: MOD §4.6.

A filter on a person (`PersonRef`) requires the permission, and finds and counts only events of devices it covers. The search for a text looks at
`payload` and `title_args`, which have no personal fields (HIS §5).

### 7.2 In the audit (#1033)

`EventAccessAudit` writes two things (AUD §4.1):

- **`privacy.personalDataViewed`** (Normal): somebody asked for the events of one person (`GET /events?person=`) and got some, or opened one event with its personal fields readable
  (`GET /events/{id}`). It names the reference of the person or the event, no value. **Once an hour** for a reader and a person or event: the id of the record is made of them and the
  hour, so two nodes that answer give one entry. The reader does not wait for it; an audit that fails is tried again.
- **`privacy.eventsExported`** (Sensitive): who took events out, with range, format, number of rows, which filters were used (not their values: a text that is searched for can be a name), and
  `personalData`, whether the person may see some. An export that fails is one too. **Without the entry there is no file.**

**Not counted**: lists without a person, the live view, the alarms and the reports, where a name is beside what the work is about. An operator has them open all day, so an entry would say
only that somebody was on duty, and 300,000 events a day on 50 screens would bury the rest. Nor a field that is masked, a person without events, and the pages where users and their
rights are managed: that is administration, and its changes are entries.

**What it costs**: an entry takes about 750 bytes in PostgreSQL with its indexes (measured with 50,000 entries). 50 operators who each look at 6 people or events an hour in a shift of 8 hours
give 2,400 entries a day: 0.9 million and 0.7 GB a year, 3.3 GB in the 5 years that the audit keeps (AUD §10). Five times as many, 12,000 a day, are 4.4 million and 3.3 GB a year, 16 GB
in 5 years. Who opens one event after the other writes an entry for each.

## 8. Live topic `events`

- Filter: same fields as `EventQuery` without time range, plus `"includeHealth": bool`.
- Source: in-process subscriber (Order 350: after alarms, before what acts on a record, AUT) on partition records of kinds `event`, `sysevent` (device-bound),
  `operator.note`, and (when included) `alarm.*`, `command.*`; plus the global records of WP_SYS, which
  **every node** follows on its own (`FollowAsync`, PIP §5.4) from the moment it starts. A durable consumer would share
  them: each event would reach the clients of one node at most. After an error the node goes on with the record after the last
  batch; a record that cannot be projected is left out and logged (2530). Each record projected to `JournalEvent` and matched against subscriptions
  (index by kind and location).
- In a cluster the device-bound records come from every partition, also those that run on other nodes (PIP §7.5); records older than the
  start of the node are not sent.
- **A client that subscribes misses no event** (T9.02x, #706). The history writes an event a moment after the nodes have published it, and later when its writer moves to
  another node. The snapshot therefore also has what the history does not have yet:
  - Each node remembers the events it published in the last 10 min, at most 5,000 (`RecentEvents`), whichever node runs the partition. Adding an event and giving it to
    the subscriptions is one step, so one who subscribes gets it in the snapshot or as a delta. The history is asked first and the memory after it.
  - What was recorded before the node followed the log is read from the log once, at the first snapshot, from the position of the history's consumers (`UnstoredEvents`,
    `IEventLogStatistics`), at most the last 10,000 records of a stream. A snapshot waits at most 5 s for it; without an answer the next snapshot tries again (2535).
  - Each event once, by its id. Where the history has it, the history's version counts (it may have been pseudonymised); a delta that was in the snapshot is not sent.
  - When the history does not answer, the snapshot is what the node remembers.
  - Limits: a history that is more than 10 min or 5,000 events behind; the health shows such a lag. Alarm and command activity comes as deltas only, as before.
- Snapshot on subscribe: the last 200 matching events (most recent first), then live
  deltas; resume supported within the log retention (sequence = WP_LOG sequence; WP_SYS events
  carry a separate sequence namespace `s:<n>` and are not resumable — the snapshot covers them).
- Not coalescable.

## 9. API

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/events?from=&to=&category=&kind=&minSeverity=&location=&server=&entity=&tag=&person=&operator=&text=&alarms=&commands=&limit=&cursor=` | `operate.events.view` + scope | Journal query |
| `GET /api/v1/events/{id}` | same | One event |
| `POST /api/v1/events/notes` | `operate.notes.create` | Operator note |
| `POST /api/v1/events/export` | `operate.events.export` | `{ query, format: "csv" | "xlsx" }` → job (API §5.6) producing a file (FIL in M5; M2: temporary file served by the job endpoint for 1 h) |
| `GET /api/v1/event-types` | authenticated | Device event definitions + system event catalogue with title keys and severities; `title` for events of scripts (§6) |

`ITitleTexts.Render(titles, language)` gives the texts of titles as the export writes them, for alarms too, where no interface makes them (scripts, SCR §7).

## 10. Errors, observability

Errors: `events.query.range_too_large`, `events.not_found`, `events.note.too_long`,
`events.export.too_many_rows` (limit 1,000,000 rows), `events.erase.mixed_versions` (409, arg `nodes`, HIS §12), `events.live.resume_expired` (the
requested resume point is older than the log retention).

| EventId | Level | Message |
|---|---|---|
| 2501 | Information | System event catalogue: {Count} definitions |
| 2510 | Debug | Derived {Kind} for {EntityId} |
| 2520 | Information | Export {JobId} completed: {Rows} rows |
| 2534 | Information | Privacy request {Action} finished: {Outcome}, {Rows} rows (HIS §12) |
| 2530 | Debug | Event record {RecordId} of kind {Kind} could not be projected |
| 2531 | Warning | Live system event feed stopped; restarting |
| 2532 | Warning | Live events snapshot failed; sending an empty snapshot |
| 2535 | Warning | The events that the history has not written yet could not be read from the log: a live list may miss some of them |
| 2536 | Warning | The audit did not take a record about personal data that was looked at; it is tried again |
| 2537 | Error | The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start |
| 2533 | Warning | Live events: the subscriber's rights could not be read; event not sent |

Metrics: `watchpoint.events.recorded` (counter by `category`, `severity`),
`watchpoint.events.live.subscriptions` (gauge).

## 11. Tests

| Id | Layer | Test |
|---|---|---|
| EVT-U-001 | U | Device event record projected with source snapshot and title message |
| EVT-U-002 | U | Health offline transition derives `health.wentOffline` once |
| EVT-U-003 | U | Coming back online derives `cameOnline` with downtime |
| EVT-U-004 | U | Fault added/removed derive raised/cleared per fault code |
| EVT-U-005 | U | Server offline: single server event, no per-device events |
| EVT-U-006 | U | System event registration and publishing to WP_SYS vs device partition |
| EVT-U-007 | U | Unknown system event kind publish → argument exception |
| EVT-U-008 | U | Payload validated against the definition |
| EVT-U-009 | U | Operator note to device partition / to WP_SYS |
| EVT-U-010 | U | Note length limit |
| EVT-U-011 | U | Query range limit 31 days |
| EVT-U-012 | U | Query filters map to HIS query |
| EVT-U-013 | U | Scope filtering; system events require permission |
| EVT-U-014 | U | Personal data masked without permission; visible with permission |
| EVT-U-015 | U | Person filter requires permission |
| EVT-U-016 | U | Live topic matching by kind prefix and location subtree |
| EVT-U-017 | U | Live snapshot = last 200 from HIS then deltas |
| EVT-U-018 | U | Alarm/command activity included only when requested |
| EVT-U-019 | U | Title for Arabic culture with bidi-isolated device name (formatting in UI; server provides key+args) |
| EVT-U-020 | U | Event types endpoint lists device and system definitions |
| EVT-U-027 | U | `events` hub topic: snapshot then masked deltas within the caller's scope (T2.15) |
| EVT-U-028 | U | `events` hub topic: filter validation and filter update (T2.15) |
| EVT-U-030 | U | Events declared with `AddSystemEvents` are in the catalogue from its creation |
| EVT-U-031 | U | An event keeps the record id its publisher chose |
| EVT-U-032 | U | An event declares its subject fields, which exist in its payload; the built-in events have one and the identity sink keeps it (T5.04c) |
| EVT-U-040 | U | The `events` topic reads rights again for every snapshot and event | A right ends without a resync → its events are not sent; a resync shows the rights of that moment |
| EVT-U-041 | U | Export titles in the language of the exporting user, with their arguments; the key in a column of its own (T1.25i) |
| EVT-U-042 | U | A title argument named as a personal field is masked like the field (T1.25i) |
| X-EVT-ALL-C-001 | C | Every kind a module raises is registered, titled in en/fr/ar and accepted by the real publisher |
| EVT-I-001 | I | Simulator events appear in live topic and in history |
| EVT-I-002 | I | Health events derived end-to-end (simulator device offline) |
| EVT-I-003 | I | Journal query with cursor over 10,000 events |
| EVT-I-004 | I | Export CSV job content and masking |
| EVT-I-005 | I | Export XLSX opens (ClosedXML read-back) |
| EVT-I-006 | I | Resume of live topic after reconnect |
| EVT-I-007 | I | IDN sign-in failures appear as system events |
| EVT-I-008 | I | Operator note via API visible in journal |

## 11a. Implementation notes (T2.05)

Where the implementation refines this spec (`docs-mismatch`):

- `EventCategory` is the history enum (`Watchpoint.History.Contracts`); `JournalEvent.Source` is `EventSource` with `TypeId` (string) instead of `TypeRef`
  and an extra `LocationPath` (ancestors, for subtree matching). `JournalEvent.Masked` is set by the masker.
- `EventQuery.Scope` is the API `IVisibleScope` (device set); `CanViewSystemEvents` and `PersonalDataOf` (a device set too) carry the caller's permissions, so
  `IEventJournal.QueryAsync` keeps its spec signature. `PersonRef` without personal data permission returns `common.forbidden`; with the permission for some devices it finds only theirs (§7.1).
- `IEventJournal.GetAsync(id, scope)` takes the caller's scope; history has no lookup by id, so the journal searches a ±10 minute window around the
  time carried by the UUID v7 envelope id. The id of an event with a key (UUID v8, INT S7) carries the source time instead, and
  the node may have received the event later (the buffer of a host holds 7 days). If it is not in that window, the journal asks once more, from 10 minutes before the
  source time to 31 days after that. An event received later still, or from a device whose clock runs ahead, is **not found by its id**; it is in the
  journal like any other. Compressed history has no index by id, so the time grows with the period: a month of 10,000,000 events, all compressed, takes 0.2 s, whether the
  event is there or not (measured on 4 cores, data in memory); a look at many years would reach the time limit of a query.
- `HealthEventDeriver.Process` is the pure part of `OnRecords` (the partition context is internal to PIP); derived record ids are deterministic
  (hash of the source record id and kind) so a recovery replay does not duplicate events.
- Initial catalogue: identity, integrations, pipeline, host, history and rights kinds are registered by `InitialCatalogue` (their modules do not reference EVT); the others are declared by their module. `IdentitySystemEventSink` implements
  IDN's `ISystemEventSink` and keeps the `identity.*` / `rights.changed` definitions in step with the keys identity sends.
- Live topic: `EventsTopic` (subscriptions, matching, snapshot, `ResumeAsync` from a WP_LOG sequence, `events.live.resume_expired` when older than
  the retention) is in place. The hub registration (`EventsLiveTopic`, `AddLiveTopic`) was missing after T1.20 and was added by T2.15: filter
  fields `category`, `kind`, `minSeverity`, `location`, `server`, `entity`, `alarms`, `commands`, `includeHealth` (the history-only filters
  `tag`, `person`, `operator`, `text` are not matched live); items are `EventLiveItem(Id, ReceivedTime, EventJson)` where `EventJson` is the
  masked REST DTO, so clients read one shape for live and history; visibility follows the caller's `operate.events.view` scope and
  `admin.systemEvents.view`, masking `operate.personalData.view`. Hub subscriptions are **not resumable** (each gets its own sequence; device
  records and WP_SYS records have separate sequences): a reconnect gets a fresh snapshot, which the client merges by event id.
- Export: `POST /api/v1/events/export` starts the job; the finished job result names the file, served by
  `GET /api/v1/events/export/{jobId}/file` to the same user for 1 hour; then the file is deleted. CSV is UTF-8 with BOM and neutralises formula prefixes. The *Title* column is the title
  in the exporting user's language (English when it lacks a text): device events from the type translations, system events from
  the UI's `app` bundle, which the module embeds; a placeholder without a title argument takes the (masked) payload value, and without a value the rule of §4 holds.
  *Title key* holds the translation key.

## 12. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.05 | All | EVT-U-001…EVT-U-020, EVT-I-001…EVT-I-008 |
| T1.25i | §9 (export titles), §7.1 (masked title arguments) | EVT-U-041, EVT-U-042 |
