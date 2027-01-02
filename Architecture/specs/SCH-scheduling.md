# SCH — Scheduling and Calendars

| | |
|---|---|
| Spec id | SCH |
| Projects | `src/service/Watchpoint.Scheduling` |
| Milestone | M2 |
| Tasks | T2.08 |
| Design docs | [Core runtime §4](../../docs/modules/core-runtime.md#4-scheduler-and-calendars) |

## 1. Purpose and scope

- **Calendars**: named weekly schedules with exceptions and holiday sets, in a time zone.
  Used by rights (when a grant applies), alarm rules (active hours, priority by time), automations,
  notifications (on-call), expressions (`inSchedule`).
- **Holiday sets**: per country/site, editable, importable from ICS.
- **Time triggers** for other modules: one-shot, cron, calendar edges, intervals, sunrise/sunset —
  with defined behaviour across restarts and DST.

## 2. Dependencies

K (incl. NodaTime), STO, REG (site and location time zones and geo), Cronos (MIT) for cron
expressions. Used by ALM, RGT, AUT, NOT, EXP, RPT.

## 3. Model

Log event ids: 2350–2399 ([README §8](../README.md#8-observability-conventions)).

```csharp
public sealed record Calendar(CalendarId Id, string Key /* ^[a-z][a-z0-9-]{1,63}$, unique */, LocalizedName Name,
    string? TimeZone /* IANA; null = site time zone */, IReadOnlyDictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>> Weekly,
    IReadOnlyList<CalendarException> Exceptions, IReadOnlyList<HolidaySetUse> HolidaySets,
    DateOnly? ValidFrom, DateOnly? ValidUntil, long Version);

public sealed record TimeRange(LocalTime Start, LocalTime End);   // End exclusive; "24:00" allowed as End; Start < End
public sealed record CalendarException(DateOnly Date, ExceptionMode Mode, IReadOnlyList<TimeRange>? Ranges, string? Note);
public enum ExceptionMode { Closed /* inactive all day */, Open /* active all day */, Custom /* use Ranges */ }
public sealed record HolidaySetUse(HolidaySetId Set, ExceptionMode Mode /* usually Closed */, IReadOnlyList<TimeRange>? Ranges);

public sealed record HolidaySet(HolidaySetId Id, LocalizedName Name, string? CountryCode /* ISO 3166-1 alpha-2 */,
    IReadOnlyList<Holiday> Holidays, long Version);
public sealed record Holiday(DateOnly Date, LocalizedName Name, bool RecursYearly);
```

(`HolidaySetId` is added to the Kernel id list, prefix `hol`.)

Rules: ranges of a day must not overlap (validated, `scheduling.range.overlap`); overnight
periods are expressed as two ranges (22:00–24:00 on Monday, 00:00–06:00 on Tuesday). Precedence
for a given date: explicit `Exceptions` > holiday sets (in list order) > weekly.

**The time zone of the site (T1.26).** A calendar without one follows it: the host gives it before the calendars are loaded and at every change of the registry,
also one another node published. Every calendar concerned is announced (`Changed`), as if it had been edited: its edges are computed again, and rules and rights
that are limited to it follow, also when it opens or closes by that alone. Until T1.26 such calendars ran in UTC.

## 4. Evaluation contract

```csharp
public interface ICalendarService
{
    bool IsActive(string calendarKey, DateTimeOffset instant);                // false for unknown keys (logged once)
    Result<bool> IsActiveStrict(CalendarId id, DateTimeOffset instant);
    DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after, int maxDaysAhead = 400);
    IReadOnlyList<ActivePeriod> GetPeriods(string calendarKey, DateTimeOffset from, DateTimeOffset to);  // UI previews (≤ 62 days)
    Result<Calendar> Get(string key);
    event EventHandler<CalendarChangedEventArgs>? Changed;
}
public sealed record ActivePeriod(DateTimeOffset Start, DateTimeOffset End);
```

DST behaviour (local times converted with NodaTime, `Resolvers.LenientResolver`): a range starting
in a skipped hour starts at the first valid instant after the gap; a range ending in a repeated
hour ends at the **later** occurrence. All evaluations are pure functions of the calendar
document and the instant (cached per calendar version for the current day).

## 5. Time triggers

```csharp
public abstract record TriggerSpec
{
    public sealed record At(DateTimeOffset Utc) : TriggerSpec;                                         // one-shot
    public sealed record Cron(string Expression /* 5 fields */, string? TimeZone) : TriggerSpec;       // Cronos
    public sealed record CalendarEdge(string CalendarKey, EdgeKind Edge /* Start | End | Both */) : TriggerSpec;
    public sealed record Every(TimeSpan Interval /* ≥ PT1S */, DateTimeOffset Anchor /* it counts from there */) : TriggerSpec;
    public sealed record Sun(SunEvent Event /* Sunrise | Sunset */, TimeSpan Offset, LocationId? Location /* geo from REG; null = site */, GeoPoint? Point /* instead of a location */) : TriggerSpec;
}
public enum MissedPolicy { Skip, FireOnce, FireLast }

public interface ITimeTriggerService
{
    // Registration is in-memory; owners re-register at start-up. Key must be stable across restarts.
    IDisposable Register(string owner, string key, TriggerSpec spec, MissedPolicy missed,
                         Func<TriggerFired, CancellationToken, ValueTask> callback);
    DateTimeOffset? NextFire(string owner, string key);
}
public interface ITriggerOwner { string Owner { get; } Task RegisterTriggersAsync(CancellationToken ct); }   // asked by the node that fires
public sealed record TriggerFired(string Owner, string Key, DateTimeOffset ScheduledAt, DateTimeOffset FiredAt, bool CatchUp,
    int LeftOut /* FireLast: how many before it were missed too */, DateTimeOffset? LeftOutSince);
```

- A single timer loop (driven by `TimeProvider`) keeps a min-heap of next fire times. **A callback never runs on the timer's thread**: it goes through
  the side-effect queue, class `Background` (PIP §9), kind `trigger.<owner>`, unless the owner passes its own dispatcher (ALM/AUT post to partitions).
  It holds one of the two workers for at most 1 s; one that takes longer goes on by itself, so six that hang delay what is due next by about 3 s. Nothing
  else uses the class today. (#946)
  - **The callbacks of one trigger run one after the other**, in the order of their planned times, except those that failed; also when the trigger is registered again meanwhile. Between
    different triggers there is no order, and none waits for another.
  - A callback has **10 min**. Then its token is cancelled, it counts as failed, and the next one begins even if it does not listen to the token.
  - **A callback that fails** (2358) never keeps the later times of its trigger from running, and no time is lost by it. `Skip`: it is not tried again. `FireOnce`: it goes
    behind those that wait and is tried again a minute after it failed, until it succeeds. `FireLast`: when a later one waits or comes, that one takes it over (`LeftOut`, `LeftOutSince`);
    until then it is tried again each minute.
  - When the queue takes nothing more, the callback is asked for again every minute; a `Skip` trigger's until it is 2 min old.
  - 100 may wait for the one before them, of a `FireOnce` trigger 10,000, for none of these may be missed. What comes on top is left out with a warning (2361); `FireLast` makes one of it and the last that waits, and says so in
    `LeftOut`. A `Skip` that waited longer than 2 min is left out too (2361).
  - **When the node stops** (`TimeTriggers`, HST §5.3) nothing begins any more. A callback that runs has 5 s, then its token is cancelled. What did not end is not
    stored as handled, so the next node or the next start fires it.
- **Up to when a trigger is handled** is stored in `wp_scheduling.trigger_state` (§6), after its callback has
  completed (T2.08b). It never goes past a time that is still open (waits, runs, or failed): after a restart each of these is fired again by itself, with `CatchUp = false`, also when later ones
  succeeded; what comes after the last one that succeeded counts as missed. A recurring trigger registered for the first time gets the time of its registration, so what a node
  misses before the first occurrence counts too. At the start, or when a node takes over, occurrences between that time and now are
  missed, and the policy decides:
  - `FireOnce`: fires once for all of them (`CatchUp = true`), also a one-shot `At` that was never handled. If that call is still open at the next restart although later ones
    succeeded, the last of them is fired, not each.
  - `FireLast`: as `FireOnce`, with the **last** missed occurrence, how many were left out before it and since when. The same when the machine stood still over
    several occurrences. Up to 10,000 are counted one by one; of a longer time only the last day.
  - `Skip`: only an occurrence at most **2 min** old still fires (a restart or a takeover must not lose the one that falls into it);
    older ones are dropped. A callback that fails is logged and not tried again.
- **One node fires** (T2.08b): the one that holds the lease `scheduler` (CLU §5); on the others the registrations wait. The host starts it
  at the end of the phase `Runtime`. When a node takes the lease, and every minute while it holds it, it asks every
  `ITriggerOwner` to register its triggers again: another node may have taken the request that made one. A trigger made on another
  node less than a minute ahead can therefore fire up to a minute late.
  Nothing fires before the stored state of the trigger is read: only the store knows what another node fired. If it cannot be read (2357), it is tried again each minute.
- **Triggers of work with a lease of its own** (`LeasedTimeTriggers(services, lease, owner)`, T8.04): the same service once more, which fires under that lease on the node where the work is. Its owner has a name of its own; the
  stored state is in the same table. Scripts use it (lease `scripts`, SCR §8). `NextFire` of the site's service does not know these triggers.
- **At least once, with the same `ScheduledAt`.** A node that stops between the callback and the stored time leaves the
  occurrence to the next one, which fires it again. An owner must recognise it, so that its effect happens once. A callback gets a
  token that is cancelled when the node loses the lease.
- What happens to an occurrence missed while no node was running, per owner:

  | Owner | Policy | Missed | How a second call is recognised |
  |---|---|---|---|
  | `config` (scheduled publish, CFG §8) | `FireOnce` | Published late, at the start | Only a draft that is still `Scheduled` is published; who changes that first wins |
  | Automations (AUT §6, T8.01) | `FireLast` | The last one is asked for; the start's own maximum age decides whether it runs, and the list of runs shows it | Run id from the automation and `ScheduledAt` |
  | Scripts (SCR §8, T8.04) | `Skip` | Dropped when older than 2 min | Not by the product: the script gets the same `time`, and SCR §8 says so |
  | Scheduled reports (RPT, later) | `FireOnce` | One report, made late, for the last period | Report id from schedule and `ScheduledAt` |

- A wait longer than a day goes in steps: a system timer takes at most about 49 days.
- Sunrise/sunset: NOAA solar position algorithm (own implementation, ±1 min accuracy) using the
  location's geo point (REG), the site's, or the point of the trigger; polar day/night → no event that day (logged once). Today every sun trigger carries its point
  (AUT §6): the provider that reads the registry (`ILocationGeoProvider`) comes with the first owner of a trigger that names a location (T1.26).
- **The clock is set back: no planned time fires twice**, for every kind of trigger, on one node and after a takeover or a restart (#946), because an automation can
  open a door. The planned times that fired are kept with the trigger, as ranges (`trigger_state.fired`, §6), and what lies in one does not fire. So a daily trigger at 8:00 that fired
  does not fire again when the clock goes from 8:05 to 7:00; what lies between the ranges and did not fire still does. A clock that was far ahead for a while leaves
  a range there and keeps nothing before it from firing. 16 ranges are kept; beyond that the two oldest become one, but never over a time that is still to come. If the clock goes back by more than 1 min, the next times
  are worked out again (warning 2352). The one repetition that stays is that of *At least once* above: the node ends between the callback and the stored time.
  - *A small correction* (up to 1 min, as a time server makes them): nothing is worked out again, and no time repeats or gets lost.
  - *Back by an hour*: the times of that hour that fired do not fire again; what did not fire does.
  - *Ahead and back again*: what fired while the clock was ahead does not fire when its time comes; everything before it does.
  - *Another definition of the trigger, or a change of its calendar* (also a holiday set, or the time zone of the site): the ranges hold for the definition they were made by
    (`trigger_state.definition`: a readable text of the expression, the time zone, or the calendar with its version; never a hash of the run time, for it has to be the same on
    every node and after an update). The name or the actions of an automation are no part of it. For another one only the first and the last time of each range count as fired, as single times, so that no old range silences a new time.
    Only when the definition changes and the clock is set back too can a time from the middle of a range fire again, if the new plan has it as well.
  - *A row from before the column `fired`*: everything up to its `last_fired_at` counts as fired (the migration writes that), whatever the definition.
  - *During an update of a cluster* a node of the version before writes `last_fired_at` without ranges: what it fired is not fired again, except when the clock is set back over it.
  - **The change to winter time is not a clock that goes back**: the planned times are instants (UTC), so the local hour that comes twice has two different ones. What a cron
    expression makes of it is for Cronos: a fixed time (`30 2 * * *`) fires once, the first time; an interval (`*/10 * * * *`) goes on through both hours.
- **The clock is set ahead**: the times in between are missed, and the policy above decides. The node looks at the clock every minute, so it sees it within a minute.

## 6. Data (`wp_scheduling`)

| Table | Columns |
|---|---|
| `calendars` | id, key (unique), name jsonb, time_zone, weekly jsonb, exceptions jsonb, holiday_sets jsonb, valid_from, valid_until, row_version, timestamps |
| `holiday_sets` | id, name jsonb, country_code, holidays jsonb, row_version, timestamps |
| `trigger_state` | owner text, key text, last_fired_at timestamptz (up to when it is handled), fired jsonb (`[{"from","to"}]`, planned times that fired, §5), definition text (what they were planned by; empty in a row from before) — PK (owner, key) |

Calendars and holiday sets are written by publishing only (`scheduling.calendar`, `scheduling.holidaySet`, CFG §4; T3.02b2) and loaded in
the start-up phase `Configuration`, before the alarm rules and grants that use them. `weekly`, `exceptions`, `holiday_sets` and `holidays`
have the JSON of the same fields of the documents. `row_version` is the document's version (1 when created). A calendar key is unique; two
calendars may exchange keys in one publish. `Changed` is raised for every calendar written, renamed (old key too) or deleted, and for the
calendars that use a changed holiday set.

## 7. API

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/calendars`, `GET /api/v1/calendars/{id}` | authenticated | |
| `GET /api/v1/calendars/{id}/periods?from=&to=` | authenticated | Preview (≤ 62 days) |
| `POST/PATCH/DELETE /api/v1/calendars…` | `config.calendars.edit` (M3 via drafts) | Delete and rename refused with `409 scheduling.calendar.in_use` while the calendar is used (§7.1) |
| `GET/POST/PATCH/DELETE /api/v1/holiday-sets…` | `config.calendars.edit` | |
| `POST /api/v1/holiday-sets/import` | `config.calendars.edit` | ICS upload (≤ 1 MB): `VEVENT` with all-day `DTSTART;VALUE=DATE`, optional `RRULE:FREQ=YEARLY`; other content ignored, with one warning for each event that is left out |
| `GET /api/v1/holiday-sets/{id}/export` | authenticated | ICS |

Shipped presets (data files, imported on demand from the UI): public holidays for FR, MA, DZ, TN,
AE, SA, QA, US, GB, DE, ES, TR for the current and next year (Islamic holidays marked
"date to confirm" because they depend on moon sighting; administrators adjust).

### 7.1 Calendars in use (T3.02f)

Other modules store the **key** of a calendar: alarm rules (`activeCalendar`, `priorityByCalendar`, `inSchedule("…")` in any condition), grants
(`schedule`), users' own quiet hours (subscriptions, notification settings) and report schedules (trigger and ranges). Contracts, in `Watchpoint.Scheduling.Contracts`:

- `ICalendarReferenceProvider`: implemented and registered by **every module that stores a calendar key** (ARCH-13). `GetReferencesAsync` gives the
  uses in force, from memory, those of missing calendars included; `ReferencesIn(entry)` those of a draft document. A `CalendarReference` is
  `(Calendar, Kind, Id, Name, Permission)`; `Kind` is the configuration object type when there is one (`alarms.rule`, `rights.grants` with the user's id
  and name, `notifications.subscription`, `notifications.userSettings`, `reports.schedule`); `Permission` shows such an object (CFG §5). What a deleted account left behind
  does not count: nobody could change it.
- `ICalendarUsage`: `Exists(key, draft)` (the calendar exists once the draft is published) and `Begin(keys, draft)`, which a module calls before it
  saves an object that uses calendars and holds until the object is in force or given up (a publish: from the prepare to the complete or abort).
- `ICalendarFaults`: the uses of calendars that do not exist (§8).

**Users' own settings** (`PersonalTo`): only the user can change their quiet hours, so they do not keep a calendar. Deleting or renaming it is a warning with the
number of these users (`scheduling.calendar.quiet_hours`); their quiet hours then count as none, and they are told in their settings (NOT §4.2).

A calendar that anything else uses is neither deleted nor renamed. The check sees the draft: a draft may delete the calendar together with its last user, or
make that user take another calendar; one that adds a user is refused; a calendar and its first user may be created in one draft (so a rollback
brings both back). **Race:** a deletion announces its keys, then looks at what is being saved and at the uses in force; a change announces its
keys and is refused when one is going (`scheduling.calendar.not_found`, which the modules answer as their own "calendar unknown"). Whichever comes
second is refused; nobody waits for a lock of another module. Two publishes can overlap for a moment (one is given up or completed after its
transaction while the next one prepares), so a key stays announced until the last holder lets go, and the calendars in force have one writer at a time. The guard is per node, like the write gates of the modules (CFG §7.1): with
several nodes writing at the same moment an object may still end up with a calendar that is gone; it is then reported as faulty (§8).

## 8. Errors, observability

Errors: `scheduling.calendar.not_found`, `scheduling.calendar.key_taken`, `scheduling.holiday_set.not_found`,
`scheduling.range.overlap`, `scheduling.range.invalid` (start ≥ end), `scheduling.calendar.in_use` (conflict; args `calendar`, `count`; as a
problem of a draft also `references`, CFG §5), `scheduling.calendar.quiet_hours` (warning; args `calendar`, `count`),
`scheduling.ics.invalid`, `scheduling.cron.invalid`, `scheduling.timezone.invalid`.

Logs 2350–2399: trigger registered (debug), catch-up fired (info), clock jump detected (warning), last fire time not read or stored
(2357, warning), a callback failed (2358, error), this node fires the triggers (2359, info), an owner's triggers not registered (2360, warning),
an occurrence left out because the trigger could not keep up (2361, warning), polar day/night (info), an object uses a calendar that does not exist (2356, warning, once per object until it is repaired). Such an object is
never silently out of force: the health item `configuration.calendars` (HLT §5) is an error that names the calendars and counts the rules and
users, and editing the object is refused until it names another calendar. Metrics: `watchpoint.scheduling.triggers` (gauge), `…fired` (counter by
owner), `…lateness` (histogram ms between scheduled and fired).

## 9. Tests

| Id | Test |
|---|---|
| SCH-U-001 | Weekly ranges active/inactive at boundaries (start inclusive, end exclusive, 24:00) |
| SCH-U-002 | Overlapping ranges rejected |
| SCH-U-003 | Overnight via two ranges |
| SCH-U-004 | Exception Closed / Open / Custom precedence over weekly |
| SCH-U-005 | Holiday set precedence order and recurring yearly holidays |
| SCH-U-006 | Validity window |
| SCH-U-007 | Calendar time zone vs site time zone |
| SCH-U-008 | DST spring gap: range starting in the gap starts after it |
| SCH-U-009 | DST autumn overlap: range ending in the repeated hour ends at the later occurrence |
| SCH-U-010 | NextTransition across days, holidays and DST |
| SCH-U-011 | GetPeriods preview limited to 62 days |
| SCH-U-012 | Unknown key → IsActive false, logged once |
| SCH-U-013 | ICS import: all-day events, yearly RRULE, warnings for unsupported content |
| SCH-U-014 | ICS export round-trip |
| SCH-U-015 | Key pattern and uniqueness |
| SCH-U-016 | At trigger fires once |
| SCH-U-017 | Cron trigger with time zone, incl. DST days (Cronos semantics) |
| SCH-U-018 | Invalid cron rejected |
| SCH-U-019 | Calendar edge triggers at starts/ends |
| SCH-U-020 | Calendar change recomputes edge triggers |
| SCH-U-021 | Every interval with anchor |
| SCH-U-022 | Sunrise/sunset for Paris, Casablanca, Dubai within ±2 min of reference values |
| SCH-U-023 | Polar day → no event, logged |
| SCH-U-024 | Missed FireOnce fires once with CatchUp after restart |
| SCH-U-025 | Missed Skip does not fire |
| SCH-U-026 | Last fired persisted only after callback completion |
| SCH-U-027 | Wall clock jump backwards recomputes without double firing |
| SCH-U-028 | Callbacks run on side-effect queue unless dispatcher provided |
| SCH-U-029 | Calendar in use cannot be deleted (reference provider; with CFG-U-081) |
| SCH-U-030 | Presets import produce valid holiday sets |
| SCH-U-031 | The database trigger-state store overwrites the last fire time of an existing row (contexts do not track by default, T0.21) |
| SCH-U-032 | A deletion and a new use of a calendar never both succeed, whichever is first; an abort gives the calendar back; both at once, many times (T3.02f); two overlapping deletions keep it closed until the last lets go (T3.02h) |
| SCH-U-034 | Users' own settings: a warning with the number of users, the calendar can go, no fault afterwards (T3.02f) |
| SCH-U-033 | Objects whose calendar does not exist are found, and logged once (T3.02f) |
| SCH-U-035 | Writers of the calendars at once never leave a calendar that is found by its key but not by its id (T3.02h) |

## 10. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.08 | All | SCH-U-001…SCH-U-030 |
| T0.21 | §5, §6 (`trigger_state`) | SCH-U-031 |
| T2.16b | Host composition (`SchedulingModule`, HST §5.2): `AddScheduling` with calendars and trigger state in memory, so ALM's `ICalendarProbe` and RGT's `IRightsCalendars` resolve over `ICalendarService`; the `wp_scheduling` tables (§6) and endpoints (§7) are not composed yet | X-ALM-SCH-C-001 |
| T3.02b2 | §6 composed: `AddSchedulingStorage` (migration, load at start), configuration documents and applier (CFG §4). The trigger state stays in memory in the host; the endpoints (§7) are still to come | CFG-U-080…CFG-U-083, CFG-I-010 |
| T3.02f | §7.1, §8 (calendars in use, missing calendars) | SCH-U-032…SCH-U-034, CFG-U-081, CFG-U-100, CFG-U-101, CFG-I-016 |
| T3.02h | §7.1 (overlapping publishes) | SCH-U-032, SCH-U-035 |
