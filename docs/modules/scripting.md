# Scripting

> Requirement: scripting like in classic PSIMs, but better — a modern IDE inside the client
> where users write scripts, see errors as they type, get suggestions, just like a modern
> code editor.

Scripting is for what [automations](automations.md) (no-code) cannot express: custom
logic, calculations, integrations with external web services, complex correlations.

## 1. Language and runtime

| Choice | Detail |
|---|---|
| Language | **TypeScript** (compiled to JavaScript) |
| Engine | **V8** isolates via Microsoft ClearScript, in a separate `watchpoint-script-host` process |
| Isolation | Each script runs in its own isolate: own memory heap, no shared globals, no file system, no process, no raw network |
| Limits per script | Memory (default 64 MB), CPU time per handler call (default 2 s), total CPU share, max timers, max API calls per second and at once, max outbound HTTP calls per minute |
| Failure behaviour | An exception, limit breach or infinite loop aborts only that handler call; the script is suspended after repeated failures with a system event (and alarm if configured). The node and other scripts are unaffected |
| Host crash | The script host process is restarted by the node; scripts resume; events that arrived meanwhile are delivered (with an option to skip stale ones) |
| Cluster | One node runs the scripts; when it fails, another one takes over by itself |

**What a script loses** when the service restarts, or when another node of the cluster takes over: everything it only
had in its variables, its timers, and the work it was doing at that moment. It begins again as after publishing, and nothing old is run
again. What it put in its storage stays, also for at least 30 days after the script was deleted, in case it is brought back. So keep in the storage what the script needs later, and use an
[alarm rule](events-and-alarms.md) or an [automation](automations.md) for a reaction that must never be missed.

**What a script stores** is up to who writes it. When it holds personal data, its author is responsible for it: the script must delete
what is no longer needed, with `storage.delete`. What a script leaves behind goes only when the script was deleted for more than 30 days and
scripts are published again. Each write counts as five calls, so store what belongs together as one value.

Who publishes a script needs every right of its script user, and confirms it with the password or second factor. Switching
a script off needs neither.

## 2. The Watchpoint script API

Scripts interact with Watchpoint only through a typed API (published as TypeScript
declaration files). Main parts:

| Area | What scripts can do |
|---|---|
| **Triggers** | React to events (by type, scope, payload), property changes, alarm transitions, command results, schedules (cron-like and calendars), HTTP webhooks (inbound, authenticated), manual runs, messages from other scripts |
| **Devices** | Find devices (by id, name, location, type, tag), read properties and overall state, read history |
| **Commands** | Send commands and **await their result** (`succeeded`, `failed` with reason, `verified`) |
| **Alarms** | Raise custom alarms, comment, acknowledge (if granted), read alarms |
| **Events** | Emit events that the script declares |
| **Virtual devices** | Create and update **virtual devices** owned by the script (e.g. a computed "Building occupancy" counter) that appear like any device in lists, synoptics and rules. They take no commands, count for the licence by their type, are offline while the script does not run, and go with the script |
| **Notifications** | Write to users, groups, contacts and rosters of the site by e-mail, SMS or push |
| **HTTP** | `fetch` to the **HTTP entries** of the site only, with timeouts |
| **Storage** | Persistent key-value store per script (replicated in the cluster) |
| **Time** | Timers, delays, site time zone helpers, calendars |
| **Webhooks** | Another system calls a script with a signed request and hears its answer. An administrator makes the secret, for each webhook; it is shown once, and a new one ends the old one at once. The same request starts the script once. 60 a minute for each webhook; this is also all that holds a ring through another system |
| **Logging** | `log.info/warn/error` to the script console and logs |
| **Automations** | Start automations and wait for their result; events of a script start automations. Planned: a function of a script as a step of an automation |

Everything a script does runs **as its script identity** with its own rights (see
[Users and rights](users-and-rights.md)): a script allowed only to read Building A cannot
open a door in Building B. Rights for script identities are granted with the same editor
and rights-copy tool as for people. Every call is checked when it is made, so a right that is
taken away holds at once; without an enabled script user a script can do nothing. What its
identity may not see looks to the script as if it did not exist.

**What starts a script**: an event, another value of a property, an alarm, the end of a command, a time, a message of another script.

- Its script user must be allowed to see it: *devices* for properties and commands, *events* for events of devices, *system events* for events of the system and of other scripts, *alarms* for
  alarms. What it may not see does not start the script, and no message says so. Look there first when a handler does not start.
- **Only what happens from now on.** When the service restarts, or another node takes over, what happened in between starts nothing. So a script that follows something reads the present state
  when it begins (outside of functions, with `devices.get` and `prop`), and then listens to the changes.
- A script does not start itself, also not through the alarm that a rule raises from its event. Scripts that start each other, also through an alarm rule, stop after ten runs in a row, and the log
  of the service says so. This also holds when the way goes through an automation. Two cases are not noticed: when the way goes through a device (a command changes the door, and the door starts
  the script), and when a timer waits longer than a minute. Take care there that it ends.
- At most 1,000 calls wait for a script. What comes on top is dropped; the log says how many, and the other scripts and the alarms go on as usual.
- Calls begin in the order of what happened, but up to eight of them run side by side. When one must be finished before the next begins, set `concurrent` to 1.
- A name in a filter that fits no device, and a filter with a mistake, do not stop the script from being published: the log of the service says that the handler does not start.

**Times** that start a script:

- A time of the clock is read in the time zone of the site; a calendar starts the script when it begins, ends, or both.
- A time that passed while the service was down for at most two minutes is made up for. An older one is not, and a schedule that is new begins with the next time.
- In one rare case a script is started twice for the same time: when the service ends in the moment in which it starts the script. If that would do harm, keep the last `time` in the storage and compare.

**Messages** between scripts:

- A message reaches every other script that listens on the channel at that moment. It is kept nowhere: a script that does not run misses it. Put what must not be lost into the storage or an event.
- 600 messages a minute, at most 100 at once, each with at most 64 KB. More are refused.
- **What one script passes on, the other knows**, also when its own script user may not see it. Who writes the script is responsible for that.

**Notifications** of a script:

- Its script user needs the right *Send notifications from scripts*. With it the script can write to every user, group, contact and roster of the site, but never to an address that is not entered there.
- They go out after all others, also when the script calls them critical, so they never hold up an alarm. They take at most a tenth of the quota of a channel, and when it is used they wait for the next hour.
  For a message that must arrive at once, let the script raise an alarm.
- 10 notifications a minute. The script is told when none of the people named can be reached.
- **You are responsible for what is in the text.** It can go to people outside and is kept with the sent messages; Watchpoint does not know when it is about a person. Name no persons unless it is needed.

**Commands** of a script:

- It can send what its script user may send, to one device or to a group of up to 500. A group is sent to all of them or to none.
- A command that a second person has to approve does not hold the script up: it reads `awaitingApproval` and goes on. Waiting is not done.
- A command that needs a reason is refused when the script gives none. One whose right asks for a password at each use is not for scripts.
- After two minutes the script goes on, even when the device is not finished.
- `scr.api.not_confirmed` means that the event log did not answer and the command may still be carried out. Sending it again sends a second one: read the
  state of the device first.

**Alarms** of a script:

- Its script user needs the right *Raise alarms from scripts* and the right to see alarms, both for the device and the priority. To close an alarm it needs the rights to close and to acknowledge.
- Priorities go from 1 to 1000, and a lower number is more urgent.
- An alarm stays active until a person or the script closes it. It shows `script.` and the key of the script as its rule.
- More than 20 alarms in a minute are counted in an open one of the script that is at least as urgent. When there is none, at most 40 are raised in a minute.
- **Write no names of persons into titles and comments.** They are kept with the alarm, and Watchpoint does not know that they are personal.
- The audit says which script raised, commented, acknowledged or closed an alarm, and for which script user.

**Events** of a script:

- The script declares each event it emits, with a title, a severity and its fields. It can emit no others. Its script user needs the right *Emit events from scripts*.
- They stand in the journal among the system events, and an [alarm rule](events-and-alarms.md) can react to them: its event is `script.`, the key of the script and the name of the event.
  Script and rule can be published together.
- An event that an alarm rule or an automation uses cannot be taken away, and its script neither be deleted nor get another key, until that is changed. Both can be done in one publish.
- 60 events a minute, and at most 60 at once after a quiet time, each with at most 16 KB. More are refused.
- **Write no names of persons into titles.** A field that holds data about a person is declared as personal: only who may see personal data sees it.

**Automations** and scripts:

- A script can start an automation that is made to be called (trigger *called*), with its parameters, and wait for its end: up to 15 minutes, one minute unless it says otherwise. After that the automation goes on alone.
- Its script user needs the right *Start automations* for the whole place of the automation. The automation then acts as its own script user, so it can do things the script may not.
- 60 starts a minute. The audit says which script started which automation.
- An event of a script can start an automation. The identity of that automation needs the right to see *system events*. Until the editor has a form for it, this trigger is set in the draft through the API.
- A script is not told of what an automation did because of it, such as an alarm it raised. Use the result of the run instead.

**Requests to other systems** go only to the *HTTP entries* of the site that the script names. An entry has an https address, the methods
allowed, and the headers that Watchpoint adds, for example an access key. Keys are entered as secret headers: nobody can read them again, and the
script never sees them.

- Who creates an entry, or changes where it leads, confirms it with the password or second factor. When the address or the certificate changes, the
  secrets must be entered again.
- Scripts never reach Watchpoint's own servers, its database or its event log through an entry. Redirects are not followed.
- Do not point an entry at a system that sends back what it receives: Watchpoint hides a secret in an answer, but not when that system has encoded it.
- A script can send 60 requests a minute, 10 at once, with at most 1 MB each way and 30 seconds for an answer.

Scripts name things as the product shows them (`"Main entrance"`, `"Building A/Floor 1"`) or by id. A name
that fits two things is refused instead of guessed. Errors have a code that never changes and the text
people see in the interface, in the language of the script user.

## 3. The IDE

Located in the desktop client, configuration side (*Configuration → Scripts*). Built on
**Monaco** (the editor of VS Code).

| Feature | Description |
|---|---|
| Errors while typing | Red/yellow underlines from the TypeScript language service running in the client (no server round trip); problems panel listing all errors with plain explanations |
| Completion | Of the API, and of **the site's own objects**: device names, locations, tags, event types, property names and enum values — generated from the live configuration as TypeScript types, so `door.doorPosition.position === "` proposes `open`, `closed`, `forced`… |
| Hover documentation | Types, descriptions and examples for every API member, in the user's language |
| Signature help, go to definition, find references, rename | Standard TypeScript tooling |
| Quick fixes | e.g. "Device 'Back door' not found — did you mean 'Back door B'?" |
| Snippets and templates | "React to a forced door", "Daily report", "Call a REST API", "Counter of people in a zone" |
| Formatting and lint | Prettier-like formatting; lint rules for common mistakes (unawaited command, unbounded loop in handler) |
| Multi-file scripts | A script can have several files and import shared libraries published by the site |
| Diff and versions | Compare with the published version; history; roll back |
| AI-assisted help (optional, later) | Explain an error, suggest code — only if the site enables it |

### 3.1 Testing and debugging

| Tool | Description |
|---|---|
| **Run in test mode** | Executes the draft script in a test isolate with **simulated or recorded events**: pick an event from history or build one with a form; commands are **not sent** to devices but shown as "would send Open to Main entrance" |
| **Console** | Live log output of the running script, filterable |
| **Breakpoints and step-through** | V8 inspector protocol bridged to the IDE for test mode (step, watch variables, call stack) |
| **Execution history** | Each handler run: trigger, duration, outcome, logs, commands sent |
| **Metrics** | Runs per minute, average/max duration, errors, limit breaches |

### 3.2 Publishing

- Saving compiles TypeScript in the client (instant feedback) and again on the server
  (authoritative check with the same compiler version).
- A script with errors cannot be published; the previous published version keeps running.
- Publishing is a configuration change (draft → publish, versions, rollback, optional
  approval). Running scripts are swapped to the new version without losing their storage.

## 4. Why this is safer and better

| Problem in classic designs | Watchpoint |
|---|---|
| Scripts run inside the server process with full privileges | Separate process, V8 isolates, explicit rights |
| A slow script stalls all processing | Scripts run outside the event pipeline; limits per call |
| Errors appear at build time on the server, in a compiler's words | Errors as you type, in plain language, with fixes |
| Bad operand names discovered only at compile | Completion and type-checking from the live configuration |
| No test without affecting the field | Test mode with simulated events and dry-run commands |
| Reloading leaks memory | Isolates are disposed cleanly |

## 5. Limits of scripting (by design)

- No direct access to the database, file system or OS.
- No loading of DLLs or npm packages at runtime. Shared code comes from site libraries
  (TypeScript) published like scripts. A curated set of utility libraries (date handling,
  CSV, crypto hashes) is bundled.
- Outbound network only through `fetch` to allow-listed hosts.
