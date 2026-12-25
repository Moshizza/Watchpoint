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
│   ├── Triggers/TriggerIndex.cs, AutomationSubscriber.cs (IPartitionSubscriber, Order 400), ScheduleTriggers.cs, WebhookTriggers.cs
│   ├── Engine/RunExecutor.cs, RunStateStore.cs (per partition), StepExecutors/*.cs, Timers.cs, ConcurrencyGate.cs, DryRunSink.cs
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
  "failurePolicy": "stop",                            // stop (default) | continue | stopAndAlarm (raises system alarm "Automation failed")
  "limits": { "maxDuration": "PT1H", "maxSteps": 500, "maxStartAge": "PT60S", "maxStartsPerMinute": 60 }   // these are the defaults
}
```

| Part | Rule |
|---|---|
| `scope`, `selector` | `devices`, `locationsSubtree`, `types`, `categories`, `servers`, `tagsAll`, `tagsAny`, as in alarm rules (ALM §4.1): values of a list are ORed, lists ANDed. Ids are full UUIDs; in the target of a step one may be a placeholder, in a trigger never |
| Node ids, variables, branches | `^[a-z][a-zA-Z0-9]{0,31}$`, so that expressions can name them. `position` is the editor's |
| `edges` | One first step (nothing leads to it), one next step per outcome, no way back (`repeat` holds its steps itself). A step without a next one ends the run as succeeded; ways may meet again |
| `limits.maxStartAge` | The oldest start that still runs, 1 s to 15 min: a door that opens ten minutes after its reason is a danger. An older start is recorded as `skipped` |
| `limits.maxStartsPerMinute` | 1 to 600; there is one more limit for the whole site (§7.2) |


### 4.1 Block catalogue

| Category | Blocks (type) |
|---|---|
| Triggers | `event` (event path + scope + payload filters), `property` (device/scope + property + condition, edge `becomesTrue`), `alarm` (transition raised/acknowledged/resolved/closed/escalated; rule, priority range, scope), `commandResult` (command, outcome), `schedule` (cron, calendar edge, sunrise/sunset ± offset for a location's coordinates), `manual` (with typed parameters; from synoptic button, alarm procedure, menu), `called` (by script/automation, typed parameters and return), `webhook` (inbound, §6.4), `maintenance` (started/ended) |
| Conditions | `if` (`condition`: an expression, branches `then`/`else`; the groups of the editor are written as one expression), `switch` (`value`: an expression; `cases` with `branch` and `equals`; else `default`) |
| Actions | `command` (`target` `deviceId` or `selector`; await `accepted|completed|verified`; outputs `succeeded`/`failed`/`total` counts), `raiseAlarm`, `updateAlarm` (priority, comment), `closeAlarm`, `comment`, `notify`, `showOnScreens` (synoptic, cameras, popup message → workstations/user groups), `setVirtual` (virtual device property, SCR), `startAutomation` (fire-and-forget or await), `callScript` (function, typed args, result into variable), `bookmark`, `snapshot`, `setVariable` (`variable`, `value`: an expression). `http` is left out for now (decision T8.01) |
| Flow | `end` (`status` succeeded/failed, `message`), `wait` (duration), `waitUntil` (condition + timeout → branches `met`/`timeout`), `repeat` (count ≤ 100, body sub-flow), `parallel` (branches, join all/any), `try` (body, onFailure branch) |
| Operator | `askOperator` (audience users/groups/workstations; kind confirm/choose/text; text localized; timeout + default; outputs answer, answeredBy) |

**What runs today.** The triggers `event`, `property`, `alarm`, `commandResult`, `manual` and the steps `command`, `if`, `switch`,
`setVariable`, `end` can be published. Every other one of the table is refused with `aut.block.not_available`, so that nobody publishes
a flow of which a part would silently not run. Until the engine is there, an enabled automation has the warning `aut.engine.not_available`.

Expressions (EXP) and placeholders `{{…}}` name the same things; a placeholder is a name, never an expression. A text that is nothing but
one placeholder keeps the type of its value.

| Name | Members |
|---|---|
| `trigger` | `time`; from a device `device`, `deviceName`, `type`, `location` (ids as text); `event`: `event`, `severity`, `payload.<field>`; `alarm`: `alarm`, `transition`, `rule`, `ruleKey`, `priority`; `commandResult`: `command`, `commandId`, `outcome`; `manual`: `user`, `parameters.<name>` |
| `vars` | The variables |
| `steps.<id>` | `succeeded`, `failed`, `total` of a command step that may have run **before** (not one of another branch) |
| `device` | The device of the trigger as it is now, in expressions only; not with `manual`. In the condition of a `property` trigger it is what is watched |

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
| **What starts it** can be passed on by the flow, so the identity needs the right to see it: `operate.devices.view` on every device of the trigger's scope, and `alarms.view` for an alarm. Personal fields of an event are left out for an identity without `operate.personalData.view` | `aut.identity.missing_rights` at `/trigger` |
| `safety` needs `commands.priority.critical` of the **identity**, at the publish and in every run. The publisher has it too, because they hold every right of the identity; the automation goes on when that person leaves | `aut.safety.not_allowed` |
| **Step-up** (CFG §7.1): publishing needs a fresh proof when a step can send a command of critical risk, when the right of the identity asks for it, or with `safety`. A placeholder in an argument counts as its most dangerous value | `identity.stepup.required` |

An automation that is **not enabled** gets these as warnings and needs no proof: switching one off must never fail for want of a right.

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
  (`prev`). A first value is no change, nor is one that only changes its quality. The condition must name a property
  (`aut.trigger.no_property`); a lost connection starts through an alarm.
- **The states are those after a whole batch** (PIP §7.3). For each record the subscriber puts back what the device's properties were at its
  moment, from `prev` of the later records of the batch; otherwise a condition on two properties would start twice, or not at all, depending
  on how records are batched. Health and place are not put back. If the snapshot of this consumer is older than that of the state, the
  records between the two are looked at with later states; that needs a failed snapshot write before the stop.
- An event a remote host sent long after it happened (`replayed`) starts nothing, as for alarms.
- Which run follows from a request, and the engine: §7.
- Schedule triggers through SCH (`TriggerSpec` cron / calendar edge / `Sun(location, event,
  offset)` — SCH gains sun times computation with NodaTime + a NOAA algorithm implementation,
  added by T8.01); fired once per occurrence (leader-only in M9).
- Manual/called: `POST /api/v1/automations/{id}/start { parameters }` (permission
  `automations.run` + scope of the automation's location, or the caller identity for scripts).
- **Webhook**: `POST /api/v1/automations/hooks/{hookId}` with HMAC-SHA256 signature header
  (`X-Watchpoint-Signature`, secret per hook in SEC) or shared token; body JSON validated
  against the hook's parameter schema; rate-limited 60/min per hook.

## 7. Engine (T8.01)

### 7.1 Run lifecycle and persistence

Records in the automation partition (all JSON payloads, small):

| Record | Meaning |
|---|---|
| `automation.runStarted { runId, automationId, version, trigger, vars }` | after concurrency gate admits |
| `automation.stepStarted { runId, stepId, attempt }` | before a step's side effect |
| `automation.stepCompleted { runId, stepId, outcome, outputs }` | after it |
| `automation.waiting { runId, stepId, until?, condition?, taskId? }` | timers, waitUntil, operator tasks |
| `automation.runFinished { runId, status (succeeded|failed|cancelled|timedOut|skipped), error? }` | |
| `automation.control { runId, action (pause|resume|cancel), by }` | operator control |

- `RunStateStore` (in-memory per partition, snapshot participant via STA-style
  `ISnapshotParticipant`) rebuilds runs from records on recovery.
- **Resume rule**: a step with `stepStarted` and no `stepCompleted` after recovery is resolved by
  kind: `command` → query CMD by `ClientCommandId` = `aut:<runId>:<stepId>:<attempt>` (CMD's issuer
  idempotency key) and continue with its actual outcome; `notify` → NOT dedup key ensures no
  double send, mark completed; `raiseAlarm`/`updateAlarm`/`closeAlarm` → idempotent by key; `http`,
  `callScript` → outcome unknown → treated as failed with `aut.step.outcome_unknown` and the
  failure policy applies (documented: at-most-once for non-idempotent external calls); pure
  steps (conditions, variables) re-executed.
- Timers (`wait`, `waitUntil` timeout, task timeout, maxDuration) in `OnTick`; `waitUntil`
  conditions re-evaluated on relevant records (index by referenced devices) and on tick.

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
- `maxSteps` ends the run as failed, `maxDuration` as timed out, both with `aut.limits.exceeded`.

### 7.2 Concurrency policies

Per automation (optionally per `key` value): `parallel` (≤ `maxParallel` 20), `queue` (FIFO, ≤ 50
queued, older dropped with log), `skipIfRunning` (new trigger recorded as run `skipped`),
`replace` (cancel running then start). Enforced in the partition → deterministic.

### 7.3 Step execution

Side-effect steps run through PIP side-effect queues (class `Automation`, timeout per step,
default 30 s, ≤ `limits.maxDuration`) and report results back as `stepCompleted` records via the
dispatcher. Commands: CMD issuer `Automation { automationId, runId }`, identity from the
document, priority from step (default Normal), result awaited per `await`. Group commands use
CMD batches where available.

### 7.4 Operator tasks

`askOperator` creates an `OperatorTask` (id, run, audience, kind, text, options, timeout, default)
→ live `Notice` `automation.task` to the audience (desktop and web, mobile in M10) + tasks list
API; first valid answer (user in audience with `automations.answer`) recorded as
`automation.taskAnswered` → run continues; timeout → default answer. Tasks visible in the runs
panel and in the related alarm details when the trigger is an alarm.

### 7.5 Maintenance and licence

During maintenance with `PauseNonSafetyAutomations`, non-`safety` automations do not start
(runs `skipped` with reason) and running ones pause at the next step boundary until the end.
Scripting-related blocks (`callScript`) require `opt.scripting` (LIC) where the edition lacks it
(validation error).

## 8. Dry run (T8.01)

`POST /api/v1/automations/{id}/test { triggerPayload | sampleRecordId, mode: dryRun | realOnTestDevices, testDevices? }`:

- Runs the **draft or published** version in an isolated executor (not in the partition, no
  records written to WP_LOG); side effects replaced by the `DryRunSink` (commands listed with
  resolved targets and arguments, notifications rendered, alarms described, HTTP requests shown
  without sending, operator tasks answered from the test request or default), waits shortened
  (time acceleration ×60, max 10 min wall time).
- `realOnTestDevices`: commands executed only on devices listed in `testDevices` (others dry);
  requires `automations.testReal`.
- Result: step trace (inputs, outputs, branch taken, durations), problems.

## 9. Editor (T8.02)

- Configuration side route `/config/automations/{id}`: React Flow canvas with palette (§4.1),
  node forms (generated from block schemas + custom pickers: device selector builder, rule
  picker, recipients, templates, CEL editor), edge labels for branches, auto-layout with `dagre` (MIT), minimap, undo/redo, validation panel and
  inline node badges with plain messages, placeholder completion in text fields.
- Test panel: choose a trigger sample (recent matching records list, or form), run dry-run,
  step-by-step trace highlighted on the canvas.
- Templates gallery: "Lockdown building", "Fire alarm: unlock doors and show cameras", "Door
  forced: snapshot + notify guard", "Night arming check", "Parking full" — instantiated with a
  wizard asking for the template's parameters (locations, groups).
- Versions/publish via CFG (draft bar), identity picker (Script users) with rights summary.

## 10. Runs panel (T8.02)

Operation side *Automations* (permission `automations.view`): running and recent runs (filters
automation, status, time), run detail (timeline of steps with outcomes, variables, operator
tasks, link to trigger record/alarm), controls pause/resume/cancel (`automations.control`),
manual start buttons for `manual` automations (`automations.run`), operator tasks inbox.

Permissions added to RGT: `automations.view` (Locations), `automations.run` (Locations),
`automations.control` (Locations), `automations.answer` (None), `automations.testReal` (None),
`config.automations.view/edit` (Locations; as for alarm rules, changing an automation needs them for the whole site).

## 11. Data, API, errors, observability

The published automations are in `wp_automations.definitions` (id, key, document jsonb, version, published_at), written in the publish transaction
(CFG §7.1).

Run summaries are projected to `wp_automations.runs` (id, automation_id, version, status,
started_at, finished_at, trigger jsonb, steps_count, error) and `run_steps` (run_id, step_id,
attempt, started_at, completed_at, outcome, outputs jsonb) by a durable consumer, for queries;
retention 90 days (HIS-like job).

| Method and path | Permission | Description |
|---|---|---|
| `/api/v1/drafts…` with the type `automations.automation` | `config.automations.view/edit` | The documents, as for every configuration object (CFG §6) |
| `POST /api/v1/automations/{id}/start` | `automations.run` | Manual start with parameters |
| `POST /api/v1/automations/{id}/test` | `config.automations.edit` | Dry run |
| `GET /api/v1/automation-runs?automation=&status=&from=&to=` / `{runId}` | `automations.view` | |
| `POST /api/v1/automation-runs/{runId}/pause|resume|cancel` | `automations.control` | |
| `GET /api/v1/automation-tasks?mine=true` / `POST …/{taskId}/answer` | `automations.answer` | Operator tasks |
| `POST /api/v1/automations/hooks/{hookId}` | signature/token | Webhook trigger |
| `GET /api/v1/automation-templates` | `config.automations.edit` | Templates |

Live topic `automationRuns` (filter automation ids/status) and `automationTasks` (own).

Problems of a document (§5): `aut.key.duplicate`, `aut.block.not_available`, `aut.engine.not_available`, `aut.trigger.event_unknown`,
`aut.trigger.scope_empty`, `aut.trigger.no_property`, `aut.flow.empty`, `aut.flow.start_unclear`, `aut.flow.cycle`, `aut.flow.step_unknown`, `aut.flow.branch_twice`,
`aut.flow.branch_unknown`, `aut.expression.invalid`, `aut.expression.type`, `aut.placeholder.unknown`, `aut.calendar.unknown`,
`aut.variable.unknown`, `aut.command.unsupported`, `aut.command.approval_required`, `aut.target.empty`, `aut.target.not_published`,
`aut.identity.unusable`, `aut.identity.missing_rights`, `aut.identity.rights_by_calendar`, `aut.identity.not_delegable`,
`aut.safety.not_allowed`.

Errors: `aut.run.not_found`, `aut.run.not_running`,
`aut.task.not_found`, `aut.task.already_answered`, `aut.task.not_in_audience`,
`aut.step.outcome_unknown`, `aut.step.target_invalid`, `aut.step.value_unknown`, `aut.flow.failed`, `aut.limits.exceeded`, `aut.hook.invalid_signature`,
`aut.concurrency.queue_full`.

| EventId | Level | Message |
|---|---|---|
| 2900 | Information | Automation {Key} run {RunId} started by {Trigger} |
| 2901 | Information | Automation {Key} run {RunId} finished {Status} in {ElapsedMs} ms |
| 2910 | Warning | Automation {Key} step {StepId} failed: {Error} |
| 2911 | Warning | Automation {Key} run {RunId} step {StepId} outcome unknown after recovery |
| 2930 | Warning | Automation {Key} cannot run any more: {Problems} |
| 2931 | Error | The trigger of automation {Key} could not be evaluated for record {RecordId} |
| 2920 | Information | Operator task {TaskId} answered by {User}: {Answer} |

Metrics: `watchpoint.automations.runs` (counter: automation, status),
`watchpoint.automations.running` (gauge), `watchpoint.automations.step.duration` (histogram).

## 12. Tests

| Id | Test |
|---|---|
| AUT-U-001…010 | Schema and graph validation: single trigger, reachability, cycles only via repeat, branches, parallel joins, limits |
| AUT-U-011…018 | Reference validation for each block kind; empty selectors warning; script signatures |
| AUT-U-019…022 | Identity rights validation with plain messages from RGT Explain |
| AUT-U-023…025 | Placeholders and expression environment checks |
| AUT-U-026…033 | Triggers: event, property edge, alarm transitions with filters, command result, schedule (cron, calendar edge, sunrise/sunset with fixture coordinates), manual parameters, called, maintenance |
| AUT-U-034 | Webhook signature/token validation, schema, rate limit |
| AUT-U-035 | No runs started during recovery replay |
| AUT-U-036 | Start requests routed to the automation partition |
| AUT-U-037…040 | Concurrency policies parallel/queue/skip/replace with keys |
| AUT-U-041…045 | Records sequence per run; state rebuild from records; snapshot participation |
| AUT-U-046…050 | Resume rules per step kind after crash between stepStarted and stepCompleted (CMD idempotency, NOT dedup, alarms idempotent, http/script unknown → failure policy) |
| AUT-U-051…054 | Flow: if/switch, wait, waitUntil met/timeout, repeat bound, parallel join all/any, try/onFailure |
| AUT-U-055 | Failure policies stop/continue/stopAndAlarm |
| AUT-U-056 | Operator tasks: audience, first answer wins, timeout default, permissions |
| AUT-U-057 | Maintenance pause of non-safety automations |
| AUT-U-058 | Dry run: side effects captured, time acceleration, trace |
| AUT-U-059 | Real-on-test-devices mode restricted to listed devices and permission |
| AUT-U-060 | Limits maxDuration/maxSteps enforced |
| AUT-U-061…070 | Editor: palette, node forms per block, pickers, edges and branch labels, dagre layout, undo/redo, validation badges, placeholder completion |
| AUT-U-071…075 | Editor test panel: samples, dry-run, trace highlighting |
| AUT-U-076…078 | Templates gallery and wizard instantiation |
| AUT-U-079…085 | Runs panel: list filters, run detail timeline, controls permissions, manual start form, tasks inbox, live updates, RTL |
| AUT-I-001 | Fire evacuation template on simulator campus: doors opened and verified, cameras shown on wall workstation (Notice), notification sent |
| AUT-I-002 | Kill the node during a run waiting 30 s → after restart the run resumes at the wait, no duplicate commands |
| AUT-I-003 | Crash between command stepStarted and stepCompleted → resumes with CMD outcome, no duplicate |
| AUT-I-004 | Operator task answered from web client; timeout default path |
| AUT-I-005 | Webhook trigger with HMAC from a test client |
| AUT-I-006 | Concurrency skipIfRunning under a burst of 100 triggers |
| AUT-I-007 | Calendar edge schedule (FakeTimeProvider) end-of-day arming check |
| AUT-I-008 | Load: 50 automations triggered 1,000 times/min — partition latency within PIP budget |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T8.01 | §4–§8, §11 | AUT-U-001…AUT-U-060, AUT-I-001…AUT-I-008 |
| T8.02 | §9–§10 | AUT-U-061…AUT-U-085 |
