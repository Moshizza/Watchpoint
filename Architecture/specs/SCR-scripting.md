# SCR — Scripting

| | |
|---|---|
| Spec id | SCR |
| Projects | `src/service/Watchpoint.Scripting` (node side: scripts as configuration, gateway, triggers), `src/service/Watchpoint.ScriptHost` (process: V8 isolates), `schemas/proto/script_host.proto`, `types/script-api/` (TypeScript declarations `watchpoint.d.ts`), UI `src/ui/packages/configuration/src/scripts/` (IDE) |
| Milestone | M8 |
| Tasks | T8.03 (§4–§6), T8.04 (§7–§9), T8.05 (§10–§11), T8.06 (§12) |
| Event id range | 3000–3099 |
| Design docs | [Scripting](../../docs/modules/scripting.md) |

## 1. Purpose and scope

TypeScript scripts for what automations cannot express, executed in **V8 isolates** in a
separate **script host** process with strict limits, interacting with Watchpoint only through a
typed **script API** executed by a node-side **gateway** under the script's own identity and
rights. A Monaco-based **IDE** with type-checking against generated site typings, test mode with
simulated events and dry-run commands, and an inspector bridge for debugging.

## 2. Dependencies

| Uses | Used by |
|---|---|
| Node side: K, CFG (object types `scripts.script`, `scripts.httpEndpoint`, `scripts.library`), IHO (`ProcessSupervisor`), PIP (follows `WP_LOG` and `WP_SYS` for the triggers, §8), CMD, ALM, EVT (custom events), NOT, REG/STA/HIS (reads), AUT (call/start), IDN (Script identities), RGT, SEC (webhook secrets, secrets of HTTP entries), INT SDK (`SecureHttp`), LIC (`opt.scripting`), AUD | AUT (`callScript`), ALM (Script action), UIF (IDE) |
| Script host: Microsoft.ClearScript.V8 (MIT; bundles V8 BSD-3), Grpc.Net.Client, `typescript` npm package (Apache-2.0) loaded into a compiler isolate | |
| IDE: Monaco (MIT) with its bundled TypeScript worker, `@watchpoint/api-client` | |

## 3. Layout

Log event ids: 3000–3099 ([README §8](../README.md#8-observability-conventions)).

```
schemas/proto/script_host.proto              package watchpoint.scripthost.v1
types/script-api/watchpoint.d.ts             public API declarations (versioned with the API, docs comments en/fr/ar via @i18n tags)
Watchpoint.Scripting/
├── Contracts/ScriptDocument.cs (files, entry, identity, limits, triggers metadata), ScriptRun.cs, IScriptService.cs, ScriptErrors.cs
├── Internal/
│   ├── Host/ScriptHostManager.cs (process via IHO ProcessSupervisor; deployment, crash recovery), HostLink.cs (session: correlation, writer),
│   │   ScriptHostServer.cs (local socket/pipe gRPC server), FailurePolicy.cs (suspension), EventBuffer.cs (invocations while not deployed)
│   ├── Compile/ServerCompiler.cs (asks the host's compiler isolate), SiteTypingsGenerator.cs
│   ├── Gateway/ScriptApiGateway.cs (dispatch API calls, rights), Handlers/*.cs (devices, commands, alarms, events, notify, http, storage, automations, time, log)
│   ├── Triggers/TriggerTable.cs (who listens to what), Listener.cs, TriggerFollower.cs (reads the log), TriggerMatcher.cs (rights, filters, what a handler is told),
│   │   TriggerCalls.cs (limits), WebhookTriggers.cs, ScheduleTriggers.cs
│   ├── Storage/ScriptKeyValueStore.cs (wp_scripting.kv), RunHistory.cs
│   └── Testing/TestSessionService.cs, InspectorBridge.cs
├── ScriptingModule.cs, ScriptingLog.cs
Watchpoint.ScriptHost/
├── Program.cs (--pipe; the one-time token in WATCHPOINT_SCRIPT_HOST_TOKEN, never on the command line), HostLinkClient.cs
├── Isolates/IsolatePool.cs, ScriptRunner.cs (per script: active + draining isolates, queue, concurrency), ScriptIsolate.cs (one per
│   published version: slices, CPU watchdog, heap limit, timers, API calls), IsolateThread.cs, CpuShareMeter.cs, EffectiveLimits.cs,
│   ApiBindings.cs (the only host object: JS ↔ gRPC calls)
├── Runtime/bootstrap.js (lockdown + runtime), watchpoint.js, wp-date.js, wp-csv.js, wp-crypto.js (embedded)
├── Compiler/CompilerIsolate.cs (typescript.js, T8.05), ModuleLoader.cs (site libraries, bundled utilities)
└── Inspector/InspectorServer.cs (V8 inspector protocol over the link)
```

## 4. Script host process (T8.03)

- One script host process per node (M8), started on first use by `ScriptHostManager` through IHO's
  `ProcessSupervisor` (`Watchpoint.Integrations.Hosting.Contracts`: same readiness, liveness, restart and
  crash-loop rules as isolated hosts, IHO §6.2; one-time session token in the host's environment);
  resource limits as IHO §6.3 through `HostProcessLaunchers.ForMachine` (default memory 2 GB for the whole host).
  The build deploys the host with its V8 natives to `script-host/` next to the node (`ScriptHost.Deploy.targets`).
- Protocol `script_host.proto`: host is the gRPC client on a local pipe/socket (as IHO §5.1),
  bidirectional `Session` stream with messages: `Deploy(scriptId, version, compiled JS modules,
  source maps, limits)`, `Undeploy`, `Invoke(scriptId, handlerId, payload, invocationId,
  deadline)`, `InvocationResult`, `ApiCall(scriptId, version, invocationId, method, args JSON)` /
  `ApiResult`, `Log`, `Metrics`, `TimerFired` (timers live in the host), `Compile(files)` /
  `CompileResult`, `Inspector` frames, `Status` (every status interval: the liveness signal), `ScriptFault`
  (an isolate died: the node redeploys the script). `Hello`/`Welcome` open the session (token, protocol
  version 1). `Compile` is answered `scr.compile.failed` until the compiler isolate (T8.05); inspector frames
  are ignored until T8.06.
- Payloads JSON (UTF-8) with a 1 MiB cap per message (larger → error `scr.payload.too_large`), checked on both
  sides: invocation arguments and results, API call arguments and results.

## 5. Isolates and limits (T8.03)

- One **V8 isolate per published script** (ClearScript `V8ScriptEngine` with
  `V8ScriptEngineFlags.EnableTaskPromiseConversion`, no host objects except the API bindings,
  `AllowReflection = false`, no `require`, no `eval`/`Function` constructor). ClearScript has no API for the V8
  flag `--disallow-code-generation-from-strings`, so `bootstrap.js` locks the realm before any script code runs:
  `eval`, `Function` and the constructors of async, generator and async generator functions throw `EvalError`;
  `WebAssembly`, `SharedArrayBuffer`, `Atomics` and the engine's `console` are removed. The bindings object is
  passed to the bootstrap function and captured in its closure, never put on the global object (the only
  non-standard global left is ClearScript's own non-configurable `EngineInternal`, plain JavaScript helpers).
  Async handlers of one isolate interleave on its single thread; script code runs in *slices* (top-level code,
  handler start, continuation after an API result, timer callback), each timed and guarded by the watchdog.
- Modules: ES modules compiled from TypeScript; imports only of the script's own files, site
  libraries (`@site/<lib>`), and bundled utilities (`@wp/date` (date-fns subset, MIT), `@wp/csv`,
  `@wp/crypto` (SHA-256/HMAC via host binding)).
- Limits (defaults, per script override within site maxima):

| Limit | Default | Enforcement |
|---|---|---|
| Heap | 64 MB | `MaxRuntimeHeapSize` (sampled every 5 ms; the hard V8 limit is set far above so a breach never ends the process); breach → isolate terminated, script restarted (counts as failure) |
| CPU per handler invocation | 2 s | Watchdog `Interrupt()` after deadline (CPU time measured as the time of the invocation's slices on the isolate's thread, summed across awaits) → invocation fails `scr.limit.cpu` |
| Total CPU share | 25 % of one core per script (sliding 1 min) | Invocations delayed when exceeded (queue) |
| Concurrent invocations | 8 per script (async handlers interleave on one thread per isolate) | Further queued (≤ 1,000, then dropped and counted: `scr.limit.queue`) |
| Timers | 100 active | `scr.limit.timers` |
| Pending API calls | 50 | `scr.limit.pending` (script host, and again in the gateway) |
| API calls | 200 per second, 1,000 at once after a quiet time; `devices.find`, `device.history` and `alarms.query` count as 20, `storage.set`, `storage.delete`, `events.emit`, `virtual.define`, `virtual.remove` and a change of an alarm as 5 | `scr.limit.calls`, before anything of the call is read (gateway) |
| Alarms | 20 raised a minute each on its own, 40 at most | Counted in an open one, then `scr.limit.alarms` (§7 *Alarms*) |
| Events | 60 a minute, at most 60 at once after a quiet time, 16 KB each | `scr.limit.events`, `scr.limit.event_size` (§7 *Events*) |
| Messages to other scripts | 600 a minute, at most 100 at once after a quiet time, 64 KB each | `scr.limit.messages`, `scr.limit.message_size` (§7 *Messages*) |
| Notifications | 10 a minute, at most 10 at once after a quiet time | `scr.limit.notifications` (§7 *Notifications*) |
| Automations | 60 starts a minute, at most 60 at once after a quiet time | `scr.limit.automations` (§7 *Automations*) |
| Virtual devices | 200; 60 changes and 600 values a minute, as many at once after a quiet time | `scr.limit.devices`, `scr.limit.device_changes`, `scr.limit.device_values` (§8 *Virtual devices*) |
| Outbound HTTP | 60 requests per minute, 10 at once, 1 MB each way (§9) | `scr.limit.http` (gateway) |
| Storage | 10 MB per script, values ≤ 256 KB | gateway |

- **Failure policy**: an exception or limit breach aborts only that invocation (logged with
  source-mapped stack). Counted: `scr.script.error`, `scr.limit.*` except `scr.limit.queue`,
  `scr.payload.too_large`, `scr.module.not_allowed`, `scr.api.invalid_arguments`, and failing timer callbacks; not
  counted: host unavailable, replaced version terminated, full queue. A suspended script is undeployed from the
  host (no timers) until resumed; a new version that loads ends the suspension. ≥ 10 failures in 5 min → script **suspended** (system event
  `scripts.suspended`, alarm-able), resumed manually or after `scr.suspendCooldown` (30 min) if
  configured.
- Host crash: node restarts the host, redeploys published scripts; events that arrived meanwhile
  are delivered from the subscriber's buffer (≤ 10,000 per script, older dropped) unless the
  script declares `skipStaleAfter` (e.g. 60 s) — then older ones are skipped.
- A deployment that the node gave up (no answer in time) leaves nothing behind: when the host answers after all, the
  node makes it run what is published, or nothing. What is done to one script is done one after the other; scripts
  do not wait for each other, and at most 4 load at once.

## 6. Deployment (T8.03, T8.04)

- Scripts are CFG object types `scripts.script` (below) and `scripts.library` (files, exported API; T8.05). Publish
  validation = **server compile** (§11) with zero errors; dependencies on libraries resolved by version
  (scripts pin `@site/lib@<publishedVersion>` implicitly at publish).
- **`scripts.script`**: `key` (one script has it), `name`, `description`, `enabled`, `identity` (a user), `entry` and `files` (path → text),
  `httpEndpoints` (ids, at most 20, §9), `eventTypes` (§7 *Events*), `skipStaleAfter` (seconds), `limits` (`heapMb` 8–512, `cpuMs` 50–10,000, `cpuSharePercent` 1–100, `concurrent` 1–32, `timers` 0–1,000; what is not
  given has the value of §5). At most 50 files and 1 MB together; names of letters, digits, `_`, `-` and `.`, with folders. Until the
  server compiles (T8.05) the files are `.js`; `.ts` is refused (`scr.document.typescript`).
- **Who may publish one**: the identity is a script user that people made, and who publishes has every right of it
  (`scr.identity.not_delegable`), as for automations (AUT §5). A script that is on needs a step-up proof at every
  publish, whatever changed: its code does not say beforehand what it will do. For a script that is off, a missing licence
  or right is a warning, so that switching one off never fails.
- **One node runs the scripts**: the one with the lease `scripts` (CLU §5). It follows what is published, by any node, and begins
  after every start with nothing but the published scripts. When it loses the lease it refuses every call, cancels those
  under way and ends its script host, before another node can have the lease.
  **What such a change of the node loses** (also a restart): what the script had in variables, its timers,
  handlers that were running, and a suspension with its count of failures. What was published and what it stored (§8) stays.
  Nothing old is run again. What must not be lost does not belong in a script alone: an alarm rule or an automation waits for it.
- A published version that does not load is told once (system event `scripts.notDeployed`) and the one before it goes on, on the node
  that runs one. That the script host, the licence or the database is missing is tried again every 10 s.
- Apply: `Deploy` new version into a fresh isolate, run its top-level module code (registers
  handlers via the API, max 5 s), then atomically switch triggers to the new isolate and
  `Undeploy` the old one after its running invocations finish (≤ 30 s, then terminated:
  `scr.script.terminated`). Storage is kept across versions (it belongs to the script id; an API call carries the
  version too, which decides the identity, §7). A version that fails to load (top-level error, `scr.limit.cpu` at registration, refused import) is
  discarded and the previous one keeps running. Handlers are registered by the top-level code only
  (`on.<kind>(…, fn)` → id `<kind>:` and the first 16 hex digits of the SHA-256 of its filter as JSON, with `.2`, `.3` for the same filter again); so a
  call that waited while another version was loaded finds the handler with the same filter there, or none (`scr.script.no_handler`: the call is dropped and is no failure of the script). Exported functions are handlers `export:<name>`.
- `opt.scripting` licence feature required (LIC gate); without it publish is refused.

## 7. Script API (T8.04)

Declared in `types/script-api/watchpoint.d.ts` (module `watchpoint`). Excerpt:

```ts
import { on, devices, commands, alarms, events, notify, http, storage, automations, time, log, virtual } from "watchpoint";

on.event({ path: "doorPosition.forced", scope: { locations: ["Building A"] } }, async (e) => {
  const door = await devices.get(e.source);
  const cams = await door.linked("cameraViews");
  for (const cam of cams) await commands.send(cam, "ptz.gotoPreset", { preset: "door" });
  await alarms.raise({ title: `Forced: ${door.name}`, priority: 200, source: door.id });
});

on.property({ device: "Room 101 temperature", property: "measurement.value" }, (c) => { /* c.value, c.previous */ });
on.alarm({ transition: "acknowledged", rule: "std.ac.door.forced" }, handler);
on.commandResult({ command: "openable.open" }, handler);
on.schedule({ cron: "0 20 * * 1-5" } | { calendar: "night", edge: "start" }, handler);
on.webhook("occupancy-in", { schema: {/* JSON schema */} }, async (req) => ({ status: 200 }));
on.message("channel-name", handler);                           // from other scripts
export async function countPeople(zone: string): Promise<number> { … }   // callable from automations (typed)
```

| Area | Members (all async; rights of the script identity apply) |
|---|---|
| `devices` | `get(idOrName)`, `find(selector)` (locations, types, categories, tags, devices, text; > 1,000 results are refused, not cut off), `device.state()`, `device.prop(path)`, `device.history(path, { from, to?, bucketSeconds? })` (HIS §7.1: ≤ 1,000 spans or 5,000 changes), `device.linked(kind)` (from both ends) |
| `commands` | `send(device, command, args, { await: "accepted"\|"completed"\|"verified", reason?, priority?: "normal"\|"background" }) → CommandResult`, `sendGroup(selector, …)` (≤ 500 devices): see *Commands* below |
| `alarms` | `raise({ title, priority, source? }) → AlarmRef` (rule `script.<scriptKey>`), `comment`, `acknowledge`, `close(alarm, { report? })`, `query(filter?)` (open ones, the most urgent first; > 1,000 are refused): see *Alarms* below |
| `events` | `emit(name, payload?)`: only events the script declares in its document (`eventTypes`): see *Events* below |
| `virtual` | `define({ id, type, name, location })`, `set(id, property, value)`, `health(id, connectivity)`, `remove(id)`: see §8 *Virtual devices* |
| `notify` | `send({ to: { users?, groups?, contacts?, rosters? }, subject, body, channels?, priority? })`: see *Notifications* below |
| `http` | `fetch(url, init)` subset (method, headers, body string/JSON, timeout ≤ 30 s, 1 MB each way): only to the entries of the script (`httpEndpoints`, §9) |
| `storage` | `get/set/delete/list(prefix)` per script, JSON values, replicated (M9) |
| `automations` | `start(automation, parameters?) → { run }`, `run(automation, parameters?, { timeoutSeconds? }) → { run, succeeded, error }`: only `called` ones, see *Automations* below |
| `time` | `now()`, `inSchedule(calendar)`, `zoned(zone?, at?)` (left out: the zone of the site, now), timers `setTimeout/setInterval/clearX` (host-side) |
| `log` | `debug/info/warn/error` → script console (live), logs (EventId 3050) |
| `messages` | `publish(channel, payload)` to other scripts' `on.message`: see *Messages* below |

The gateway (`ScriptApiGateway`) is the only way from a script to the product, and it trusts nothing the script
host says it has checked. For every call, in this order:

1. **Limits** (§5), per script: another script is not touched.
2. **Identity**: that of the version that made the call. A version may call from its loading until its last invocations
   have had their time after a newer one took over; one that did not load, or whose deployment was given up, no more; calls of any other version are refused. The identity must be a
   script user that is enabled and valid now, otherwise every call is refused, also one that needs no right
   (`scr.api.identity_unusable`). An invocation counts only when one of this script runs under that id.
3. **Arguments** against JSON schemas made from the d.ts by `tools/script-api-schemas` (`types/script-api/schemas.json`, in
   the repository; `pnpm run typecheck` fails when it is not the current one). Members the d.ts does not have are refused.
4. **Rights**, by the method, for the target (RGT): device scope, permission per call, e.g. `commands.<cap>.<cmd>`. They are
   asked at each call, so a right that is taken away holds for the next one. What the identity may not see is
   answered like what does not exist (`scr.api.not_found`); reading devices needs `operate.devices.view`, history
   `operate.history.view` too.

A **name** is the one the product shows, upper and lower case as it is. One that fits two things the identity sees is refused
(`scr.api.ambiguous_name`); a place can be given with those around it (`Building A/Floor 1`). An id always works. An empty
selector or list is refused, so that a mistake never means "everything".

**Commands** go to CMD like those of everybody: issuer `Script` with the script, its run and its identity; CMD checks the
right, schedule, reason and arguments for the device (CMD §5), and the audit has all three.

- `send` ends when the command did what `await` says, when it ended in another way, or after two minutes: then `outcome` is null and the command
  goes on. What CMD refuses throws.
- One that needs a **second person** comes back at once, whatever `await` says: `succeeded` false, `outcome` null, `awaitingApproval` true. No call is held
  until somebody decides; the result comes with `on.commandResult`.
- One that needs a **reason** is refused without it (`commands.reason.required`); nothing is filled in. When the right of the identity asks for a **proof** at each use, the script
  is refused (`commands.step_up.not_possible`). What the site asks of people for critical commands (`Commands:StepUpForCritical`) is given once, at the publish (§6).
- `sendGroup` is all or none: CMD checks every device before it records anything, and the refusal names one that may not get the command
  (`details.device`). A right that goes away after that ends the single commands it holds for; `results` has each device with its code. It counts as 20 calls.
- **The log does not answer**: the node asks again for 30 seconds, always with the one key of the call, so that it is one command. Then
  `pipeline.operation.not_taken` (nothing happened) or `scr.api.not_confirmed` (it may still happen). A new call is a new command, so a script must
  not simply repeat after the second. When the lease goes to another node meanwhile, the call ends like this too, and the new node does not repeat it. An error of the log that
  never changes, such as a record that is too large, is answered at once.

**Alarms** go to ALM (§7.4 there), which asks for the rights where the alarm is; what the identity does not see is `scr.api.not_found`.

| Call | Right of the identity |
|---|---|
| `raise` | `alarms.raise.script` and `alarms.view`, both for the device (without one: for everything) and the priority |
| `comment`, `acknowledge` | `alarms.comment`, `alarms.acknowledge` |
| `close` | `alarms.close` and `alarms.acknowledge`, always both: whether it works does not hang on who was faster. Without the report a rule asks for `alarms.closeWithoutReport` too. Closed already is no error |
| `query` | `alarms.view`; titles are in the language of the identity (EVT §9) |

- The alarm keeps the **id of the script**; the key `script.<key>` is only what the rule is called. Two scripts that exchange their keys do not exchange their alarms.
- **Too many**: more than 20 in a minute are counted in the last open one of that minute that is at least as urgent, whose id comes back; an urgent alarm is never
  hidden in a less urgent one. Without such a one they are raised, up to 40 in a minute, then `scr.limit.alarms` (arg `max`). The log says it once a minute (3021). What was refused does not count.
- **The log does not answer**: as for commands, with the one id of the alarm or of the change. On a single node an alarm is shown before its record is in the log (#997): then it is there, and the record follows.
- The **title and the comments** come from the author of the script and are kept with the alarm: no names of persons in them.

**Events** are system events (EVT §6) with the kind `script.<key of the script>.<name>`. The document declares them, at most 50 with at most 30 fields each; names of events and fields are
letters and digits, begin with a small letter and stand there once:

```json
"eventTypes": { "roomFull": { "title": { "default": "Room is full" }, "severity": "warning",
  "fields": { "count": { "type": "integer", "required": true }, "guest": { "type": "string", "personal": true } } } }
```

- A field is a `string`, `integer`, `number` or `boolean`. What does not fit the declaration of the version that calls is refused (`scr.api.invalid_arguments`), also a name it does not declare.
- `emit` needs `events.emit.script` of the identity. It ends when the event is in the log. **The log does not answer**: as for commands, with the one id of the event.
- **Too many**: 60 a minute, and at most 60 at once after a quiet time, then `scr.limit.events` (arg `max`); the log says it once a minute (3021). More than 16 KB: `scr.limit.event_size` (arg `kilobytes`). What was refused does not count.
- **Known on every node**: a node reads the declarations of all published scripts when it starts, before the alarm rules, and after each publish; also those of a script that is switched off. The
  prefix `script.` belongs to scripts alone, so an event never takes the name of one of the product. The record keeps the **id of the script** (`origin`, `corr.script`): the key can change.
- **In use**: a publish after which the script would no longer declare an event that an alarm rule or an automation names is refused (`scr.event.in_use`, args `events`, `count`, `references`), unless that is
  changed or deleted in the same draft. A new name, another key, two scripts that exchange their keys and a deleted script count too. A rule and the script that declares its event can be published together.
- The **title** is the text of the author as it is (`default`), in the journal and in notifications. No names of persons in it: fields about a person are declared `personal`, and then
  handled like those of the product (EVT §7.1).

**Messages** go from one script to every other one that listens on the channel, and never to the sender itself. All scripts of a site run on one node, so a message stays in its memory: it is
kept nowhere and is in no log, and a script that does not run at that moment misses it. Nobody listening is no failure. `publish` ends when the handlers are asked for, not when they have run.

- No right is needed: a message reaches only scripts, and each of them still does only what its own identity may do. So **what one script passes on, the other knows**, also what its identity may not
  see; who writes the sender is responsible for that, and for personal data in it. `from` is set by the node.
- The payload has at most 64 KB as JSON (`scr.limit.message_size`, arg `kilobytes`). 600 messages a minute and at most 100 at once, for each script (`scr.limit.messages`, arg `max`; the log says it
  once a minute, 3021): far fewer than may wait for a script, so that one sender does not take the place of everything else that starts the other.
- A message counts in the chain like a record of the log (§8 *Chains*).

**Notifications** go out through NOT with the kind `script.message`, to users, groups, contacts and rosters of the site, by id or by name (the sign-in name of a user). Never to an address: the
schema has none, and NOT refuses one to this sender.

- The identity needs `notifications.send.script`, asked before anything is looked up. Who has it may **name** every recipient of the site; the names are not checked against what the identity sees.
  One that does not exist is `scr.api.not_found`, one that fits two `scr.api.ambiguous_name`, and then nobody gets it. When none of them can be reached, `scr.notify.nobody`; held back by quiet hours or maintenance is not that.
- **Never before an alarm**: they go after every other message of the channel and take a tenth of its quota at most, whatever `priority` says (NOT §7, §11). `priority` still decides about quiet
  hours and maintenance.
- 10 a minute for a script (`scr.limit.notifications`, arg `max`, told like the others). What was refused before does not count.
- The text is that of the author. It is stored with the message and can go to people outside; the product does not know what in it is personal: **the author is responsible for it**.
- The request has the id of the run and the identity. It is done when NOT has stored it, not when it has arrived.

**Automations** are started by key or id, through `IAutomationStarts` (AUT §7.8), and only those with the trigger `called`. They act as their own identity, not as that of the script.

- The identity needs `automations.run` for the whole place of the automation. One it may neither start nor see (`automations.view`) is `scr.api.not_found`; one it only sees is `scr.api.forbidden`.
- `start` ends when it is decided that the run begins or has its place in the queue. What the rules of a start refuse (AUT §7.2) throws with their code, such as `aut.start.disabled`. Not decided after 30 s: `scr.api.not_confirmed`, it may still begin.
- `run` waits for the end, 60 s when the script does not say, 900 s at most; then `scr.api.timeout` (arg `seconds`), and the run goes on. A run that fails is an answer (`succeeded` false, `error`), no exception.
- **The log does not answer**: as for commands, with the one id of the run.
- 60 a minute for a script (`scr.limit.automations`, arg `max`, told like the others), a tenth of what all automations of the site have (AUT §7.2); a call counts as 10.
- Each start is in the audit as done by the script (AUT §7.8).
- The other way round: an event of a script starts an automation (AUT §6 `scriptEvent`). That an automation calls a function of a script (`callScript`) and the action *Script* of an alarm rule are not there yet: #1026.

**Runs and causes.** The node gives every invocation a run id; the host never names one. Every record of what a script does says which script and run caused
it, and how many runs of scripts led there (`corr.script`, PIP §5.2): 1 when something else than a script began it, one more than the record that triggered it otherwise. Code outside of functions
and timers have no run; they count as many as the deepest run of the script that began in the last minute, else 1. Above 10 nothing is started (§8 *Chains*).

**Values** are plain JSON without their kind: a time is ISO 8601 text, a duration a number of seconds, a position
`{ lat, lon }`. `prop` gives null for a value that is not good or uncertain; `state()` has it with its quality. What is personal in a
value is not known to a script whose identity may not see it (`operate.personalData.view`, MOD §4.6). Times in arguments
need a zone.

**Errors** are thrown in the script as `WatchpointError { code, message, details }`: the message is the text of the UI in
the language of the identity, `details` has the arguments of the error and `fields` (`path`, `code`) for what does not
fit. What a module says for developers, and what goes wrong in the node, stays in the node (log 3030).

What is published stays: a member is added, never renamed or removed. Lists of values in answers can grow: a script
treats one it does not know as "other", which the d.ts says at its top.

## 8. Triggers, virtual devices, webhooks, storage (T8.04)

- **Registration**: the handlers that the top-level code registered come with the answer to `Deploy`. The node checks each against the schema of its kind (from the d.ts, §7). One that
  does not fit never starts: log 3026 says which and why, and the version runs on, because the top-level code has run already.
- **From the log** (`event`, `property`, `alarm`, `commandResult`): the node that runs the scripts follows `WP_LOG` and `WP_SYS` itself (`ILogConsumerFactory.FollowAsync`, looks every
  100 ms), and reads only the kinds of records that a handler wants: no handler, no reading. It is **no partition subscriber**: those run where the partition of a device is processed, which
  in a cluster is every node, while the scripts run on one. A subscriber would have to send what it finds to that node, and lose it or send it twice when either of them changes. It would
  also stand in the way of the alarms, which come from the same thread.
- **From now on**: reading begins at the end of the log, when the first handler is there (log 3028, with the position). What happened before starts nothing: after a restart, after a takeover
  by another node, and while nobody listened. While the script host is away, calls wait in its buffer (§4) as before.
- **What a handler is told** comes from the record, never from what the node knows meanwhile: both values of a property, the state of an alarm at that moment. `time` is that of the
  source when it gave one. A property starts a handler when its value is another one, and when it had one and has none for a moment, or gets one again; the first value known and a change of the quality alone do not. Records that a remote host sent
  later (`replayed`) start nothing.
- **Rights**, asked for each record as they are then: `operate.devices.view` for properties and ends of commands, `operate.events.view` for events of a device (over everything for those of a server),
  `admin.systemEvents.view` for those of the system and of scripts, `alarms.view` and the audience for alarms (ALM §7). What the identity may not see starts nothing and is told nowhere. Without
  `operate.personalData.view` personal fields are left out, a filter on one fits nothing, and a property in which nothing else changed starts nothing.
- A name in a filter that the site does not have is told once for a version (log 3027); the handler starts as soon as the site has it. The devices of a filter are looked for again when
  devices or rights change, not for each record.
- An alarm or a command can be in the log a moment before this node knows it. The follower waits for it, 2 s at most; then the record starts nothing, log 3035 says so, and the next such
  ones do not wait for a minute.
- **Schedules** (`schedule`) are time triggers of SCH, no clock of their own. They fire on the node that runs the scripts: an instance of `TimeTriggerService` under the lease `scripts`
  (`LeasedTimeTriggers`, SCH §5), with the stored state of SCH. The expression is read in the time zone of the site, and a new zone counts within a minute. Two handlers of a script with the same schedule share it. One that never
  comes is told (3026), a calendar that does not exist too (3027); it starts when there is one.
  - **Missed**: a time at most **2 minutes** old is made up for, because a restart or a takeover lasts about as long; an older one is not. A schedule that is new begins with the next time.
  - **Twice**: in one case. When the node ends after it has started the handler and before it has noted the time (usually milliseconds), the next one starts it again with the same `time`. A script for which that matters keeps the last `time`
    in its storage and compares. A clock that is set back repeats nothing (SCH §5).
  - `time` is the planned time; `edge` is the one the handler asked for, with `both` what the calendar does then.
- **Messages** (`message`): §7 *Messages*. They come from no log.
- **Too much**: the follower never waits for a script. A script has at most `1,000` calls waiting beside those that run (§5). What does not fit is dropped (`scr.limit.queue`), and so is what
  is older than `skipStaleAfter` (`scr.event.stale`). Both are counted in a metric and told at most once a minute for a script (log 3025 with the number). Calls are *begun* in the order of the log; with
  `concurrent` above 1 they run side by side. The two logs are read each on its own: between an event of the system and one of a device there is no order.
- **Chains**: what a script caused itself does not start it. What another script caused starts it with one more in the count (`corr.script.depth`, §7); above **10** nothing is started
  (`scr.limit.chain`, counted and told as above). An alarm that a rule raises from an event of a script, and the commands of its actions, carry that cause too (ALM §7.4), so the
  ring script → event → rule → alarm → script ends like any other. What an automation does carries the cause of its start (AUT §7.8) and adds nothing to the count. So a script is not told of what an automation did because
  of it: it waits for it with `run`. Not counted: a ring through a real device, because the change that the device reports carries no cause, and one whose timers wait longer than a minute.
- **Virtual devices**: a script defines devices of its own, of any device type of the catalogue. They are written and reported in the node itself: there is no package and no connection for them, because both
  would need a host process, a hidden object of the configuration and an import of inventory for what the node already has at hand.
  - **Where they are**: each script has one server of the type `virtual.server` (SCM §7), made with its first device; the connection of that server is the script (REG §6 step 1b). Nobody else makes such a server
    or puts devices there, and a script reaches nothing but its own. States, alarms, history, synoptics and rights treat them like any other device.
  - **`define`** adds the device, or gives it the name and the place the script says now; when nothing differs, nothing is written. A name that a person gave stays and is the one shown. The same id with
    another type is refused (`scr.virtual.other_type`): remove it first. A device made again, after `remove`, from a backup or by an older version, has the same id as before, so what names it still fits;
    with another type it is another device. Once defined it is online. **`remove`** is no error when there is none. A device the script no longer defines stays until it is removed.
  - **`set` and `health`** are done when the log has them. A property must be one of the type (`scr.api.not_found`; those of `health` are said with `health`), its value is checked as that of any device (PIP §6.2).
    Nothing is kept of what is said of a device that is switched off. There is no call for events of a device yet.
  - **Right**: `devices.virtual.script` for the whole place, at every call; for the place before and the one after when the device moves.
  - **Limits**, each with its own code: 200 devices (`scr.limit.devices`), 60 changes a minute by `define` and `remove` together (`scr.limit.device_changes`: a script that defines and removes in turn cannot fill
    the history of changes), 600 values a minute by `set` and `health` (`scr.limit.device_values`).
  - **Commands** to them are refused: no connection takes them (`commands.connection.missing`).
  - **Chains**: what a script says of its device carries the script (`corr.script`), so a ring through such a device ends as any other.
  - **Licence**: a device counts by its type, like any other device of that type (LIC §6). One more than the licence has is refused with the code of the configuration (`config.licence.quota_exceeded`, `config.licence.restricted`).
  - **Audit**: `scripts.deviceDefined` (new, or changed) and `scripts.deviceRemoved` with script, run and identity; values are in the history only.
  - **While the script does not run**, its server is offline: when it is switched off, suspended, has no licence or did not load, within 10 s; when it is the script host that is away, after 60 s. One node says so, the one that
    runs the scripts. A node that stops or loses the lease says nothing, so a change of the node is no change of the devices.
  - **When the script is deleted**, its server and devices go with it, within 10 s after the publish, by the node that runs the scripts. That is refused while an alarm rule, an automation, a synoptic or the like names one of
    them (`scr.virtual.in_use`), unless the same draft deletes or changes that. It is not done in the publish itself: after a backup that brings back the devices and not the script the same has to happen without one.
  - **The script is the source of its devices.** An export leaves them out, with their server and links; what names them is then open in another site until it is set again there. Where a script is
    published, by an import, an older version or a backup, its next `define` makes its devices; devices without a script do not stay.
- **Webhooks** (`webhook`): `POST /api/v1/scripts/hooks/{scriptKey}/{name}`, a JSON object of at most 64 KB, without sign-in.
  - **Signature**: the header, the form and the 5 minutes of AUT §6, one implementation (`HookSignature`). No shared token (issue #696).
  - **Secret**, one for each webhook: `POST /api/v1/scripts/{id}/hooks/{name}/secret` makes it (32 random bytes) and shows it once; it is kept in SEC. Another one takes the place of the old one at once. Who makes it can start
    the script from outside, so it needs what a publish of the script needs: `config.scripts.edit`, every right of the identity (`scr.identity.not_delegable`), a fresh proof, and the desktop (API §5.3); audit
    `scripts.hookSecretMade`, without the secret. Once it is made it is answered, also when the audit cannot be written at that moment: the entry waits and is tried again. Only for a webhook that the running version has (`scr.hook.not_registered`), because only its code says which there are. It is in no export, and goes with the script, or as
    soon as a version runs that has no such webhook in its code; one that is there and never starts keeps it.
  - **Order**: the size and the limits of the API for each address (API §4.2), the signature, 60 signed requests a minute for each webhook (429), the body against the schema (400 with the places), then the handler.
    Only signed requests count, so nobody else can use them up.
  - **Refusals**: no such script or webhook, off, no secret, too old, wrong signature: always the same 401 (`common.unauthenticated`); the reason is in the log (3041), once a minute.
  - **Any node takes it** and looks at the signature; the one that runs the scripts is asked (`INodeCalls`, PIP §8.4) and looks at it again. When there is none, or the script does not run: 503.
  - **Once**: the id under the signature, or else the signature, is written to `wp_scripting.hook_calls` in one step before the handler starts, so of two at the same moment one starts it, also over a change of the node.
    The same request gets the answer that was given, or 409 (`scr.hook.running`) while there is none; that stays so when the node ended in between. It is known for 5 minutes, and for as long as the signature is fresh when the clock of the sender
    is ahead or the same id comes signed anew; then it is deleted by the clock, with the answer, because that can hold personal data. When it cannot be written: 503, and nothing starts. What was refused before it started (a full queue) can come again; when the script host ended, nobody knows how far the handler got: 503, and that stays the answer.
  - **Answer**: what the handler returns: a status of 200–299 or 400–599 and JSON of at most 64 KB, always `application/json`; nothing is 204. It sets no header and sends nobody elsewhere (no 3xx). Something else: 500, `scr.hook.answer_invalid`.
    It threw or reached a limit: 500 with the code, never its text. After 10 s: 504 (`scr.hook.timeout`); what the handler does goes on, within the limits of every run.
  - **Schema**: `type`, `properties`, `required`, `additionalProperties` (true, false), `items`, `enum`, `minimum`, `maximum`, `minLength`, `maxLength`, `minItems`, `maxItems`, `title`, `description`; 16 KB, 200 values of an `enum`, each a text,
    a number, a boolean or null, and 64 levels (as for a body). Nothing that can take long in the node, where the request waits: no `pattern`, no references, no alternatives, and a body is gone through once, whatever
    the lists of the schema are (measured: 30 ms at most for 64 KB). With another one the webhook never starts (3026); nor does a handler of any trigger with half a
    character in a text (an escape without its other half).
  - **Chains** begin at it: another system is outside. A ring through one is held only by the 60 a minute.
- **Storage**: `wp_scripting.kv (script_id, key, value, bytes)`: the JSON as text, as the script gave it; keys in the order of their bytes.
  `wp_scripting.storage (script_id, bytes, deleted_at)` has the sum: writers of one script take turns on its row, so nothing gets past the
  10 MB. A value counts its key, its JSON and 100 bytes. What makes less of it is always possible; what has no room is refused
  (`scr.limit.storage`, one value over 256 KB `scr.limit.storage_value`) and changes nothing. A write has
  reached the database when the call returns. What a deleted script kept stays 30 days at least, for a publish that brings
  the script back, and goes with the first publish of scripts after that. Replicated with the database (M9). Secrets must not be stored there (documented; secrets are
  provided to HTTP calls through the endpoint allow-list, §9).

## 9. HTTP allow-list and security (T8.04)

- **`scripts.httpEndpoint`** is an object of the configuration: `key` (one entry has it), `name`, `description`, `baseUrl` (https, no user name, `?` or `#`),
  `methods`, `headers` (name → value), `secretHeaders` (name → write-only field, CFG §6.3), `tls` (`system`; `ca` with `caPem`; `pin` with
  `pinSha256`; INT §10). Rights: `config.scripts.view` / `.edit`. A script names the entries it uses (`httpEndpoints`, ids);
  an entry that a script names cannot be deleted.
- **Secrets**: at the publish the value moves from the draft to a secret of its own in the vault (owner `Scripting`, the entry); the document has its id
  only. At least 8 characters of visible ASCII. It stays while the entry leads to the same place: with another `baseUrl` or `tls` it
  must be given again (`config.secret.required`), also when a publish is undone, because **a secret never follows to another address by itself**.
  One that is no longer used is deleted after the publish. An ordinary header whose name looks like a credential (`auth`, `cookie`, `key`,
  `token`, `secret`, `password`, `credential`, `signature`, `session`) is refused (`scr.endpoint.header_secret`).
- **Proof**: a new entry, and a change of `baseUrl`, `methods`, `headers`, `secretHeaders` or `tls`, needs a step-up proof. Another name does not.
- **The node sends the request**, not V8. The address must be `baseUrl` or below it, in whole parts of the path; one with a part that goes up, in
  any encoding, is refused. Of several entries the one with the longest path counts. Entries are read at each request, so a
  change holds at once on every node.
- **Where it may lead** is decided at each connection, on the addresses the name has then, all of them, and the connection goes to the address that was
  checked (INT §10 `CreateGuardedClient`): never to this machine or another node of the cluster (any port), nor to the ports of the database, event log
  and telemetry servers in the settings of the node, nor to what INT §10 never allows. Other addresses of the site's network are allowed: the
  systems scripts are for are there. No proxy, no cookies, a connection of its own for each request. A node whose name and addresses this node does
  not know cannot be recognised.
- **Redirects are not followed**: the script gets the answer as it is, and may ask for the new address when an entry has it.
- **Headers of the script**: refused (`scr.http.header_not_allowed`) when the entry sets them, when they belong to the connection (`Host`,
  `Content-Length`, `Proxy-*`…) or cannot be sent. So is `Accept-Encoding`, in an entry too: an answer comes as plain text, which the node can
  read. The methods of an entry hold for the other system too, so a script may not set a header that names another method
  (`X-HTTP-Method-Override`, `X-HTTP-Method`, `X-Method-Override`); an entry may. `body: null` is no body.
- **Answer**: `Set-Cookie` is left out. Where a secret of the entry stands in the answer, as it is or as in JSON or an address, there is `***`.
  Another encoding is not recognised: who sets up an entry must not point it at a system that sends back what it gets.
- **Limits**: 60 requests a minute and 10 at once for each script (`scr.limit.http`; a refused one counts too), 1 MB for a request and for an answer, as
  for every call (`scr.payload.too_large`), 30 s in all (`scr.http.timeout`). Any other failure is `scr.http.failed` without a
  reason, which is in the log of the node (3031, 3032).
- Every API call is attributable (run id, script, identity); commands/alarms audited as usual
  with issuer Script.

## 10. IDE (T8.05)

- Configuration side `/config/scripts/{id}`: file tree (multi-file), Monaco editors with
  TypeScript worker configured with `watchpoint.d.ts` + **site typings** + library declarations;
  problems panel (all files) with plain explanations for common TS errors (mapping table of TS
  error codes → localized hints), quick fixes from the language service + Watchpoint fixes
  (unknown device name → nearest names via Levenshtein from typings).
- **Site typings** (`GET /api/v1/scripts/typings`, ETag, regenerated on registry/model changes,
  per user rights scope): union types of device names (`DeviceName`), locations, tags, event
  paths, per-type property maps with enum literal types — e.g.
  `devices.get("Main entrance")` returns `DoorDevice` whose `prop("doorPosition.position")` is
  `"open" | "closed" | "forced" | …`. Large sites: names union capped at 20,000 entries
  (beyond: `string` with a completion provider calling `GET /api/v1/devices?text=`).
- Hover docs in the user's language (d.ts JSDoc with `@i18n` blocks), signature help, go to
  definition, find references, rename (within the script).
- Lint rules (custom TS-service-based checks): unawaited `commands.send`, `while(true)` without
  await in handlers, handlers registered inside handlers, storage writes in tight loops.
- Formatting: Monaco's TypeScript formatter (Prettier-like defaults).
- Snippets/templates: "React to a forced door", "Daily report", "Call a REST API",
  "People counter in a zone", "Virtual device from MQTT data".
- Versions: diff with the published version (Monaco diff editor), history list, rollback (CFG).

## 11. Server compile (T8.05)

`ServerCompiler` sends files + library declarations + `watchpoint.d.ts` + current site typings
to the host's **compiler isolate** (`typescript` package version pinned and identical to the
IDE's Monaco TS version — CI check), options `strict`, `target ES2022`, `module ESNext`,
`noEmitOnError`; returns diagnostics and emitted JS + source maps. Publish refused on any error
(`scr.compile.failed` with diagnostics). Compile time limit 20 s, memory 512 MB isolate.

## 12. Test mode and debugging (T8.06)

- **Test session** (`POST /api/v1/scripts/{id}/test-sessions` with the draft files): compiled and
  deployed into a separate **test isolate** with the same limits; API gateway in **dry-run
  mode**: reads are real (within rights), side effects are recorded not executed (commands "would
  send Open to Main entrance", alarms/events/notifications/http described; storage uses a
  throwaway copy of the script's storage; virtual devices simulated).
- Trigger simulation: pick a record from history (events, alarms, property changes — search UI)
  or build one with a form generated from the trigger's payload type; fire; results stream to the
  IDE console (logs, side effects, errors with source-mapped stacks, duration).
- Option "real commands on selected test devices" (permission `scripts.testReal`).
- **Debugger**: V8 inspector protocol (ClearScript `EnableDebugging` on the test isolate only)
  bridged over the host link and a WebSocket `/api/v1/scripts/test-sessions/{id}/inspector`
  (desktop configuration endpoint) to the IDE's minimal debugger UI (breakpoints in Monaco
  gutter, step over/into/out, continue, call stack, scopes/watch). Paused test isolates time out
  after 10 min. Never available on production isolates.
- Execution history (production): last 1,000 invocations per script (trigger, duration,
  outcome, logs excerpt, side effects summary) in `wp_scripting.runs`, metrics per script.

## 13. Data, API, errors, observability

Tables `wp_scripting`: `scripts`/`http_endpoints`/`libraries` (via CFG), `kv`, `storage`, `runs` (id, script_id, version,
handler, trigger summary, started_at, duration_ms, outcome, error, logs excerpt), `hooks`
(script_id, name, secret_ref), `test_sessions`.

| Method and path | Permission | Description |
|---|---|---|
| `GET/POST/PATCH/DELETE /api/v1/scripts…`, `/api/v1/script-libraries…` | `config.scripts.view/edit` | CFG-backed |
| `POST /api/v1/scripts/compile` | `config.scripts.edit` | Server compile of given files |
| `GET /api/v1/scripts/typings` | `config.scripts.edit` | Site typings (d.ts) |
| `GET /api/v1/scripts/{id}/runs` / `metrics` | `config.scripts.view` | History |
| `POST /api/v1/scripts/{id}/suspend|resume` | `config.scripts.edit` | |
| `POST /api/v1/scripts/{id}/test-sessions`, `…/{sid}/fire`, `DELETE …/{sid}`, WS `…/{sid}/inspector`, WS `…/{sid}/console` | `config.scripts.edit` | Test mode |
| `GET /api/v1/scripts/{id}/console` (WS) | `config.scripts.view` | Live production console |
| `POST /api/v1/scripts/hooks/{scriptKey}/{name}` | hook signature | Webhooks (§8) |
| `POST /api/v1/scripts/{id}/hooks/{name}/secret` | `config.scripts.edit`, the rights of the identity, proof | Makes the secret of a webhook: `path`, `secret` (§8) |

Errors: `scr.compile.failed`, `scr.limit.cpu`, `scr.limit.heap`, `scr.limit.timers`,
`scr.limit.pending`, `scr.limit.queue`, `scr.limit.chain` (§8), `scr.event.stale`, `scr.script.no_handler` (§6), `scr.limit.http` (args `max`, `pending`), `scr.limit.storage` (args `megabytes`), `scr.limit.storage_value` (args `kilobytes`), `scr.payload.too_large`,
`scr.script.error` (the script threw), `scr.script.terminated` (replaced version did not finish its drain),
`scr.script.suspended`, `scr.module.not_allowed`, `scr.http.endpoint_not_allowed`, `scr.http.method_not_allowed` (args `method`),
`scr.http.header_not_allowed` (args `header`), `scr.http.address_not_allowed`, `scr.http.timeout` (args `seconds`), `scr.http.failed`, `scr.api.invalid_arguments`,
`scr.api.unknown_method` (no such API method, or no gateway installed),
`scr.api.forbidden` (permission, target), `scr.api.identity_unusable`, `scr.api.not_found`, `scr.api.ambiguous_name`,
`scr.api.too_many_results`, `scr.api.not_confirmed` (§7 *Commands*), `scr.api.timeout` (args `seconds`), `scr.limit.calls`, `scr.limit.alarms`, `scr.limit.events` (args `max`), `scr.limit.messages`, `scr.limit.notifications`, `scr.limit.automations`, `scr.limit.devices`, `scr.limit.device_changes`, `scr.limit.device_values` (args `max`), `scr.limit.event_size`, `scr.limit.message_size` (args `kilobytes`), `scr.notify.nobody`, `scr.virtual.other_type` (args `id`, `type`), `scr.host.unavailable`, `scr.licence.missing`.
Of a document (§6): `scr.key.duplicate` (args `key`), `scr.identity.unusable` (args `reason`: `not_found`, `not_script`, `reserved`, `disabled`),
`scr.identity.not_delegable` (args `identity`, `permission`, `reason`), `scr.document.file_name`, `scr.document.entry_missing` (args `name`),
`scr.document.typescript`, `scr.document.too_large` (args `files`, `kilobytes`), `scr.event.in_use` (args `events`, `count`, `references`, §7 *Events*), `scr.virtual.in_use` (args `count`, `references`, §8 *Virtual devices*).
Of a webhook (§8): `scr.hook.not_registered` (args `hook`), `scr.hook.running`, `scr.hook.timeout`, `scr.hook.answer_invalid`.
Of an HTTP entry (§9): `scr.endpoint.address`, `scr.endpoint.header`, `scr.endpoint.header_secret` (args `header`), `scr.endpoint.secret_unusable` (args `header`, `min`),
`scr.endpoint.tls`.

| EventId | Level | Message |
|---|---|---|
| 3000 | Information | Script host ready (V8 {V8Version}), {Scripts} scripts deployed |
| 3001 | Error | Script host exited ({ExitCode}); restarting |
| 3002 | Warning | Script host session refused: {Reason} |
| 3003 | Error | Script host in a crash loop; next try in {Cooldown} |
| 3010 | Information | Script {Key} v{Version} deployed in {ElapsedMs} ms |
| 3011 | Warning | Script {Key} v{Version} not deployed: {Error} |
| 3012 | Warning | The published scripts could not be read; what runs goes on, and it is tried again |
| 3013 | Warning | The system event {Kind} of script {Key} was not published |
| 3020 | Warning | Script {Key} invocation {Handler} failed: {Error} |
| 3021 | Warning | Script {Key} limit breached: {Limit} |
| 3022 | Error | Script {Key} suspended after {Failures} failures |
| 3023 | Information | Script {Key} resumed |
| 3024 | Warning | Script {Key} isolate terminated: {Error}; deploying it again |
| 3025 | Warning | Script {Key} was not started for {Count} things that happened: {Reason} (once a minute for a reason) |
| 3026 | Warning | Script {Key} v{Version}: its handler on.{Kind} never starts: {Reason} |
| 3027 | Warning | Script {Key} v{Version}: its handler on.{Kind} does not start until the site has what it names: {Reason} |
| 3028 | Information | Scripts of this node listen to {Stream} from position {Position} on; what was before starts nothing |
| 3029 | Error | Script {Key}: the call of its handler {Handler} failed in the node |
| 3033 | Warning | The log {Stream} could not be read for the scripts; it is tried again (5 s later, whatever the fault was) |
| 3034 | Error | The record {Id} ({Kind}) started no script: it could not be matched |
| 3035 | Warning | The record {Id} ({Kind}) started no script: this node does not know what it is about; told once a minute |
| 3036 | Information | No script of this node listens to {Stream} any more; what happens from now on starts nothing |
| 3037 | Information | Script {Script} is gone: {Devices} devices it had defined were removed |
| 3038 | Warning | The devices that scripts define could not be looked after; it is tried again |
| 3039 | Warning | An audit record about a script is not written yet; it is tried again |
| 3040 | Error | Audit records about scripts are lost: {Lost} so far, the last one {Action} |
| 3041 | Warning | A request to a webhook of script {Key} was refused: {Reason} (at most once a minute for each reason) |
| 3042 | Warning | The webhooks of scripts could not be looked after; it is tried again |
| 3043 | Error | Script {Key}: a request to its webhook {Hook} could not be noted in the database |
| 3030 | Error | Script {Key}: the call {Method} failed in the node |
| 3031 | Warning | HTTP entry {Endpoint}: a request of script {Key} got no answer |
| 3032 | Error | HTTP entry {Endpoint}: a request of script {Key} was not sent, a secret cannot be read |
| 3050 | Information | [script {Key}] {Message} (script log) |
| 3090 | Information | Script host process ready (V8 {V8Version}) (host's stderr) |
| 3091 | Error | Script host process lost its link to the node: {Reason} (host's stderr) |
| 3092 | Error | Script host process session refused by the node (host's stderr) |

Metrics: `watchpoint.scripts.invocations` (counter: script, outcome),
`watchpoint.scripts.duration` (histogram), `watchpoint.scripts.queue.depth` (gauge),
`watchpoint.scripts.heap.bytes` (gauge per script), `watchpoint.scripts.events.dropped` (counter: script, reason).

## 14. Tests

| Id | Test |
|---|---|
| SCR-U-001…005 | Host process supervision via ProcessSupervisor (fake), protocol handshake, message size cap |
| SCR-U-006…010 | Isolate creation flags: no eval/Function, no reflection, no host objects other than bindings; module loader restrictions |
| SCR-U-011…016 | Limits: heap breach terminates isolate; CPU watchdog interrupt; CPU share queuing; concurrent invocations; timers; pending calls |
| SCR-U-017…020 | Failure policy: invocation failure isolation, suspension after 10 in 5 min, cooldown resume |
| SCR-U-021…024 | Host crash recovery: redeploy, buffered events delivery, skipStaleAfter |
| SCR-U-025…030 | Deployment: top-level registration time limit, atomic switch, old isolate drained/terminated, storage kept, licence gate |
| SCR-U-031…040 | API gateway: argument schema validation per method, rights per call and target, names, usable identity of the version that calls, call limits, devices as objects, error mapping to WatchpointError with localized messages |
| SCR-U-041…048 | devices/time/commands/alarms/events/notify/automations handlers against module fakes |
| SCR-U-049…053 | Triggers: schedules and messages between scripts (those from the log: [T8.04](tests/SCR-scripting/T8.04.md)) |
| SCR-U-054…058 | Virtual devices: replaced by SCR-U-162…172 and SCR-I-014 ([T8.04](tests/SCR-scripting/T8.04.md)) |
| SCR-U-059…062 | Webhooks: replaced by SCR-U-173…181 and SCR-I-015 ([T8.04](tests/SCR-scripting/T8.04.md)) |
| SCR-U-063…066 | Storage: get/set/delete/list, size accounting and limits, version swap keeps data |
| SCR-U-067…070 | HTTP allow-list: endpoint names, secret header injection invisible to scripts, redirect rules, response limits |
| SCR-U-071…076 | Site typings generation: unions, per-type property maps with enum literals, rights scope, caps, ETag regeneration on changes |
| SCR-U-077…080 | IDE: TS worker configuration with typings, problems panel hints mapping, Watchpoint quick fixes (nearest names) |
| SCR-U-081…084 | IDE: lint rules (unawaited command, busy loop, nested registration, storage loop) |
| SCR-U-085…087 | IDE: multi-file tree, libraries imports, snippets/templates |
| SCR-U-088…090 | Server compile: same TS version as IDE (CI check), strict options, errors block publish, time/memory limits |
| SCR-U-091…095 | Test sessions: separate isolate, dry-run gateway (side effects recorded), throwaway storage copy, simulated virtual devices |
| SCR-U-096…098 | Trigger simulation from history records and forms; console streaming with source-mapped stacks |
| SCR-U-099…100 | Real commands on test devices permission |
| SCR-U-101…104 | Debugger: breakpoints, stepping, scopes/watch via inspector bridge; paused timeout; not available for production isolates |
| SCR-U-105 | Execution history and metrics |
| SCR-I-001 | Real script host with ClearScript V8 on Windows and Linux CI: deploy, invoke, logs |
| SCR-I-002 | Infinite loop script interrupted at 2 s; others unaffected |
| SCR-I-003 | Memory bomb script terminated at heap limit; host stays up |
| SCR-I-004 | Kill script host process → restart and redeploy; buffered events delivered |
| SCR-I-005 | Forced door script: PTZ preset commands and custom alarm end-to-end with rights (T8.03: against a dispatcher standing in for the gateway; T8.04 runs it on the simulator through the real gateway) |
| SCR-I-006 | Load: 100 scripts × 50 events/s — p99 invocation latency < 50 ms (steady state: measured after 1 s of warm-up) |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T8.03 | §4–§6 | SCR-U-001…SCR-U-030, SCR-I-001…SCR-I-006 |
| T8.04 | §7–§9 | SCR-U-031…SCR-U-070 |
| T8.05 | §10–§11 | SCR-U-071…SCR-U-090 |
| T8.06 | §12–§13 | SCR-U-091…SCR-U-105 |
