# End-to-End Scenarios

End-to-end (layer `E`) scenarios exercise a **running system**: node(s) built from source,
real PostgreSQL + TimescaleDB and NATS, simulators, and real clients (desktop shell through
Playwright for Electron, browsers through Playwright, API-level checks through the generated
TypeScript client). Each milestone's exit criteria reference these scenarios.

## 1. Harness (`tests/e2e`, built in T1.25)

```
tests/e2e/
├── compose/e2e.yml              postgres (timescale), nats (JetStream; no volume, recreated per scenario), mailpit
├── stage/                       .NET tool: signs the builtin simulator package with a development key (IRT §4.3)
├── harness/                     TypeScript: startNode (node process with per-scenario config), Wpsim (remote
│                                simulator process), ApiDriver, readEventLog (WP_LOG), launchDesktop, UI helpers
├── fixtures/seeds/*.json        dev-seed documents per scenario (HST §9 format)
├── playwright.config.ts         projects: "desktop" (Electron), "web" (Chromium), "api"
├── scenarios/M1/*.spec.ts       one file per scenario id, named `<id>[-<slug>]-<project>.spec.ts`
└── reports/                     HTML report, traces, videos on failure (CI artefacts)
```

Rules:

- Each scenario starts from a **fresh database** and a **fresh NATS server** (the container is
  recreated without a volume: the `WP_*` streams reserve their storage, so unique prefixes per
  scenario would exhaust JetStream), node in `Development` with the scenario's seed.
- The node runs as a process of the harness (`dotnet Watchpoint.Host.dll --config <scenario>.json`)
  with: `Identity:Mfa:RequireFor` `none` (the seed's administrator signs in without enrolment),
  `Integrations:BuiltinPath` pointing at the staged simulator package and `Api:UiRoot` at the built
  desktop UI and web client. `wpsim` binds loopback only, so it is a harness process too (`Wpsim`), not a compose
  service.
- A scenario that needs a cluster starts one with `startCluster({ seed, nodes })`, the way a customer gets one: every node is a
  process with HTTPS and an event log server of its own (the pinned `nats-server` of `deploy/versions.env`), the first one has the
  password of the database as a secret, and the others join with `wpctl cluster join` and a token. It returns when every node is active and health calls
  `cluster.copies` good: until then the first node alone has the whole event log. Three nodes, or the one that is
  left after a stop has no majority and does no work. Linux only: the nodes reach the database by the address of its container,
  because a database on `localhost` cannot be the one of a cluster.
- A scenario that must read state persisted before a crash disables the connection in the
  database while the node is down (E-003), so a running connector cannot overwrite it first.
- The simulator runs with fixed seeds and scenario timelines, so expected values are deterministic.
- Time-based checks use generous bounds (CI variance) and explicit polling (`expect.poll`) — no
  fixed sleeps, except one bounded settle wait before asserting that something did **not** happen
  (no duplicate in the log, E-004).
- Every scenario records the node logs; a scenario fails if the node logged any Error/Critical not
  expected by the scenario (allow-list per scenario). The harness writes `[e2e] harness: node starting`
  and `node ready` markers into the log; readiness-probe failures are allowed only between them.
- A check blocked by a filed product issue runs only with `E2E_STRICT=1` and the test carries a
  Playwright annotation `issue: <issue URL>`, so it stays visible in every report without blocking
  unrelated pull requests.
- The end of the file name chooses the project (`-desktop.spec.ts`, `-web.spec.ts`, `-api.spec.ts`). CI fails for a file in `scenarios/`
  that no project picks up (`tools/ci/shards.py scenarios`): it would never run, and nothing would say so.
- Runs: on every pull request touching the product or the harness (Linux, desktop project with Electron on
  Xvfb, split by file over several runners: [README §10.1](../README.md#101-how-ciyml-is-split)), nightly for all scenarios and platforms (Windows runner for desktop weekly).

## 2. M1 scenarios — "First device on screen"

### E-001 — First start and sign-in from the desktop app

| Step | Action | Expected |
|---|---|---|
| 1 | Start compose stack and the node with seed `m1-basic.json` (site "E2E Site", admin user, simulator connection: profile office, seed 42, scenario off) | `/health/ready` 200 within 60 s |
| 2 | Launch the desktop shell with an empty profile store | Profiles page shown |
| 3 | Add site `http://localhost:5080` (Development) | Site name "E2E Site" displayed |
| 4 | Sign in as admin / seed password | Explorer route opened; location tree shows HQ → Building A → Floor 0 |
| 5 | Switch language to Arabic | Layout mirrored (navigator on the right), texts in Arabic, no untranslated keys (pseudo-check helper) |
| 6 | Sign out | Sign-in page; refresh token removed from vault |

### E-002 — Simulator devices visible and live

| Step | Action | Expected |
|---|---|---|
| 1 | Seed `m1-sim-scenario.json`: simulator with scenario timeline (door-0001 opens at +10 s, closes at +20 s, is forced at +40 s; `ana-0001` 35.2 at +60 s) | Connection `Connected` in `GET /connections` |
| 2 | Open explorer Floor 0 | 62 devices listed: 20 doors, 20 readers, 2 areas, 10 zones, 4 inputs, 4 outputs, 2 analogs (office profile) |
| 3 | Open door-0001 device page | Position `closed` |
| 4 | Wait for +10 s | Position becomes `open` on the page within 3 s of the simulator change; state badge `normalActive` |
| 5 | Wait for +40 s | Position `forced`, overall state `alarm` with cause shown; Floor 0 tree node shows 1 alarm |
| 6 | Wait for +60 s | `ana-0001` shows 35.2 °C, state `alarm` (above 32) |

### E-003 — Restart and crash persistence

| Step | Action | Expected |
|---|---|---|
| 1 | Seed `m1-sim-scenario.json`, run until +45 s (door forced) | Device page shows forced |
| 2 | Stop the node gracefully (SIGTERM) | UI shows connection banner within 5 s |
| 3 | Start the node | UI reconnects automatically within 30 s without user action; door-0001 still `forced` (or later scenario value), no duplicate events in `GET /events` (M2: checked when EVT exists; M1: log stream inspected via harness) |
| 4 | Kill the node (SIGKILL) during simulator stress activity | — |
| 5 | Start the node | States equal to the last acknowledged observations (harness compares `GET /states/batch` with simulator ground truth for devices whose last change is older than 2 s before the kill) |

### E-004 — Connection loss and recovery

| Step | Action | Expected |
|---|---|---|
| 1 | Seed `m1-remote-sim.json`: simulator in **remote** mode against `wpsim` | Connected |
| 2 | `POST wpsim /control/drop` and keep the simulator refusing connections (`/control/pause`) | Within 10 s: connection state `Reconnecting`; devices shown with stale quality (grey, clock icon) in the UI |
| 3 | Inject 5 events in `wpsim` while disconnected | — |
| 4 | `/control/resume` | Connection `Connected` within 70 s (back-off); devices fresh; the 5 events present exactly once in the log (harness reads `WP_LOG`) |
| 5 | Stop the connection from the API | Devices stale; connection `Configured`/stopped on the `connections` topic |

## 3. M2 scenarios — "Act and react"

All use seed `m2-site.json`: simulator (office, seed 42) with a scenario timeline, default alarm
rule templates installed, admin and an operator user, desktop client.

### E-010 — Forced door alarm, full lifecycle

| Step | Action | Expected |
|---|---|---|
| 1 | Timeline forces door-0001 at +20 s, closes it at +60 s | At +20 s: alarm `std.ac.door.forced` (High) appears in the console within 2 s, High sound plays, details pop up (desktop) |
| 2 | Operator acknowledges | State Acknowledged, acknowledged by the operator (acknowledging does not take ownership, ALM §7), sound stops |
| 2b | Operator comments with a photo | The timeline names the comment and the file; the picture is shown in place, also once the alarm is closed |
| 3 | +60 s door closes | Alarm Resolved then auto-closed (report not required) |
| 4 | Open alarm history (device page → Alarms) | Timeline: raised, acknowledged (by, computer of the desktop as "not verified"), commented (by; the workstation of an enrolled desktop: ALM-I-025), resolved, closed; times consistent |

### E-011 — Open door command with verification

| Step | Action | Expected |
|---|---|---|
| 1 | Operator opens door-0002 page → "Open" (sensitive → confirm) | Inline status Sending → Queued → Sent → Succeeded → Verified within 5 s |
| 2 | Command journal | Entry with issuer, duration, verified |
| 3 | `GET /history/commands?device=…` (after HIS lag) | Same command with timestamps |

### E-012 — Refused and unverified commands

| Step | Action | Expected |
|---|---|---|
| 1 | Simulator `setFailures` refuse `openable.open` (the `failures` connection setting: the manifest does not declare the diagnostics action, so the API does not run it, IRT §10) | "Open" → Failed with the simulator's translated refusal (`errors.refused`, C-SIM §9; en/fr/ar checked) |
| 2 | Door mode `lockedDown` (`doorMode.setMode`, critical by argument: reason and step-up; or a timeline step while the prompt does not offer them, #282) then "Open" | Failed with the simulator's "locked down" message (`errors.lockedDown`) |
| 3 | Failure mode: success without effect (`setFailures` with mode `noEffect`, simulator test hook) | Succeeded then Unverified (API: the inline status collapses 10 s after Succeeded, UIO §10.1); alarm `std.command.unverified` raised |

### E-013 — Arm area refused with open zones

| Step | Action | Expected |
|---|---|---|
| 1 | Activate zone-001-01 (diagnostics `setProperty`) and arm area-001 | Failed InvalidState listing "Zone 001-01" |
| 2 | Bypass zone-001-01, arm again | Area Arming → Exit delay → Full; armed event in journal |
| 3 | Activate zone-001-02 while armed | Critical alarm `std.intrusion.zone.alarm` with looping sound |

### E-014 — Delayed alarm and escalation

| Step | Action | Expected |
|---|---|---|
| 1 | Admin creates rule "Analog high" (OnState `device.measurement.value > 30`, StartDelay PT10S, escalation NotAcknowledged after PT30S → priority 50) via API | Rule validates |
| 2 | Timeline sets ana-0001 to 35 for 5 s then back to 21 | No alarm (delay not reached) |
| 3 | Set 35 for 15 s | Alarm raised after 10 s; after 30 s unacknowledged → priority Critical, escalation in timeline, louder sound flag |

### E-015 — Restart with active alarms and pending commands

| Step | Action | Expected |
|---|---|---|
| 1 | Raise two alarms (one acknowledged), queue a command on a disconnected remote-simulator door (fail-fast disabled for this test) | — |
| 2 | Kill the node, restart | Alarms identical (states, counts, owners); queued command still queued then dispatched when connected or expired at expiry; no duplicate alarm actions |

### E-016 — Event journal

| Step | Action | Expected |
|---|---|---|
| 1 | Run simulator busy activity 2 minutes | Live journal shows events newest first; pause buffers and counts |
| 2 | History mode last 10 minutes with filter `accessEvents.denied` | Only denied events; paging through > 200 events |
| 3 | Export CSV | File downloaded with same rows; holder names masked for the operator without personal-data permission (M3: permission; M2: masked for non-admins) |

## 4. M3 scenarios — "Configure safely, many users"

All use seed `m3-site.json`: simulator (campus, seed 7) with locations Building A, Building B,
Building C; default alarm rule templates; users `admin` (administrator), `config1` and `config2`
(configuration permissions incl. `config.rights.edit`, `config.maintenance`), template user
`tpl-operator-a` (operation grants scoped to Building A, `commands.openable.*` with
`RequireReason`), user group `Night shift` with operators `op1`…`op3` (no grants), operator
`op4` (grants on whole site). OpenLDAP container for E-026 (`tests/e2e/fixtures/ldap/seed.ldif`).

### E-020 — Template rights copied to a group

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` opens Rights copy, source `tpl-operator-a`, target group `Night shift`, Replace, no translation | Preview: 3 targets, each +4 grants, warning-free; `config1` itself not in targets; nothing written yet |
| 2 | Apply with reason | Operation in history; users grid shows drift badge "in sync" for op1…op3 |
| 3 | `op1` signs in on desktop operation side | Navigator shows Building A and no other building; device search for a Building B door returns nothing |
| 4 | `op1` opens a Building A door with reason | Command succeeds (reason dialog required) |
| 5 | `op1` calls `POST /commands` on a Building B door through the API | `403 common.forbidden` (device outside scope) |
| 6 | Building B door forced (timeline) | No alarm shown to `op1`; `op4` sees it |
| 7 | `config1` undoes the operation | op1…op3 have no grants; `op1` session re-filtered: navigator empty |

### E-021 — Rights reduced while connected

| Step | Action | Expected |
|---|---|---|
| 1 | `op4` signed in, device list of Building B open with live values, alarm console open | Values update |
| 2 | `config1` quick-edits `op4` grants: scope Building A only, first for the devices, then for the alarms | Each within 2 s: `op4`'s Building B list empties (live resync), Building B alarms disappear from console; the open Building B device tab shows "Device not found" |
| 3 | `op4` REST call for a Building B device | `404 registry.device.not_found`: the answer does not say that the device exists (REG §11) |
| 4 | `config1` restores grant | Building B reappears without sign-in |

### E-022 — Draft, plain-language validation, publish, rollback

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` creates draft "Night rules", edits forced-door rule priority to Critical and adds condition `device.doorPosition.positin == "forced"` | Problem shown in plain language at the field ("There is no property doorPosition.positin here. Did you mean doorPosition.position?") with a button "Use doorPosition.position" |
| 2 | Click it | Expression corrected; problems 0; saved in the draft |
| 3 | Delete location Building C | Refused before it enters the draft: "Building C is not empty (0 sub-locations, 24 devices)" with fix "move contents to parent" |
| 4 | Publish with comment | Version v(n+1); rule effective: next forced door alarm is Critical |
| 5 | Versions page → v(n+1) with its diff → roll back → publish | Rule priority back to High for the next alarm; both versions in the audit viewer with comment and version |

### E-023 — Soft lock, concurrent drafts and merge

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` opens device door-0005 in draft D1 | Soft lock acquired |
| 2 | `config2` opens door-0005 in draft D2 | Editor read-only: "being edited by config1 since …"; no take-over button (no `config.locks.break`) |
| 3 | `config1` changes tags, saves into D1, closes the editor | Lock released; `config2`'s editor becomes editable by itself, with the changed document |
| 4 | `config2` changes the name, saves into D2 | Entry with base version = live version |
| 5 | `config1` publishes D1, then `config2` publishes D2 | `config2` is told that others published first; "Take over the other changes" merges without a question (different fields); both changes live |
| 6 | Both change the location in new drafts (sequentially, lock released between); `config1` publishes first, then `config2` | `config2` takes over the other changes; ConflictResolver shows base/live/mine; picks mine; publish succeeds |

### E-024 — Connection wizard with discovery and import

| Step | Action | Expected |
|---|---|---|
| 1 | `config1`, with a draft of their own, adds a connection: type Simulator, settings (12 doors, 40 inputs, 40 outputs, seed 9), Test | Test passes with steps listed |
| 2 | Placement: default location Building C, auto-import off; discovery | Created and started at once; then the review tree with 118 devices |
| 3 | Select only the subtree "Controller 01", set tag `new`, add to the draft, publish | 24 devices in the draft, none in the registry yet; after the publish they are in Building C |
| 4 | Operation side (admin) | New devices live with states; others not imported |
| 5 | Stop connection | Connection status Stopped in details; imported devices unknown, marked "Server unavailable", with their last values as not current |

### E-025 — Site maintenance mode

| Step | Action | Expected |
|---|---|---|
| 1 | `op4` on desktop operation and on web; `config1` opens Maintenance dialog (site, reason, auto-end on); `config2` is signed in | Impact lists op4 sessions (2) to close, op4 locked out, config1/config2 keep access (`config.maintenance`, MNT §5.1) |
| 2 | Confirm and start | `op4` desktop shows full-page message with initiator, reason, end; web session closed; `config1` stays signed in and sees banner |
| 3 | `op4` tries to sign in on web and at the desktop | Refused with the same message |
| 4 | Door forced during maintenance | Alarm recorded (visible later in history), notification mode Continue |
| 5 | `config1` ends it from the banner (reminder and auto-end: MNT-U-013, MNT-U-014) | `op4` desktop returns to sign-in automatically and signs in |
| 6 | Audit viewer | `maintenance.started`, `maintenance.ended` entries |

The steps on the web run through the API as client `web`; with the web app from T6.08.

### E-026 — LDAP sign-in with group mapping

| Step | Action | Expected |
|---|---|---|
| 1 | `admin` configures LDAP provider (OpenLDAP container) with mapping group `cn=guards` → template `tpl-operator-a`, user group `Night shift`; test connection (page: T3.07) | Test OK |
| 2 | LDAP user `guard7` (member of guards) signs in | JIT user created, source Directory, member of Night shift, grants copied from template (source DirectoryMapping), sees Building A only |
| 3 | Remove `guard7` from `cn=guards` in LDAP; sign in again | Mapped grants and the user group removed; operation side shows no devices |
| 4 | LDAP container stopped; `guard7` sign-in | Refused (`identity.directory.unavailable`); local `admin` still signs in |

### E-027 — MFA and step-up for a critical command

| Step | Action | Expected |
|---|---|---|
| 1 | The second factor is required for `op4` (user setting); `op4` signs in and sets it up (the test reads the key beside the QR code) | QR code and key; recovery codes shown once, until they are kept; MFA active |
| 2 | Sign out/in | Code step required; wrong code refused; correct code accepted |
| 3 | `op4` grant for `commands.armable.disarm` has `RequireStepUp`; disarms Area 1 | Step-up dialog; TOTP accepted; command succeeds; audit shows step-up |
| 4 | Disarm again | Asked again: a proof is for one command (CMD §5); cancelled → nothing sent |

### E-028 — Configuration endpoints refuse non-desktop clients (security)

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` signs in on the web client (with T6.08) | Operation only; no side switch; bundle has no configuration module |
| 2 | With the web access token call `PUT /api/v1/drafts/{id}/entries`, `POST /api/v1/rights-copy/apply`, `POST /api/v1/maintenance` | `403 api.client_kind.not_allowed` for each; audit records `config.changeRefused`, `Denied` |
| 3 | Same with a mobile token | Same results |
| 4 | Desktop token of `op4` (no config permissions): an entry in a draft of its own, and the two others | `403 common.forbidden` |

## 5. M4 scenarios — "Real protocols"

Seed `m4-site.json`: admin, operator; compose stack adds containers: Mosquitto (TLS, user/pass),
`ModbusTestServer` (as a small container image built from the test project), net-snmp `snmpd`
with trap sender, a second "remote" machine container with the integration host installed, and
Toxiproxy between them and the node.

### E-030 — Network checks with Ping connector

| Step | Action | Expected |
|---|---|---|
| 1 | Admin adds Ping connection with 20 targets (CSV import in wizard): 18 reachable containers, 1 unroutable, 1 HTTP endpoint with a certificate expiring in 10 days | Test passes with 1 unreachable warning; import 20 devices |
| 2 | Wait 2 rounds | 18 up, 1 down → `std.net.unreachable` alarm after `alarmAfter`; certificate warning event and alarm |
| 3 | Stop a container that is parent of 2 targets | Parent down alarm; children `unknown` (parentDown), no alarms for them |
| 4 | Restart container | Alarm resolves; children back up |

### E-031 — Modbus I/O and analog thresholds

| Step | Action | Expected |
|---|---|---|
| 1 | Add Modbus connection to the Modbus server of the harness with template `generic-io-8di-8do` and `generic-analog-4ai` (unit 1, 2) | 20 devices imported, the analog values read |
| 2 | Server toggles DI 3; the administrator gives AI 1 an `alarmAbove` (draft, publish), and the server sets it above | Binary input state change within 2 s; analog alarm `std.analog.threshold` raised |
| 3 | Operator switches DO 5 on | Command succeeded and verified (read-back); coil 5 is written and no other |
| 4 | Pulse DO 6 for 2 s | Coil on then off; command succeeded after second write |
| 5 | Server returns exception 02 for every read with a register of AI 4 in it | AI 4 quality Bad; other points good and read on; the connection is `Degraded` and names the unit |

### E-032 — MQTT sensors discovered dynamically

| Step | Action | Expected |
|---|---|---|
| 1 | Add MQTT connection with rule `site/{building}/{deviceId}/temperature`, auto-import off | Test shows messages received on the rule |
| 2 | Publisher starts 50 sensors in 2 buildings | Discovery review lists 50 devices with suggested locations; import all |
| 3 | One sensor publishes 45 °C | Alarm raised |
| 4 | Sensor stops publishing for `staleAfter` | Quality Uncertain shown (stale marker) |
| 5 | Broker restarted while a sensor publishes QoS 1 | No message lost after reconnect (persistent session) |

### E-033 — Isolated host crash and recovery

| Step | Action | Expected |
|---|---|---|
| 1 | Set a remote simulator connection (`wpsim`) that runs in the node to host mode Isolated (draft, publish) | Connection restarts in an isolated host; `GET /api/v1/hosts` shows it Ready (*no page yet*) |
| 2 | Kill the host process (SIGKILL, the process id is in the host's timeline); `wpsim` makes events before, while and after | Within 5 s the host restarts, connection reconnects; `hostRestarted` in the connection's timeline; every event of the simulator is in the event log exactly once |
| 3 | Kill each new process, until the host failed 5 times | Crash loop → host Faulted, connections Faulted; a rule of the site on the system event `integrations.hostCrashLoop` raises its alarm (there is no standard rule for it) |
| 4 | Stop killing, "restart host" | Host Ready, connection Connected, events arrive |
| 5 | Kill the node itself (SIGKILL) while `wpsim` makes events, and start it again | Connection Connected again; every event of the simulator is in the event log exactly once |

### E-034 — Remote host pairing, WAN cut and buffering

Through the API: there is no page of hosts yet. The remote site is a network of containers that the node cannot reach. The cut lasts only
a little longer than `Hosts:ReplayAlarmCutoff`, which is 5 s here; IHO-I-011 cuts the same link for 70 s, and for 10 minutes with `WATCHPOINT_STRICT_TIMING=1`.

| Step | Action | Expected |
|---|---|---|
| 1 | Admin creates a pairing code; in the remote container `pair <code> <address>` with the CA fingerprint | `GET /api/v1/hosts` shows the host Ready |
| 2 | Create an SNMP connection on the remote host (agent = `snmpd` reachable only from the remote container) and a rule for linkDown | The host gets the package from the node; the ports are imported; a trap of the remote network is an event and raises the alarm |
| 3 | Toxiproxy cuts the link between node and host; a port goes down and `snmptrap` sends 20 linkUp/linkDown traps | Host Unavailable, the devices behind it stale at once; none of the 20 events here |
| 4 | Link restored | Host Ready; the 20 events in the journal once each, in order, with their original times; no alarm for them; the port is shown down; the next trap raises its alarm |
| 5 | Delete the remote host while the connection is assigned | Refused; after the connection moved, the delete works and the host cannot connect again |

## 6. M5 scenarios — "History, reports, notifications"

The scenarios use the seeds of M1 and M2 and make what else they need through the API: users and groups, external contacts, the
mail server of the stack (Mailpit) and old rows of the history. **The node has no clock that a test can move**: a scenario waits for a
short real period, or starts by hand what a clock would start. A step marked *no page yet* goes through the API.

### E-040 — Alarm e-mail notification with timeline status

Seed `m2-site.json`; `op1` (English) and `op2` (Arabic) with confirmed addresses in the group Operators.

| Step | Action | Expected |
|---|---|---|
| 1 | Admin configures the SMTP channel and sends a test message (*no page yet*); in a draft gives the forced-door rule priority 50 and the action Notification (e-mail, group Operators), publishes | Test e-mail arrives; the rule is changed |
| 2 | Door forced (Critical) | Within 10 s, e-mails to op1/op2 in their languages (op2 right to left), link to the alarm in the web client |
| 3 | Open the alarm's details | Timeline shows "Message sent" for op1 and for op2, also when it goes out after the details were opened |
| 4 | Stop Mailpit, another door is forced; the last try of one message is brought forward in the database (the tries are up to 30 min apart); Mailpit starts again, that message is sent again by hand (*no page yet*) | Both messages tried again; one is given up (dead letter) and goes out when it is retried; the other goes out by itself |

### E-041 — SMS through a provider with roster, flood summary and quota

Seed `m2-site.json`; the provider (generic HTTP) is a server of the scenario; `op1` and `op2` with confirmed phones. API only (*no page yet* for channels and rosters).

| Step | Action | Expected |
|---|---|---|
| 1 | Admin makes the SMS channel, the roster "Night duty" (`op1` at all times, fallback `op2`), an escalation of forced doors after 5 s that calls the roster, and a message to `op1` when a door is held open | `op1` is on duty |
| 2 | A door is forced and nobody acknowledges; the provider reports the SMS as delivered | One SMS, to `op1`; the timeline shows sent, then delivered; a report about an unknown message is refused |
| 3 | 15 doors are held open at once (window of a flood: 1 min) | `op1` gets 5 SMS, then one that sums up the other 10; `op2` none |
| 4 | Quota of one SMS an hour for each recipient; 4 more doors | The messages wait (`held`, `quota`); system event `notifications.quotaReached` once |

### E-042 — Scheduled shift report

Seed `m2-site.json`; `mgr` with the rights for reports and schedules and a confirmed address, external contact "Security company". The calendar
"Day shift" is made so that a period ends one to two minutes later, and the next one two minutes after it. PDF is left to the PDF tests (RPT §6.3): it needs a browser on the node.

| Step | Action | Expected |
|---|---|---|
| 1 | `mgr` schedules `std.shiftReport` at the end of "Day shift", for the last period of that calendar, HTML + XLSX with the files by e-mail; and a report about the work of persons for the contact | The first is saved; the second is refused (`reports.delivery.personal_data_external`) |
| 2 | The shift ends | E-mail to `mgr` with both files and a link to the run; the report holds the alarm of the shift |
| 3 | `mgr` loses `operate.events.view`; the next period ends | No report; the schedule stops (`reports.schedule.owner_rights`) and `mgr` is told by e-mail |

### E-043 — Retention purge and what the reports still know

Seed `m2-site.json`; events and alarms of 3, 10 and 20 days ago are put into the database. API only (*no page yet*).

| Step | Action | Expected |
|---|---|---|
| 1 | Publish an events retention of 7 days, the least that is allowed | The draft warns that older history is deleted for good (`history.retention.shortened`) |
| 2 | The database's retention job runs by itself | Events older than 7 days are gone from the journal and from the numbers of the reports (HIS §7); younger ones stay, and all alarms: they have their own retention |
| 3 | Read the audit trail | Earlier entries are still there, and the publish is in it |

### E-044 — Privacy: subject search, export, pseudonymisation

Seed `m2-site.json`; three passages of "Holder 0042" and one of somebody else, each also 20 days ago. The requests have *no page yet*.

| Step | Action | Expected |
|---|---|---|
| 1 | Admin searches person reference "Holder 0042" | Six events over 30 days and the reference of the card; no name in the result |
| 2 | Export (JSON) | The file holds the six events with the name, nothing of the other person; audited |
| 3 | Operator without personal data permission opens the event journal | Names masked, also in the title of the event ("Access granted to Cardholder #…") |
| 4 | Admin erases with a reason and a proof (step-up) | All eight events are still there; those of the person show a pseudonym, one per month; the search finds nothing; audit `privacy.subjectErased` with the reason; the audit chain still verifies |

### E-045 — A report from its template to the mailbox

Seed `m1-basic.json`; Mailpit as the SMTP server of the site; no fake clock: the schedule is made to run by hand.

| Step | Action | Expected |
|---|---|---|
| 1 | Admin copies `std.alarmStatistics` in a draft, gives the copy a name and adds a heading with HTML in it | The live preview shows the heading as text, in a frame without scripts |
| 2 | Publishes the draft | The template is offered under *Reports* |
| 3 | Makes the report as HTML and CSV | Both files can be downloaded; the HTML holds the heading as text |
| 4 | Makes a daily schedule for a user with a confirmed address and an external contact, and runs it now | The user gets an e-mail with a link to the report and no file; the contact gets the files and no link |
| 5 | The user signs in | The report is under *My reports*; the one of the admin is not |

## 7. M6 scenarios — "Synoptics, video, web"

Seed `m6-site.json`: simulator (campus) with locations Building A (levels 1–2) and site geo
coordinates; `OnvifTestDevice` cameras (2 fixed, 1 PTZ) streaming from `mediamtx` test
patterns, linked to doors of Building A Level 1 (`camera-for` links); offline PMTiles extract of
a small test area; users admin, `config1`, operators `op1` (desktop) and `op2` (web, Chromium and
Firefox).

### E-050 — Plan import and device placement

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` creates synoptic "Building A – L1" (plan), imports a 2-page PDF, picks page 2 at 150 DPI, sets scale by two points (10 m) | Background job completes; tiles displayed |
| 2 | Devices panel "unplaced devices of this location" → drag 20 doors and 2 cameras; draw zones for 3 rooms bound to child locations | Symbols bound with type defaults; camera cones from geometry |
| 3 | Add a command button "Lock down" (doorMode.setMode lockedDown on a group) and an appearance rule with an invalid CEL expression | Validation panel shows plain-language error; fix; publish |
| 4 | Delete one placed door in the registry (draft, publish) | Synoptic shows a grey "no longer exists" symbol; warning in the synoptic's validation |

### E-051 — Alarm focus on plan

| Step | Action | Expected |
|---|---|---|
| 1 | `op1` has the plan open zoomed out (zones only) | Zone colours reflect aggregated states |
| 2 | Door forced in room 2 | Room 2 zone turns alarm colour; console shows alarm |
| 3 | "Show on plan" from the alarm | Plan centres on the door, zooms to labels level, pulses 5 s |
| 4 | Zoom/pan around 1,000 simulated symbols (campus plan fixture) | Viewport subscription ≤ visible devices; frame time within budget |

### E-052 — Linked camera in alarm details (desktop)

| Step | Action | Expected |
|---|---|---|
| 1 | Door with linked camera forced | Alarm details show live video within 2 s (WebRTC) |
| 2 | "Play from alarm time − 10 s" | Timeline missing (camera has no recordings) → button disabled with explanation ("This camera has no recordings") |
| 3 | Snapshot | Snapshot stored as alarm attachment, visible in the timeline |

### E-053 — PTZ with arbitration and joystick

| Step | Action | Expected |
|---|---|---|
| 1 | `op1` moves the PTZ camera with on-screen pad and goes to preset 2 | Test device receives ContinuousMove/Stop/GotoPreset |
| 2 | `op2` (lower PTZ priority) tries to move within hold time | Refused: "controlled by op1, 25 s" |
| 3 | Virtual gamepad (Playwright gamepad emulation) on `op1` | Moves throttled ≤ 10/s; release stops within 1 s |

### E-054 — Map synoptic offline

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` creates a map synoptic, places devices from geo-coordinates, building zone linked to the L1 plan | Offline basemap tiles loaded from the node (no internet in the test network) |
| 2 | `op1` opens the map; clusters at low zoom show aggregated state; clicks the building | L1 plan opens |

### E-055 — Web client operation only

Built so far (T6.08): steps 1, 2, 4 and 5 in Chromium, step 1 with several tabs of one browser, panels
and a small screen. A headless browser has no hidden
tab and no place for notifications: the page is told that it is hidden, and the click is made on the notification it created.

| Step | Action | Expected |
|---|---|---|
| 1 | `op2` signs in on the web (Chromium and Firefox) | Operation UI; enables sounds and browser notifications |
| 2 | Alarm raised while tab hidden | Browser notification; click returns to the alarm; acknowledge works |
| 3 | Opens synoptic and a camera tile | Plan renders; video plays (WebRTC or MSE fallback) |
| 4 | `config1` signs in on the web | No configuration UI; direct config API calls → 403 |
| 5 | Admin sets `Web:AllowedNetworks` excluding the test client network | Next web request → 403; sign-in refused |

### E-056 — Video under load and gateway restart

| Step | Action | Expected |
|---|---|---|
| 1 | 16 tiles (desktop) + 10 web viewers of the same camera | One source connection per camera/profile at the gateway |
| 2 | Kill the go2rtc process | Gateway restarts; players reconnect within 10 s; streams re-registered |

## 8. M7 scenarios — "Licensing"

Compose stack adds the LPT portal (API, signer with SoftHSM2, PostgreSQL, Mailpit) on a
network reachable from the "online" node; a second "offline" node has no route to the portal.
Portal seeded with partner "Integrator SA", customer "Example Bank", an order (Professional, 100
units, 3 desktop seats, 2 web seats, `int.simulator` included, `int.modbus` included) and its
activation code. FakeTimeProvider control on nodes; portal time real.

### E-060 — Online activation with review

| Step | Action | Expected |
|---|---|---|
| 1 | Fresh online node starts | Trial state, watermark banner, 30 days |
| 2 | Admin requests activation with the code (online) | Request "pending review" in the UI; portal review queue shows it with no anomaly |
| 3 | Licensing staff approves | Within one poll interval (test: 30 s) the node imports the licence; banner gone; audit `licence.activated`; configurators notified |
| 4 | Licence panel | Edition Professional, 5/5 components match, usage vs quotas |

### E-061 — Offline activation by files

| Step | Action | Expected |
|---|---|---|
| 1 | Offline node: save request file | `.wprq` downloaded |
| 2 | Partner uploads it in the portal; staff approves; partner downloads `.wplic` | Licence issued |
| 3 | Admin imports `.wplic` on the offline node | Licensed |
| 4 | Import the same licence on the online node | Refused: footprint 0/5 match / installation mismatch with plain message |

### E-062 — Quota enforcement

| Step | Action | Expected |
|---|---|---|
| 1 | Simulator connection importing 120 full-class devices in a draft | Publish refused: "120 units requested, 100 licensed" with numbers; forecast line in licence panel |
| 2 | Import only 90 | Publish succeeds |
| 3 | Fourth desktop session | Refused with seats message; existing sessions unaffected; admin emergency seat works |

### E-063 — Expiry, grace and restricted mode keep alarms working

| Step | Action | Expected |
|---|---|---|
| 1 | Subscription licence ending tomorrow; fake clock +2 days | Grace: daily banners and notifications |
| 2 | Fake clock +31 days | Restricted mode banner |
| 3 | Door forced; operator acknowledges | Alarm raised, notified and acknowledged normally |
| 4 | Configurator publishes a change | Refused (restricted); licence import still possible |
| 5 | Journal query 10 days back | Refused with restricted-history message; last 7 days OK |
| 6 | Import renewed licence | Back to Licensed immediately |

### E-064 — Hardware change (re-host) and clock rollback

| Step | Action | Expected |
|---|---|---|
| 1 | Change 3 footprint components (test hook replacing collector values) | FootprintMismatch: 14-day grace in full mode with banner |
| 2 | Re-host request online; portal shows "2/5 components match previous licence" anomaly; staff approves | New licence imported; banner gone |
| 3 | Move node clock back 3 days | Clock rollback banner; after 3 days grace (fake clock forward from the rolled-back time) restricted |

## 9. M8 scenarios — "Automate"

Seed `m8-site.json`: simulator (campus) with fire category devices in Building A, linked cameras
(C-RTSP test devices), a "video-wall" workstation group with one desktop client, Script-kind
identities "Fire robot" (grants: doorMode on Building A, notify, alarms raise) and "Counter
script" (read Building A, virtual devices), a test HTTP endpoint (allow-listed) recording requests.

### E-070 — Fire evacuation automation

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` instantiates the "Fire alarm: unlock doors and show cameras" template for Building A with identity "Fire robot"; dry-run with a sample fire alarm | Trace lists 20 door commands (not sent), wall notice, notification; publish |
| 2 | Simulator fire alarm in Building A | Doors set to emergencyOpen and verified; wall workstation shows exit cameras; security team e-mail |
| 3 | One door refuses (simulator failure mode) | "Exit door not open" Critical alarm raised by the automation |
| 4 | Runs panel | Run timeline with steps and outcomes |

### E-071 — Run continues after node restart

| Step | Action | Expected |
|---|---|---|
| 1 | Automation: trigger manual → command → wait 60 s → command | Started manually |
| 2 | Kill the node during the wait; restart | Run resumes at the wait; second command sent once; first not repeated (CMD journal shows one each) |

### E-072 — Operator task

| Step | Action | Expected |
|---|---|---|
| 1 | "Night arming check" at calendar edge (fake clock) with Building B disarmed | Task "Arm Building B?" shown to operators (desktop and web) |
| 2 | Operator answers Yes on the web | Area armed by the automation identity; task closed for others |
| 3 | Next day, nobody answers within 10 min | Default (No) path taken; run succeeded with note |

### E-073 — Script reacting to events with test mode

| Step | Action | Expected |
|---|---|---|
| 1 | `config1` writes a script in the IDE (forced door → PTZ preset + custom alarm); a typo in a device name | Red underline with "did you mean 'Main entrance'?" quick fix |
| 2 | Test mode: pick a recent forced-door event from history | Console: "would send ptz.gotoPreset to Camera 3", alarm described; nothing sent |
| 3 | Set a breakpoint in the handler and fire again | Debugger pauses; variables visible; continue |
| 4 | Publish; real forced door | PTZ preset command sent with issuer Script; custom alarm raised |

### E-074 — Virtual device and HTTP

| Step | Action | Expected |
|---|---|---|
| 1 | "Counter script" defines virtual device "Building A occupancy" (analog input) and updates it from access granted events; posts the count to the allow-listed endpoint every minute | Virtual device appears in lists, synoptic value element and alarm rule (threshold) work |
| 2 | Script tries `fetch` to a non-listed host | Error `scr.http.endpoint_not_allowed` in console; script keeps running |

### E-075 — Script limits isolation

| Step | Action | Expected |
|---|---|---|
| 1 | Publish a script with an infinite loop in a handler and one allocating 1 GB | Invocations aborted (CPU/heap limits); after 10 failures the script is suspended with system alarm |
| 2 | Other scripts and automations meanwhile | Unaffected (E-074 counter keeps updating) |
| 3 | Kill the script host process | Restarted; scripts redeployed; buffered events delivered |

## 10. M9 scenarios — "Cluster, health, federation"

Topology `m9-cluster`: nodes A and B (containers) + witness W + PostgreSQL HA per the T9.04
decision, Toxiproxy between all members; simulator remote mode (2,000 devices); second cluster
"HQ" (single node) for federation; desktop and web test clients.

### E-080 — Failover under load

| Step | Action | Expected |
|---|---|---|
| 1 | Simulator 200 events/s; operators connected to A and B | Leases split; health dashboard shows both nodes |
| 2 | Kill node A | Within 30 s B owns all partitions and connections; clients on A reconnect to B; simulator event counter = journal count; no duplicate command in the journal |
| 3 | Restart A | A rejoins; rebalance moves some work back (≤ 2 moves/min) |

### E-081 — Split-brain prevention

| Step | Action | Expected |
|---|---|---|
| 1 | Toxiproxy isolates A from B and W | A becomes Isolated within 6 s (banner, connections stopped, commands refused); B takes over |
| 2 | Operator connected to A tries a command | Refused `cluster.no_quorum` |
| 3 | Heal the network | A regains quorum; no conflicting writes; fencing rejections logged only for stale attempts |

### E-082 — Database failover

| Step | Action | Expected |
|---|---|---|
| 1 | Stop the PostgreSQL primary | Standby promoted; nodes reconnect; writes resume < 30 s; health shows replication state |

### E-083 — Rolling upgrade

| Step | Action | Expected |
|---|---|---|
| 1 | Drain A (UI) | Leases handed to B with zero gap; A Drained |
| 2 | Upgrade A to version N+1 (test build), undrain | A Active with N+1; mixed-version window; singletons needing new schema stay on old node until both upgraded |
| 3 | Repeat for B | Both N+1; no lost events throughout |

### E-084 — Health dashboard and diagnostic bundle

| Step | Action | Expected |
|---|---|---|
| 1 | Fill A's data disk to 96 % (test volume) | Health Error for disk; system event; alarm via `std.system.health.error` |
| 2 | Create diagnostic bundle | Preview lists contents; zip contains logs of both nodes, no secrets (scanner test over the zip) |

### E-085 — Federation link with WAN cut and resume

| Step | Action | Expected |
|---|---|---|
| 1 | Pair site (child) with HQ (central); filters: priority ≥ 300, Building A | HQ console shows site alarms with site column |
| 2 | Cut WAN 30 min; 50 alarms and 500 events at the site | Site works normally |
| 3 | Restore | HQ receives all in order with original times; lag returns to ~0 |

### E-086 — Remote actions with double rights check

| Step | Action | Expected |
|---|---|---|
| 1 | HQ operator acknowledges a site alarm | Acknowledged at the site; site timeline "M. … @ HQ via federation link" |
| 2 | HQ operator opens a Building B door (not in the federation identity's grants) | Refused, "denied by the site" |

### E-087 — Handover schedule

| Step | Action | Expected |
|---|---|---|
| 1 | Ownership mode schedule "Opening hours" (fake clock) | During hours site consoles handle; outside, HQ owns (sounds at HQ only) |
| 2 | Fallback mode: site alarm not acknowledged for 2 min | Ownership moves to HQ automatically, both timelines show it |

### E-088 — Central drill-down

| Step | Action | Expected |
|---|---|---|
| 1 | HQ site map → site → location tree → device page | Remote states shown live; synoptic fetched read-only |
| 2 | Proxied video of a site camera | Plays through the link with bitrate cap |

## 11. M10 scenarios — "Mobile"

Stack: node (simulator office), push relay with fake APNs/FCM servers (records requests), Android
emulator running the app (Maestro), operator `op1` with mobile access and licence.

### E-090 — Enrol, sign in, acknowledge

| Step | Action | Expected |
|---|---|---|
| 1 | `op1` shows "Connect mobile app" QR on the web; app scans it (image injection) | Site profile created after CA fingerprint match |
| 2 | Sign in with password + TOTP; enable biometric lock | Alarm list shows active alarms within rights |
| 3 | Acknowledge an alarm, tick a procedure step, comment | Changes visible on desktop console immediately |

### E-091 — Push and deep link

| Step | Action | Expected |
|---|---|---|
| 1 | App in background; Critical alarm raised | Node → relay → fake FCM request contains only ids and title key (assert no names/personal data) |
| 2 | Tap the notification (simulated) | App unlocks, opens the alarm details fetched from the site |

### E-092 — On-site network only

| Step | Action | Expected |
|---|---|---|
| 1 | Relay unreachable from the node | Push channel unavailable in health; e-mail fallback per user preferences |
| 2 | App in foreground on the site network | Live alarm notices still delivered in-app |

### E-093 — Lost phone

| Step | Action | Expected |
|---|---|---|
| 1 | Admin revokes `op1`'s mobile device | Next app contact wipes local data and returns to enrolment |
| 2 | Relay token for that device | Unregistered; further pushes not sent |

## 12. M11 scenarios — "Fit any IT, ship it"

Run on clean VMs/containers per platform (Windows Server 2022 runner, Ubuntu 24.04, Rocky 9),
SQL Server 2022 container (Developer edition, tests only), signed test release keys.

### E-100 — Fresh install on Windows with the setup wizard

| Step | Action | Expected |
|---|---|---|
| 1 | Silent install with bundled PostgreSQL | Service running; setup page reachable only on loopback |
| 2 | Wizard: language French, site, bundled DB, generate CA, admin with TOTP, trial, single node | Summary checks green; service in normal mode |
| 3 | Desktop client connects (CA fingerprint), admin signs in with MFA | Configuration side available; simulator connection can be added |

### E-101 — Fresh install on Linux with an external PostgreSQL

| Step | Action | Expected |
|---|---|---|
| 1 | `.deb` install; wizard with remote PostgreSQL + TimescaleDB, import customer certificate | Health ready; TimescaleDB capability reported |

### E-102 — SQL Server provider end-to-end

| Step | Action | Expected |
|---|---|---|
| 1 | Wizard with SQL Server (Express edition simulated by the probe override) | Warning about 10 GB limit and suggestion to map History to PostgreSQL; accept mapping |
| 2 | Run the M2 scenarios E-010/E-011/E-016 on this site | Pass identically |

### E-103 — Store migration online

| Step | Action | Expected |
|---|---|---|
| 1 | Site on SQL Server (all stores) with 30 days of history; start `wpctl storage migrate --store history --to pg --background` while the simulator runs | New history written to PostgreSQL immediately; journal queries span both; copy completes; verification passes; mapping switched; audit entry |

### E-104 — Signed update and automatic rollback

| Step | Action | Expected |
|---|---|---|
| 1 | Upload update N+1 in System → Updates | Signature verified; snapshot; update; health OK; version shown |
| 2 | Upload a tampered package | Refused (signature) |
| 3 | Upload a test build whose health check fails | Automatic rollback to N+1; data intact; event and notification |
| 4 | Desktop client signs in after node update | Prompted update installed at a safe moment; signature verified |

### E-105 — Backup and restore to a new machine

| Step | Action | Expected |
|---|---|---|
| 1 | Scheduled backup to an SMB share and S3 (MinIO) | Bundles signed, retention applied |
| 2 | Restore on a new VM with the recovery passphrase | Site restored (configuration, history, files, users); licence state FootprintMismatch with re-host request prepared |

## 13. Later milestones (to be detailed with their specs)

| Id | Milestone | Scenario |
|---|---|---|
