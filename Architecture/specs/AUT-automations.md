# AUT — Automations (no-code)

| | |
|---|---|
| Spec id | AUT |
| Projects | `src/service/Watchpoint.Automations`, UI `src/ui/packages/configuration/src/automations/` (editor) and `src/ui/packages/operation/src/automations/` (runs panel, operator tasks) |
| Milestone | M8 |
| Tasks | T8.01 (§4–§8), T8.02 (§9–§10) |
| Event id range | 2900–2999 |
| Design docs | [Automations](../../docs/modules/automations.md) |

## 1. Purpose and scope

*When something happens, if conditions hold, do these steps* — configured as a **flow
document** (no code), executed by a durable engine whose run state is persisted step by step in
the event log so that a restart or failover **continues** a run instead of repeating side
effects. Includes operator tasks (ask/confirm/choose), concurrency policies, dry-run testing,
templates, a visual editor (React Flow) and a live runs panel.

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, PIP (subscriber Order 400, partition records, `IPartitionDispatcher`, OnTick), CFG (object type `automations.automation`), EXP (conditions), SCH (schedule triggers, calendars, sun times), CMD (commands with issuer Automation), ALM (raise/update/close, comments; alarm transitions as triggers; action kind `Automation`), NOT (notify), VID (snapshots, bookmarks, show camera), SYN/UIO (show synoptic/camera/popup on workstations via live `Notice`), SCR (call script function, virtual devices), IDN (script identities kind Script), RGT (identity rights), AUD | ALM (Automation action), SYN (automation buttons), SCR (`automations.start`), UIO (manual start, operator tasks) |

## 3. Layout

Log event ids: 2900–2999 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Automations/
├── Contracts/
│   ├── AutomationErrors.cs
│   ├── (with the runs) AutomationRun.cs, RunStatus.cs, IAutomationService.cs (start, cancel, pause, resume, answer task), OperatorTask.cs
├── Internal/
│   ├── Document/AutomationModel.cs (the flow as read), AutomationReader.cs, Fields.cs (JSON pointers of problems), TextTemplate.cs (placeholders)
│   ├── Compile/FlowCompiler.cs (document → executable plan, checks), FlowGraph.cs, TriggerNames.cs (what `trigger` has), SiteTypes.cs, IdentityCheck.cs
│   ├── Configuration/AutomationDocuments.cs (object type, calendar uses), AutomationApplier.cs
│   ├── Triggers/TriggerIndex.cs, AutomationSubscriber.cs (IPartitionSubscriber, Order 400), ScheduleTriggers.cs, MaintenanceTriggers.cs, WebhookTriggers.cs, ScriptEventTriggers.cs
│   ├── Engine/AutomationService.cs (lease), AutomationEngine.cs, StartRules.cs, RunLogic.cs, CommandResults.cs, RunStore.cs, RunJournal.cs (WP_AUT, snapshot), RunState.cs, FlowValues.cs
│   ├── Control/AutomationControl.cs (start by hand, cancel)
│   ├── History/RunHistoryWriter.cs, RunFold.cs, RunHistoryStore.cs, RunRows.cs
│   ├── Tasks/OperatorTaskService.cs
│   ├── Templates/ (flows JSON en/fr/ar)
│   └── Storage/AutomationsDbContext.cs (definitions; run summaries for queries), AutomationStore.cs
├── AutomationsModule.cs, AutomationsLog.cs
```

## 4. Document model (T8.01)

The document is the object `automations.automation` of the configuration (CFG §4); its id and version are those of the
configuration object. Everything the reader does not know is refused, also a misspelt field: a flow never silently leaves
something out.

```jsonc
{
  "key": "door-forced",                               // ^[a-z][a-zA-Z0-9.-]{1,99}$, unique
  "name": { "default": "Door forced", "translations": { "fr": "Porte forcée" } },
  "enabled": true,
  "safety": false,                                    // life safety: goes on during maintenance, its commands go first; §5.1
  "identity": "<user id>",                            // Script user whose rights its steps use (required)
  "location": "<location id>",                        // where it belongs, for automations.view/run/control; optional: the whole site
  "trigger": { "kind": "event", "events": ["doorPosition.forced"], "scope": { "locationsSubtree": ["<location id>"] },
               "condition": "inSchedule('nights')" },
  "concurrency": { "policy": "skipIfRunning", "key": "{{trigger.location}}" },   // parallel | queue | skipIfRunning | replace; optional key per value; maxParallel 1–20
  "variables": [ { "name": "failures", "type": "int", "initial": 0 } ],          // bool | int | decimal | string
  "nodes": [
    { "id": "unlock", "type": "command", "target": { "selector": { "locationsSubtree": ["{{trigger.location}}"], "types": ["ac.door"] } },
      "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "verified", "timeout": "PT15S",
      "onFailure": "continue", "outputs": { "failed": "failures" }, "position": { "x": 10, "y": 20 } },
    { "id": "check", "type": "if", "condition": "vars.failures > 0" },
    { "id": "failed", "type": "end", "status": "failed", "message": "{{vars.failures}} doors" }
  ],
  "edges": [ { "from": "unlock", "to": "check" }, { "from": "check", "to": "failed", "branch": "then" } ],
  "failurePolicy": "stop",                            // stop (default) | continue | stopAndAlarm (raises the system alarm "Automation … failed", §7.7)
  "limits": { "maxDuration": "PT1H", "maxSteps": 500, "maxStartAge": "PT60S", "maxStartsPerMinute": 60 }   // these are the defaults
}
```

| Part | Rule |
|---|---|
| `scope`, `selector` | `devices`, `locationsSubtree`, `types`, `categories`, `servers`, `tagsAll`, `tagsAny`, as in alarm rules (ALM §4.1): values of a list are ORed, lists ANDed. Ids are full UUIDs; in the target of a step one may be a placeholder, in a trigger never |
| Node ids, variables, branches | `^[a-z][a-zA-Z0-9]{0,31}$`, so that expressions can name them. `position` is the editor's |
| Steps that hold others | `repeat` and `try` have `body: { nodes, edges }`, `parallel` has `branches: [ { name, nodes, edges } ]`, 1 to 10. Each is a flow of its own, by the rules of `edges`; an edge never leads into or out of it. Step ids are unique in the whole document; at most 5 levels |
| `edges` | One first step (nothing leads to it), one next step per outcome, no way back (`repeat` holds its steps itself). A step without a next one ends the run as succeeded; ways may meet again |
| `limits.maxStartAge` | The oldest start that still runs, 1 s to 15 min: a door that opens ten minutes after its reason is a danger. An older start is recorded as `skipped` |
| `limits.maxStartsPerMinute` | 1 to 600; there is one more limit for the whole site (§7.2) |


### 4.1 Block catalogue

| Category | Blocks (type) |
|---|---|
| Triggers | `event` (event path + scope + payload filters), `scriptEvent` (`events`: `script.<key>.<name>`, `condition`; no scope; §6), `property` (device/scope + property + condition, edge `becomesTrue`), `alarm` (transition raised/acknowledged/resolved/closed/escalated; rule, priority range, scope), `commandResult` (command, outcome), `schedule` (`when`: `cron`, `calendar` with `edge`, or `sun` with `event`, `offset`, `latitude`, `longitude`; §6), `manual` (with typed parameters; from synoptic button, alarm procedure, menu), `called` (by another automation or an alarm, typed `parameters`; §7.8), `webhook` (by another system, typed `parameters`; member `request`: the id of the sender; §6), `maintenance` (`changes`: started/ended; §6) |
| Conditions | `if` (`condition`: an expression, branches `then`/`else`; the groups of the editor are written as one expression), `switch` (`value`: an expression; `cases` with `branch` and `equals`; else `default`) |
| Actions | `command` (`target` `deviceId` or `selector`; await `accepted|completed|verified`; outputs `succeeded`/`failed`/`total` counts), `raiseAlarm` (`text`, `priority`, `deviceId`; output `alarm`), `updateAlarm` (`alarm`, `priority`, `comment`), `comment` (`alarm`, `text`), `closeAlarm` (`alarm`, `report`), `notify` (`recipients`, `channels`, `subject`, `text`, `priority`): §7.7, `showOnScreens` (`cameras` or `camerasOf`, `text`, `to`, `duration`; output `reached`; a plan: #860), `snapshot` (`cameras` or `camerasOf`, `alarm`; outputs `taken`, `failed`), `bookmark` (`cameras` or `camerasOf`, `text`; outputs `marked`, `failed`): §7.9, `setVirtual` (virtual device property, SCR), `startAutomation` (`automationId`, `parameters`, `await` `started|finished`, `timeout`; output `run`): §7.8, `callScript` (function, typed args, result into variable), `setVariable` (`variable`, `value`: an expression). `http` is left out for now (decision T8.01) |
| Flow | `end` (`status` succeeded/failed, `message`), `wait` (`duration`, shorter than `maxDuration`), `waitUntil` (`condition` + `timeout` → branches `met`/`timeout`), `repeat` (`count` ≤ 100, `body`), `parallel` (`branches`, `join` all/any), `try` (`body` → branches `done`/`failed`); what they do: §7.1b |
| Operator | `askOperator` (audience users/groups/workstations; kind confirm/choose/text; text localized; timeout + default; outputs `answer`, `answered`, `answeredBy`): §7.4 |

**What runs today.** The triggers `event`, `scriptEvent`, `property`, `alarm`, `commandResult`, `schedule`, `maintenance`, `manual`, `called`, `webhook` and the steps `command`, `raiseAlarm`, `updateAlarm`, `comment`,
`closeAlarm`, `notify`, `askOperator`, `showOnScreens`, `snapshot`, `bookmark`, `startAutomation`, `if`, `switch`, `setVariable`, `wait`, `waitUntil`, `repeat`, `parallel`, `try`, `end` can be published. Every other one of the table is refused with `aut.block.not_available`, so that nobody publishes
a flow of which a part would silently not run. The step `callScript`, and the action *Script* of an alarm rule, are issue #1026.

Expressions (EXP) and placeholders `{{…}}` name the same things; a placeholder is a name, never an expression. A text that is nothing but
one placeholder keeps the type of its value.

| Name | Members |
|---|---|
| `trigger` | `time`; from a device `device`, `deviceName`, `type`, `location` (ids as text); `event` and `scriptEvent`: `event`, `severity`, `payload.<field>` (the fields the script declares); `alarm`: `alarm`, `transition`, `rule`, `ruleKey`, `priority`; `commandResult`: `command`, `commandId`, `outcome`; `manual`: `user`, `parameters.<name>`; `called`: `caller` (key of the automation or alarm rule), `callerRun`, `alarm` (when an alarm started it), `parameters.<name>`; `webhook`: `request` (the id of the sender, else empty), `parameters.<name>`; `schedule`: `edge` (`start`/`end`) of a calendar, `time` is the planned time; `maintenance`: `change` (`started`/`ended`), `period`, `wholeSite` |
| `vars` | The variables |
| `steps.<id>` | `succeeded`, `failed`, `total` of a command step, `alarm` (id as text) of a `raiseAlarm` step, `answer`, `answered`, `answeredBy` of an `askOperator` step, the counts of a step with cameras (§7.9), that may have run **before** (not one of another branch) |
| `device` | The device of the trigger as it is now, in expressions only; not with `scriptEvent`, `manual`, `called`, `webhook`, `schedule`, `maintenance`. In the condition of a `property` trigger it is what is watched |

`now`, `inSchedule("key")` and the functions of EXP §4.4 are there too. A member that does not exist is an error, not an empty value.

## 5. Compilation and validation (T8.01)

`FlowCompiler` runs when a draft is checked, when it is published and when automations are loaded. Its problems are data with the JSON
pointer of the field (CFG §5):

- **Document**: every field known, of the right form and within its bounds; key unique, also within the draft.
- **Flow**: a first step, no way back, branches that the step has (§4).
- **What it names**: events and commands exist on the device types of the scope or target; references to devices, places, tags, rules and
  the user are checked by CFG, so none of them is deleted while an automation uses it; calendars exist, and the module reports their use
  (SCH §7). A target that selects no device now is a warning, one with devices that lack the command too.
- **Expressions and placeholders**: names, types of variables, outputs and switch cases.
- **Attributes that do not fit** (T2.08d): a **published** automation, also an earlier version a run is on, that compiles only with the attributes of an expression unchecked
  (EXP §4.5) goes on exactly as before and is reported (2932, warning `aut.expression.attributes_unchecked`). A draft that keeps the text of such an expression gets the same
  warning, also in a dry run, and can be published; a rollback brings back any earlier text that way. A changed or new expression is refused, and so is another change that makes
  a right one wrong.
- **Arguments** of commands against the parameter schema (MOD §4.3). Where a value is a placeholder, its type is checked now and the value
  when the command is sent.

### 5.1 Rights

Every command is authorised again when it is sent (CMD §5). Publishing checks what can be known before, against the rights in force:

| Rule | Problem |
|---|---|
| The identity is an existing, enabled user of the kind Script, valid now | `aut.identity.unusable` |
| Whoever publishes holds every right of the identity (RGT §10, `IRightsDelegation`): nobody gets more by letting a robot act. An unknown publisher is refused | `aut.identity.not_delegable` |
| The identity has the right for each command on every device the target selects now, and may see the devices a selector finds (CMD leaves out the others) | `aut.identity.missing_rights`, with how many and which. A warning when a placeholder decides which device it will be and the right is there for some |
| A right with a calendar holds only at certain times | `aut.identity.rights_by_calendar` (warning) |
| A command that needs a second person (`RequireFourEyes` on a device the target can reach, also through a placeholder) cannot be published: there is no approval step yet, and no way around it | `aut.command.approval_required` |
| **What starts it** can be passed on by the flow, so the identity needs the right to see it: `operate.devices.view` on every device of the trigger's scope, and `alarms.view` for an alarm, with every priority the trigger lets through (`minPriority`, `maxPriority`); asked again at each start for the priority of the alarm. An event of a script: `admin.systemEvents.view`, asked again at each start. When only the priorities are the reason, the problem names those the identity sees (`aut.identity.priorities`, args `min`, `max`). Personal fields of an event are left out for an identity without `operate.personalData.view` | `aut.identity.missing_rights` at `/trigger` |
| **Steps on alarms** (ALM §7.3): `alarms.view` for the place and the priority of an alarm it raises; for `closeAlarm` `alarms.close` and `alarms.acknowledge`; for a comment `alarms.comment`; for a priority `alarms.acknowledge` (more urgent) or `alarms.close` (less urgent). Checked on the device the step names, or on those of the trigger; every right is asked again when the step runs | `aut.identity.missing_rights`, a warning when only a run can tell |
| **Steps with cameras** (§7.9): `video.live` on each camera for `snapshot` and `showOnScreens`, `video.playback` for `bookmark`; `automations.showOnScreens` for `showOnScreens`. Asked again when the step runs | `aut.identity.missing_rights`, a warning when only a run can tell which device it is; `aut.step.no_camera` (warning) when no camera is linked |
| `safety` needs `commands.priority.critical` of the **identity**, at the publish and in every run. The publisher has it too, because they hold every right of the identity; the automation goes on when that person leaves | `aut.safety.not_allowed` |
| **Step-up** (CFG §7.1): publishing needs a fresh proof when a step can send a command of critical risk, when the right of the identity asks for it, or with `safety`. A placeholder in an argument counts as its most dangerous value | `identity.stepup.required` |

An automation that is **not enabled** gets these as warnings and needs no proof: switching one off must never fail for want of a right.

### 5.2 Automations that start each other

Checked with the documents of all automations as they will be after the draft (`AutomationCalls`):

| Check | Problem |
|---|---|
| The other one starts by a call | `aut.call.not_called` |
| What the step gives is what the other one takes: required, known, of the type | `common.value.required`, `common.value.not_allowed`, `aut.expression.type` at `/parameters/<name>` |
| The other one is on | `aut.call.disabled` (warning) |
| **No circle**, directly or through others, and at most 5 in a row, as at the start (§7.2) | `aut.call.circle`, `aut.call.too_deep`, with the names in their order |
| The identity has `automations.run` for the whole place of the other one | `aut.identity.missing_rights` |
| An automation that others start still takes what they give; they can change in the same draft | `aut.call.breaks_caller` |
| Alarm rules and procedures that start this one still can: it is on, is started in that way, and takes what they give. Asked through the host (`IAutomationStarters`), as they will be after the draft, rules that are off included | `aut.call.breaks_alarms` (warning, with `references`: who may not see alarm rules is told how many) |

- An automation that another one starts is not deleted (reference).
- `automations.run` is a right of the identity as every other: whoever publishes must hold it too, for the same place (`aut.identity.not_delegable`, §5.1). Nobody
  reaches through an identity an automation they could not start themselves.
- Automations give nothing back but whether they succeeded.
- **A proof**: whoever publishes an automation, or starts it by hand, needs one when it, or anything it starts over any number of automations, needs one (§5.1).

## 6. Triggers (T8.01)

- `AutomationSubscriber` (PIP partition subscriber, Order 400, after STA, CMD and ALM) looks each record up in the `TriggerIndex` (event path,
  property, alarm change, outcome of a command) and evaluates scope and condition **with the time of the record**.
- A match writes **`automation.startRequested`** as a follow-up in the partition of the device: `{ automation, version, at, trigger, cause? }`.
  Its id is made from the automation and the trigger record, and is the id of the run. So a record that is looked at twice (a replay after a
  stop, another node) asks for the same run, and the log keeps it once (PIP §7.4). `cause` is the run whose command led to the record.
- **Nothing is remembered between records.** How far a partition was looked at is stored with the snapshots (consumer `automations`); after a
  stop the records behind it are looked at again, and a match whose request was not written is found then. The age of the start decides
  whether it still runs (§4, `maxStartAge`).
- **A record from before the publish of a version does not start it** (`published_at`): after a stop, records are looked at again with the
  automations of now.
- **`property` starts when its condition becomes true**: it holds with the new value of the record and did not hold with the value before
  (`prev`). A first value is no change, nor is one that only changes its quality. So the first value after none starts nothing; none comes only from clearing personal data. The condition must name a property
  (`aut.trigger.no_property`); a lost connection starts through an alarm.
- **The states are those after a whole batch** (PIP §7.3). For each record the subscriber puts back what the device's properties were at its
  moment, from `prev` of the later records of the batch; otherwise a condition on two properties would start twice, or not at all, depending
  on how records are batched. Health and place are not put back. If the snapshot of this consumer is older than that of the state, the
  records between the two are looked at with later states; that needs a failed snapshot write before the stop.
- An event a remote host sent long after it happened (`replayed`) starts nothing, as for alarms.
- **`scriptEvent`**: `{ events: ["script.<key>.<name>"], condition? }`, an event that a script emits (SCR §7 *Events*). It has no device and stands in `WP_SYS`, so no partition subscriber sees it: the node
  that runs the automations follows `WP_SYS` and writes the request into `WP_AUT`. The id of the run comes from the automation and the record, so nothing runs twice.
  - After a takeover it reads the events of the last 15 min again, as old as the oldest start that may run; what had its run has none again, and `maxStartAge` decides about the others. **Limit**: an event in the
    moment between a publish and the node having read it can start nothing.
  - Published is only what a script declares, in force or in the same draft (`aut.trigger.event_unknown`). The other way round, a script cannot take away an event that an automation uses (`scr.event.in_use`, SCR §7 *Events*).
  - Personal fields are left out for an identity without `operate.personalData.view` for the whole site: such an event has no place.
  - The editor shows it as it is written and keeps it; a form comes with the screens for scripts (T8.05).
- Which run follows from a request, and the engine: §7.
- **`schedule`**: `{ when: "cron", cron: "0 18 * * 1-5" }`, `{ when: "calendar", calendar, edge: "start" | "end" | "both" }` or
  `{ when: "sun", event: "sunrise" | "sunset", offset?, latitude, longitude }` (offset at most 12 h either way).
  - Cron is in the time zone of the site. The hour that comes twice in autumn counts once for a fixed time; a time in the hour that is missing in spring
    runs right after it. The document has the coordinates itself, also when a place has some (REG §4): what runs
    stays what was published, and a place that is moved or deleted stops nothing. The editor fills in the point of the place (T8.02).
  - Times that never come (30 February, sunrise at a pole) are refused: `aut.trigger.never`.
  - The node that fires the time triggers of the site (SCH §5) writes the request into `WP_AUT`, as for a start by hand. The id of the run comes from the
    automation and the planned time, so a takeover or a second node that fires the same time again starts it once.
  - **No catching up.** After a stop only the last time that was missed is asked for, and it runs only when it is not older than `maxStartAge`. Otherwise it
    is in the list of runs as `skipped` (`aut.start.too_old`) with its planned time; how many there were before it, and since when, is in the log (2918).
  - A time before the version in force was published starts nothing: the automation was off then, or had other times.
- **`maintenance`**: `{ changes: ["started", "ended"] }`. An automation with a place starts for periods of the whole site, of its place, of a place around it or
  in it; one without a place for every period. An extended period starts nothing.
  - The node that runs the automations looks at the periods when one changes and when it takes over, 15 min back. **Limit**: a period that started or ended
    longer before a takeover starts nothing, and nothing says so; for that, no node ran the automations in all that time. The id of the run comes from the
    automation, the period and the change.
  - An automation the period pauses is not started by it (`aut.start.maintenance`, §7.5); one with `safety` is, and so is every one when the period ends.
- **By hand**: `POST /api/v1/automations/{id}/start { parameters, stepUpToken?, clientKey? }` on any node → `202 { run }`. It writes the same
  `automation.startRequested`, with `by` and `clientKey`, into `WP_AUT`; the engine decides by the rules of §7.2, and the answer is in the run
  (§7.6): such a start that does not run is always recorded by itself, never only counted.
  - Right: `automations.run` for the whole place of the automation (§10). The steps act as the identity, not as who starts it: whoever published
    it has let it act (§5.1).
  - **No way around the checks of the publish**: an automation that is off cannot be started (it was published without them), and one whose publish
    needs a proof (§5.1) needs a fresh one for every start. A proof is used up, together with those of commands (CMD §5).
  - Every parameter is checked against its declaration; an unknown one is refused, one that is left out is empty in the flow. Texts have at most
    1,000 characters.
  - `clientKey` (at most 64 characters): the same user, automation and key within 20 minutes is the same start, on every node. The first record of
    the log counts.
- Called by another automation, an alarm or a script: §7.8.
- **Webhook**: `POST /api/v1/automations/hooks/{id}` (the id of the automation), a JSON object of at most 64 KB, without sign-in.
  - **Signature**: header `X-Watchpoint-Signature: t=<unix seconds>,v1=<hex>`, HMAC-SHA256 with the secret of the hook over `<t>.<body>`, the bytes as they
    are sent. At most 5 minutes old, or as much ahead. There is no shared token; systems that cannot sign: issue #696.
  - **The same event once**: the same signed request is one start for as long as it is taken at all. So two events with the same content in the same second would be one:
    a sender that has an id for its events puts it in the header, `t=…,id=<id>,v1=…` (1–64 of `A–Z a–z 0–9 _ -`), and signs `<t>.<id>.<body>`. Then the id alone says which event it
    is: sent again, also with a new time or another body, it is the same start, for as long as the run is in the history.
    The id names the event, never a person: it can be in the message of a run (`trigger.request`), which is kept.
  - **Secret**: `POST …/{id}/hook-secret` makes it (32 random bytes) and shows it once; it is kept in SEC. Another one takes the place of the old one at once. Who makes it can
    start the automation from outside, so it needs `automations.run` for the place of the automation too, and always a fresh proof; only on the desktop, as everything that changes the configuration (API §5.3); audit `automations.hookSecretMade`. It
    is not in the document, and is deleted with the automation.
  - **Parameters**: the members of the body that are declared are checked as for a start by hand; others are left out, because other systems send more than is wanted. A
    wrong one is refused with its place in the body.
  - **Refusals**: no such automation, another trigger, off, cannot run, no secret, too old, wrong signature: always the same 401 (`common.unauthenticated`); the reason is in the
    log (2919). Accepted is 202 without a body: what became of it is in the list of runs.
  - **Limits**: 60 signed requests a minute for each hook on each node (429); only signed ones count, so nobody else can use them up. Before the signature is looked at, the
    limits of the API for each address count (API §4.2), and after it those of the automation (§7.2).

## 7. Engine (T8.01)

### 7.1 Run lifecycle and persistence

**One node runs the automations of the site**: the one that holds the lease `automations` (CLU §5). It reads the requests from `WP_LOG`, and
the results of the commands too (`corr.automationRun`), whichever node runs the device. What a run does is in a stream of its own, `WP_AUT`
(PIP §5.1), as JSON; a record is written before what it says counts:

| Record | Meaning |
|---|---|
| `automation.startRequested { automation, version, at, trigger, by, clientKey }` | somebody starts it by hand (§6), on any node |
| `automation.cancelRequested { run, by }` | somebody ends a run or a start that waits (§7.6), on any node |
| `automation.runStarted { start, vars, first, request }` | it runs: `start` has the run, automation, version, trigger, key and chain; `request` is the sequence of the request |
| `automation.runQueued { start, request }` | it waits for another run (§7.2) |
| `automation.startSkipped { automation, reason, request, at, count, run?, version?, trigger? }` | it does not run (§7.2) |
| `automation.stepStarted { run, number, step, log, system, strand?, until?, opens? }` | before a step sends a command (from where to look for its records), waits (until when) or goes through flows it holds (`opens`: their first steps). `strand` is the flow the step is in: none for that of the automation, else the step that holds it, with `/branch` in a `parallel` |
| `automation.roundStarted { run, strand, round, first }` | a `repeat` begins once more |
| `automation.runHeld { run, by? }` / `automation.runResumed { run, by? }` | no step begins until it is resumed (§7.5); without `by`: maintenance |
| `automation.commandSent { run, number, command }` | the command service took it: command or group, number of devices |
| `automation.screensShown { run, number, automation, text, cameras, to, at, until, reached }` | something is shown on screens (§7.9) |
| `automation.stepCompleted { run, number, step, next, branch, error, vars, results, strand?, stopped?, cause? }` | the step is done; `stopped`: the steps in the flows it held that end with it, `cause`: the one of them that failed |
| `automation.runFinished { run, status, error, message, step }` | `succeeded`, `failed`, `cancelled`, `timedOut` |
| `automation.requestsRead { request, generation }` | how far the requests were read, every 5 min when no start says it |

- **Every node keeps the runs** (`RunStore`), so the next engine has them at once, also without the database. A record that does not follow
  from the state is left out, by the same rule on every node: when two engines write for a moment, the first record counts, and the fixed
  command keys (§7.1a) keep everything from being done twice.
- **Snapshot** (`wp_automations.engine`, every minute): a node that starts goes on from it. One that a version with another `format` wrote is not read; the runs come
  from the log then. So a run may wait longer than the stream keeps its
  records. Without the database the automations go on.
- **Versions**: a run stays on the version it started with, also when another one is published. `wp_automations.versions` keeps a replaced
  version as long as a run is on it, and a day at least.
- **After a takeover** the engine reads `WP_LOG` up to its end of that moment, then goes on with the runs. A step under way:
  - its command is in the log → the step goes on with it, and with the result it had meanwhile;
  - never recorded → `aut.step.outcome_unknown` and the failure policy; the engine waits 2 s first, for one that has just lost the lease. Only
    a `safety` automation sends it, while the start is not older than `maxStartAge`.
- **Requests from before the takeover** go through the same rules, so one that is older than `maxStartAge` is recorded as skipped, never run late.
- **The log of the runs is lost, restored, or was full** (it dropped records after the snapshot): what the runs did last is not known. Every run
  and waiting start from before that is ended with `aut.run.interrupted`; the system event `automations.runsInterrupted` says how many and names
  the automations. Nothing starts again by itself. When `WP_LOG` was replaced (PIP §5.6), requests from before that are not new and start nothing.
- **Without the log** nothing goes on: the engine waits for it and writes the same record again.
- **Before every step** the identity is checked: disabled, deleted or out of its dates → the run ends with `aut.identity.unusable`. An automation
  that was switched off lets its runs end; a deleted one cancels them at the next step (`aut.run.automation_deleted`).
- **`safety` whose identity lost `commands.priority.critical`**: the run goes on, its commands with normal priority; a health warning (§11).
- **Personal data.** The trigger can carry personal fields of an event (§5.1), and a flow can copy them. Personal members of a **property** (MOD §4.6) follow the same right,
  `operate.personalData.view` of the identity for the device: without it they are **not known** in the start, in conditions and in texts, as if the system had not reported
  them, and never a text `"•••"` that a condition could compare with. `WP_AUT` keeps its records as long as
  `WP_LOG` (`Log:Retention`), so the window that an export or erase states (HIS §12) holds for both. The snapshot has the values of open runs
  only, 14 days at most (`maxDuration`, and the time it was held, 7 days each). The history of the runs (§7.6) has no values that can be personal.

### 7.1a The rules of a run

`RunLogic` has no clock, log or device: from the state of a run follows one move, and the same state gives the same move. `RunState.After`
applies what happened, the same live, after a restart and on another node.

- `if` and `switch`: an unknown value is not true; an expression that fails (such as a division by zero) ends the run as failed, whatever the
  failure policy says, because there is no branch to take.
- `setVariable`: a variable keeps its type and never becomes unknown (`aut.step.value_unknown`); then the failure policy decides.
- `command`: the step fails when one device did not do it. `onFailure` decides, else the failure policy. Its counts go on either way. A
  placeholder in the target that gives no id fails the step (`aut.step.target_invalid`); leaving that filter out would reach more devices.
- The **command key** is `aut:<run>:<number of the step in the run>`: the same however often the run is taken up, another one for every step.
- The reason of a command is that of the step, else the name of the automation (critical commands need one, CMD §5).
- `maxSteps` ends the run as failed, `maxDuration` as timed out, both with `aut.limits.exceeded`. Every round of a `repeat` counts its steps.

### 7.1b Steps that wait and steps that hold others

- **`wait`**: its end is a time in the record, so a restart or takeover does not begin it again.
- **`waitUntil`**: the condition is looked at every second, with the values and the state of that moment. What holds for less than that can be missed. A value
  that is not known (no state, connection lost) is never true. An expression that fails is a failed step.
- **`repeat`**: one round after the other. After it, `steps.<id>` has the counts of the last round.
- **`parallel`**: its ways run at the same time and share the variables; what one of them counted is known after the step, not in the others. `all`: it is
  done when every way came to its end. `any`: with the first one. The others end then (`aut.step.stopped`): their waits stop, no step of theirs begins, and **a
  command they sent already is not taken back**.
- **`try`**: a failure inside that would end the run leads to `failed`, with its error; what is under way in it ends as in `any`. The nearest `try` around the
  step counts. It does not catch the limits of the run, an `end` with `failed`, or a run that is ended from outside.
- An `end` ends the run, wherever it stands.
- **A target that another way changed**: a step under way waits for the command it sent, whatever its target would be now. When a new node cannot tell whether it
  was sent, and the target can no longer be made, the outcome is unknown (§7.1), also for `safety`.
- One refused command does not say which step asked for it. When a node takes a run over with several commands in this state, their outcome is unknown (§7.1).

### 7.2 Which start runs

In this order; a start that does not run is recorded with the reason. Of one automation and reason, the first 10 within a minute are recorded one
by one, the others as one record with their number, so that a storm does not fill the log.

| Rule | Reason |
|---|---|
| The automation is there and on, and its version can run. When the start names a version this node has not read yet, because it was published a moment ago, it is read first. Known limit: when the database does not answer at that very moment, the start is skipped all the same (log 2913) | `aut.run.automation_deleted`, `aut.start.disabled`, `aut.run.version_gone` |
| The identity can be used and may see what starts the automation (§5.1) | `aut.identity.unusable`, `aut.identity.missing_rights` |
| The reason is not older than `maxStartAge` | `aut.start.too_old` |
| **No loop**: a run whose command led to the start hands on its chain of automations. One that is in the chain already does not start again, and no chain is longer than 5 | `aut.start.loop` |
| `maxStartsPerMinute` of the automation | `aut.start.rate_limit` |
| Limits of the site: `Automations:MaxRunning` (200) runs at once, `Automations:MaxStartsPerMinute` (600). They do not hold back a `safety` automation: others that are busy must not keep doors shut | `aut.start.site_limit` |
| Concurrency, per value of `key`: `parallel` up to `maxParallel`; `skipIfRunning`; `queue`: one after the other, at most 50 wait, the oldest is dropped; `replace`: the running one is cancelled (`aut.run.replaced`), what it sent is not taken back | `aut.start.parallel_limit`, `aut.start.running`, `aut.start.queue_full` |

A start that waits in the queue does not get too old: its age was checked when it came. Whether the automation is on and its identity can be used
is checked again when its turn comes.

### 7.3 Steps that send commands

- The step sends through CMD with the issuer `Automation` and its own key, and waits for what `await` says, `timeout` at most. Every device that
  has not answered by then failed (`aut.step.timed_out`).
- The command service refuses it → the step fails with that code. A device of another node: CMD asks that node (CMD §6.2). Nobody confirms it, or the
  log does not answer → the engine asks again every 500 ms with the same key, until the time of the step is over.
- A group: the devices that did not do it are counted; one is enough for the step to have failed (§7.1a).

### 7.4 Operator tasks

`askOperator` asks people something and waits for the first answer.

| Field | |
|---|---|
| `audience` | `users`, `groups`, `workstations`: whoever is in one of them **and** has `automations.answer`. An administrator is asked only when they are in it |
| `kind` | `confirm` (`yes`, `no`), `choose` (`options`: up to 10 with `key` and `label`), `text` (up to 500 characters) |
| `text` | `default` and `translations`, with placeholders. The values are those of the moment it is asked |
| `timeout`, `default` | 1 s to 7 days, less than `limits.maxDuration`. Then `default` is the answer; without one the step fails (`aut.step.not_answered`, `onFailure`) |

After it, `steps.<id>` has `answer`, `answered` (false for the default) and `answeredBy` (a name, empty for the default).

- **Log.** `automation.stepStarted` has the question with its values, so every node can show it; there is no table. `automation.taskAnswered` is written by the node of the
  person. The first one in the log counts, also over a takeover, while the run is held and when nobody runs the automations at the moment. An answer that is in the log
  counts even when the engine finds the time over a moment later: its own decision is left out then.
- **API.** `GET /automation-tasks`: the open questions for whoever asks. `POST /automation-tasks/{run}/{number}/answer`: 204 when this answer counts;
  409 `aut.task.over` when the question is not open, and just the same when it is not for them: they do not learn that it exists.
- **What is kept.** Audit `automations.answered` with run, step and answer; of a `text` only that there was one. The message at the end of a run is left out of the history when it has a written
  answer, a name or a variable of such a run (§7.6).
- **Live** (`automationRuns` topic, desktop and web) comes with the interface (T8.02), mobile in M10. Tasks appear there in the runs panel and in the details of the
  alarm that started the run; the list has the device and the alarm.

### 7.5 Pause, maintenance and licence

- **A run that is held** ends the steps under way, also one that waits for a command; no other step begins. Its time does not count for `maxDuration`.
- **By hand** (`automations.control`): `pause` and `resume`, from any node. Whoever resumes it decides whether its reason still holds, so the detail says since when it
  stands and which steps come next. After 7 days in all it ends (`aut.run.held_too_long`), with the event
  below: nobody may forget one for ever.
- **Maintenance** with `PauseNonSafetyAutomations`, for the whole site or a location the automation is in (one without a place: the whole site only):
  - starts do not run (`aut.start.maintenance`);
  - a run is held from the moment its next step would begin. One that waits through the whole maintenance was never held;
  - at the end it goes on, **unless it stood longer than its `maxStartAge`**: then it is ended (`aut.run.maintenance`), because a door must not open hours after its
    reason. The system event `automations.runNotResumed` names it, how many steps it had begun and which one comes next: a run that is half done must be seen. When
    somebody holds it as well, it stays held, and they decide;
  - `safety` automations go on.
- Scripting-related blocks (`callScript`) require `opt.scripting` (LIC) where the edition lacks it (validation error).

### 7.6 Ending runs, and their history

- **Cancel** (`automations.control` for the whole place of the automation): any node writes the request, the engine ends the run as `cancelled`
  (`aut.run.cancelled`) at once, also while it waits for a command. What was sent is not taken back. A start that waits does not run. While no node
  runs the automations, starts and cancels stay in the log and the next engine does them.
- **History**: the node with the lease copies `WP_AUT` into `wp_automations.runs` and `run_steps`, with its place in the log in the same
  transaction; so nothing is there twice, and a log that was replaced is read again from its beginning. The engine does not wait for it: without
  the database the automations go on and the rows follow (log 2914).
- **What it has**: automation, version, status, kind of trigger with the ids of device, alarm or command, who started and who ended it, times, error;
  of each step the way it took, error, times, command and counts. **Not** the values of triggers, parameters and variables; the message of the flow only
  when it cannot hold any of them (`messageLeftOut` says so). The event in the history (HIS) shows them to who may see them, for as long as it is kept.
- **Kept** 90 days after the end (`Automations:HistoryDays`). A row without an end whose run no node knows any more (30 min after its start) gets
  `aut.run.interrupted`.
- **A person's data** (HIS §12): a search, export or erase is about somebody the access system names, and nothing of them is here. `started_by` and
  `cancelled_by` are operators, that is staff, as in alarms and commands: those requests do not reach them, and the row goes after its 90 days.
- The lists stay readable while a node cannot confirm the sessions (`.OperationRead()`, API §4); starting and ending do not.
- **Audit**: `automations.started`, `automations.cancelled`, `automations.held`, `automations.resumed`, `automations.answered` (§7.4) and `automations.hookSecretMade` (§6), with the run and who did it, without the values: the audit is never erased.

### 7.7 Alarms and messages

The steps go through `IAutomationEffects` (the host connects it to ALM and NOT) with the identity of the automation.

- **Once.** Each request has an id made from the run and the number of the step, so it can be asked again: after a lost answer, and by the next engine
  for a step that was under way. An alarm that exists is not raised again (ALM §7.4), a message with a known id is not sent again (NOT §4), an action on an
  alarm is remembered for 10 minutes (PIP §8.3); after that a priority or an end that is there already changes nothing, and a comment has the same record id.
- **How long.** Asked every 500 ms for 30 s, by each engine. No answer until then: `aut.step.effect_unknown` when it may have been done, else the reason. A refusal
  is not asked again. `alarms.not_found` is asked for 5 s: another node may have raised the alarm just now.
- **`raiseAlarm`**: a new alarm each time, on a device or, without `deviceId`, a system alarm. The identity must be able to see it, place and priority; there is no right
  of its own to raise alarms. It stays active until somebody or `closeAlarm` closes it.
- **How many**: 20 alarms within a minute for each automation (`Automations:MaxAlarmsPerMinute`), whatever starts it or repeats the step. From then on they are counted in its last
  alarm that is at least as urgent, with their text in its timeline; without one, or when that one is closed, the alarm is raised. So a flood of one automation cannot bury the other alarms, and nothing urgent
  hides behind something that is not (log 2917). The next engine counts from the beginning. Messages have the quota of their channel (NOT).
- **`closeAlarm`** acknowledges the alarm too when nobody has. One that is closed already is fine. An alarm whose condition still holds is refused, unless its rule
  allows it, and so is one that lacks its report or answers of its procedure.
- **`notify`** names users, groups, contacts and rosters, no addresses: those would need `config.notifications.edit` of whoever is asked for. The recipients are part of
  what is published, as in alarm rules; what the text passes on is what the identity may see (§5.1). Nobody can be reached: `aut.step.nobody_notified`.
- A text is at most 200 characters (alarm, subject), 2,000 (comment, report) or 4,000 (message); the rest is cut off. An empty one fails the step (`aut.step.text_empty`).
- **`stopAndAlarm`**: when a run ends as `failed` or `timedOut`, also through an `end` step, the alarm "Automation … failed" is raised first (priority 300, with `safety` 100),
  then the run ends. A node that stops in between raises it again: the same one. When it cannot be raised within 30 s the run ends all the same (log 2916). A run
  that is cancelled raises none. The failures of one automation are one alarm while it is open.
- **No circle.** The records of what a run does to alarms name the run, so an automation that starts from its own alarm is a loop like one through commands (§7.2).

### 7.8 Starting another automation

- `startAutomation` writes the request into `WP_AUT`, with the run as its cause: the rule against loops (§7.2) and all other rules of a start hold for it. The id of
  the new run comes from the step, so the next engine finds it and starts none twice.
- **`await: started`** (default): the step is done when the other one runs or has its place in the queue. **`finished`**: it waits for the end, `timeout` at most
  (default 5 min, shorter than `maxDuration`). The other one is not ended with the step, nor with the run that started it.
- The step fails with the reason why the other one did not start (§7.2), with `aut.call.failed` when it waited and the other one did not succeed, with
  `aut.step.timed_out`, or with `aut.call.not_called`, `aut.call.parameters`, `aut.identity.missing_rights` when the other one is not what it was at the publish.
- The other one acts as its own identity. Its run says which run started it (`callerRun`).
- **From outside** (`IAutomationStarts`): the action of an alarm rule starts a `called` automation, as an identity with `automations.run`, with a reason that gives the
  id of the run (ALM §14). The step of a procedure is a start by hand of a `manual` one (ALM §12).
- **By a script** (SCR §7 *Automations*): a `called` automation too, with `automations.run` of the identity of the script; `caller` is `script.<key>`. It is in the audit as `automations.started`, done by the script,
  with the run, the run of the script and its identity.
- **The script behind it**: a run that a script started, or an event or alarm that came from one, keeps that cause (`corr.script`, PIP §5.2, as it was: an automation does not count in the chain). Its commands, its
  alarms and the automations it starts carry it on, also after a takeover, so that a ring of scripts and automations ends (SCR §8 *Chains*). It is the cause only: **who did it** is the automation, in the
  record, at the alarm and in the audit.
- An engine that takes a step over after 15 min and finds no run of it does not start one: the outcome is unknown.

### 7.9 Cameras (T8.02b)

`showOnScreens`, `snapshot` and `bookmark` work on 1 to 4 cameras: named (`cameras`), or those linked to a device (`camerasOf`, `cameraViews` of REG; the first 4 by name, as
they are when the step runs). A device without one fails the step (`aut.step.no_camera`). The rights are those of the identity **now**.

- **Each camera by itself**: one that fails, or that the identity may not use, does not hold up the others. The step then fails with the first reason, and its counts say how many
  worked, also after `onFailure: continue`. All are asked at the same time, 30 s at most (`aut.step.timed_out`).
- **Not again**: a picture or a bookmark has no id by which a second request could be known. An engine that takes over such a step does not repeat it (`aut.step.outcome_unknown`).
- **A stop** (#924, also when the lease goes to another node): a camera that was asked has 5 s more, and the note of what it did (`stepCompleted`) 2 s after that; the next engine goes on after the step. A step
  with a camera that ends its run (it failed, without `continue`) is not noted: the next engine ends the run, with its alarm. A step that waits for a command
  needs nothing: the next engine finds the command by its key and its result in `WP_LOG`. A stop between the record of the step (`stepStarted`) and the
  question to the camera (#953): the engine that wrote the record still asks the camera, with the same 5 s, because the next one could only say that nobody knows.
- **`snapshot`** takes the picture of now (VID §10). It is listed at the step of the run, for whoever may see the run **and** has `video.live` for that camera now; the file asks the
  same again. It is kept as one that a person takes (`Video:SnapshotRetention`), and counts for the same limit, by identity and camera. With `alarm` it belongs to that alarm and
  goes with it. Only an alarm the run itself knows: `{{trigger.alarm}}` of a start by an alarm or an alarm rule, or `{{steps.<id>.alarm}}` of a `raiseAlarm` step; every other one is refused
  (`aut.alarm.not_of_run`). When a run **ends** because the step failed in part, the pictures it took are in the audit, not at the run.
- **`bookmark`** marks the time at which the step began.
- **`showOnScreens`** shows live pictures beside the work of people for `duration` (10 s to 1 h, 5 min without one). `to` has users, groups and workstations; a workstation counts only
  when the session has proven it (IDN §6.2). It is one record of the log (`automation.screensShown`), so every node knows it, a second engine writes no second one, and nothing is shown twice.
  - `reached` counts the open sessions of the operation side it is for when it is sent: who was signed in, **not who looked**. Nobody there is no failure.
  - Each person gets only the cameras they may see live now, and of the others how many there are, without a name.
  - A later one of the same automation takes the place of its own. It goes when `duration` is over or the right ends.
  - A text without a camera is fine when the device has none; neither text nor camera is `aut.step.no_camera`.
  - Announced by the topic `popups` (API §8.5): `kind` `automation`, `id` the automation, `occasion` `{run}/{number of the step}`, with which the page reads
    `GET /automation-screens/{run}/{number}`.
  - **The panel** (`automations/ScreenPanels.tsx`, in the place of UIO §9.2, below questions and alarms): the name of the automation and the time, the text, the cameras live with a link to
    each, how many others there are, *Close*. It takes no focus, is read aloud once and politely, and changes nothing in the layouts of the person. The three newest; an older one comes back
    when one is closed. It goes by the clock of the node when its time is over. What was shown before the page was loaded does not come up.
    A request for it that fails is made again every 3 s; only `aut.screen.not_found` ends it.
  - Its live pictures count for the streams of the person (`Video:MaxStreamsPerUser`). When there is none left, one picture of now is taken (VID §10, for this person, in the audit) and stands
    there with the reason until there is a stream again; a camera that gives no pictures has the reason alone.
  - In kiosk mode it stays for its `duration`, not for the minute of an alarm card: it ends by itself in any case.
- **Dry run**: which cameras, which of them the identity may not use, and how many are signed in now. No picture is taken.

## 8. Dry run (T8.01)

`POST /api/v1/automations/{id}/test { document?, trigger? | sampleRecordId?, steps? }` goes through a document that need not be published, or else the published automation, and says what
it would do.

- **It cannot do anything.** What a run does next is decided by a function of its state and values (`RunLogic`); sending is outside of it. The dry run (`DryRun`) drives the
  same function with a run in memory, and gets only services that read: devices, states, types, rights, calendars, expressions. `AUT-U-172` holds that. Nothing is recorded,
  no audit is written, and the queues of §7.2 do not count it.
- **Its own clock** jumps to the next moment something happens: a wait of a day takes no time. The limits of the automation count (`maxDuration` on that clock, `maxSteps`), and
  10 s of real time (`aut.test.too_long`).
- **`trigger`**: the values of `trigger` (§4.1): `device`, whose name, type and place are looked up; `payload`, `parameters` and the others as objects and values, each checked
  against its type. The condition of the trigger is not asked.
- **What the outside gives** is supposed: commands succeed on every device the identity may command, alarms and messages work, an automation that is started succeeds and is not
  gone through, nobody answers a question (`default`). `steps.<id> { outcome, answer? }` says otherwise: `succeeded`, `failed`, `timedOut`, for `waitUntil` whether its condition
  comes true, for a question the answer. Expressions see the devices as they are now.
- **The answer** has the problems of the document (§5) and, when none of them is an error, the run: its end, the first 1,000 steps with times, branch, error, values and what each
  would have done (command with arguments and devices, those that refuse it marked, and one that the identity may not see or that does not exist by its id only; alarm; message; question; start), and **`assumed`**: every outside answer that the request did not
  give, values the flow asked for and that were empty, the condition of the trigger, calendars that do not exist, and that the devices stay as they are. A dry run is no proof.
- **Who**: `config.automations.edit` for the place, on the desktop as the editor (API §5.3), and the document is checked as at its publish, as if it were on: only who may let the identity act (§5.1) sees what it sees. A
  device it may not see is refused like one that does not exist.
- **With real devices**: a draft whose target is a test device, published and started by hand. Then the log, the recovery and all rules of a run are there, which a test beside them would
  not have.
- **An event of the past** as the start (`sampleRecordId`, T8.02), instead of `trigger`: the journal is read with the rights of the caller, and one they may not see is not found
  (`events.not_found`). It must fit the start (its kind, its devices). It gives the time, kind, severity and fields it gave then; the device is looked up as it is now. A field with
  personal data that the caller or the identity may not see stays empty, and the answer says so (`assumed`). Personal members of properties are not known either when one of the two lacks the right.

## 9. Editor (T8.02)

**What stands** (parts 1, 2, 4, 5 and 6: the list and the editor, with the steps as a list or as a drawing, the test panel, and the templates of §9.1). The end of this section is the goal of the later parts.

- `/config/automations`: every automation whose whole place the caller may see, with its state, what starts it, its place, and a mark when it cannot run; those only in the
  draft too. New and duplicated automations are **switched off**: a copy would otherwise do everything twice.
- `/config/automations/{id}`: general fields, identity, start, variables, steps, concurrency and limits. Problems of the draft stand at their field, those of a closed step at the step.
- **What the editor does not know stays in the document word for word**: members, types of steps and starts of a later version, positions. A step or start without a form is shown as
  it is written; it can be moved and removed, not changed.
- **Forms**: every start and every step of §4.1 "What runs today". The values a command or another automation asks for follow their type (choice, limits, duration); written as text
  they can hold a placeholder. A value that is not asked for stays.
- **Times**: most schedules are a time of the day on some weekdays, chosen without cron; every other cron is written as such. The sun takes the coordinates of the place, else of the
  nearest place around it, else of the site, and keeps them. A calendar is given by its key until calendars have an API.
- **Placeholders**: after `{{` the names known at that step are offered (§4.1): what the start gives, the variables, and the results of steps that may have run before it.
- **Test panel** (§8), for who has `config.automations.edit`: it tests what stands in the editor, also before it is saved. The start is an event of the last 7 days (the newest 50
  that fit its kinds, places and devices, and that the caller may see), or values by hand: the device, the parameters, and of the other values of `trigger` those the automation uses. For each step that
  gets an answer from outside it can say another one. The result has the problems, the end, the steps with time, way, error and effect in words, and what was supposed. The list and
  the drawing mark the steps and ways of the test. After a change of the automation the result says that it is old, and the marks go. The panel says how to try it with a real device.
- **Webhook**: the editor shows the address and makes the secret (§6) of the **published** automation, after a proof; it is shown once and is never in the document.
- **A way or a step with steps in it** is not lost by accident: a value of a `switch` or a way of a `parallel` is taken out only when it is empty, a step that holds others after a question.
- **Steps as a list** (`flow.ts`): `edges` are read as a list, the ways of a decision indented below it, and each way says where it goes on when that is not the next step. A change
  rewrites only the edges it is about. Edges that a list cannot say (two beginnings, a circle, ways that cross) are never rewritten: the steps are then shown in the order of the
  document, for changing and removing only.
- **A command never goes to every device because something was left out**: a new one goes to the device that started the automation, or to one device still to be chosen. A choice
  that names nothing is refused, here and by the service (`aut.target.unlimited`); who means the whole site chooses its top place.
- **A script user of Watchpoint itself** ("Alarm actions", ALM §15) is not in the choice, and a document that names it newly is refused (`aut.identity.unusable`, reason
  `reserved`), also when it is switched off: its rights were given for the alarm rules. An automation that is published with it goes on.
- **Whose rights count** is said above the choice of the identity. What a step asks for and the identity may not do comes from the check of the draft (§5.1), so before the publish,
  at the step.

- **Steps as a drawing** (`StepsDrawing.tsx`, React Flow): beside the list, on the same document. A step is chosen, moved, added into a way or behind a step, and taken out; what led to
  it goes on with what followed when that is one step only. A way is drawn from the lower edge of a step to another step, or chosen in "What follows" below the drawing, so everything
  can be done without a mouse; the list stays the first view. Ways that cross and steps nothing leads to can be drawn; when
  nothing leads to several steps, they are marked and named, as a run has one beginning. A way back is refused, as a run never goes back (§4).
- **Steps inside a step** are opened from it, and a line above the drawing leads back out.
- **Places** (`layout.ts`): a step without `position` is laid out from the top down (dagre, without a worker), and its ways go around other steps. `position` (x and y in the drawing, its
  upper left corner) is written only for a step that somebody moved; "Arrange again" removes all of them in the flow that is shown. The service keeps `position` and does nothing with it.
- **Undo and redo** (`useHistory.ts`) are for the whole automation, also from the list; what is typed in one go is one step. They last until another document comes from elsewhere; a
  save keeps them. Ctrl+Z and Ctrl+Y count in the drawing only: in a text field they are those of the field.
- **Problems** of the draft are marked at their step in the drawing, and named below it with a link to the step.
- React Flow and dagre are loaded only when the drawing is opened: neither the web client nor the start of the desktop has them (licences: `THIRD-PARTY-NOTICES.md`).

Still to come:

- The identity picker with a summary of the rights of the script user.

### 9.1 Templates (T8.02, part 6)

`GET /api/v1/automation-templates` gives five automations with gaps: lock down a building, fire opens the doors, door forced, evening arming, car park full. "From a template" on the
page of the automations asks what a template needs, checks the automation as it would be switched on (§8, the same check as the publish) and puts it into the draft, **switched off**.
From there it is an automation like any other. It runs with the rights of the script user chosen in the wizard, never more; a right that user lacks is named before anything is made.

- **Questions** (`asks`): a place, devices with one of some capabilities, people, who may answer, a time of day, a duration, a number, yes or no. The pickers offer what the caller may see.
  A question without a `default` has to be answered: an empty answer never becomes a target that means everything.
- **A question that hangs on another one** (`when`) is asked, and has to be answered, only when the other one was answered and not with no.
- **Gaps** in the document: a text that is only `${name}` is the answer as it is, within a longer text its characters; `{ "$text": … }` is a text in the language of whoever makes the
  automation. `{ "$kinds": { of, conditions } }` is the condition for the capability the chosen devices have; when they have several, each condition stands behind `has(device.…)`. A
  condition that names a capability none of them has would be refused (EXP §4). An object with `$if` is there only when that question was answered, and not with no.
- **Fire**: contacts are binary inputs or zones. It opens all doors of the place at once and asks nobody; the message goes out beside the commands, and a door that fails stops neither the
  others nor the message, but raises an alarm with the counts. Whether it is a safety automation (§7.5) is **asked** and never assumed. The template says that it does not replace the wired
  release by the fire panel, that a contact whose connection is lost is not a fire (that needs an alarm rule), and that a contact closed already when it is switched on does not start it.
- **Cameras** (§7.9): fire can show up to 4 chosen cameras to chosen people, for 15 min; door forced can take a picture with the cameras linked to the door. Both are beside the rest and
  hold up nothing: not the doors, not the message, not the question. In door forced the message, the question and the picture therefore go out at the same time.
- **Fire and lockdown at the same doors**: the last command counts. No automation holds a door against another one, and `safety` does not either. Both templates say so.
- **What the alarms count**: every device that did not say "done" in time, also one that never answered. A command that was refused as a whole, or whose outcome nobody knows, reached
  nothing the run can count: its `failed` and `total` are 0. The templates therefore raise the alarm at `failed > 0 || succeeded == 0`; `failed > 0` alone would keep silent.
- **More than 5,000 devices**: the command service refuses such a command as a whole (CMD §10), so the publish and "Check" refuse a target of that size with both numbers
  (`commands.group.too_large`); with a placeholder in the target it is a warning.
- The commands of the templates wait for `completed`, not for `verified`: `doorMode.setMode` declares no expected effect.
- **Evening arming** asks somebody whether the building is empty, arms, and raises an alarm when an area did not arm. An expression cannot read the state of a device that did not start the run,
  so it cannot look first which areas are armed.

## 10. Runs panel (T8.02)

Operation side *Automations*, in the desktop and in the web client (`/automations`, a run: `/automations/runs/{id}`):

- **Questions** (`automations.answer`): those for the caller, with their answers (§7.4). How many wait stands in the top bar on every page; without a
  question nothing stands there. Who has only this right sees only the questions.
- **Start by hand** (`automations.run`): the `manual` automations the caller may start, with a field for each parameter. What is not set is not sent.
  One opened form is one start, however often it is pressed (§6).
- **Runs** (`automations.view`): the runs and the starts that did not run, the newest first, by automation, status and time. A run has its steps with
  how each ended, the way it took and how many devices did it, and links to the device, the alarm and the run that started it. The pictures of a step are listed and opened there (§7.9). Variables are not
  shown: they can hold what a request sent, and the history leaves them out for that reason (§7.6).
- **Pause, go on, end** (`automations.control`) in the run; an end is asked about first.

The page follows two live topics (API §8.5): `automationRuns` says how the open runs stand, sooner than the rows of §7.6, which follow the log by up to a
second; `automationTasks` says that a question came or went. How a run ended is only in its row, so the lists are read again after a change.

Permissions added to RGT: `automations.view` (Locations), `automations.run` (Locations),
`automations.control` (Locations), `automations.answer` (None), `automations.showOnScreens` (None; for the identity of an automation, §7.9),
`config.automations.view/edit` (Locations; as for alarm rules, changing an automation needs them for the whole site).

The right on an automation is that on its whole `location`; for one without a place, or a run whose automation is gone, on the whole site. A right on
some devices of the place is not enough: the automation reaches others too. Without `automations.view` it is answered as if it did not exist.

## 11. Data, API, errors, observability

The published automations are in `wp_automations.definitions` (id, key, document jsonb, version, published_at), written in the publish transaction
(CFG §7.1), with every version in `wp_automations.versions` (id, version, document jsonb, replaced_at). `wp_automations.engine` has one row, the
snapshot of the engine (generation, position, state jsonb).

Health (HLT §5): `configuration.automations` is an error when an automation that is on cannot run, a warning when a `safety` one lost its priority.

`wp_automations.runs`, `run_steps` and `history` (one row: the place in the log): §7.6.

| Method and path | Permission | Description |
|---|---|---|
| `/api/v1/drafts…` with the type `automations.automation` | `config.automations.view/edit` | The documents, as for every configuration object (CFG §6) |
| `GET /api/v1/automations` | `automations.view` | The published automations the caller may see, with what they may do with them and the parameters of a start by hand |
| `GET /api/v1/automations/documents`, `…/documents/{id}` | `config.automations.view` | For the editor (§9): the published documents as they are stored, `{ id, version, canRun, document }`; only those whose whole place the caller may see. Desktop only, as the drafts |
| `GET /api/v1/automations/identities` | `config.automations.edit` | For the editor: the script users an automation can act as, `{ id, name, usable }`. Whether the caller may let one act is checked with the document (§5.1). Desktop only |
| `POST /api/v1/automations/{id}/start` | `automations.run` | Start by hand (§6) |
| `POST /api/v1/automations/{id}/test` | `config.automations.edit` | Dry run (§8) |
| `GET /api/v1/automation-runs?automation=&status=&from=&to=` / `{runId}` | `automations.view` | Runs and starts that did not run, the newest first, in pages; a run with its steps (§7.6) |
| `POST /api/v1/automation-runs/{runId}/cancel` | `automations.control` | §7.6 |
| `POST /api/v1/automation-runs/{runId}/pause|resume` | `automations.control` | §7.5 |
| `GET /api/v1/automation-tasks` / `POST /api/v1/automation-tasks/{runId}/{number}/answer` | `automations.answer` | The open questions for the caller; the answer (§7.4) |
| `GET /api/v1/automation-screens/{runId}/{number}` | signed in; only what is shown to the caller | What an automation shows them now: text, the cameras they may see, how many others (§7.9). Else `aut.screen.not_found` |
| `POST /api/v1/automations/{id}/hook-secret` | `config.automations.edit` + `automations.run` + proof | Makes the secret of a webhook: `path`, `secret` (§6) |
| `POST /api/v1/automations/hooks/{id}` | signature | Webhook trigger (§6) |
| `GET /api/v1/automation-templates` | `config.automations.edit` | Templates |

Live topic `automationRuns` (filter automation ids/status) and `automationTasks` (own).

Problems of a document (§5): `aut.key.duplicate`, `aut.block.not_available`, `aut.trigger.event_unknown`,
`aut.trigger.scope_empty`, `aut.target.unlimited`, `aut.trigger.no_property`, `aut.trigger.never`, `aut.call.not_called`, `aut.call.disabled`, `aut.call.circle`, `aut.call.too_deep`, `aut.call.breaks_caller`, `aut.call.breaks_alarms`, `aut.call.parameters`, `aut.call.failed`, `aut.flow.empty`, `aut.flow.too_deep`, `aut.flow.start_unclear`, `aut.flow.cycle`, `aut.flow.step_unknown`, `aut.flow.branch_twice`,
`aut.flow.branch_unknown`, `aut.expression.invalid`, `aut.expression.type`, `aut.placeholder.unknown`, `aut.calendar.unknown`,
`aut.variable.unknown`, `aut.command.unsupported`, `aut.command.approval_required`, `aut.target.empty`, `aut.target.not_published`, `aut.target.not_camera`, `aut.alarm.not_of_run`, `aut.step.no_camera`,
`aut.identity.unusable`, `aut.identity.missing_rights`, `aut.identity.rights_by_calendar`, `aut.identity.priorities`, `aut.identity.not_delegable`,
`aut.safety.not_allowed`.

Reasons of runs and starts: §7.1, §7.2; `aut.run.internal` for an error of the program (log 2909).

Errors: `aut.automation.not_found`, `aut.start.not_manual`, `aut.start.disabled`, `aut.start.cannot_run`, `aut.run.not_found`, `aut.run.not_running`,
`aut.task.not_found`, `aut.task.already_answered`, `aut.task.not_in_audience`,
`aut.step.outcome_unknown`, `aut.step.timed_out`, `aut.step.command_failed`, `aut.step.target_invalid`, `aut.step.value_unknown`, `aut.step.effect_unknown`, `aut.step.text_empty`, `aut.step.nobody_notified`, `aut.step.not_answered`, `aut.step.no_camera`, `aut.screen.not_found`, `aut.task.over`, `aut.flow.failed`, `aut.limits.exceeded`, `aut.hook.not_webhook`, `aut.test.too_long`.

| EventId | Level | Message |
|---|---|---|
| 2900 | Information | Automation {Key} run {RunId} started by {Trigger} |
| 2901 | Information | Automation {Key} run {RunId} finished {Status} in {ElapsedMs} ms |
| 2902 | Information | Automation {Key} did not start {Count} times: {Reason} |
| 2903 | Information | This node runs the automations from now on: {Open} runs go on, {Queued} starts wait |
| 2904 | Error | The engine of the automations stopped and starts again |
| 2905 | Warning | The automations wait for the event log: {Reason} |
| 2906 | Warning | The snapshot of the automation runs could not be written; it is tried again |
| 2907 | Error | The log of the automation runs lacks records: wanted {Wanted}, first there {First}. Runs from before are ended |
| 2908 | Error | {Count} automation runs were ended because the log of the runs lost records: {Keys} |
| 2909 | Error | Automation {Key} run {RunId} met an error |
| 2910 | Warning | Automation {Key} step {StepId} failed: {Error} |
| 2911 | Warning | Automation {Key} run {RunId} step {StepId} outcome unknown after recovery |
| 2912 | Warning | Automation {Key} protects life, but its identity lost the right to send commands before all others: they go with normal priority |
| 2913 | Warning | A version of automation {Key} is not in memory and the database does not answer |
| 2914 | Warning | The history of the automation runs could not be written; it is tried again. The runs go on |
| 2915 | Information | Automation {Key} run {RunId} stands: maintenance pauses the automations |
| 2918 | Warning | Automation {Key} was not started {Count} times from {Since} on, because no node was there at those times; the next one after them was {At} |
| 2917 | Warning | Automation {Key} raises more than {Limit} alarms within a minute: the others are counted in the last one |
| 2916 | Error | Automation {Key} run {RunId} failed, and the alarm that says so could not be raised: {Code} |
| 2919 | Warning | A webhook request for automation {Key} was refused: {Reason} (at most once a minute for each reason) |
| 2921 | Warning | The webhook secret of the deleted automation {Id} could not be deleted |
| 2922 | Warning | A start of an automation by a script is not in the audit yet; it is tried again |
| 2923 | Error | The audit record {Action} of a script is lost; {Lost} are since the start |
| 2930 | Warning | Automation {Key} cannot run any more: {Problems} |
| 2932 | Warning | Automation {Key} asks for something its device types do not have, or uses their attributes in a way that does not fit; it goes on as before until it is corrected: {Paths} |
| 2931 | Error | The trigger of automation {Key} could not be evaluated for record {RecordId} |
| 2920 | Information | Operator task {TaskId} answered by {User}: {Answer} |

Metrics: `watchpoint.automations.runs` (counter: status, `skipped` included),
`watchpoint.automations.running` (gauge), `watchpoint.automations.step.duration` (histogram).

## 12. Tests

What was planned. The tests of T8.01 as they are written, with their own ids, are in [its table](tests/AUT-automations/T8.01.md); `→` names those that cover a planned one that was not
written under its id.

| Id | Test |
|---|---|
| AUT-U-001…010 | Schema and graph validation: single trigger, reachability, cycles only via repeat, branches, parallel joins, limits → from 006: AUT-U-127, 138, 145, 152 |
| AUT-U-011…018 | Reference validation for each block kind; empty selectors warning; script signatures → from 013: AUT-U-137, 159; scripts with SCR |
| AUT-U-019…022 | Identity rights validation with plain messages from RGT Explain |
| AUT-U-023…025 | Placeholders and expression environment checks |
| AUT-U-026…033 | Triggers: event, property edge, alarm transitions with filters, command result, schedule (cron, calendar edge, sunrise/sunset with fixture coordinates), manual parameters, called, maintenance → from 030: AUT-U-114, 152–158, 162 |
| AUT-U-034 | Webhook signature validation, parameters, rate limit → AUT-U-166…170 |
| AUT-U-035 | No runs started during recovery replay |
| AUT-U-036 | The requests of the triggers are read from every partition by the engine, once → AUT-I-010 |
| AUT-U-037…040 | Concurrency policies parallel/queue/skip/replace with keys → 040: AUT-U-103, 106…108 |
| AUT-U-041…045 | Records sequence per run; state rebuild from records; snapshot participation → from 042: AUT-U-102, 104, 105, 132 |
| AUT-U-046…050 | Resume rules per step kind after crash between stepStarted and stepCompleted (CMD idempotency, NOT dedup, alarms idempotent, http/script unknown → failure policy) → from 049: AUT-U-135, 141 |
| AUT-U-051…054 | Flow: if/switch, wait, waitUntil met/timeout, repeat bound, parallel join all/any, try/onFailure |
| AUT-U-055 | Failure policies stop/continue/stopAndAlarm |
| AUT-U-056 | Operator tasks: audience, first answer wins, timeout default, permissions → AUT-U-145…150 |
| AUT-U-057 | Maintenance pause of non-safety automations |
| AUT-U-058 | Dry run: side effects captured, own clock, trace → AUT-U-172…175 |
| AUT-U-060 | Limits maxDuration/maxSteps enforced |
| AUT-I-002 | Kill the node during a run waiting 30 s → after restart the run resumes at the wait, no duplicate commands → AUT-I-011 (a run that waits for its command), AUT-U-128 (a wait) |
| AUT-I-003 | Crash between command stepStarted and stepCompleted → resumes with CMD outcome, no duplicate → AUT-U-046…048, 112, 134 |
| AUT-I-004 | Operator task answered from web client; timeout default path → AUT-I-016, AUT-U-147 |
| AUT-I-005 | Webhook trigger with HMAC from a test client → AUT-I-020 |
| AUT-I-006 | Concurrency skipIfRunning under a burst of 100 triggers → AUT-U-108 |
| AUT-I-007 | Calendar edge schedule (FakeTimeProvider) end-of-day arming check → AUT-I-017, AUT-U-153, 157 |
| AUT-I-008 | Load: 50 automations started 1,000 times a minute for half a minute, among 200 other observations a second: every start runs once; 99 % of the calls of the triggers within the budget of a subscriber (5 ms, PIP §7.3); 95 % of the commands accepted within 1 s of the event |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T8.01 | §4–§8, §11 | AUT-U-001…AUT-U-060, AUT-I-002…AUT-I-008 |
| T8.02 | §9–§10 | AUT-U-071…AUT-U-078, AUT-I-001 |
