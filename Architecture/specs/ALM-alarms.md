# ALM — Alarms

| | |
|---|---|
| Spec id | ALM |
| Projects | `src/service/Watchpoint.Alarms` |
| Milestone | M2 |
| Tasks | T2.09 (§4–§6), T2.10 (§7–§9), T2.11 (§10–§13), T2.12 (§14–§15) |
| Design docs | [Events and alarms](../../docs/modules/events-and-alarms.md) |

## 1. Purpose and scope

Alarm **rules** (separate from devices), the **evaluation engine** on the pipeline, the alarm
**lifecycle** with operator actions, start/end **delays**, **composite** rules, **escalation**,
**procedures**, **audience**, **default rules** from device types, and alarm **actions**.

Not in scope: notifications delivery (NOT, M5 — ALM calls a hook), alarm history storage (HIS),
UI (UIO), incidents grouping UI (later; the model field exists), handover between sites (FED).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, MOD, REG, STA, PIP (subscriber Order 300, dispatcher, side effects), EXP, SCH, CMD (actions), EVT (system events), STO (snapshots), RGT (M3: visibility, permissions) | API/UIO, NOT, AUT (alarm triggers), HIS, RPT, FED, MOB |

## 3. Project layout

```
Watchpoint.Alarms/
├── Contracts/
│   ├── AlarmRule.cs, RuleScope.cs, RuleTrigger.cs, LifecyclePolicy.cs, EscalationStep.cs, AlarmActionSpec.cs, RuleOverride.cs
│   ├── Alarm.cs, AlarmState.cs, AlarmOwner.cs, AlarmRecords.cs
│   ├── Procedure.cs, ProcedureStep.cs
│   ├── IAlarmRuleStore.cs, IAlarmService.cs, IAlarmQuery.cs, IAlarmNotificationHook.cs
│   ├── PriorityBands.cs
│   └── AlarmErrors.cs
├── Internal/
│   ├── Rules/RuleCompiler.cs, RuleIndex.cs, ScopeResolver.cs, TemplateInstaller.cs, OverrideResolver.cs
│   ├── Engine/AlarmSubscriber.cs (IPartitionSubscriber, Order 300), EvaluationState.cs, CompositeWindows.cs, DelayTimers.cs
│   ├── Lifecycle/AlarmStateMachine.cs, AlarmStore.cs (per partition), OperatorActions.cs
│   ├── Escalation/EscalationScheduler.cs
│   ├── Actions/AlarmActionRunner.cs
│   ├── Live/AlarmsTopic.cs
│   └── Storage/AlarmsDbContext.cs (rules, overrides, procedures, settings)
├── AlarmsModule.cs
└── AlarmsLog.cs                      event ids 2550–2699 (2550 shared with EXP errors)
```

## 4. Rules (T2.09)

### 4.1 Document

```csharp
public sealed record AlarmRule
{
    public required AlarmRuleId Id { get; init; }
    public required string Key { get; init; }                 // ^[a-z][a-zA-Z0-9.-]{1,99}$ unique; templates: "std.ac.door.forced", "std.ac.door.heldOpen"
    public required LocalizedName Name { get; init; }
    public string? DescriptionKeyOrText { get; init; }
    public bool Enabled { get; init; } = true;
    public string? TemplateKey { get; init; }                 // set when created from a type template
    public required RuleScope Scope { get; init; }
    public required RuleTrigger Trigger { get; init; }
    public string? Condition { get; init; }                   // extra CEL condition (bool)
    public string? ActiveCalendar { get; init; }              // rule active only when calendar active
    public bool ActiveCalendarInverted { get; init; }
    public required int Priority { get; init; }               // 1 (highest) … 1000
    public IReadOnlyList<CalendarPriority> PriorityByCalendar { get; init; } = [];   // first active calendar wins
    public TimeSpan StartDelay { get; init; }                 // 0 … PT24H
    public TimeSpan EndDelay { get; init; }
    public required LifecyclePolicy Lifecycle { get; init; }
    public ProcedureId? Procedure { get; init; }
    public IReadOnlyList<AlarmActionSpec> Actions { get; init; } = [];
    public IReadOnlyList<EscalationStep> Escalation { get; init; } = [];
    public AlarmAudience Audience { get; init; } = AlarmAudience.Everyone;
    public AlarmDisplay Display { get; init; } = new();
    public bool EvaluateInMaintenance { get; init; }           // default: skipped on devices in maintenance (§10)
    public long Version { get; init; }
}

public sealed record RuleScope(
    IReadOnlyList<DeviceId>? Devices, IReadOnlyList<TypeId>? Types /* IsA */, IReadOnlyList<Category>? Categories,
    IReadOnlyList<LocationId>? LocationsSubtree, IReadOnlyList<ServerId>? Servers,
    IReadOnlyList<TagId>? TagsAll, IReadOnlyList<TagId>? TagsAny, IReadOnlyList<TagId>? TagsExclude,
    bool System /* rule on system events (no devices) */);
// Non-null lists are ANDed; within a list ORed. Empty scope (all null, System=false) = invalid.

public abstract record RuleTrigger
{
    public sealed record OnEvent(IReadOnlyList<string> Kinds /* "doorPosition.forced", "accessEvents.denied", "health.wentOffline", "sysevent:identity.accountLocked" */,
        string? PayloadCondition /* CEL with `event` */, EndMode End) : RuleTrigger;
    public sealed record OnState(string Condition /* CEL bool with `device`; alarm while true */) : RuleTrigger;
    public sealed record OnHealth(IReadOnlyList<Connectivity> Connectivity, IReadOnlyList<string> AnyFaults) : RuleTrigger;  // alarm while matching
    public sealed record OnCount(IReadOnlyList<string> Kinds, string? PayloadCondition, int Count /* 2–1000 */, TimeSpan Within, bool PerDevice, EndMode End) : RuleTrigger;
    public sealed record OnSequence(IReadOnlyList<SequenceStep> Steps /* 2–5 */, TimeSpan Within, bool SameDevice, EndMode End) : RuleTrigger;
}
public sealed record SequenceStep(IReadOnlyList<string> Kinds, string? PayloadCondition, bool Absent /* "and no X" step */);

public abstract record EndMode
{
    public sealed record Immediate : EndMode;                                       // resolved right after raising (event alarms)
    public sealed record OnEvent(IReadOnlyList<string> Kinds) : EndMode;            // e.g. forced → closedAgain
    public sealed record OnCondition(string Condition) : EndMode;                   // CEL on device: resolved when true
    public sealed record Manual : EndMode;                                          // only operator close
}

public sealed record LifecyclePolicy(bool AcknowledgeRequired = true, bool ReportRequired = false,
    bool AutoCloseWhenResolvedAndAcknowledged = true, bool AllowCloseWhileActive = false,
    RepeatBehaviour Repeat = RepeatBehaviour.Counter, TimeSpan? MaxShelve = null);
public enum RepeatBehaviour { Counter, NewAlarm }

public sealed record EscalationStep(TimeSpan After, EscalationWhen When, int? RaisePriorityTo,
    IReadOnlyList<UserGroupId> NotifyGroups, bool LouderSound, int? RepeatCountThreshold);
public enum EscalationWhen { NotAcknowledged, NotResolved, NotClosed, RepeatedCount }

public sealed record AlarmActionSpec(AlarmActionOn On, AlarmActionKind Kind, JsonElement Parameters);
public enum AlarmActionOn { Raised, Acknowledged, Resolved, Closed, Escalated }
public enum AlarmActionKind { Command, Automation, Notify, Snapshot, Popup, Bookmark, Script }

public sealed record AlarmAudience(IReadOnlyList<UserGroupId> UserGroups, IReadOnlyList<WorkstationId> Workstations)
{ public static readonly AlarmAudience Everyone = new([], []); }
public sealed record AlarmDisplay(string? Sound = null, bool? Popup = null, string? Color = null,
    string? TitleKey = null, IReadOnlyList<string>? TitleArgs = null);   // title: §7.1

public sealed record RuleOverride(Guid Id, AlarmRuleId Rule, RuleScope AppliesTo /* devices/locations/tags */,
    bool? Enabled, int? Priority, TimeSpan? StartDelay, TimeSpan? EndDelay, ProcedureId? Procedure, long Version);
```

### 4.2 Validation (compile)

`RuleCompiler` compiles every CEL expression with the right environment (EXP §4.5) for the set
of device types the scope can match (types listed, or all types present in REG within the scope);
plain-language diagnostics are returned with paths (`/trigger/condition`). Other checks: priority
range, delays range, event kinds exist (MOD event paths or registered system kinds), calendars
exist, also those of `inSchedule` in a condition (`alarms.rule.calendar_unknown`, arg `calendar`; T3.02f), procedure exists, actions parameters valid (per kind schema), escalation steps ordered by
`After`, `Count` 2–1000, sequence steps 2–5 with at most one `Absent` step not first.

**Calendars (T3.02f).** The rules report every calendar they name (SCH §7.1), and a calendar is not deleted while a rule that names it is saved; the rule
is refused when the calendar is being deleted (conflict). A **stored** rule whose `activeCalendar` or `priorityByCalendar` does not exist does not
run (2640); one that names it only in a condition still runs, with `inSchedule` false. Both are reported as faulty (SCH §8, HLT
`configuration.calendars`), and the rules are compiled again as soon as the calendar exists.

**Read again (T9.02m).** A node reads the rules again when another node changed any of the tables of `Alarms` (STO §7.4). What runs for a rule (delays,
counts, sequences, open alarms) belongs to the rule and its device and stays. A changed rule may be read a moment before the calendar or the procedure
it names: a rule that ran then goes on as it was before, is reported like the others above, and changes as soon as both are there (2648). A rule that is
now disabled does not go on.

**Scopes limited to places (T1.25i).** When a scope names devices, locations, servers or tags, its types are those of the
devices it matches (none yet: the catalogue's, narrowed by `types` and `categories`). The rules are compiled again when a
device change gives such a scope other types. A new or changed rule must compile for all of them. A **stored** rule never
stops because a device is added: it runs for the types that compile and is reported (2646,
`alarms.rule.types_left_out` with `types`); with no type left it does not run. `GET /api/v1/alarm-rules/problems`
(`config.alarms.view`) lists the stored rules with a problem, and the configuration UI shows it on the rule.

**Attributes that do not fit (T2.08d).** An expression of a **stored** rule that compiles only with its attributes unchecked (EXP §4.5) goes on exactly as before and is
reported (2656, `alarms.rule.attributes_unchecked` with the path of the expression): one from before attributes had their type, or one whose attribute got another type or went
with a later version of the device type. The rule can still be switched off, renamed or changed otherwise: saving, a draft, a publish and an import name the expression as a
warning (`validate` gives it with `valid: true`), as long as its text stays the same; a rollback brings back any earlier text that way. A changed or new expression is refused, and
so is a change of the scope that makes a right one wrong.

### 4.3 Rule index

Built per rule-set version (atomic swap):

| Index | Key → rules |
|---|---|
| Event | event kind → rules with `OnEvent`/`OnCount`/`OnSequence`/`EndMode.OnEvent` using it |
| Property | property path → rules whose condition/end condition references it (`ReferencedProperties`) |
| Health | → `OnHealth` rules and any rule referencing `health.*` |
| Overall | rules referencing `device.overall` (computed from every property and health): candidates for any property change and any health change of the device |
| Registry | rules that read what the registry knows of the device (`device.tags`, `location`, `type`, `isA`, `name`, `attributes`, `maintenance`, `enabled`): candidates for any property or health change of the device, and looked at again on the tick after a change of the registry (T2.08c) |
| Time | rules whose expressions use `now`/calendars, `device.changedAgo` or `device.quality` (a value gets stale without a record), or have `ActiveCalendar` (re-evaluated on ticks/calendar edges) |
| Scope membership | rule → `HashSet<DeviceId>` resolved from REG (recomputed on registry or rule changes; for large scopes stored as predicate over enrichment to avoid huge sets: types/categories/locations/tags checks are O(1) per device using enrichment) |

Overrides resolved per (rule, device): most specific wins — device > tag > location (deepest) —
and the effective rule (enabled, priority, delays, procedure) is computed lazily and cached per
device until rules/overrides/registry change.

### 4.4 Default rules from type templates

- Rule **templates** are documents shipped with the standard library (`types/rules/*.json`) and
  packages (`rules/`), format = `AlarmRule` without ids, with `scope.types` set to the template's
  types (or `scope.categories` = every category for templates of every device type). A template
  names only what differs from a new rule: absent members keep the `AlarmRule` defaults. The
  standard templates are embedded in the alarms module (`StandardRuleTemplates`); the library
  validator (SCM §7) resolves `defaultAlarmRules` against the `rules/` folders of the library and
  its dependencies (unresolved ids stay warnings).
- **Packages have the same format** (`AlarmRuleTemplates`, #77). The `rules/*.json` of the active packages are templates like the standard ones, of each package
  those of its highest active version. A document the alarms cannot read, with a member a rule does not have, without `scope.types`, for the system, or with a key
  of the standard library or of another package, **refuses the package** with the file and the reason (IRT §4.3, step 6). Its expressions and event kinds need the
  types of the site: they are checked when its rule is made, and a rule that fails there is not made and logged (`TemplateInvalid`). For the packages of the
  product ALM-I-040 checks both.
- `TemplateInstaller` runs at start and whenever MOD registers types: for every template
  referenced by a type's `defaultAlarmRules` whose type has at least one device in REG (or always
  for system templates), ensure **one site rule** exists with `TemplateKey` = template key, switched on unless the
  template has `"enabled": false`. Existing rules are never modified by templates (users may have edited them); template
  updates are shown as "template changed" in the configuration UI (UIF). **An update on a running site**: a rule that is new to it is made once, at the
  start after the update or when the package is installed, switched on or off as its template says; what an administrator changed, switched off or deleted stays as
  it is.
- **The rules come first** (#77): what the first device of a type reports is let through only after the rules of its type are made (`IDefaultAlarmRules`, IRT §7.4), so
  they see its first event, health and value, and counts and sequences begin with it. In a cluster 3 s more pass, in which every node reads the rule (STO §7.4); no node is
  asked, so one that is away holds up nobody. Each node does this once per type.
- **The first look** (#77) is for what is left: an update brings new rules for devices that are there already, or the rules were not made within the limit. A rule is evaluated when a record of a device comes. So a rule that
  the installer made, that is on and that nobody saved since, looks once at the devices as they are, on the ticks after it is there: triggers `OnHealth` and
  `OnState`, each partition at its own devices, at most half of `Alarms:TickBudget` per tick, not during a recovery. What holds is raised as a record would have
  raised it, as of the time since when it is so (the connectivity: since it changed; anything else: since the device last changed), and the start delay counts
  from there. So do escalation steps: of a device that is down for long, several can be due at once. Devices that are disabled, in maintenance or whose server is unavailable are passed over, as for a record. That a partition has looked is in its
  evaluation snapshot (`looked`); a node that stops before looks again, which raises nothing twice, since what is active is in the snapshot or the log. Rules
  that people make, change or switch on do not look. A site that is updated to the version with this look does it once for the installed rules it has: an alarm
  that was missing until then comes.
- **Template states** (alarm setting `templates`: key → `{ hash, dismissed }`): the SHA-256 of the
  template a site rule was installed from; `GET /api/v1/alarm-rule-templates` flags `changed`
  when the current template's hash differs (a user's edit of the rule is not a template change).
  Deleting a rule that has a `TemplateKey` **dismisses** the template: it is never installed
  again, system templates included. The rule and the state of its template are one write, and a template is installed only if the site
  has no rule of it and did not dismiss it at that moment, so that two nodes do not install it twice (T9.02m).
- The installer also runs in the background on every registry, type-catalogue or package change
  (`TemplateInstallTrigger`; requests during a run make one more run), so the first device of a
  type installs its templates without a restart.

Standard templates v1:

| Key | Trigger | Priority | Notes |
|---|---|---|---|
| `std.ac.door.forced` | OnEvent `doorPosition.forced`, end OnEvent `doorPosition.closedAgain` | 200 (High) | |
| `std.ac.door.heldOpen` | OnState `device.doorPosition.position == "heldOpen"` | 400 (Medium) | |
| `std.ac.access.denied.repeated` | OnCount `accessEvents.denied` ×5 within PT1M per device, end Immediate | 400 | |
| `std.intrusion.zone.alarm` | OnEvent `zoneInput.activated` with condition `"full" in linkedState("memberOf", "armable.armState") \|\| "partial" in linkedState("memberOf", "armable.armState")` (zone's area armed, §6), end OnEvent `zoneInput.restored` | 50 (Critical) | |
| `std.intrusion.tamper` | OnState `device.tamper.tampered` | 200 | |
| `std.health.offline` | OnHealth connectivity [offline], StartDelay PT2M | 400 | all device types (scope: every category) |
| `std.health.fault` | OnHealth any fault (`anyFaults: ["*"]`) | 600 (Low) | all device types |
| `std.analog.threshold` | OnState `device.overall == "alarm"` for `generic.analog-input` | 300 | |
| `std.system.accountLocked` | OnEvent `sysevent:identity.accountLocked`, Immediate | 600 | System scope |
| `std.system.breakGlass` | OnEvent `sysevent:identity.breakGlassUsed` | 10 | System scope |
| `std.system.connectionFaulted` | OnEvent `sysevent:integrations.connectionFaulted`, end OnEvent `sysevent:integrations.connectionStateChanged` (any change: `EndMode.OnEvent` has no payload condition) | 300 | System scope |
| `std.command.unverified` | OnEvent `command.unverified` (command records `command.*` of a device reach the rules as events of that kind, no payload) | 500 | all device types |

Standard types → templates (`defaultAlarmRules`): `ac.door` forced, heldOpen,
access.denied.repeated, command.unverified; `ac.reader` access.denied.repeated;
`generic.analog-input` analog.threshold; `generic.binary-output`, `intrusion.area`
command.unverified; `intrusion.zone` intrusion.zone.alarm, intrusion.tamper; every device type
also health.offline and health.fault.

### 4.5 Priority bands

Site setting (`wp_alarms.settings`): bands with thresholds — default Critical 1–99, High 100–299,
Medium 300–599, Low 600–899, Info 900–1000. Used for colours, sounds, filters, permissions
(`alarms.view` grants can be limited to a priority range).

## 5. Evaluation engine (T2.09)

`AlarmSubscriber.OnRecords` for each record:

1. Determine candidates from the index (event kind, properties changed, health).
2. For each candidate rule: skip if disabled (effective, with overrides), device not in scope,
   or `ActiveCalendar` inactive.
3. Evaluate per trigger type:
   - **OnEvent**: payload condition + rule condition (with `event` and `device`) → if true, a
     *raise request* for (rule, source).
   - **OnState / OnHealth**: compute condition for the device → feeds the **evaluation state**
     machine of (rule, device): `Normal → PendingStart (StartDelay) → Active → PendingEnd
     (EndDelay) → Normal`. Transition to Active → raise request; to Normal → resolve request.
   - **OnCount**: append timestamp to the window (per device or per rule); count ≥ N within
     `Within` → raise request, window cleared.
   - **OnSequence**: advance the sequence matcher (per device if `SameDevice`); completion within
     `Within` → raise request; `Absent` steps check that no matching event occurred between
     neighbours (evaluated when the next step arrives or when the window expires).
   - **End modes** for event-type triggers: `OnEvent` end kinds → resolve request for active
     alarms of (rule, source); `OnCondition` → evaluated on property records of the source;
     `Immediate` → resolve right after raise; `Manual` → none.
4. Raise and resolve requests go to the lifecycle (§7), producing follow-up records via
   `PartitionContext.Emit`.

`OnTick`: start/end delays expiry, time-dependent conditions re-evaluation (for (rule, device)
pairs currently PendingStart/Active/PendingEnd and for rules flagged Time — bounded work per tick:
at most `Alarms:TickBudget` evaluations, default 5,000, continuing next tick), composite window
expiry (`Absent` steps), escalation timers (§11), shelving expiry.

System-scope rules (no device) are evaluated by a small dedicated worker (§9 for its restart) consuming `WP_SYS`
`sysevent` records; their alarms live in partition `Partitioning.Of(rule.Id)` (records posted
through `IPartitionDispatcher`).

Replayed records (M4, IHO §10): event records flagged `replayed` (buffered by a remote host and
older than `Hosts:ReplayAlarmCutoff`) do not produce raise requests for `OnEvent`, `OnCount` and
`OnSequence` triggers; state-based triggers still evaluate the resulting current state. Test
ALM-U-126 (added by T4.02).

Determinism: evaluation only uses the record, current state (STA) and time from the context; the
same log replay yields the same alarms (recovery replays without re-running actions — §15).

## 6. Expressions environment notes

- `device` resolves from STA state of the source device.
- Rules with `OnEvent` have `event` too.
- `refs` are not available in rules (cross-device conditions are composite rules or automations).
- **Linked device state**: ALM adds one function to its expression environment (EXP supports
  environment-specific functions through `ExpressionEnvironment.Functions`):
  `linkedState("<linkKind>", "<cap>.<prop>")` returns the list of current values of that property
  on the devices linked to the source device by that link kind (REG links, both directions for
  `memberOf`). Example: a zone alarm only when its area is armed:
  `"full" in linkedState("memberOf", "armable.armState")`.

## 7. Alarm lifecycle (T2.10)

### 7.1 Model

```csharp
public enum AlarmState { Active, Acknowledged, ActiveResolved, Resolved, Shelved, Closed }

public sealed record Alarm
{
    public required AlarmId Id { get; init; }
    public required AlarmRuleId RuleId { get; init; }
    public required long RuleVersion { get; init; }
    public required string RuleKey { get; init; }
    public required AlarmSource Source { get; init; }        // device/server snapshot or system
    public required int Partition { get; init; }
    public required AlarmState State { get; init; }
    public AlarmState? StateBeforeShelve { get; init; }
    public required int Priority { get; init; }
    public required int InitialPriority { get; init; }
    public required Message Title { get; init; }
    public required DateTimeOffset RaisedAt { get; init; }
    public required DateTimeOffset LastOccurrenceAt { get; init; }
    public int Count { get; init; } = 1;
    public bool ConditionActive { get; init; }               // source still abnormal
    public DateTimeOffset? AcknowledgedAt { get; init; }  public UserId? AcknowledgedBy { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }        public UserId? ClosedBy { get; init; }
    public string? Report { get; init; }
    public AlarmOwner? Owner { get; init; }                  // User or UserGroup
    public DateTimeOffset? ShelvedUntil { get; init; }    public UserId? ShelvedBy { get; init; }  public string? ShelveReason { get; init; }
    public int EscalationLevel { get; init; }
    public ProcedureId? Procedure { get; init; }  public long? ProcedureVersion { get; init; }
    public IReadOnlyDictionary<string, ProcedureAnswer> ProcedureAnswers { get; init; } = Empty;
    public IncidentId? Incident { get; init; }
    public Guid TriggerRecordId { get; init; }               // envelope id of the record that raised it
    public IReadOnlyList<DeviceId> LinkedCameras { get; init; } = [];
    public AlarmAudience Audience { get; init; } = AlarmAudience.Everyone;
}
```

`Title`: `alarms.title` default = rule name; templates may provide a title key with arguments
(event title): `AlarmDisplay.TitleKey` (a translation key) and `AlarmDisplay.TitleArgs` (≤10 camelCase names of
members of the triggering event payload, copied as text, scalars only; `name` is always the rule name). A field that is personal (MOD §4.6) is left out, whoever reads: the title goes
into the timeline, e-mails, SMS, webhooks and reports. The event itself shows it to those with the right.
Invalid → `alarms.rule.title_invalid`. The arguments are kept in the `alarm.raised` detail (`titleArg.<name>`)
so replay rebuilds the title (T2.11).

### 7.2 Transitions

| From | Trigger | To | Record |
|---|---|---|---|
| — | raise request, no open alarm for (rule, source) | Active | `alarm.raised` |
| Active / Acknowledged / ActiveResolved / Resolved | raise request with `Repeat = Counter` | same state, but Resolved → Acknowledged and ActiveResolved → Active (condition back) | `alarm.occurred` (count+1, last occurrence) |
| any open | raise request with `Repeat = NewAlarm` | new alarm Active | `alarm.raised` |
| Active | acknowledge (operator) | Acknowledged | `alarm.acknowledged` |
| ActiveResolved | acknowledge | Resolved (then auto-close if policy) | `alarm.acknowledged` |
| Active | resolve request | ActiveResolved | `alarm.resolved` |
| Acknowledged | resolve request | Resolved | `alarm.resolved` |
| Resolved | auto-close (policy, report not required) | Closed | `alarm.closed` (by system) |
| Resolved | close (operator, report if required) | Closed | `alarm.closed` |
| Acknowledged | close while condition active | Closed only if `AllowCloseWhileActive` | `alarm.closed` |
| Active/Acknowledged/ActiveResolved/Resolved | shelve (duration ≤ MaxShelve and permission max) | Shelved | `alarm.shelved` |
| Shelved | expiry or unshelve | if condition active → previous state (or Active if it was ActiveResolved…); else Closed when ack not required, else Resolved | `alarm.unshelved` (+ `alarm.closed`) |
| any open | comment, transfer, take ownership, procedure answer, priority change (escalation) | same | `alarm.commented`, `alarm.transferred`, `alarm.procedureAnswered`, `alarm.priorityChanged`, `alarm.escalated` |

Rules:

- **At most one open alarm per (rule, source)** in `Counter` mode.
- `AcknowledgeRequired = false`: raise produces Active; resolve then closes automatically (no
  operator action), useful for informational alarms.
- Operator actions are executed **on the alarm's partition** (`IPartitionDispatcher`): the
  current state is checked there, so two concurrent acknowledgements produce one success and one
  `alarms.already_acknowledged` (args `by`, `at`).
- Every transition record carries actor (user/session/client kind or system), time, and the new
  state; HIS stores them as the alarm timeline.
  Every `alarm.*` record carries the whole alarm after the transition and `raisedAt` (body type
  `AlarmTransitionBody`, HIS §5): HIS folds the records into one row per alarm.

### 7.3 Operator service

```csharp
public interface IAlarmService
{
    Task<Result> AcknowledgeAsync(AlarmId id, AlarmActor actor, CancellationToken ct);
    Task<Result<BatchResult>> AcknowledgeManyAsync(IReadOnlyList<AlarmId> ids, AlarmActor actor, CancellationToken ct); // ≤ 500
    Task<Result> CommentAsync(AlarmId id, AlarmActor actor, string text /* 1–2,000 */, IReadOnlyList<FileId>? attachments, CancellationToken ct);
    Task<Result> TransferAsync(AlarmId id, AlarmActor actor, AlarmOwner to, string? message, CancellationToken ct);
    Task<Result> TakeOwnershipAsync(AlarmId id, AlarmActor actor, CancellationToken ct);
    Task<Result> ShelveAsync(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, CancellationToken ct);
    Task<Result> UnshelveAsync(AlarmId id, AlarmActor actor, CancellationToken ct);
    Task<Result> CloseAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct);
    Task<Result> AnswerProcedureStepAsync(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, CancellationToken ct);
}
public sealed record AlarmActor(UserId? User, SessionId? Session /* none: an automation */, ClientKind ClientKind, string? WorkstationId, string? WorkstationName /* not verified, IDN §12 */)
{
    public Guid? Request { get; init; }   // the id of a request that may be repeated (API §5.5)
}
```

Each action checks the rights on the node of the person, then runs as the operation `alarms.action` at the owner of the alarm's partition (PIP §8.3,
`AlarmActionHandler`), which checks the rights once more, then the state. The answer comes when the record is in the log and this node shows it, at most 2 s after it was done. A
batch is one operation per partition: when one owner does not answer, its alarms have the error and the others are done. The same request again
(same `Idempotency-Key` and content) has the alarms it already acknowledged as done; those another request acknowledged are `alarms.already_acknowledged`.

**Rights** (T3.18b). Each action needs its own, on the device of the alarm (an alarm without a device: on the system) and for its priority
(constraint priority range). The endpoint asks whether the person holds it anywhere, the service whether they hold it for this alarm.

| Action | Right | |
|---|---|---|
| Acknowledge, one or many | `alarms.acknowledge` | |
| Answer a step of the procedure | `alarms.acknowledge` | A command of a step also needs the right of the command (CMD) |
| Comment | `alarms.comment` | |
| Transfer | `alarms.transfer` | The new owner must be able to see the alarm |
| Take | `alarms.transfer` | |
| Shelve | `alarms.shelve` | At most as long as the grant (max duration) and the rule allow: `alarms.shelve.too_long` |
| Unshelve | `alarms.shelve` | |
| Close | `alarms.close` | Without the report its rule asks for: `alarms.closeWithoutReport` too |
| Raise the priority (an automation, AUT) | `alarms.acknowledge` | For the old and for the new priority |
| Lower the priority (an automation, AUT) | `alarms.close` | For the old and for the new priority: a less urgent alarm can leave the sight of those who should act |

- **An alarm the actor may not see (§13) is `alarms.not_found`**, as one that does not exist. One they see and may not act on is
  `alarms.forbidden` (arg `permission`). In a batch each alarm is decided by itself and the others are done.
- **Transfer** only to a user who may see the alarm, or a group with at least one member who may: `alarms.transfer.target_cannot_see` (422). The
  audience counts; when it names workstations, whoever has the right sees the alarm there.
- **An automation** or a **script** acts with its identity as `User` and without a session: the same rights and the same audience. A script that closes (`FinishAsync`) needs
  `alarms.acknowledge` too, also when somebody has acknowledged already. The system itself does none of these actions.
- **The rights of now count.** The owner of the partition asks for them again just before it runs the action, and the stricter answer of the two nodes counts:
  a right taken away stops an action that is on its way. A new right counts on every node after at most 2 s (RGT §11.1). While a node has not read the rights
  for 60 s, the actions of people are refused with `rights.unconfirmed`; those of automations go on, as for commands (CMD §7.1).

- **The interface asks the same rights**: `GET /alarms/{id}` answers `rights: { acknowledge, comment, transfer, shelve, maxShelveSeconds, close, closeWithoutReport }` (the
  longest shelving by the grant and the rule), and each alarm of the list and of the live topic says `mayAcknowledge`. A change of rights sends the live topic afresh (API §8.6).

`IAlarmAuthorizer` answers these questions (the host implements it over RGT, §6.1 there). The module has no stand-in for it: without one, no action runs.

```csharp
public interface IAlarmAuthorizer                        // in memory, no I/O
{
    Error? Unconfirmed { get; }
    AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null);   // place and priority, now
    IReadOnlyList<AlarmSight> SightOf(UserId identity);      // what Decide lets it see, for a query (§13)
    string? GroupName(UserGroupId group, string language);
    IReadOnlyCollection<UserId> MembersOf(UserGroupId group);
}
public readonly record struct AlarmRight(bool Allowed, TimeSpan? MaxDuration = null);
```

### 7.4 Alarms of automations and scripts (T8.01, T8.04)

An automation (AUT §7.7) or a script (SCR §7) raises alarms without a rule of the site: `IAutomationAlarms.RaiseAsync`, the operation `alarms.raise` at the owner of the partition
(PIP §8.3). They belong to three rules that are part of the service; nobody sees or edits them, and their alarms are not closed for want of a rule (§10).

| Rule key | Alarm | Life |
|---|---|---|
| `automation.raised` | What a `raiseAlarm` step says (`alarms.title`), new each time | Active until it is closed; it can be closed once acknowledged |
| `script.<key of the script>` | What a script says (`alarms.title`), new each time. One rule for all scripts: its id stays, the key in the alarm is that of the script | As `automation.raised` |
| `automation.failed` | `alarms.automationFailed` with the name of the automation | Its condition ends at once, so that to acknowledge it closes it. While it is open, more failures of the same automation are counted in it |

- The **id** comes from the step. One that exists, also closed in the last 24 hours, is not raised again.
- **What a partition remembers of them** (#1012): the alarms of these rules that were closed, and the records that counted one in an open alarm, of the last 24 hours and 1,000 at most, only what is in
  the log (`AnsweredRaises`). It is stored with the evaluation state (§9), and a node that shows the partition keeps it as well. So the next owner knows without reading the log what was asked
  for before. The stored state also says from when on nothing is missing. When that is less than 10 min ago, because a version before this one stored it or the list was full, the owner reads
  the last 11 min of the log first, as for other operations (PIP §8.3).
- **A system alarm in a cluster waits for `WP_SYS`** (#1012). The worker of a partition begins when its own part of `WP_LOG` is replayed; the system stream is read after that (§9). Until this node has read
  it, the answer is `pipeline.operation.not_yet` and it is asked again: raised at once, an alarm that the last owner raised and somebody closed would come a second time. So it comes late when a
  node has just taken the partition and the log is away, and never twice. One of a device does not wait, and on one server neither does.
- **Source**: the device, or none for a system alarm (its records are in `WP_SYS`, as for other rules without a device), and the automation (`AlarmSource.Automation`,
  `detail.automation` of every record). Records of what a run does have the run in their correlation (`corr.automationRun`).
- **Too many** (AUT §7.7): the request names an open alarm of the automation, and is counted there (`alarm.occurred`, `detail.text`). When that one is closed, the alarm is raised.
- **Scripts**: the source is the device and the script (`AlarmSource.Script`, `detail.script` of every record); the actor is the identity with the script and its run (`corr.script`, PIP §5.2).
  Raising needs `alarms.raise.script` besides `alarms.view`.
- **Audit**: §7.6. What is only counted in an open alarm has no entry.
- **After an update** the partitions of these rules have no position in `WP_SYS` yet, also on a site without rules of its own for the system: the first start reads the stream once from its beginning,
  in the background. Measured with 1,000,000 records: 18 s (100,000: 2.3 s); the stream has 30 days or 2 GB at most (PIP §5). Until then the node runs, automations and scripts raise alarms (without a device in a cluster: after the reading), and
  device alarms are as always; rules on system events are evaluated when the reading has caught up, in the order of the log.
- **Right**: the identity must be able to see the alarm it raises (`alarms.view`, place and priority), else `alarms.forbidden`. That an automation failed is said by the
  service and needs none.
- `IAlarmService.FinishAsync` acknowledges, when nobody has, and closes; `SetPriorityAsync` changes the priority (`alarm.priorityChanged`). For automations only: no endpoint.

### 7.5 Files of comments

A comment may have files: photos and PDF documents (`alarm.attachment`, FIL §4), at most 10 (`alarms.comment.attachments_too_many`).

- **A file is sent for one open alarm** (`ownerModule=alarms`, `entityType=alarm`, `entityId=<alarm>`, FIL §6.1), by whoever may comment on it or answer the
  steps of its procedure (§7.3). The reference to the alarm is stored in one transaction with the file: from then on the file belongs to that alarm and to no other, and it is not collected.
- **At most 20 files of a person wait for a comment or an answer** on one alarm; the next one is refused with `alarms.attachment.too_many_waiting` (409), also when a
  resumable upload ends.
- **A comment names files its author sent for the same alarm in the last 6 days** (the daily round below looks at those of
  7 days). Any other one is refused at `/attachments/<n>` with `alarms.comment.attachment_invalid`, whatever the reason, and nothing is written. The
  right to comment is asked first.
- **The photo of a procedure step** (§12) is such a file too: the answer is its id, under the same conditions, refused at `/value`; the timeline names it as a
  comment does.
- **Whoever sees the alarm opens its files** (§13): an open one by its audience and the right of now, a closed one as in the history, inside its window.
  For everybody else the file is not there (`files.file.not_found`).
- **Pictures** that a `Snapshot` action took (`video.snapshot`, VID §10) refer to the alarm with the role `snapshot`. They stay as long as the history has the alarm, although no
  comment names them, and only who has the right to their camera opens them.
- **Nobody deletes a file by hand.** Once a day one node (lease `alarm-attachments`) takes the reference from the files older than 7 days that no comment
  and no answer names, or whose alarm is neither open nor in the history any more; the collector of FIL then deletes them. When the history does not answer, nothing is taken.

### 7.6 The audit (#1020)

What somebody does to an alarm is in the audit (AUD §4.1), once its record is in the log: `alarms.acknowledged`, `closed`, `closedWithoutReport` (the rule asks for a report and there is
none; severity Sensitive), `shelved` and `transferred` (also to take it). For scripts `raised` and `commented` too.

- **Who.** A person with the client and the workstation, the session in the details; a name that only the client gave its workstation is in the details (`workstationName`), because nobody checked it. An
  automation or a script with its id, the run and the identity in the details. A record of an earlier version names only the run of an automation. What the service does by itself is not there: an
  alarm that closes when it is over, a shelving that ends, an escalation.
- **Which.** Objects: the alarm and its device; details: the key of the rule and the priority. Not the words of a comment, a report or a reason: they are in the alarm, and the audit is kept longer.
- **Once.** The owner of the partition writes it when the record is in the log, and a new owner again for what it replays: the audit record has the id of the log record, so it is stored once. The
  first start after the update can therefore write what people did in the last minutes before it. A node that is killed can lose what it had not handed to the audit, unless the record is read again
  by the next owner.
- **Actions of an alarm** (§14) do not acknowledge, close, shelve or transfer; an automation that one of them starts can, and is the actor then.
- **Many at once.** One record for each alarm. The queue has room for 10,000 (`AuditOutbox`); what has none is lost and logged (2657). Measured with PostgreSQL on 4 cores (#1020), all put
  in the queue at once: 5 people with 1,000 alarms each fill half of it, 10 people almost all of it (9,925); nothing was lost, and it was empty again after 0.3 s and 0.6 s. While the audit does not answer it only fills.
- **`alarms.muted`** is no record of an alarm: the sound is a matter of the screens of one person (UIO §9). The screen is silent at once and then tells the service
  (`POST /api/v1/alarms/sound/mute { durationSeconds }`, 1 s to 1 h, `204`), which writes one record for one press (each press has an `Idempotency-Key` of its own): the person, the workstation, the session, for how long and until when. When the service cannot be reached, or
  refuses writes, the sound is off all the same and the audit does not have it. That the sound is switched on again is not in the audit.
- **Health.** What waits is in `security.auditBacklog.<node>` (HLT §5).

## 8. Queries and live topic (T2.10)

```csharp
public interface IAlarmQuery
{
    IReadOnlyList<Alarm> GetActive(AlarmFilter filter, IVisibleScope scope);   // in-memory, all partitions
    Result<Alarm> Get(AlarmId id);                                               // active or recently closed (24 h cache)
    AlarmCounters GetCounters(AlarmFilter filter, IVisibleScope scope);
}
public sealed record AlarmFilter(int? MinPriority, int? MaxPriority, IReadOnlyList<AlarmState>? States,
    IReadOnlyList<LocationId>? LocationsSubtree, IReadOnlyList<Category>? Categories, bool? Mine, bool? Unassigned,
    UserId? ForUser /* for Mine */, IReadOnlyList<AlarmRuleId>? Rules);
public sealed record AlarmCounters(int Active, int Unacknowledged, int Mine, IReadOnlyDictionary<string /* band */, int> ByBand);
```

Threads: the worker of a partition is the only writer of its alarms (§7.2); queries, the live topic and
other modules read from any thread. Every change publishes a new immutable map of the partition's alarms, so
a reader sees each partition as it was at one moment and never waits for a worker. Rules and overrides are
read the same way while they are edited.

API:

| Method and path | Permission | |
|---|---|---|
| `GET /api/v1/alarms?…filter…` | `alarms.view` + scope + priority range | Active alarms |
| `GET /api/v1/alarms/counters?…filter…` | same | |
| `GET /api/v1/alarms/{id}` | same | Alarm + timeline (HIS) + procedure definition snapshot (see contract below) |
| `POST /api/v1/alarms/{id}/acknowledge` / `comment` / `transfer` / `take` / `shelve` / `unshelve` / `close` / `procedure/{stepId}` | per action (§7.3) | |
| `POST /api/v1/alarms/acknowledge` | `alarms.acknowledge` | `{ ids: [...] }` → per-id results |
| `POST /api/v1/alarms/sound/mute` | `alarms.mute` | For the audit only (§7.6) |
| `GET/POST/PATCH/DELETE /api/v1/alarm-rules…` | `config.alarms.view/edit` (M3 drafts) | rule CRUD with compile diagnostics |
| `POST /api/v1/alarm-rules/validate` | `config.alarms.edit` | Compile without saving → diagnostics |
| `POST /api/v1/alarm-rules/scope-preview` | `config.alarms.view` | `RuleScope` → `{ count, sample: [{ id, name, type, location }] }`, sample = first 50 matching devices by name (T3.13, used by UIF) |
| `POST /api/v1/alarm-rules/test-condition` | `config.alarms.edit` | `{ expression, deviceId }` → `{ value, type, diagnostics: [{ severity, code, start, length, args }] }`: compiled (any result type) against the device's type, evaluated with its current values, where personal data is not known but on devices the caller may see it of (MOD §4.6); `value`/`type` are `null` when it does not compile, an evaluation error (`expr.eval.*`) is a diagnostic over the whole expression; a device that is unknown or outside the caller's `operate.devices.view` → 404 `registry.device.not_found`, and a linked one (§6) outside it gives no value (T3.13, #983; used by UIF) |
| `GET/POST/PATCH/DELETE /api/v1/alarm-rule-overrides…` | `config.alarms.view/edit` | Validated: `appliesTo` only devices/locations/tags (at least one), priority 1–1000, delays 0–24 h, procedure exists → `alarms.override.invalid` with field errors (`alarms.override.scope_invalid`, …) |
| `GET/POST/PATCH/DELETE /api/v1/procedures…` | `config.alarms.view/edit` | Procedure CRUD (§12); `PATCH` with `If-Match` = version; `DELETE` refused while a rule or override uses it (`alarms.procedure.in_use`) |
| `GET /api/v1/alarm-rule-templates` | `config.alarms.view` | Templates with "changed since rule creation" flags |
| `GET/PUT /api/v1/alarm-settings` | `config.alarms.edit` | Priority bands, sounds per band; versioned: `GET` answers an `ETag`, `PUT` needs `If-Match` (T9.02m) |

The workstation of a reader and of an actor is the one of the session (token claim `wks`, IDN §12), in REST and live — see §13.

**Names** (T2.16c). Whoever may read an alarm may read the names of who acted on it and of who owns it: the alarm DTO (REST and
live) carries `acknowledgedByName`, `ownerUserName` and `ownerGroupName` (in the reader's language) next to the ids, a timeline entry
`actorUserName` and `actorWorkstationName`. The server reads them when it answers: users (`IUserNames`, IDN §4) and groups
(`IAlarmAuthorizer`) from memory, workstations from their store with one query. So a rename shows with the next answer or
change of the alarm; `null` for an unknown or deleted one. Records hold no names. The body of a timeline entry holds the id of the
`workstation` when the session of the actor has one, else the `workstationName` its client gave (IDN §12); `actorWorkstationVerified` tells
them apart, and an unverified name is shown as such.

Live topic `alarms`: filter = `AlarmFilter`; snapshot = active alarms matching (visible scope +
audience: user's groups/workstation); deltas = alarm DTO after every transition (`Coalescable =
false`), plus `removed` marker when an alarm no longer matches (closed or out of filter; a new filter removes all of them in one delta).
The partition worker only numbers and queues a transition; matching and deltas are the
subscription's own task (API §8.4), so a slow subscriber never delays an alarm. What comes up on a screen is a topic of its own, `popups` (§9.1, §14).

## 9. Persistence of active state

`ISnapshotParticipant` (STA §8.1): consumer `alarms`, kinds `alarm` (open alarms) and
`alarm-eval` (evaluation states with pending timers, composite windows, escalation schedule, what automations asked for before: §7.4).
Closed alarms are removed from snapshots. Recovery restores the alarms before the replay.

**Replay after a stop without a last snapshot (kill, power loss).** The log is the truth (T2.10d):

- A replayed `alarm.*` record sets the alarm to the state it carries, and the evaluation state of its (rule, source) to the one it
  had then: ticks are not in the log, so this is how a delay or a window that had ended is known. The alarm is part of the next
  snapshot, whose checkpoint is past the record.
- The other replayed records are evaluated to rebuild the evaluation state (count windows, sequences, delays), but their raise and
  resolve requests change nothing: they were applied before the stop. The replay emits no alarm record.
- A request whose transition is not in the log was lost with the node (killed between the append of a record and of its alarm
  records). It is applied once, by the first call of the partition after the replay, without actions (§14); its notifications are sent,
  because its record is new. Requests are matched with
  the recorded transitions by rule, source and time; those that depend on the device state by rule and source only, because the state
  seen while replaying is the one after the replayed batch.
- Every `alarm.*` record carries the state, the counts, the owner and the procedure with its version. The rest is rebuilt from the
  detail of the record that changed it: the end, author and reason of a shelving from `alarm.shelved` (its end is its time plus its
  duration), an answer from `alarm.procedureAnswered` (T2.10f). A shelved alarm without an end is unshelved at the next tick: an alarm
  never stays hidden for ever.
- A rule ignores replayed **events** older than itself (it did not exist when they came): the creation time is the one in its UUIDv7
  id. State and health rules are evaluated on the replayed state whatever its age.

**System alarms** (T2.10f). `alarm-eval` also keeps the last `WP_SYS` sequence applied to the partition. When the rules are loaded and
the partition workers run, `SystemAlarmWorker` replays `WP_SYS` after the oldest of these sequences with the same rules, then the
worker follows the stream (PIP §5.4, follower); a record at or below the sequence of the partition is skipped, so a system event delivered again
is not counted again. Unlike device events, a system event that left no alarm record may have come while the node was down or starting:
it is applied after the replay **with** its actions.

In a cluster (T9.02g) every node reads the whole of `WP_SYS` and evaluates only the rules of the partitions it holds; a durable consumer shared
by the nodes would give each event to one of them, mostly not the one with the rule. A partition a node gains, at start or from
another node, is replayed as above, from its own sequence, before it is live; meanwhile the live system events of the other partitions wait. A
partition gained again under another lease counts as gained: another node may have had it. A partition lost during the work is left to its next owner and
is no error. The queued record of a system alarm is written only while the partition is held under the lease it was made under, otherwise
dropped (log 2645): the next owner evaluated the event itself, and a late record would undo what it did since. An operator's action that was
not written when the partition was lost is dropped with it. The durable `alarms-sys` of earlier versions is no longer used and can be deleted.

The stored snapshot of a gained partition is loaded first (STA §8.3) and can be older than what this node wrote before it lost the partition. The
replay of `WP_SYS` normally skips records this node wrote, because their effect is in memory; after a load it is not, so the ids of the
partition are forgotten and its records are applied. A load during a replay starts the replay of that partition again.

**A lost or restored stream** (T9.02k, STA §8.4). The stored evaluation state also has the `WP_SYS` stream its sequence belongs to. When
the position is not in the stream, both sequences go to the new one, so no system event is skipped; alarms stay as stored, and the
`alarm.*` records of the new stream are followed as in every replay, so what they record is not raised again.

**Open lists** (T1.25g). A stored snapshot and a replay set alarms without a transition, so nothing is sent for each of them. When the
partitions recovered together are complete (`OnPartitionsRecovered`, PIP §7.4), and when the replay of `WP_SYS` has restored system
alarms, every open subscription of the `alarms` topic gets **one** fresh snapshot, without a resync: the list stays on screen until it is
replaced. An alarm that another node closed meanwhile leaves the list the same way. Alarms restored at the start of a node give no popup; after a takeover see §9.1.

**A lost or restored event log** (PIP §5.6). The alarms in memory stay as they are, open ones open, also those the new log knows nothing
of. Every transition record carries the alarm (state, counts, times, who acknowledged, owner, escalation level) and its title arguments
(`titleArg.*` in the detail), so a node that reads only the new log shows the alarm from its next change. What only earlier records told,
the answers of a procedure, the steps already escalated and the end of a shelving, it takes from the snapshot when it gains the partition.

### 9.1 The alarms of other nodes (T9.02b)

Every node shows every alarm, whichever node runs its partition (PIP §7.5, CLU §7). `AlarmSubscriber.OnFollowed` sets the alarm to the state
of each `alarm.*` record, with its time and detail as in a replay, and the live lists, summaries and popups of this node get the transition.

- **Showing only.** No rule is evaluated, no action, notification or record is made: the node that runs the partition does that.
- **Records older than the node** are set as in a replay: no transition for the lists, one fresh snapshot at the end, no popup. Older is what was in the log when the start of the
  node **began** (T9.02z2); what comes later is followed, popup included, also while the older part is still being read: somebody may be connected to the node already.
- **Once.** The position shown of a partition is noted by the work that shows the record, on the partition: a record that is read again after partitions moved, or after an interrupted
  start, is not announced again (T9.02z2).
- **System alarms.** Their records are in `WP_SYS`. `SystemAlarmWorker` shows those of the partitions this node does not run: at the start from
  the sequences of the stored evaluation states to the end of the stream, then as they come. A single node reads only system events there.
- **Taking over.** The position of the evaluation (`GetRecoveryCheckpoint`) stays where this node last evaluated the partition; only the
  position of the alarms shown (`GetFollowedPosition`) goes on. A node that gains the partition loads the stored snapshot (STA §8.3); without
  the database it replays from its own older position, so running delays and counts are rebuilt either way.
- **One popup per alarm.** What is open on the screens is a list of each node (`AlarmPopups`, topic `popups`, API §8.5), built from the same records everywhere: a person gets it
  from the node that they are connected to. The popup of a rule's display comes when the `alarm.raised` record is in the log, not when the alarm is raised: until then the node may
  lose the partition, and the next one raises the alarm again. It waits 2 s at most (`RaisedAlarms`): when the log is slower, the popup comes without it, and the record that comes
  later shows none. An entry is named by the alarm and its occasion (`raised`, `escalated1`…), so a node that takes over, or announces it again, gives no second card.
- **First seen at a takeover** (T9.02z3). A node that gains a partition before it has read the last records of the former owner gets their alarms from the stored snapshot or the
  replay. When the partition is complete, each alarm that is `Active` and that this node did not hold before gives its popup, once (`UnseenAlarms`): the node holds every alarm it
  announced and every one older than its start, so no times of two nodes are compared. One acknowledged, shelved or ended meanwhile gives none. A `Popup` **action** (§14) whose
  record was not read before the takeover is not repeated.
- **After a restart** the list is built again from the open alarms and their rules. Its entries are marked `restored`: a screen that had the card keeps it, no other opens it.
- **Only what is shown listens to the transitions.** `AlarmRuntime.Transitioned` also tells those of other nodes; what acts on an alarm must
  not listen (ALM-U-200). The list of the popups listens to take an entry away: the alarm was acknowledged or closed.
- **What never reached the log.** The lists show a transition at once. When another node runs the partition before its record is written, the
  alarm goes back to what the log says and the open lists get a fresh snapshot (`UnloggedTransitions`; system alarms: when log 2645 drops the record).
  The same holds for an action of a person whose record the log refuses for good (PIP §8.3, #997): an alarm is not shown acknowledged when the log does not know
  it, and the person reads that the action could not be confirmed. A record of a system alarm that is refused for good is given up in the same way, so that those after it are
  written, and the log of the node says so once (2661, #1013). What can be over a moment later (the list of PIP §8.3: no answer of the log, a stale fence, a partition
  that moves) is no refusal: the record waits, and is dropped when the partition has gone to another node. So does one that fails for a reason nobody expected (2662). An automation or a script whose system alarm is refused for good gets the
  same answer as for an alarm on a device: it is raised; in a cluster log 2660 then says who raised it and that it has no record. What the alarm did itself stays as it is shown, for system alarms and for those of devices: one that came up stays visible. So does an action when
  a later transition of the same alarm already waits for the log: the record of that one holds the whole alarm, so the log then has the state the lists show, only the entry of the
  refused action is missing in the timeline. The person still reads that it could not be confirmed. While the log only does not answer, the node that runs the partition keeps showing the transition,
  because the record is written as soon as the log is back; other nodes show it from then on.
  An alarm that an automation or a script raises on a single node is shown at once, before its record, as long as the worker of its partition does not already wait for the log; otherwise as
  soon as the log is back, and the step of the run stays under way until then.
  **In a cluster** (#1012) it is raised just as soon, also right after a takeover, by the node that runs the partition; the other nodes show it when its record is in the log. The run asks again until then
  (AUT §7.7); a script is told after 30 s that it may still come (SCR §7). When the partition moves before, the node that lost it takes the alarm back, and the next owner raises it with the same id: one alarm. An alarm whose record is not in the log is not in the stored
  state either, so that no node shows what the log never got. A node that gets the partition back writes what it could not write before. One case is left: when the node that shows
  the alarm and the one that runs the automation both stop while the log is away, nobody knows of the alarm any more; the run itself goes on at the next engine when its step was still under way, and asks again.
  The stored state (§9) never has an action of a person that is not in the log: a node that stops meanwhile finds the alarm as it was before, never acknowledged or closed
  without a record. What the alarm did itself stays in it, the raising most of all.
- **Memory.** Closed alarms are forgotten after the same time as on the owner (`OnFollowedTick`). No snapshot is written for them.
- Actions of an operator go to the node that runs the partition of the alarm (§7.3).

## 10. Delays and composite details (T2.11)

- StartDelay: condition must stay true continuously for the delay; a false evaluation during
  PendingStart cancels it (no alarm, no record). EndDelay symmetrical for resolution.
- For event triggers, StartDelay means "raise only if not ended within the delay" (end event or
  condition within delay cancels).
- Composite windows memory bounded: per rule max 10,000 tracked keys; when full, the oldest tenth
  (by last event) is evicted with log 2620.
- Time-dependent conditions (`now`, calendars, `changedAgo`, `quality`) of `OnState` rules are re-evaluated on ticks (the
  pairs are watched), within the tick budget, round-robin; those that read the registry once after each change of it. The
  same goes for the end condition of an open event alarm (T2.08c). A device is watched from its first property or health record on.
- The time zone of an expression (`now.hour()`) is that of the site at that moment, read at each evaluation: a new one counts from the next tick on, on
  every node (T1.26).
- Rules are skipped on devices in maintenance (REG) unless `AlarmRule.EvaluateInMaintenance` (default
  false). Health rules ignore devices whose server is unavailable (STA): the server's own health alarm
  covers them (no flood).
- Rule and device changes, applied on partition ticks (not while the partition replays its log): a
  deleted rule (no longer stored; a stored rule that fails to compile is not deleted) or a deleted device
  closes its open alarms by the system (`alarm.resolved` first if the condition was active, then
  `alarm.closed`, both with detail `reason: ruleDeleted | deviceDeleted`); a disabled `OnState`/`OnHealth`
  rule resolves its alarms (event alarms stay for the operator); the evaluator forgets their state. Rule
  edits apply to new evaluations; open alarms keep their `RuleVersion`.
- Record ids are deterministic UUIDv7 (unix ms of the transition, then its sequence in the batch, then a
  hash): the timeline is ordered by (time, record id), so the transitions of one batch at the same
  instant (raised → resolved, resolved → closed…) keep their order.

## 11. Escalation (T2.11)

- On raise, schedule escalation steps (relative to raisedAt). On each due step: check `When`
  (NotAcknowledged: state Active/ActiveResolved; NotResolved: ConditionActive; NotClosed: not
  Closed; RepeatedCount: Count ≥ threshold) → apply: priority raised (`alarm.priorityChanged`),
  `alarm.escalated` record with step index and the groups to notify, louder sound flag in DTO.
  The live alarm changes once: a reader never sees the new priority with the old level. The timeline comes from the
  history (HIS), which is written a moment later and record by record.
- Steps fire once each, when due and their `When` holds (a due step whose condition does not hold
  yet stays pending); cancelled when the alarm closes; shelved alarms do not escalate. Escalated
  steps and the louder-sound flag (`louderSound`, live key 21) are restored on replay. Notifications
  are in the record of the step and sent from the log (§14.1).
- Compile checks: `After` ≥ 0, `RaisePriorityTo` 1–1000, `RepeatedCount` threshold 2–1000
  (`alarms.rule.escalation_invalid`).

## 12. Procedures (T2.11)

**UI contract (as built by T2.14, UIO §9.1; T2.11 implements this shape).** `GET /api/v1/alarms/{id}` returns
`{ alarm, rights, timeline, procedure?, procedureAnswers? }`: `rights` is what the reader may do (§7.3), `procedure` is the definition snapshot below in camelCase
(`{ id, name, steps: [{ id, kind: "instruction"|"checklist"|…, label, mandatory, parameters, branches:
[{ answer, gotoStepId }] }], version }`; checklist parameters `{ items: [label] }`; action parameters may name
`command.device`, else the alarm's device); `procedureAnswers` maps step id → `{ value: string, falseAlarm?: bool }`.
Answers are posted one by one: `POST /api/v1/alarms/{id}/procedure/{stepId} { value, falseAlarm? }` → `204`,
recorded as timeline `alarm.procedureAnswered { step, answer, falseAlarm }`. Escalations appear in the timeline as
`alarm.escalated { level }`, and the live item carries `escalationLevel`.

```csharp
public sealed record Procedure(ProcedureId Id, LocalizedName Name, IReadOnlyList<ProcedureStep> Steps, long Version);
public sealed record ProcedureStep(string Id /* ^[a-z0-9-]{1,32}$ */, ProcedureStepKind Kind, LocalizedName Label,
    bool Mandatory, JsonElement? Parameters = null, IReadOnlyList<Branch>? Branches = null);
public enum ProcedureStepKind { Instruction, Checklist, Question, Input, Call, Action, Wait }
public sealed record Branch(string Answer, string GotoStepId);
public sealed record ProcedureAnswer(JsonElement Value, UserId By, DateTimeOffset At);
```

Parameters per kind: Question `{ choices: [{ value, label }] }`; Input `{ type: "text" | "number" |
"choice" | "photo", choices? }`; Call `{ contactSource: "location" | "fixed", phone?, intercomDevice? }`;
Action `{ command: { path, arguments } | automation: id, parameters? }`; Wait `{ duration }`. Answers validated
per kind; a step skipped by branching is not mandatory. Close is refused while mandatory reachable
steps are unanswered (`alarms.procedure.incomplete` with step ids); auto-close waits for them too.
The alarm stores the procedure version used (an override's procedure wins over the rule's).

Procedures are versioned (create → 1, each replace +1); every version is kept so alarms render the
version they were raised with; delete marks the procedure deleted. Validation: name, 1–100 steps, step
ids unique, branch targets exist and go forward (no cycle), branch answers among the choices, parameters
per kind (checklist 1–50 items; question ≥ 2 choices; call: location, or fixed with phone or intercom
device; action: command XOR automation; wait 0 < duration ≤ PT24H) → `alarms.procedure.invalid` with field
errors. Answer values (1–2000 chars): instruction `done`; checklist all item indexes, comma-separated;
question/choice input a choice value; number input a number; photo input the id of a file sent for the alarm (§7.5); call `called`;
action the accepted command id, or the id of the run (the UI sends the command through CMD, or starts the automation as every start by hand (AUT §6), with the operator's
rights, a proof when it needs one, and the alarm and the step as client key); wait
`waited`. Otherwise `alarms.procedure.answer_invalid` (with `expected`). Call steps with
`contactSource: location` get `contact` (nearest location with an address: name, address) merged into
their parameters in the detail DTO; REG has no phone field yet, so `phone` is empty.

## 13. Audience (T2.11)

Visible to a user iff `alarms.view` covers the **place** of the alarm (its device; a system alarm: the system) **with its priority**, and the audience is
empty or names one of the user's groups or the workstation of the session. The range of priorities is that of the grants for this place: "1 to 299 in
building A, all in building B" shows an alarm of priority 300 in B and not in A.

There is one rule, `AlarmActionRights.Sees`, for the list, the counters, the details, the live topic, the popups and every action (§7.3): what is not listed is
not there for an action either. It asks `IAlarmAuthorizer` each time; rights and groups are in memory and nothing is kept in between, so a change counts for the
next read. The audience applies to what a user asks for; internal callers see everything. Messages (NOT §4) ask the same decision of RGT, without the audience.

**History** (`/history/alarms`, HIS §7.1) follows the same rules, with the final priority. History does not keep the audience of an
alarm, so the audience is the one its **rule has today**: who may see the alarms of a rule now may see its old ones. A column with the
audience of the moment would not help older rows, and would keep an alarm visible to a group after the rule was taken away from it.
The audience of a **deleted rule** is not known any more: its alarms are only for users with an unrestricted scope.
`IAlarmHistoryReader` applies these rules for one person, for lists and statistics; the endpoints and the reports use it.
The database gets the places with their priorities as parts (`IAlarmAuthorizer.SightOf`, RGT `GetPriorityScopes`): a row is visible when one of them covers it.

## 14. Actions (T2.12)

| Kind | Parameters | Behaviour |
|---|---|---|
| Command | `{ target: "source" \| { deviceId } \| { selector: { types?, categories?, locationsSubtree?, servers?, tagsAll?, tagsAny? } }, command, arguments? }` | CMD request with issuer `AlarmAction` (identity = §15); correlation alarm id; reason `alarm <rule key>`. Outcome = the request's (accepted / refused); the command itself is tracked by CMD |
| Automation | `{ automationId, parameters? }` | Asks AUT (§7.8) for a run of an automation with the trigger `called`, under the action identity (§15), which needs `automations.run` for its place. The outcome is the request's; whether it runs is in the list of runs. The id of the run comes from the alarm, its change and the action, so the same one starts it once. A run that changed the alarm is handed on, for the rule against loops |
| Notify | `{ channels, recipients, template }` | Not run here: the transition's record asks for it and it is sent from the log (§14.1). `IAlarmNotifyActions` gives the actions of the rules to NOT, which keeps a roster that one of them names (NOT §10) |
| Snapshot | `{ cameras: "linked" \| [ids] }` | A picture of each camera (VID §10) with the rights of the identity (§15): `video.live`. It refers to the alarm and goes with it (§7.5). 32 cameras at most; `linked`: those of the alarm, none → `alarms.action.no_camera`. Every camera is tried, the first failure is the outcome. Without the video module ignored with warning |
| Popup | `{ userGroups?, workstations? }` | An entry of the topic `popups` (API §8.5) for whoever sees the alarm and is in one of the groups **or** at one of the workstations; neither given: everyone who sees it. A workstation counts when the session proved it (IDN §12). Rights, groups and workstation are asked with every message and every 30 s. It goes when the alarm is acknowledged or closed; one about an alarm that is closed already (`on: closed`) after 10 min. Every node shows it to its own sessions: the others when they read the `alarm.actionExecuted` record of the popup, with the audience of the rule as it is then (§9.1). The record holds in `sessions` how many open sessions it was for, on all nodes: who was signed in, not who looked. Records before T7.06 have no number |
| Bookmark | `{ cameras: "linked" \| [ids], text }` | A bookmark at the time of the transition in the recording of each camera, as above; `video.playback`. 1 to 500 characters |
| Script | `{ scriptId, function }` | SCR (M8); before: ignored with warning |

- Run by `AlarmActionRunner` on the transitions `raised`, `acknowledged`, `resolved`, `closed`,
  `escalated` (`AlarmActionOn`), for the actions of the rule's current version.
- Executed through the side-effect queue (PIP §9) with timeout 30 s: `Snapshot` and `Bookmark` in the class `Snapshot`, all others in
  `AlarmAction`, so that a command never waits for cameras that do not answer. The actions of one alarm have no order. Results recorded
  as `alarm.actionExecuted { action (index), on, kind, outcome: succeeded | failed | timedOut, error? }`
  (timeline; record emitted on the alarm's partition, system alarms on the system stream).
  An action that times out is cancelled; an unexpected exception is `failed` with
  `alarms.action.failed`; a `source` command of a system alarm fails with `alarms.action.no_source`.
- **Automations: a rule is no way around the checks of their publish.** Whoever saves a rule, directly or in a draft, also one that is off (an override can switch it
  on):
  - names an automation that is there, has the trigger `called` and takes these parameters (`aut.call.not_called`, field errors);
  - has `automations.run` for its place (`alarms.action.automation_forbidden`);
  - gives a proof when the automation, or anything it starts, needs one (AUT §5.2). `POST` and `PATCH /alarm-rules` cannot carry one and answer
    `identity.stepup.required`; the publish of a draft can (CFG §7.1).
  A procedure names an automation with the trigger `manual`; rights and proof are asked when an operator starts it. What a rule or a procedure starts is not deleted
  (reference). When the automation is changed later so that it no longer starts for a rule or a procedure, whoever changes it is warned, with their names
  (`IAlarmAutomationUses`, AUT §5.2); published all the same, the action fails, and the timeline says so.
- **Unavailable kinds** (no handler registered: Script before its
  module; Automation without AUT; Command without CMD or IDN; Snapshot and Bookmark without VID, `IAlarmVideoActions`) are ignored with warning 2631, counted
  (`outcome=unavailable`), and not recorded on the timeline. A module adds its kind by
  registering an `IAlarmActionHandler`.
- Parameters are checked when the rule compiles (§4.2): `alarms.rule.action_invalid` at
  `/actions/<i>/parameters/<field>`; other kinds need an object. Each recipient of `Notify` has exactly one of `user`, `group`, `contact`, `roster`
  (an id) or `address` (`channel`, `value`), because NOT leaves out what it cannot read. A **stored** rule with such a recipient goes on raising alarms.
  No `channels`, or none in the list: each recipient gets the message by the channels they prefer.
- **Never re-executed on replay**: the subscriber knows it is in recovery (PIP handshake) and skips
  action execution; actions whose `alarm.actionExecuted` record is missing after recovery are
  **not** retried (at-most-once, documented). This holds for commands, popups and the other kinds; not for notifications.

### 14.1 Notifications (T5.05)

A message about an alarm is not a command: twice is better than never. So a `Notify` action and the groups of an escalation step are sent
from the log, not by the partition that made the transition.

- **The record decides.** The records `alarm.raised`, `acknowledged`, `resolved`, `closed` and `escalated` carry `notify` when they ask for a
  message: the alarm after the transition (level and priority of that moment), the `Notify` actions of the rule version that made it, or the
  groups of the step, and the maintenance mode that covered the device (`IAlarmNotificationHook.PolicyNow`). What happens later changes nothing: a rule changed or
  deleted, a maintenance that starts or ends, a step whose alarm is acknowledged. Only who is in the groups and their addresses are those of
  the time of sending. A shelved alarm does not escalate, an inhibited one is not raised: neither has a record. An alarm that closes because its rule was deleted asks for nothing.
  `notify` stays in the log: history, the timeline and the live journal do not carry it.
- **One node reads** (lease `alarm-notifications`): the durable consumers `alm-notify` (`WP_LOG`) and `alm-notify-sys` (`WP_SYS`), up to 2,000
  records at once, the **most urgent alarms first**, the messages of one alarm in their order. `IAlarmNotificationHook.NotifyAsync` returns when NOT stored
  the request; only then are the records acknowledged. A killed node, a takeover and a database that is away are the same case: the records come again.
- **Not twice:** the id of a notification comes from the id of its record, the alarm and the action. NOT stores one request per id (NOT §4), also when a restored log is read again (PIP §5.6).
- **Late:** a message made more than `Alarms:NotifyMaxAge` (default 1 h) after its transition says since when (`alarm.since`). When the alarm is closed by then, nothing is sent and the timeline says `outdated`.
- **Refused:** a notification that NOT refuses three times while the database works is given up: it counts as "nobody reached" (NOT §7) and
  holds up no other, also when not even that can be stored (then log 2649 and the timeline say it). Nothing is given up because the database is away, full
  or read-only: NOT finds out by storing an empty request and taking it back.
- **Personal data:** `notify` can name addresses (ad-hoc recipients of an action). It stays in the log as long as the log keeps records (`Log:Retention`: 7 days, 30
  at most, PIP §5.1). The erasure of a person (HIS §12) does not reach it there, as it reaches no record of the log: it is complete when that time has
  passed, and says so (`eventLogUntil`). Users, groups and contacts are in `notify` by their ids only.
- **Timeline:** `alarm.actionExecuted { action, on, kind: "notify", outcome: succeeded | failed | outdated }`, written by the owner of the
  partition (`IPartitionOperations`, operation `alarms.notified`), tried for 10 minutes beside the reading. `succeeded` = the messages are stored; what became of them is `alarm.notificationStatus` (NOT §7).
- **Health:** `notifications.alarms` (HLT §5), from `IAlarmNotifierStatus.Behind`: a warning above one minute.
- **What remains:** while the log is away no alarm message leaves, as no alarm is recorded. A node that dies between storing and writing the line leaves the
  message sent and the line missing. Records of versions before T5.05 have no `notify` and are not sent.

## 15. Default rules installation (T2.12)

See §4.4. Also creates the `Alarms:ActionIdentity` script user at first start (IDN user kind
Script, name "Alarm actions", login `alarm-actions`, no sign-in, **not** an administrator); its id
is kept in the alarm setting `Alarms:ActionIdentity`, a lost setting finds the user by login. Its
rights come from RGT (M3); until then the fallback command authorizer lets an enabled user run
normal and sensitive commands (door lock/unlock/open/mode are sensitive), so no administrator
identity is needed in M2. A failure at start is logged (2634) and retried at the first command.

## 16. Errors

`alarms.rule.not_found`, `alarms.override.not_found`, `alarms.rule.key_taken`, `alarms.rule.invalid` (with diagnostics),
`alarms.rule.scope_empty`, `alarms.rule.calendar_unknown` (arg `calendar`), `alarms.not_found`, `alarms.already_acknowledged`, `alarms.not_open`,
`alarms.close.report_required`, `alarms.close.condition_active`, `alarms.procedure.incomplete`,
`alarms.procedure.step_unknown`, `alarms.procedure.answer_invalid`, `alarms.shelve.too_long`,
`alarms.transfer.target_invalid`, `alarms.transfer.target_cannot_see`, `alarms.batch.too_large`, `alarms.forbidden`, `alarms.shelve.duration_invalid`,
`alarms.comment.length`, `alarms.comment.attachments_too_many` (arg `max`), `alarms.comment.attachment_invalid`, `alarms.attachment.too_many_waiting` (arg `max`), `alarms.rule.escalation_invalid`, `alarms.rule.title_invalid`,
`alarms.override.invalid`, `alarms.override.scope_invalid`, `alarms.procedure.not_found`,
`alarms.procedure.invalid` (with field errors: `steps_range`, `step_id_invalid`, `step_id_duplicate`,
`branch_unknown`, `branch_cycle`, `parameters_invalid`), `alarms.procedure.in_use`,
`alarms.rule.action_invalid`, `alarms.action.automation_forbidden`, `alarms.action.no_source`, `alarms.action.no_camera`, `alarms.action.timeout`,
`alarms.action.unavailable`, `alarms.action.failed` (the last five: `error` of `alarm.actionExecuted`).

## 17. Observability

| EventId | Level | Message |
|---|---|---|
| 2600 | Information | Alarm {AlarmId} raised by rule {RuleKey} on {Source} priority {Priority} |
| 2601 | Information | Alarm {AlarmId} {Transition} by {Actor} |
| 2602 | Information | Notification for alarm {AlarmId} ({Reason}) to groups {Groups} (until NOT, M5) |
| 2610 | Warning | Rule {RuleKey} evaluation errors: {Count} in the last minute ({Sample}) |
| 2611 | Warning | Tick budget exhausted; {Remaining} evaluations deferred |
| 2620 | Warning | Composite window for rule {RuleKey} evicted keys |
| 2640 | Warning | Rule {RuleId} does not compile and does not run: {Problems} |
| 2641 | Warning | Template {TemplateKey} could not be installed: {Code} |
| 2642 | Warning | The system alarm worker stopped and will retry |
| 2630 | Warning | Alarm action {Kind} for {AlarmId} failed: {Error} |
| 2631 | Warning | Alarm action {Kind} for {AlarmId} ignored: its module is not available |
| 2632 | Error | Alarm action {Kind} for {AlarmId} threw |
| 2633 | Information | Created the alarm action identity {UserId} (Script user "Alarm actions") |
| 2634 | Warning | The alarm action identity could not be created; the first command action tries again |
| 2643 | Warning | The default rules could not be installed; the next change of devices or types tries again |
| 2644 | Error | The rules could not be compiled again after a change of the calendars; the next change tries again |
| 2645 | Information | Record {RecordId} ({Kind}) of a system alarm is not written: partition {Partition} went to another node |
| 2661 | Error | The event log refused record {RecordId} ({Kind}) of a system alarm for good ({Code}); it is not written, the ones after it are |
| 2662 | Warning | Record {RecordId} ({Kind}) of a system alarm could not be written for an unexpected reason; it waits with the ones after it and is tried again (at once, then about every minute) |
| 2646 | Warning | Rule {RuleId} has a problem and does not run, or runs without some device types: {Problems} |
| 2647 | Error | The rules limited to places could not be compiled again after a device change |
| 2648 | Warning | Rule {RuleId} goes on as it was before: what it names is not there yet: {Problems} |
| 2656 | Warning | Rule {Key} ({RuleId}) asks for something its device types do not have, or uses their attributes in a way that does not fit; it goes on as before until its conditions are corrected: {Paths} |
| 2649 | Error | The notification of alarm {AlarmId} was refused (attempt {Attempt}); after the third one it is given up and counts as having reached nobody |
| 2650 | Error | The notifications in alarm record {RecordId} cannot be read and are not sent |
| 2651 | Warning | Reading the alarm records for notifications ({Consumer}) stopped and will go on |
| 2652 | Warning | The timeline of alarm {AlarmId} does not say what became of a notification ({Outcome}) |
| 2653 | Warning | The notifications of alarm {AlarmId} could not be stored; they wait and are tried again |
| 2654 | Warning | The files of alarms that are no longer needed are looked for again tomorrow: the history does not answer ({Code}) |
| 2655 | Warning | The files of alarms that are no longer needed could not be let go; it is tried again tomorrow |
| 2657 | Error | The queue for the audit is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start (the first and every 1,000th) |
| 2658 | Warning | A record about an alarm could not be written to the audit; it is tried again unless it could not be made (§7.4) |
| 2660 | Error | The record of alarm {AlarmId}, raised by {Source} {SourceId}, is refused for good: the alarm is not in the log, and no other node shows it |

Metrics: `watchpoint.alarms.active` (gauge by band, state), `watchpoint.alarms.raised` (counter by
rule), `watchpoint.alarms.ack.latency` (histogram s, raised→ack), `watchpoint.alarms.eval.duration`
(histogram µs), `watchpoint.alarms.actions` (counter by kind, outcome).

## 18. Tests

Unit: `tests/service/Watchpoint.Alarms.Tests` (fake STA/REG, real EXP, TestClock). Integration:
`Watchpoint.IntegrationTests/Alarms` with simulator.

| Id | Test |
|---|---|
| ALM-U-001 | Rule validation: empty scope rejected |
| ALM-U-002 | Rule validation: CEL diagnostics with paths |
| ALM-U-003 | Rule validation: unknown event kind / calendar / procedure |
| ALM-U-004 | Rule validation: count/sequence bounds; Absent step position |
| ALM-U-005 | Rule key uniqueness and pattern |
| ALM-U-006 | Scope: types include descendants (IsA) |
| ALM-U-007 | Scope: location subtree, servers, tags all/any/exclude combination |
| ALM-U-008 | Scope membership recomputed on registry change |
| ALM-U-009 | Index by event kind returns only relevant rules |
| ALM-U-010 | Index by referenced properties |
| ALM-U-011 | Health index |
| ALM-U-012 | Time-dependent rules flagged |
| ALM-U-013 | Override precedence device > tag > deepest location |
| ALM-U-014 | Override disables rule for a location |
| ALM-U-015 | ActiveCalendar gating (and inverted) |
| ALM-U-016 | PriorityByCalendar picks first active calendar |
| ALM-U-017 | OnEvent raises with payload condition |
| ALM-U-018 | OnEvent with rule condition using device state |
| ALM-U-019 | OnState raises while true, resolves when false |
| ALM-U-020 | OnHealth connectivity and faults |
| ALM-U-021 | OnCount per device within window |
| ALM-U-022 | OnCount global (not per device) |
| ALM-U-023 | OnCount window expiry |
| ALM-U-024 | OnSequence same device within window |
| ALM-U-025 | OnSequence with Absent step ("forced and no granted in previous 10 s") |
| ALM-U-026 | OnSequence timeout resets |
| ALM-U-027 | EndMode Immediate |
| ALM-U-028 | EndMode OnEvent |
| ALM-U-029 | EndMode OnCondition |
| ALM-U-030 | EndMode Manual |
| ALM-U-031 | Evaluation runtime error counts as false and is counted/logged |
| ALM-U-032 | `linkedState` function for intrusion zone rule |
| ALM-U-033 | System-scope rules from WP_SYS records, partition by rule id |
| ALM-U-034 | Determinism: replay produces same alarms without actions |
| ALM-U-035 | Disabled device not evaluated |
| ALM-U-036 | Raise creates Active with title, priority, snapshot, linked cameras |
| ALM-U-037 | Counter mode: repeat increments count |
| ALM-U-038 | NewAlarm mode creates separate alarms |
| ALM-U-039 | One open alarm per (rule, source) |
| ALM-U-040 | Acknowledge Active → Acknowledged |
| ALM-U-041 | Acknowledge ActiveResolved → Resolved → auto-close |
| ALM-U-042 | Resolve Active → ActiveResolved |
| ALM-U-043 | Resolve Acknowledged → Resolved → auto-close (report not required) |
| ALM-U-044 | Report required: stays Resolved until close with report |
| ALM-U-045 | Close refused without report → `alarms.close.report_required` |
| ALM-U-046 | Close while condition active refused unless allowed |
| ALM-U-047 | Repeat after resolve returns to Acknowledged/Active appropriately |
| ALM-U-048 | AcknowledgeRequired=false: auto-close on resolve |
| ALM-U-049 | Concurrent acknowledgements: one success, one already_acknowledged with by/at |
| ALM-U-050 | Acknowledge many: per-id results, ≤ 500 |
| ALM-U-051 | Comment length and attachments recorded |
| ALM-U-052 | Transfer to user/group; invalid target |
| ALM-U-053 | Take ownership |
| ALM-U-054 | Shelve within max; too long rejected |
| ALM-U-055 | Shelve expiry restores state when condition active |
| ALM-U-056 | Shelve expiry closes/resolves when condition normal |
| ALM-U-057 | Unshelve manual |
| ALM-U-058 | Records emitted for every transition with actor |
| ALM-U-059 | Operator actions executed on the alarm's partition: one test with ALM-U-058 |
| ALM-U-060 | Active alarms query filters (priority, states, location, mine, unassigned) |
| ALM-U-061 | Counters by band |
| ALM-U-062 | Recently closed in 24 h cache |
| ALM-U-063 | Priority bands default and custom settings |
| ALM-U-064 | Live topic snapshot and transition deltas |
| ALM-U-065 | Live topic `removed` marker when out of filter |
| ALM-U-067 | Snapshot participant serialises open alarms and evaluation state |
| ALM-U-068 | Recovery restores alarms before replay; idempotent replay |
| ALM-U-069 | Closed alarms removed from snapshots |
| ALM-U-070 | An action needs somebody whose rights can be asked: none for the system itself |
| ALM-U-071 | StartDelay: continuous true raises after delay |
| ALM-U-072 | StartDelay: interruption cancels without record |
| ALM-U-073 | EndDelay symmetrical |
| ALM-U-074 | Event trigger with StartDelay cancelled by end event |
| ALM-U-075 | Time-dependent condition re-evaluated on tick |
| ALM-U-076 | Calendar edge re-evaluation |
| ALM-U-077 | Tick budget and continuation |
| ALM-U-078 | Composite window eviction bound |
| ALM-U-079 | Escalation NotAcknowledged raises priority |
| ALM-U-080 | Escalation NotResolved |
| ALM-U-081 | Escalation NotClosed |
| ALM-U-082 | Escalation RepeatedCount |
| ALM-U-083 | Escalation steps fire once, cancelled on close |
| ALM-U-084 | An escalation step asks for the notification of its groups in its record |
| ALM-U-085 | Escalation louder sound flag in DTO |
| ALM-U-086 | Procedure step validation by kind |
| ALM-U-087 | Procedure branching |
| ALM-U-088 | Mandatory steps block close; branched-out steps not required |
| ALM-U-089 | Procedure version stored on alarm |
| ALM-U-090 | Procedure answers recorded in timeline |
| ALM-U-091 | Action step executes command with rights |
| ALM-U-092 | Wait step metadata |
| ALM-U-093 | Call step contact resolution from location |
| ALM-U-094 | Audience by user group |
| ALM-U-095 | Audience by workstation |
| ALM-U-096 | Audience + scope + priority range combined |
| ALM-U-097 | A change of rights or groups counts for the next read; the list, the counters and an action agree |
| ALM-U-098 | Procedure CRUD validation (ids unique, branches reference existing steps, no cycles) |
| ALM-U-099 | Override CRUD validation |
| ALM-U-100 | Rule deletion closes its open alarms with system reason |
| ALM-U-101 | Rule edit applies to new evaluations; open alarms keep their rule version |
| ALM-U-102 | Rule disable resolves its state-based alarms |
| ALM-U-103 | Device deleted: open alarms resolved/closed with reason |
| ALM-U-104 | Device in maintenance: rules skipped (configurable per rule: default skip) |
| ALM-U-105 | Server unavailable: health rules handle server only (no device flood) |
| ALM-U-106 | Title from template key with event arguments |
| ALM-U-107 | Alarm DTO JSON shape |
| ALM-U-108 | Timeline ordering |
| ALM-U-109 | Batch acknowledge permission per alarm scope |
| ALM-U-110 | Alarm query performance: 10,000 active alarms filtered < 20 ms |
| ALM-U-111 | Templates installed when first device of a type exists |
| ALM-U-112 | A template rule deleted by a user is recorded as dismissed and never re-created |
| ALM-U-113 | Template changes flagged, rule not modified |
| ALM-U-114 | System templates always installed |
| ALM-U-115 | Action Command via CMD with AlarmAction issuer and correlation |
| ALM-U-116 | Action Notify is in the record of its transition |
| ALM-U-118 | Actions skipped during recovery |
| ALM-U-119 | Action failure recorded in timeline |
| ALM-U-120 | Action timeout |
| ALM-U-121 | Action identity created at first start |
| ALM-U-122 | Unavailable action kinds (before their modules) ignored with warning |
| ALM-U-123 | `std.*` templates validate against the standard library |
| ALM-U-124 | Unverified command alarm template |
| ALM-U-125 | Break-glass system alarm template |
| ALM-U-126 | Replayed event records (flag `replayed`) do not raise event-type alarms; state triggers evaluate (T4.02) |
| ALM-U-127 | Rule and override documents round-trip through JSON (every trigger and end mode) (T2.10b) |
| ALM-U-128 | Rule service creates, replaces (version + 1) and deletes rules and updates the engine's index (T2.10b) |
| ALM-U-129 | Rule service refuses invalid rules and duplicate keys with one field error per problem; `validate` saves nothing (T2.10b) |
| ALM-U-130 | Overrides: create, replace, delete, and unknown rule; the engine uses them (T2.10b) |
| ALM-U-131 | Stored rules are loaded at start; a rule that no longer compiles stays stored and does not run (T2.10b) |
| ALM-U-132 | TemplateInstaller creates one rule per wanted template, never modifies or duplicates existing ones (T2.10b) |
| ALM-U-133 | Priority bands persist and restore (T2.10b) |
| ALM-U-134 | System event raises a system alarm in the rule partition, record in WP_SYS (T2.10b) |
| ALM-U-135 | A rule reading `device.overall` (the STA state summary) is evaluated on any property or health change of the device; `device.overall` is the summary in the library names (`"alarm"`, `"normalActive"`…) (T2.16b, found by X-ALM-STA-C-001) |
| ALM-U-136 | Scope preview: count of matching devices, first 50 by name (id, name, type, location); empty and system-only scopes match none (T3.13) |
| ALM-U-137 | Test condition: compiled against the device's type, evaluated with its current values → value + type; compile and evaluation errors as diagnostics; unknown device → `registry.device.not_found` (T3.13) |
| ALM-U-138 | Stored rule read when jsonb moved the `type` discriminators after the other properties (T2.10c, found by ALM-I-002) |
| ALM-U-139 | Active alarms, counters and single alarms read by other threads during raises, acknowledgements, resolves, closes and purges: no error, no alarm missing or twice (T2.10e) |
| ALM-U-140 | A read that started sees the alarms of the partition as they were, whatever changes meanwhile (T2.10e) |
| ALM-U-141 | Live topic: subscribe, resync and filter change while alarms are changed (T2.10e) |
| ALM-U-142 | Rules and overrides listed, read and resolved while they are saved and deleted (T2.10e) |
| ALM-U-143 | Events replayed after a kill, with or without a snapshot, whatever the replay batches: same counts, no alarm record; new events count again (T2.10d) |
| ALM-U-144 | Property changes replayed after a kill neither repeat nor duplicate the alarm of a state rule (T2.10d) |
| ALM-U-145 | Alarms raised by a tick (start delays, absent step) are not raised again after a replay (T2.10d) |
| ALM-U-146 | A transition the log lost is applied exactly once after the replay (T2.10d) |
| ALM-U-147 | Alarms restored from the log are in the next snapshot: a second kill keeps them (T2.10d) |
| ALM-U-148 | A transition applied after the replay runs no command, but is notified (T2.10d, T5.05) |
| ALM-U-149 | A shelved alarm replayed after a kill keeps its end, author, reason and condition, and comes back at its time (T2.10f) |
| ALM-U-150 | A shelving without an end is over at the next tick (T2.10f) |
| ALM-U-151 | The procedure, its version and the answers are restored from the log (T2.10f) |
| ALM-U-152 | System events replayed or delivered again count once, count windows included, with or without a snapshot (T2.10f) |
| ALM-U-153 | A system alarm raised after the last snapshot is restored from `WP_SYS`, with its later transitions (T2.10f) |
| ALM-U-154 | A system event nobody handled raises its alarm once after the replay (T2.10f) |
| ALM-U-155 | A rule does not raise for, or count, replayed events older than itself (T2.10f) |
| ALM-U-157 | A device taken out of the visible scope while its alarm is queued → not sent, nor in the next snapshot (T1.25e) |
| ALM-U-159 | Transitions applied after a replay reach an open list in order, once (T1.25e) |
| ALM-U-164 | Alarms restored by a replay or a stored snapshot reach a list already open: one fresh snapshot per recovery, one for recoveries that wait together (T1.25g) |
| ALM-U-165 | An alarm closed on another node leaves the open list when its partition comes back (T1.25g) |
| ALM-U-166 | System alarms restored from `WP_SYS` reach a list already open, with one fresh snapshot (T1.25g), also those of a partition gained while the node runs (T9.02g) |
| ALM-U-160 | A rule reports every calendar it names, in force and in a draft, holds them while it is saved, and is refused when one is being deleted (T3.02f) |
| ALM-U-161 | A calendar that does not exist is refused in a condition too (T3.02f) |
| ALM-U-162 | A stored rule whose calendar is missing is reported; it runs again when the calendar is back (T3.02f) |
| ALM-U-163 | A reader never sees half an escalation: priority and level change together (T0.20f) |
| ALM-U-168 | A node evaluates the system rules of its own partitions; a gained one, also one lost and gained again, is replayed before it is live; one lost meanwhile is no error (T9.02g) |
| ALM-U-169 | The queued record of a system alarm is dropped when its partition was lost, or lost and gained again, and the next owner's record is applied (T9.02g) |
| ALM-U-170 | A system alarm raised, snapshotted, then acknowledged and raised again here; partition lost and gained again from that older snapshot → the records this node wrote are applied: same state, count and operator (T9.02g) |
| ALM-U-171 | A snapshot replaces the alarms and the checkpoint of a gained partition: an alarm closed on the other node goes (T9.02g) |
| ALM-U-172 | The position of the alarms, in memory and in a stored snapshot, has the sequences of `WP_LOG` and `WP_SYS` (T9.02g, STA §8.3) |
| ALM-U-181 | A rule limited to places compiles against the types found there (T1.25i) |
| ALM-U-182 | A stored rule goes on for the types that have its members and names the others |
| ALM-U-183 | A stored rule with no type left is a problem |
| ALM-U-184 | A device of another type recompiles the rule and reports the type left out |
| ALM-I-001 | Simulator forced door → alarm raised, ack, resolved, auto-closed — records in log and history |
| ALM-I-002 | Restart with open alarms → identical after recovery |
| ALM-I-003 | Kill (no last snapshot) with open alarms of event, count and sequence rules, twice → same alarms, counts and timelines, no duplicate |
| ALM-I-004 | API acknowledge concurrency (two clients) |
| ALM-I-005 | Live topic over SignalR with filters |
| ALM-I-006 | Rule CRUD via API with diagnostics |
| ALM-I-007 | Analog threshold alarm via simulator heat spike |
| ALM-I-008 | Count rule on denied access (simulator scenario) |
| ALM-I-009 | Sequence rule forced-without-grant |
| ALM-I-010 | Load: 1,000 alarms/min flood → console latency < 1 s p95 |
| ALM-I-011 | Default templates present after simulator import |
| ALM-I-012 | Alarm action command opens a door (simulator): `source` target, the alarm-actions identity granted `commands.openable.open`, outcome `succeeded` on the timeline, `openable.opened` in the journal |
| ALM-I-013 | Escalation end-to-end on a real host: a short real-time step (`After` 5 s, not acknowledged) raises the priority and runs the `Escalated` notify action; `alarm.escalated` and `alarm.actionExecuted` on the HIS timeline (the host has no injectable clock) |
| ALM-I-014 | Alarms consumed into HIS history and timeline |
| ALM-I-015 | REST: counters of active alarms (T2.10c) |
| ALM-I-016 | REST: acknowledging an unknown alarm → 404 (T2.10c) |
| ALM-I-017 | REST: a comment appears in the alarm timeline (T2.10c) |
| ALM-I-018 | REST: rule validation reports diagnostics without saving (T2.10c) |
| ALM-I-019 | REST: creating a rule with an empty scope → 400 with diagnostics (T2.10c) |
| ALM-I-020 | REST: alarm endpoints require authentication (T2.10c) |
| ALM-I-021 | Alarm shelved, node killed: still shelved with the same end, then back at its time (T2.10f) |
| ALM-I-022 | System alarm raised, node killed: same alarm, count 1 (T2.10f) |
| ALM-I-023 | Cluster of two nodes: a system event raises each system alarm once, on the node that has its partition (T9.02g) |
| ALM-I-024 | The node with a system alarm goes: the other one has the alarm with its count and state and goes on counting, in both directions (T9.02g) |

## 19. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.09 | §4–§6 | ALM-U-001…ALM-U-035 |
| T2.10 | §7–§9 | ALM-U-036…ALM-U-070, ALM-I-001…ALM-I-010 |
| T2.11 | §10–§13 | ALM-U-071…ALM-U-110 |
| T2.12 | §14–§15 | ALM-U-111…ALM-U-125, ALM-I-011…ALM-I-014 |
| T2.10b | §3, §4, §8 | ALM-U-127…134 (persistence, rule service, templates, REST), ALM-I-001…ALM-I-010 |
| T2.10e | §7.2, §8 (concurrent readers) | ALM-U-139…ALM-U-142 |
| T2.10d | §9 (replay after a kill) | ALM-U-143…ALM-U-148, ALM-I-003 |
| T2.10f | §9 (what a replay restores, system alarms) | ALM-U-149…ALM-U-155, ALM-I-021, ALM-I-022 |
| T9.02g | §9 (system alarms in a cluster), §17 (2645) | ALM-U-168…ALM-U-172, ALM-I-023, ALM-I-024 |
| T3.02f | §4.2 (calendars) | ALM-U-160…ALM-U-162 |
| T1.25i | §4.2 (places) | ALM-U-181…ALM-U-184 |
| T0.20f | §11 (one change per escalation) | ALM-U-163 |
| T1.25g | §9 (open lists after a recovery) | ALM-U-164…ALM-U-166 |
