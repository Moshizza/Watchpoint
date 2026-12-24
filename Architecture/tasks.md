# Task Sheet

Every unit of work for Watchpoint is a task listed here. Tasks are sized for **1 to 5 days**
of work by one person. Each task names the spec sections to implement and the tests that
must pass (see [README §12 — definition of done](README.md#12-definition-of-done-every-task)).

## 1. How to take a task

### 1.1 With GitHub issues (normal way)

Each task has a GitHub issue (column **Issue**) once its milestone is opened.

1. Pick a task whose status is `todo` and whose dependencies are all `done`.
2. Open its issue and claim it: people **assign themselves** (right panel → Assignees);
   agents comment `Taken by <agent-name> (<branch>)` ([CLAUDE.md §2](../CLAUDE.md)). If someone
   is already assigned, has commented, or has a branch `*/<task-id>-*`, pick another task.
3. Create the branch `<owner>/<task-id>-<short-slug>` from `main`, where `<owner>` is your
   agent name from the [agent registry](#agent-registry) (e.g.
   `claude-atlas/T1.07-registry-core`) or your GitHub username if you work without an agent
   (e.g. `moshizza/T1.07-registry-core`). Never work on `main`.
4. In your first commit on that branch, set the task's **Owner** to that exact branch name and
   **Status** to `in progress`; push it and open a **draft** pull request. Agents also comment
   on the issue (they cannot be assigned on GitHub). The issue assignment or comment is the
   source of truth while the task is in progress.
5. Open a pull request titled `<task-id> <title>` with `Closes #<issue>` in the
   description, and the list of test ids implemented.
6. After approval and green CI, squash-merge. The issue closes automatically. Set the task
   **Status** to `done` in the same pull request.

### 1.2 Without GitHub issues (fallback)

If issues are not available (or a task has no issue yet):

1. Edit the task row on `main`: put your branch name in **Owner**, today's date in the status
   (`in progress (2026-11-03)`), and push that single change **before** starting work.
2. If your push is rejected because `main` moved, pull, check the row again: if someone else
   claimed it first, it is theirs.

### 1.3 Statuses

| Status | Meaning |
|---|---|
| `todo` | Not started; available when dependencies are done |
| `blocked` | Waiting for something outside the task list (say what in the issue) |
| `in progress` | Someone is working on it |
| `in review` | Pull request open |
| `done` | Merged into `main` |

A task with no visible activity (commits or comments) for **7 days** may be released by the
project lead (owner removed, status back to `todo`) after asking the owner.

### 1.4 GitHub Project board (set up once by the project owner)

1. GitHub → your profile or the repository → **Projects → New project → Board**, name it
   "Watchpoint".
2. Columns (Status field): `Todo`, `In progress`, `In review`, `Done`.
3. Add custom fields: **Milestone** (single select M0…M12), **Spec** (text), **Task id**
   (text).
4. Project settings → **Workflows**: enable "Item added → Todo", "Item reopened → Todo",
   "Pull request merged → Done", "Item closed → Done".
5. Repository → Issues → filter `label:task` → select all → "Projects" → add to
   "Watchpoint".
6. Labels used on issues: `task`, `milestone:M0`…`milestone:M12`, `spec:<ID>`, `spike`,
   `e2e`, `docs-mismatch`.

### 1.5 Agent registry

<a id="agent-registry"></a>
Every AI agent working on the project has a unique name, used as its branch prefix and in the
**Owner** column. Rules for agents: [`CLAUDE.md`](../CLAUDE.md) (non-Claude agents: also [`AGENTS.md`](../AGENTS.md)).

| Agent name | Person responsible | Added |
|---|---|---|
| `claude-atlas` | Mohcine (Moshizza) | 2026-11-03 |
| `jules-1` | Mohcine (Moshizza) | 2026-11-05 |
| `claude-orion` | Mohcine (Moshizza) | 2026-11-07 |
| `jules-3` | Mohcine (Moshizza) | 2026-11-09 |
| `claude-lyra` | Mohcine (Moshizza) | 2026-11-13 |
| `claude-ezza3` | Mohcine (Moshizza) | 2026-12-04 |
| `claude-vega` | Mohcine (Moshizza) | 2026-11-10 |
| `claude-nova` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-rigel` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-sirius` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-deneb` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-altair` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-polaris` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-mira` | Mohcine (Moshizza) | 2026-11-14 |
| `claude-vela` | Mohcine (Moshizza) | 2026-11-15 |
| `claude-lynx` | Mohcine (Moshizza) | 2026-11-15 |
| `jules-4` | Mohcine (Moshizza) | 2026-11-12 |
| `claude-hermes` | Mohcine (Moshizza) | 2026-11-20 |
| `claude-castor` | Mohcine (Moshizza) | 2026-11-21 |
| `claude-castor` | Mohcine (Moshizza) | 2026-11-20 |
| `claude-cygnus` | Mohcine (Moshizza) | 2026-11-20 |
| `claude-spica` | Mohcine (Moshizza) | 2026-11-26 |
| `claude-draco` | Mohcine (Moshizza) | 2026-11-20 |
| `claude-achernar` | Mohcine (Moshizza) | 2026-12-17 |
| `claude-ezza1` | Mohcine (Moshizza) | 2026-12-04 |
| `claude-tarazed` | Mohcine (Moshizza) | 2026-11-20 |
| `claude-maia` | Mohcine (Moshizza) | 2026-11-26 |
| `claude-pollux` | Mohcine (Moshizza) | 2026-11-26 |
| `claude-arcturus` | Mohcine (Moshizza) | 2026-12-17 |
| `claude-pavo` | Mohcine (Moshizza) | 2026-11-27 |
| `claude-corvus` | Mohcine (Moshizza) | 2026-11-27 |
| `claude-capella` | Mohcine (Moshizza) | 2026-11-27 |
| `claude-canopus` | Mohcine (Moshizza) | 2026-11-28 |
| `claude-vesta` | Mohcine (Moshizza) | 2026-11-28 |
| `claude-antares` | Mohcine (Moshizza) | 2026-11-28 |
| `claude-electra` | Mohcine (Moshizza) | 2026-11-28 |
| `claude-ezza2` | Mohcine (Moshizza) | 2026-12-04 |
| `claude-mizar` | Mohcine (Moshizza) | 2026-12-23 |
| `claude-ezza4` | Mohcine (Moshizza) | 2026-12-05 |
| `claude-moshi1` | Mohcine (Moshizza) | 2026-12-04 |
| `claude-bellatrix` | Mohcine (Moshizza) | 2026-12-17 |
| `claude-ezza5` | Mohcine (Moshizza) | 2026-12-05 |
| `claude-mimosa` | Mohcine (Moshizza) / claude-architect | 2026-12-18 |
| `claude-regulus` | Mohcine (Moshizza) | 2026-12-17 |
| `claude-procyon` | Mohcine (Moshizza) / claude-architect | 2026-12-18 |
| `claude-megrez` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-alcor` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-mirach` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-alioth` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-rasalas` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-merak` | Mohcine (Moshizza) | 2026-12-23 |
| `claude-dubhe` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-talitha` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-alkaid` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-tania` | Mohcine (Moshizza) | 2026-12-23 |
| `claude-phecda` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-gienah` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-algol` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-markab` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-kochab` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-sadr` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-albireo` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-sabik` | Mohcine (Moshizza) / claude-architect | 2026-12-23 |
| `claude-porrima` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-nashira` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-atria` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-zaurak` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-hamal` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-luna2` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-caph` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |
| `claude-schedar` | Mohcine (Moshizza) / claude-architect | 2026-12-24 |

Owners of merged tasks keep the branch name actually used. Early Jules sessions pushed
branches without an agent prefix (`jules-<session>-<hash>`: T1.08, T1.14, T1.17, T1.18, T2.08,
T4.06); they count as Jules agents of Mohcine. New work always uses a registered
`<agent>/<task-id>-<slug>` branch.

## 2. Tasks

Columns: **Deps** = tasks that must be `done` first. **Tests** = test ids (or ranges) from the
spec that must exist and pass.

### M0 — Foundations

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T0.01 | Repository skeleton: `src/` tree, `Watchpoint.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `.editorconfig`, `.gitignore`, pnpm workspace, `.nvmrc` | README §3–§7 | — | CI-001 (solution builds empty), CI-002 (workspace installs) | [#1](https://github.com/Moshizza/Watchpoint/issues/1) | claude-atlas/T0.01-repository-skeleton | done |
| T0.02 | CI workflow `ci.yml`, issue and pull-request templates, Dependabot config, Semgrep and secret-scan jobs | README §10–§11 | T0.01 | CI-003 (workflow runs on PR), CI-004 (failing test fails CI) | [#2](https://github.com/Moshizza/Watchpoint/issues/2) | claude-atlas/T0.02-ci-workflow | done |
| T0.03 | Kernel: typed ids, `Result`/`Error`/`ErrorKind`, `TimeProvider` helpers, paging and sorting | K §4–§7 | T0.01 | K-U-001…K-U-030 | [#3](https://github.com/Moshizza/Watchpoint/issues/3) | claude-atlas/T0.03-kernel-part1 | done |
| T0.04 | Kernel: cursors, JSON options and converters, translatable texts, validation helpers, `WpValue`, `Watchpoint.Kernel.Testing` | K §7–§11 | T0.03 | K-U-031…K-U-062 | [#4](https://github.com/Moshizza/Watchpoint/issues/4) | claude-atlas/T0.04-kernel-part2 | done |
| T0.05 | Test infrastructure: `Watchpoint.Testing`, Testcontainers fixtures (PostgreSQL + TimescaleDB, NATS), architecture tests, test naming analyzer | TST | T0.03 | TST-U-001…TST-U-013, TST-I-001…TST-I-010 | [#5](https://github.com/Moshizza/Watchpoint/issues/5) | claude-orion/T0.05-test-infrastructure | done |
| T0.06 | JSON Schemas: capability, device type, integration manifest; schema versioning | SCM §3–§5 | T0.01 | SCM-U-001…SCM-U-020 | [#6](https://github.com/Moshizza/Watchpoint/issues/6) | jules-1/T0.06-json-schemas-14734361605283558806 | done |
| T0.07 | Standard type library v0 + `wptypes` validator CLI | SCM §6–§8 | T0.06 | SCM-U-021…SCM-U-040 | [#7](https://github.com/Moshizza/Watchpoint/issues/7) | claude-atlas/T0.07-type-library-wptypes | done |
| T0.08 | UI workspace skeleton: package scaffolds, TypeScript strict, ESLint, Prettier, Vitest, Tailwind preset | README §7, UIC §3 | T0.01 | UIC-U-001…UIC-U-003 | [#8](https://github.com/Moshizza/Watchpoint/issues/8) | claude-atlas/T0.08-ui-workspace-skeleton | done |
| T0.09 | Spike: NATS JetStream as event log and KV lease store (throughput, replay, KV CAS) → decision record | PIP §5, CLU §4 | T0.05 | Spike report | [#9](https://github.com/Moshizza/Watchpoint/issues/9) | claude-orion/T0.09-spike-nats-jetstream | done |
| T0.10 | Spike: go2rtc RTSP → WebRTC in Electron on Windows, Linux, macOS (H.264, H.265) → decision record. **M6 prerequisite** (T6.05): `blocked` until M6 opens so `next-task.py` does not offer it to service agents |  VID §4 | T0.01 | Spike report | [#10](https://github.com/Moshizza/Watchpoint/issues/10) | — | blocked |
| T0.11 | Spike: connector isolation — `AssemblyLoadContext` in-process vs gRPC isolated host (latency, crash behaviour) → decision record | IRT §5, IHO §4 | T0.03 | Spike report | [#11](https://github.com/Moshizza/Watchpoint/issues/11) | claude-atlas/T0.11-spike-connector-isolation | done |
| T0.12 | Fix intermittent INT-U-020 and HST-I-005 | INT §10, HST §7 | — | (fix) INT-U-020, HST-I-005 | — | claude-rigel/flaky-int-u-020-hst-i-005 | done |
| T0.13 | Make wall-clock timing tests CI-safe | TST §4.7, STO §12, REG §14 | — | (fix) STO-I-011, REG-I-009, TST-I-003, INT-C-012 (Modbus); TST-U-014 (new, TST §11) | — | claude-deneb/T0.13-ci-safe-timing-tests | done |
| T0.14 | EXP-U-040: assert the evaluator hot path is allocation-free instead of a fake-clock timing that cannot fail | EXP §5, §10; TST §4.7 | — | (fix) EXP-U-040 | — | claude-altair/T0.14-exp-allocation-free-hot-path | done |
| T0.16a | Apply architecture review: tasks sheet | reviews/2026-11-architecture-review §1 | — | — (documentation) | — | claude-hermes/T0.16a-tasks-sheet | done |
| T0.16b | Apply architecture review: module specs (PIP, REG, IRT, HST, IDN, MOD) | reviews/2026-11-architecture-review §2 | — | — (documentation) | — | claude-hermes/T0.16b-module-specs | done |
| T0.16c | Apply architecture review: cross-cutting specs (event ids, subscriber orders, README, LIC, DSK, API, HST, CLU) | reviews/2026-11-architecture-review §3 | — | — (documentation) | — | claude-hermes/T0.16c-cross-cutting | done |
| T0.16d | Apply architecture review: approved tier-2 decisions D2–D3, D5–D14 | reviews/2026-11-architecture-review §4 | — | — (documentation) | — | claude-hermes/T0.16d-tier2-decisions | done |
| T0.16e | Apply architecture review: task row for the next-task.py fix (T0.18) | reviews/2026-11-architecture-review (Applied, open point) | — | — (documentation) | — | claude-hermes/T0.16e-next-task-row | done |
| T0.17 | Architecture test, per module: every error code emitted (`Error.Create`/`Errors.*` literals) and every event id logged appears in the module spec's errors and observability sections; every `Permission("…")` literal is a known code (RGT §4, D6) | TST §6; README §12; RGT §4 | T0.05 | ARCH-9 (error codes), ARCH-10 (event ids), ARCH-11 (permission codes, D6) | — | claude-moshi1/T0.17-error-event-permission-codes | done |
| T0.18 | `tools/next-task.py`: read task ids with a letter suffix (`T1.07c`, `T0.16a`) in the ID and Deps columns (today the row regex skips them and `T1.07c` in Deps reads as T1.07); a started branch `*/T1.07c-*` counts for T1.07c only; after merge set T1.11 back to `todo` (its T1.07c dependency is then enforced). Code only in `tools/`; no CI change | CLAUDE.md §1 | — | `tests/tools`: `--list` on the current tasks.md lists every row id once (lettered ids included, no duplicates); `T1.07c` in Deps resolves to T1.07c; T1.11 not available while T1.07c is not `done`; branch `x/T1.07c-y` marks T1.07c started, not T1.07 | — | claude-deneb/T0.18-next-task-suffix-ids | done |
| T0.19 | Agent ↔ architect coordination protocol: status files on the `coordination` branch (`ongoing/<TASKS>__<STATUS>.md`), rules in CLAUDE.md, AGENTS.md and Architecture/coordination.md | — | — | — | — | claude-architect/T0.19-coordination-protocol | done |
| T0.20 | Fix recurring CI flakes: `OutboxPublisherTests.PIP_U_060` (record-limit size not deterministic) and concurrent-run contention in `Watchpoint.IntegrationTests` (Testcontainers, child host processes) | PIP §7, TST §4 | — | (fix) PIP-U-060; HST-I-001…008, PIP-I-016, STA-I-001…003 | — | claude-spica/T0.20-ci-flakes | done |
| T0.20b | Fix more intermittent tests: `QuotaAndSideEffectTests.PIP_U_041` (asserts before the concurrent ingests settle), `RegistryOutboxIntegrationTests.PIP_I_017`; triage one-off IRT-U-032 and TST-I-010 | PIP §7, REG §14, TST §4 | T0.20 | (fix) PIP-U-041, PIP-I-017, IRT-U-032 | — | claude-vesta/T0.20b-ci-flakes-2 | done |
| T0.20c | Fix recurring CI flake: `CommandIntegrationTests.CMD_I_001` times out waiting for a command to leave `Queued`, with `RegistryOutboxPublisher` repeatedly logging 1614 (`wp_registry.outbox` does not exist) — the publisher's `BackgroundService` starts with the other hosted services, before storage migrations (an `IStartupTask`) run | PIP §5.5, HST §5.3 | T0.20b | (fix) CMD-I-001 | — | claude-electra/T0.20c-ci-outbox-publisher-race | done |
| T0.20d | Priority — fix recurring CI flakes: `LiveHubTests.API_U_032` (asserts the fifth connection is refused before the first four's registrations are awaited deterministically — a timing race, not a client-count bug) and `ParallelIsolationTests.TST_I_010` (the 8 classes' `NatsClient` connections to the one shared assembly-level NATS container time out under CI load — raise the client connect timeout and/or cap how many of the 8 connect at once). Mohcine wants these fixed as soon as an ezza session is free. Also fix a real (not flaky-environment) bug found while triaging: `InboundEndpoints.RegisterTcpAsync`'s dispose callback calls `listener.Stop()` then awaits the accept loop, but a `Stop()` racing an in-flight `AcceptTcpClientAsync(ct)` can throw `InvalidOperationException` ("Not listening"), which `AcceptAsync`'s catch filter (`OperationCanceledException`/`ObjectDisposedException`/`SocketException` only) does not catch, so it propagates out of `DisposeAsync` — seen failing `IRT_U_064` intermittently; add `InvalidOperationException` to the filter (or reorder so the loop is awaited/cancelled before `Stop()`), whichever is actually correct for not swallowing a real problem | API (live hub tests), TST §4, IRT §5 | — | (fix) API-U-032, TST-I-010, IRT-U-064 | — | claude-ezza4/T0.20d-fix-recurring-ci-flakes | done |
| T0.20e | Priority — fix recurring CI flakes (round 5) — `main`'s own `ci` failed its last 3 runs, each on a different subset: `Audit.AUD_I_004` (crash mid-batch leaves no gaps), `Host.HST_I_007` (leftover cleanup), `Expressions.EXP_C_001` (CEL conformance vectors — root cause already found: the evaluator's 10 ms regex-match budget trips under a loaded runner), `Hosting.IHO_I_006` (isolated-host p99 latency/throughput target), `Registry.PIP_I_017` (NATS outbox publish-order), `Commands.CMD_I_001` (recurred — check whether T0.20c's startup-ordering fix is incomplete or this is a second cause), `AUD-U-008`, `STA-U-031`, E2E `E-003`/`E-004` (desktop crash-persistence / connection-loss-and-recovery polls timing out). All are timing- or load-sensitive; triage each as real vs. runner contention before touching it, and reduce integration-test parallelism if that turns out to be the common cause | PIP §7, HST §5, EXP, TST §4 | T0.20d | (fix) the tests named above | — | claude-ezza5/T0.20e-ci-flakes-round-5 | done |
| T0.20f | (fix) Tests that fail now and then with no owner: name the cause of each, fix the small ones (`X_SIM_IRT_C_002` and `EVT_I_007` first, a missing event may be a product fault; `SCR_U_011`: order in `ScriptIsolate.Die`). No longer timeouts, retries or loosened assertions | SCR, EVT §4, IRT, PIP §7, TST §4 | T0.20e | (fix) X-SIM-IRT-C-002, EVT-I-007, SCR-U-011, SCR-U-021, PIP-U-041, PIP-I-015, X-HST-ALL-C-003, IHO-I-003, CLU-U-030 | [#382](https://github.com/Moshizza/Watchpoint/issues/382) | claude-ezza5/T0.20f-unstable-tests | in progress |
| T0.21 | Priority — production storage is `NoTracking` globally, but Identity's unit-test harness tracks, so edit-in-place saves silently don't persist on PostgreSQL (found by claude-ezza3 on T3.07; confirmed: `UserDirectory.UpdateAsync` returns success, row stays at row_version 1); switch the Identity harness to NoTracking and fix every call site it flags (`.AsTracking()` where correct, not just test-green — includes account-lockout, refresh-token-reuse and MFA single-use paths), then check every other module's harness for the same NoTracking/tracks mismatch | IDN (affected sections), check other modules per scope | — | regression tests for each fixed call site; architecture test if a general NoTracking-vs-harness check is feasible | [#290](https://github.com/Moshizza/Watchpoint/issues/290) | claude-ezza5/T0.21-notracking-harness-mismatch | done |
| T0.22 | Priority — `TypeCatalog.Get` cannot resolve an unregistered type from its DB copy: `MOD-U-015`'s "after unregister, `Get` works" clause is written in the spec's test table but was never actually asserted in the test (found incidentally by claude-ezza5 while fixing T0.21) | MOD §5.1, §12 (MOD-U-015) | — | fix MOD-U-015 to actually assert `Get` resolves post-unregister; regression test for the resolution bug itself | [#306](https://github.com/Moshizza/Watchpoint/issues/306) | claude-ezza3/T0.22-typecatalog-get-unregistered | done |
| T0.23 | Priority — CI in 8 minutes or less: build once, run `Watchpoint.IntegrationTests` and the E2E scenarios in shards balanced by measured time, contract tests in their own job, a check that the shards together run every test, cached downloads, heavy jobs skipped for documentation-only changes; `ci-ok` stays the one required check | README §10, TST | T0.02 | (fix) shard completeness check; every existing test still runs | [#355](https://github.com/Moshizza/Watchpoint/issues/355) | claude-ezza5/T0.23-ci-under-8-minutes | done |
| T0.24 | (fix) The E2E job fails now and then because one of its fixed ports is already in use: the three ports of the E2E stack lie in the range Linux uses for outgoing connections | tests/e2e-scenarios §1 | T0.23 | (fix) port check in `tools/ci/test_ci.py` | [#376](https://github.com/Moshizza/Watchpoint/issues/376) | claude-ezza5/T0.24-e2e-fixed-ports | in review |
| T0.25 | (fix) A file rename can end the node process on Windows: the framework file watcher under `watchpoint.json` throws on a thread-pool thread; watch the file ourselves, and re-arm the package folder watcher after an error | HST §4, IRT §4.1 | — | HST-U-052…054, IRT-U-083 | [#405](https://github.com/Moshizza/Watchpoint/issues/405) | claude-atria/T0.25-file-watcher-crash | done |
| T0.29 | (fix) A node whose address is in use ends with an unhandled exception (exit code 134): one clear line, a defined exit code, and what had started is stopped in order | HST §6.1, §11 | — | HST-I-013 | — | claude-ezza5/T0.29-address-in-use | in review |
| T0.30 | (fix) A node can start with the default database: `watchpoint.json` is emptied and written again at the first start, and a reload in between drops every setting; keep the last good settings, write the file in one step, say when the default database is used | HST §4 | — | HST-U-055…HST-U-057 | [#452](https://github.com/Moshizza/Watchpoint/issues/452) | claude-luna2/T0.30-config-reload | done |
| T0.26 | (fix) `DSK-U-029` never ran in CI: its scenario file matched no Playwright project; it runs, and CI fails for a scenario file that no project picks up | DSK §9, tests/e2e-scenarios §1 | T0.23 | DSK-U-029 | [#367](https://github.com/Moshizza/Watchpoint/issues/367) | claude-ezza1/T0.26-e2e-files-without-project | done |
| T0.27 | CI: a draft pull request runs the quick jobs only; the full run starts when it is ready for review, and `ci-ok` is never green without it | README §10 | T0.23 | tools/ci/test_ci.py | [#431](https://github.com/Moshizza/Watchpoint/issues/431) | claude-ezza1/T0.27-quick-ci-for-drafts | done |
| T0.31 | (fix) npm packages with known security holes: update or force the fixed versions, and CI notices new ones | README §10.2 | T0.23 | tools/ci/test_ci.py (`Audit`) | — | claude-hamal/T0.31-package-advisories | done |


### M1 — First device on screen

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T1.01 | Host: generic host, node settings, module registration, Windows service / systemd hosting, health endpoints | HST §4–§6 | T0.04 | HST-U-001…HST-U-015, HST-U-026, HST-U-027, HST-I-001…HST-I-004 | [#12](https://github.com/Moshizza/Watchpoint/issues/12) | claude-orion/T1.01-host-finish | done |
| T1.01b | Host: configured list settings (`Http:Urls`, `Management:Urls`, `Node:Roles`) replace the code defaults instead of being appended to them | HST §4 | T1.01 | HST-U-049 | — | claude-tarazed/T1.01b-list-settings-replace-defaults | done |
| T1.02 | Host: process supervisor, bundled NATS start/stop, dev compose stack | HST §7–§9 | T1.01 | HST-U-016…HST-U-025, HST-U-028…HST-U-045, HST-I-005…HST-I-007, HST-I-009, HST-I-010 (HST-I-008 written, enabled by T1.16) | [#13](https://github.com/Moshizza/Watchpoint/issues/13) | claude-lyra/T1.02-process-supervisor-nats | done |
| T1.03 | Storage: store contracts, provider model, connection manager, migration runner, PostgreSQL provider skeleton | STO §4–§6 | T0.05 | STO-U-001…STO-U-015, STO-I-001…STO-I-006 | [#14](https://github.com/Moshizza/Watchpoint/issues/14) | claude-atlas/T1.03-storage-contracts | done |
| T1.04 | Storage: configuration store base (EF context per module, versioning column), state store (snapshot upserts) | STO §7–§8 | T1.03 | STO-U-016…STO-U-025, STO-I-007…STO-I-015 | [#15](https://github.com/Moshizza/Watchpoint/issues/15) | claude-atlas/T1.04-storage-state-store | done |
| T1.05 | Secrets vault: master key providers (file, DPAPI), AES-GCM, secret API, access audit hook | SEC | T1.04 | SEC-U-001…SEC-U-020, SEC-I-001…SEC-I-005 | [#16](https://github.com/Moshizza/Watchpoint/issues/16) | claude-atlas/T1.05-secrets-vault | done |
| T1.06 | Model: type catalogue (load standard library and package types, resolve `extends`, validate, query) | MOD | T0.07, T1.04 | MOD-U-001…MOD-U-035, MOD-I-001…MOD-I-004 | [#17](https://github.com/Moshizza/Watchpoint/issues/17) | jules-3/T1.06-model-type-catalogue-6607702112006375908 | done |
| T1.07 | Registry: servers, devices, locations, tags, links — entities, persistence, queries | REG §4–§7, §9–§13 | T1.06 | REG-U-001…REG-U-030, REG-I-001…REG-I-004, REG-I-006, REG-I-009 | [#18](https://github.com/Moshizza/Watchpoint/issues/18) | jules-3/T1.07-registry-core-1150500357666495793 | done |
| T1.08 | Registry: inventory reconciliation (rediscovery by native id, orphans, vendor names) | REG §8 | T1.07 | REG-U-031…REG-U-045, REG-I-007 | [#19](https://github.com/Moshizza/Watchpoint/issues/19) | jules-7325543338548804014-454e7657 | done |
| T1.07b | Registry: site row carries `Site:Id` (default site and dev seed), warning on a stored row with another id | REG §4 R1, §12 | T1.18s, T1.07 | REG-U-046, REG-U-047 | — | claude-mira/T1.07b-registry-site-id | done |
| T1.09 | Pipeline: event log streams, envelope, partition router, log writer/reader, consumer helpers | PIP §4–§6 | T1.02, T0.09 | PIP-U-001…PIP-U-020, PIP-I-001…PIP-I-008 | [#20](https://github.com/Moshizza/Watchpoint/issues/20) | `claude-nova/T1.09-pipeline-event-log` | done |
| T1.09b | Registry transactional outbox: persist the revision and change records in the registry transaction, publish to the log from the outbox (no lost or out-of-order registry changes across restarts or log outages) | PIP §5.5, REG §6, §10 | T1.09 | REG-U-048…REG-U-051, REG-I-005, REG-I-011, PIP-U-051…PIP-U-056, PIP-I-017…PIP-I-019 | — | claude-lynx/T1.09b-registry-outbox | done |
| T1.10 | Pipeline: ingest (type validation, units, dedup, deadband, enrichment), back-pressure, side-effect dispatcher | PIP §6–§10, §12–§13 | T1.09, T1.07 | PIP-U-021…PIP-U-050, PIP-I-009…PIP-I-016 | [#21](https://github.com/Moshizza/Watchpoint/issues/21) | `claude-vela/T1.10-pipeline-ingest` | done |
| T1.07c | Registry: align the code to REG §5–§6 and §9 (spec is the target, D1 of the 2026-11 review): reader/writer member names, `ChangeContext(Actor, Origin, ChangeSet, Comment)` + outbox columns, Kernel `Page<T>`/`PageRequest` instead of the REG-local types, `GetEnrichment`/`DeviceEnrichment`, `Revision`, `DeleteLocation` `ReassignTo`, `DeleteServer` `DeleteDevices`, `DeleteDevice` `DeleteChildren`, REG §9 error catalogue, `ready` unhealthy with reason `siteId` on a site id mismatch (REG §4 R1, D12); adapt the T1.09b/T1.10 callers; on merge set T1.11 back to `todo`. Fable-class (cross-module contract change) | REG §5–§6, §9; K §7 | T1.09b | REG-U-001…REG-U-051, REG-I-001…REG-I-011 and PIP-U-021…PIP-U-056 adapted and passing; each REG §9 code asserted by at least one REG-U test; REG-U-053 | — | claude-atlas/T1.07c-registry-contract-alignment | done |
| T1.09c | Registry: refuse a batch whose `registry.changed` record would exceed the log's record limit, before commit (`registry.batch.too_large`, arg `bytes`); the PIP §5.5 skip stays as defence in depth; Kernel `ILeaseGate` + `AlwaysHeldLeaseGate` awaited by the outbox publisher (D7) | REG §6, §9; PIP §5.5; K §6.1 | T1.09b | REG-U-052, REG-U-068, PIP-U-055 (adjusted: hand-built oversize row), PIP-U-059, PIP-U-060, K-U-063 | — | claude-lynx/T1.09c-registry-batch-size-guard | done |
| T1.10b | Pipeline: purge last-value cache entries of deleted devices/servers on registry changes (`Changed` with `kind = deleted`, posted through `IPartitionDispatcher`); PIP owns the purge; subscriber soft budget `Ingest:SubscriberBudget` + log 1646 (D13); `Log:Retention` capped at P30D (D11) | PIP §7.2, §7.3, §10; STA §6.3 | T1.10 | PIP-U-057, PIP-U-058, PIP-U-061 | — | claude-pollux/T1.10b-pipeline-purge | done |
| T1.10c | Priority (fix) — a node can fail to start because it opens a database connection synchronously: the registry snapshot is read by the first synchronous caller (`StateRecovery.RestoreAsync`), which the password provider refuses whenever the pool has no free connection. Load the registry, users, sessions and licence usage asynchronously at start-up; analyzer rule against synchronous database access | REG §7.1, §12; LIC §6; IDN §4; STO §6.3; HST §5; TST §7 | T1.10, T1.07c | REG-U-071, REG-U-072, REG-I-012, REG-I-013, HST-I-011, HST-I-012, IDN-U-146…IDN-U-148, LIC-U-081, LIC-U-082, STO-U-026, TST-U-015 | [#369](https://github.com/Moshizza/Watchpoint/issues/369) | claude-alkaid/T1.10c-async-start-up | done |
| T1.10d | (fix) A session unknown to the node (created by another node) is read asynchronously from the database, so the request does not fail when the pool has no free connection; remove the WP0006 suppression and the e2e tolerance of that cause | IDN §6.3; STO §6.3 | T1.10c | IDN-U-155…IDN-U-158 | [#385](https://github.com/Moshizza/Watchpoint/issues/385) | claude-porrima/T1.10d-async-session-read | done |
| T1.11 | State: live store, overall state computation, aggregates, queries, change feed | STA §4–§7 | T1.10, T1.07c | STA-U-001…STA-U-035 | [#22](https://github.com/Moshizza/Watchpoint/issues/22) | claude-cygnus/T1.11-state-live-store-and-aggregates | done |
| T1.11b | State: re-walk the membership scopes (aggregates) of entities whose location changed without naming them, i.e. devices and servers moved by `DeleteLocation(…, ReassignTo)` and subtrees moved by a location re-parent (follow-up of #188) | STA §6.3, §6.4 | T1.11 | STA-U-048, STA-U-049 | — | claude-pollux/T1.11b-reassigned-membership-scopes | done |
| T1.11c | State: fix `ServerUnavailable` cascade and initial value, found by claude-castor against a seeded host while implementing STA-I-006 (T1.19/#199): every server health record recomputes it for the server's devices (STA §6.1), not only when connectivity crosses the online/unavailable boundary; a newly created device initialises it from its hosting server's current chain classification (reusing `IsServerChainUnavailable` from T1.12/§8.2: offline, or unknown after being heard from) instead of always `false` (STA §4, §6.3, §8.2) | STA §4, §6.1, §6.3, §8.2 | T1.11, T1.12 | STA-U-050…STA-U-053 | — | claudem/sleepy-brown-7s2vii | done |
| T1.11d | State (fix): the aggregate consistency check no longer reads partition data while the workers write it, and a correction no longer overwrites concurrent updates | STA §6.4 | T1.11b | STA-U-058…STA-U-062 | [#377](https://github.com/Moshizza/Watchpoint/issues/377) | claude-zaurak/T1.11d-consistent-state-check | done |
| T1.12 | State: snapshotter and recovery (snapshot + replay), `ILastValueSource` implementation, uses `GetRecoveryCheckpoint` (STA §8.2) | STA §8, CMD §6 (snapshot participant) | T1.11 | STA-U-036…STA-U-047, STA-I-001…STA-I-003, STA-I-005, CMD-I-007 (STA-I-004, STA-I-006 need the API: with T1.19) | [#23](https://github.com/Moshizza/Watchpoint/issues/23) | claude-pollux/T1.12-snapshots-recovery | done |
| T1.13 | Integration contract (`Watchpoint.Integration.Abstractions`) | INT §4–§8 | T0.03, T0.04 | INT-U-001…INT-U-010 | [#24](https://github.com/Moshizza/Watchpoint/issues/24) | claude-orion/T1.13-integration-contract | done |
| T1.14 | Integration SDK helpers (polling scheduler, resilience, device map, connection store client, secure HTTP, redacting logger) | INT §9–§11 | T1.13 | INT-U-011…INT-U-040 | [#25](https://github.com/Moshizza/Watchpoint/issues/25) | jules-523469058024656279-7e0abb3b | done |
| T1.15 | Integration runtime: package folder watcher, manifest reader, verifier (dev mode), package catalogue, load contexts | IRT §4–§6 | T1.13, T1.06 | IRT-U-001…IRT-U-025, IRT-I-001…IRT-I-004 | [#26](https://github.com/Moshizza/Watchpoint/issues/26) | claude-vega/T1.15-integration-runtime-packages | done |
| T1.16 | Integration runtime: connection manager, connection state machine, watchdog, connector context implementation, connection store, `IIngestFloodingListener` (IRT §7.3); Development-only POSTs answer loopback only (IRT §10); dev-seed steps for site, locations, tags (REG) and connections + import (IRT), HST §9; remove the `Skip` of HST-I-008 | IRT §7–§10 | T1.15, T1.10, T1.08, T1.05 | IRT-U-026…IRT-U-060, IRT-I-005…IRT-I-012, HST-I-008 (enable; written in T1.02) | [#27](https://github.com/Moshizza/Watchpoint/issues/27) | claude-draco/T1.16-integration-runtime-connection-manager | done |
| T1.16b | Integration runtime follow-ups from T1.16 (#187): manifest `permissions` field (inboundTcp, inboundUdp); connector limits `maxConcurrency` and `silenceTimeout` in the manifest schema; SDK request queue honours High priority; ParameterSchema checks minimum/maximum | IRT, INT, MOD | T1.16 | IRT-U-064…IRT-U-066, INT-U-041, MOD-U-036, MOD-U-037 | — | claude-orion/T1.16b-integration-runtime-follow-ups | done |
| T1.16c | Fix the connect-time device map race found by claude-corvus while investigating T1.11c (PR #204): `ConnectorBase.RunLoopAsync` reports `Connected` and runs the connector's post-connect refresh/catch-up (INT §9) immediately, racing `ConnectionRuntime`'s reconcile + `DeviceMap` rebuild it triggers from the same report (IRT §7.2, §7.4); every observation that arrives first resolves against the still-empty map and is counted unknown. Fix: `ObservationSink` defers (not drops) a property/event/health report it cannot resolve until the connection's `DeviceMap` has rebuilt at least once since connect, then replays it | IRT §7.2, §7.4, §8 | T1.16 | IRT-U-067, IRT-U-068, IRT-U-069 | — | claude-pavo/T1.16c-device-map-connect-race | done |
| T1.16d | `ObservationSink.Defer`'s buffering only covers the connect-time race T1.16c fixed (`DeviceMap.Ready` checked once, flips true forever at the first rebuild); a device a connector's own dynamic mappings create *after* that point (e.g. MQTT, C-MQTT §6.1) always loses its first report as unknown, not just under a race, since the map rebuild that would resolve it is the same reconcile that created the device and hasn't run yet by definition (found by claude-rigel while building MQTT-I-004, T1.17b, #332) | IRT §7.4, §8 | T1.16, T1.16c | IRT-U-070, IRT-I-013 | [#336](https://github.com/Moshizza/Watchpoint/issues/336) | claude-alioth/T1.16d-dynamic-device-first-report | done |
| T1.16e | (fix) Protocol trace takes effect on a running connection (in-process, isolated and remote hosts) and stops at its end; `GET /connections/{id}/protocol-trace` text download from a bounded, masked in-memory buffer; manifest `connectors[].diagnosticActions`, exposed through the runtime; protocol trace lines of the Modbus connector, as the reference (found by claude-ezza3 while planning T3.11, #346) | IRT §8, §10; INT; SCM §5.3 | T1.16 | IRT-U-071…IRT-U-075, IRT-I-014, SCM-U-041, SCM-U-042, MODB-U-031, MODB-I-007 | [#347](https://github.com/Moshizza/Watchpoint/issues/347) | claude-dubhe/T1.16e-protocol-trace-diagnostic-actions | done |
| T1.16f | (fix) Do not acknowledge a source while its reports are still held: `FlushAsync` returns while reports of not-yet-imported devices are held (T1.16d, 30 s at most), and C-MQTT, the simulator, SNMP informs and the host link then acknowledge or move a cursor; a crash or stop within the hold loses them. Add a held count to `SinkFlushResult` and the host protocol and let each caller delay its acknowledgement for the affected items only | IRT §8, INT §7.1, IHO §5.3 | T1.16d | PIP-U-066, IRT-U-081, IRT-U-082, IHO-U-052…IHO-U-058, MQTT-U-023…MQTT-U-026, SIM-U-039, SIM-U-040, SIM-I-007, SNMP-U-016 | [#349](https://github.com/Moshizza/Watchpoint/issues/349) | claude-sadr/T1.16f-ack-after-hold | done |
| T1.16g | Connectors write protocol traces | INT, IRT §8 | T1.16e | — | [#350](https://github.com/Moshizza/Watchpoint/issues/350) | — | todo |
| T1.17 | Simulator connector (types, scenarios, random and scripted changes, commands with configurable outcomes) | C-SIM | T1.14 | SIM-U-001…SIM-U-030, SIM-I-002, SIM-I-003 | [#28](https://github.com/Moshizza/Watchpoint/issues/28) | jules-2365140055605449599-7f8a9063 | done |
| T1.17b | Simulator, Modbus and MQTT end-to-end tests | C-SIM, C-MODBUS, C-MQTT | T1.16, T1.07, T1.09, T4.05, T4.06, T2.03 | SIM-I-001, SIM-I-005, SIM-I-006 (renumbered from a duplicate SIM-I-004, docs-mismatch), MODB-I-002, MQTT-I-004 | [#331](https://github.com/Moshizza/Watchpoint/issues/331) | claude-rigel/T1.17b-sim-modbus-mqtt-e2e | done |
| T1.17c | (fix) Contract tests staged the simulator with the manifest of whichever connector was copied last to the shared test output (regression of T1.17b: about 20 contract tests failed with `irt.package.not_found`) | C-SIM §3 | T1.17b | the existing contract tests | [#340](https://github.com/Moshizza/Watchpoint/issues/340) | claude-architect/T1.17c-simulator-manifest-staging | done |
| T1.17d | (fix) The simulator emits events the type library does not define (`zone.active`, `armable.alarm`) and an unknown denial reason (`unauthorizedZone`), so the pipeline rejects them and SIM-I-005 fails (found with T1.17c) | C-SIM §6 | T1.17c | SIM-U-036…SIM-U-038, SIM-I-005 | [#342](https://github.com/Moshizza/Watchpoint/issues/342) | claude-alcor/T1.17d-simulator-event-names | done |
| T1.18 | Identity minimal: local users, Argon2id, sign-in, access/refresh tokens, bootstrap admin, session registry | IDN §4–§7 | T1.04 | IDN-U-001…IDN-U-030, IDN-I-001…IDN-I-006 | [#29](https://github.com/Moshizza/Watchpoint/issues/29) | jules-14674020379193774426-43566f4b | done |
| T1.18r | Identity security review and fixes (T1.18 code) | IDN §4–§7 | T1.18 | IDN-U-*, IDN-I-*, new tests (IDN-U-101…IDN-U-124) | — | claude-sirius/T1.18r-identity-security-review | done |
| T1.18s | Identity settings binding (§7.1) and per-site token issuer | IDN §6–§7 | T1.18r | IDN-U-125…IDN-U-129, HST-U-046, HST-U-047 | — | claude-polaris/T3.08-identity-mfa-lockout (with T3.08, #172) | done |
| T1.18t | Priority — `IUserDirectory.Get`'s synchronous `db.Users.Find` intermittently 500s every non-admin permission check (GET /site, /devices, location tree…) on a fresh pool connection (found by claude-moshi1 while running T2.16); prefer caching `RightsUser` read-through, async-refreshed, invalidated on `Changed` (fixes every caller without touching signatures); fall back to making `Get` async and updating every caller (Identity, Alarms, Rights, Commands, Configuration, Api) only if a cache can't satisfy correctness | IDN §4–§7, RGT | T1.18 | new regression test (sync-call guard + cache invalidation) + affected IDN-U/RGT/ALM/CMD-U tests | [#272](https://github.com/Moshizza/Watchpoint/issues/272) | claude-moshi1/T1.18t-user-directory-sync-get | done |
| T1.19 | API: REST framework (problem details, paging, ETag, idempotency, permission filter, OpenAPI) + endpoints for registry, state, connections, types, dev seed; Development refused on a production install and 1102 at Warning in Development (HST §12) | API §4–§7 | T1.11, T1.16, T1.18 | API-U-001…API-U-030, API-I-001…API-I-015, HST-U-048, REG-I-008, REG-I-010, MOD-I-003, MOD-I-004 (extend to HTTP), STA-I-004 (STA-I-006 moved to the STA cascade follow-up, T1.11c / T1.16c: docs-mismatch, #199) | [#30](https://github.com/Moshizza/Watchpoint/issues/30) | claude-castor/T1.19-rest-api | done |
| T1.19b | API follow-up: `errors.<code>` texts in en/fr/ar for every module error code; API-I-014 scans every module's `*Errors` class (architect decision on #199) | API §11, UIC | T1.19 | API-I-014 (all modules) | [#206](https://github.com/Moshizza/Watchpoint/issues/206) | claude-capella/T1.19b-error-code-translations | done |
| T1.20 | API: live hub (subscriptions, snapshots + deltas, sequences, resume, coalescing, limits) | API §8–§10 | T1.19 | API-U-031…API-U-055, API-I-016…API-I-025 | [#31](https://github.com/Moshizza/Watchpoint/issues/31) | claude-ezza1/T1.20-live-hub | done |
| T1.21 | UI core: generated API client, live connection client, model package | UIC §4–§6 | T1.20, T0.08 | UIC-U-004…UIC-U-030 | [#32](https://github.com/Moshizza/Watchpoint/issues/32) | claude-ezza1/T1.21-ui-core-clients | done |
| T1.22 | UI core: i18n (en/fr/ar, RTL, ICU), design system base (theme, layout, DataGrid, tree, state badges) | UIC §8–§10 | T0.08 | UIC-U-031…UIC-U-060 | [#33](https://github.com/Moshizza/Watchpoint/issues/33) | jules-1/T1.22-ui-core-12272030307080811265 | done |
| T1.23 | UI operation part 1: app shell, sign-in, device explorer (locations/servers), device page (read-only), connection banner | UIO §4–§6 | T1.21, T1.22 | UIO-U-001…UIO-U-030 | [#34](https://github.com/Moshizza/Watchpoint/issues/34) | claude-ezza1/T1.23-operation-shell | done |
| T1.24 | Desktop shell part 1: hardened Electron shell, site profiles, certificate pinning, token vault, preload bridge, UI hosting on the node, dev packaging | DSK §4–§8 | T1.23 | DSK-U-001…DSK-U-020 | [#35](https://github.com/Moshizza/Watchpoint/issues/35) | claude-ezza1/T1.24-hardened-desktop-shell | done |
| T1.25 | E2E harness (compose stack, seeded node, Playwright for desktop and browser) + scenarios E-001…E-004 + CI job | tests/e2e-scenarios §1–§2 | T1.24, T1.17 | E-001…E-004, CI job `e2e` | [#36](https://github.com/Moshizza/Watchpoint/issues/36) | claude-ezza1/T1.25-e2e-harness-m1-scenarios | done |
| T1.25b | M1 contract tests: `Watchpoint.ContractTests` (§2.1–§2.11, §2.13) and `tests/ui/contract` (§2.12) | tests/integration-matrix §2 | T1.25 | X-*-C-* rows of §2 | [#253](https://github.com/Moshizza/Watchpoint/issues/253) | claude-ezza1/T1.25b-m1-contract-tests | done |
| T1.25c | Priority — the X-UIC-API-C-001 GET sweep (`tests/ui/contract/api.contract.ts`, from T1.25b) calls T3.07's OIDC redirect endpoints (`/api/v1/auth/oidc/{providerId}/start`, `/api/v1/auth/oidc/callback`) as if they were plain JSON GETs; they correctly 404/401 without a real OIDC flow, failing X-UIC-API-C-001 on every PR and on `main` itself (found by claude-ezza3 while working T0.22) | tests/integration-matrix §2 (X-UIC-API-C-001) | T1.25b, T3.07 | exclude both OIDC redirect endpoints from the GET sweep; X-UIC-API-C-001 and X-UIC-API-C-003 green on CI | [#313](https://github.com/Moshizza/Watchpoint/issues/313) | claude-ezza3/T1.25c-oidc-redirects-get-sweep | done |
| T1.25d | Priority (fix) — E-003/E-004: values not shown as stale after a lost connection, device page empty after a restart (fails now and then in CI, on `main` too) | STA §4, §6.1, §6.5; API §8.4–§8.6; tests/e2e-scenarios §2 (E-003, E-004) | T1.25 | STA-U-057, API-U-061…API-U-063, UIC-U-063, UIO-U-097…UIO-U-099, E-003, E-004 | [#285](https://github.com/Moshizza/Watchpoint/issues/285) | claude-merak/T1.25d-stale-after-connection-loss | done |
| T1.25e | Priority (fix) — live alarms and other topics can lose an update: `alarms`, `connections`, `hosts`, `jobs` and `system` take the sequence of a delta first and queue it afterwards, so a delta can be overtaken and ignored by the client (found by claude-merak in T1.25d, by reading). `alarms` also sends the "removed" deltas of a filter change under the current sequence. Number and queue in one step, as `LiveSequence` of the Commands module does (move it next to `ILiveTopic` to share it) | API §8.4, §8.5 | T1.25d | per topic: concurrent changes reach the client in sequence order | [#361](https://github.com/Moshizza/Watchpoint/issues/361) | claude-kochab/T1.25e-live-topics-order | done |
| T1.25f | Priority (fix) — #379: the device list, context panel and alarm details do not mark values stale while the live connection is lost; #380: locations, servers, device links, device list and last events stay on screen after a refetch is refused. Also: alarm details re-read the alarm after every render | UIO §5, §6.1 | T1.25d | UIO-U-100…UIO-U-103 | [#379](https://github.com/Moshizza/Watchpoint/issues/379), [#380](https://github.com/Moshizza/Watchpoint/issues/380) | claude-gienah/T1.25f-stale-and-refused-data | done |
| T1.25g | (fix) An alarm list open while a partition is recovered (failover to this node, or a client that connects before the recovery ends) misses the alarms restored by the replay or the stored snapshot until each one changes. One fresh snapshot per open subscription when the recovery is complete, for all partitions recovered together; the other topics restored by partition (`commands`, `approvals`, `commandGroups`) checked for the same gap (found by claude-kochab in T1.25e, by reading) | ALM §8, §9; API §8.4; PIP §7.3, §7.4 | T1.25e | ALM-U-164…ALM-U-166, PIP-U-068, CMD-U-067 | [#404](https://github.com/Moshizza/Watchpoint/issues/404) | claude-luna2/T1.25g-open-lists-after-failover | done |
| T1.25h | Priority (fix) — alarm details miss the last timeline entry: the history is written after the live state changes, and the details read it only once (E-010 fails now and then) | UIO §8, ALM §11 | T1.25f | UIO-U-104…UIO-U-106, E-010 | — | claude-caph/T1.25h-alarm-timeline | done |

### M2 — Act and react

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T2.01 | Commands: model, validation (schema, rights hook, state), lifecycle state machine, log records | CMD §4–§6 | T1.16 | CMD-U-001…CMD-U-030 | [#37](https://github.com/Moshizza/Watchpoint/issues/37) | claude-lynx/T2.01-commands-model-validation-lifecycle | done |
| T2.02 | Commands: per-connection priority queues, per-device serialisation, idempotency, timeouts, failover-safe queue | CMD §7–§8 | T2.01 | CMD-U-031…CMD-U-050, CMD-I-001 (to Succeeded), CMD-I-002, CMD-I-003, CMD-I-004, CMD-I-006, CMD-I-008 (CMD-I-007 in T1.12) | [#38](https://github.com/Moshizza/Watchpoint/issues/38) | claude-maia/T2.02-command-queues | done |
| T2.03 | Commands: verification and group commands | CMD §9–§10 | T2.02 | CMD-U-051…CMD-U-065, CMD-I-001 (Verified), CMD-I-005 | [#39](https://github.com/Moshizza/Watchpoint/issues/39) | claude-maia/T2.03-verification-group-commands | done |
| T2.04 | Commands: REST + live messages, command journal queries | CMD §11 | T2.03, T1.20 | CMD-I-009…CMD-I-015 | [#40](https://github.com/Moshizza/Watchpoint/issues/40) | claude-ezza3/T2.04-commands-rest-live-messages | done |
| T2.05 | Events: model, event type registry, operator notes, journal query API | EVT | T1.10, T1.19 | EVT-U-001…EVT-U-020, EVT-I-001…EVT-I-008 | [#41](https://github.com/Moshizza/Watchpoint/issues/41) | claude-ezza3/T2.05-events-journal | done |
| T2.06 | Expressions: CEL subset in C# (parser, type checker against the model, cost-limited evaluator) | EXP §4–§7 | T1.06 | EXP-U-001…EXP-U-040 | [#42](https://github.com/Moshizza/Watchpoint/issues/42) | jules-1/T2.06-expressions-cel-subset-9548461993034351337 | done |
| T2.07 | Expressions: CEL subset in TypeScript + shared conformance vectors | EXP §8–§9 | T2.06, T1.21 | EXP-U-041…EXP-U-060, EXP-C-001 | [#43](https://github.com/Moshizza/Watchpoint/issues/43) | claude-ezza4/T2.07-expressions-cel-typescript | done |
| T2.08 | Scheduling: calendars, holiday sets (ICS import), time triggers, site time zones | SCH | T1.04 | SCH-U-001…SCH-U-030 | [#44](https://github.com/Moshizza/Watchpoint/issues/44) | jules-17736694224672813908-6b9354a8 | done |
| T2.09 | Alarms: rule model, rule index, trigger evaluation (event, state, health, expression) | ALM §4–§6 | T2.05, T2.06 | ALM-U-001…ALM-U-035 | [#45](https://github.com/Moshizza/Watchpoint/issues/45) | claude-ezza2/T2.09-alarm-rules-triggers | done |
| T2.10 | Alarms: alarm lifecycle state machine, partition-safe transitions, operator service, queries/bands, live topic + popups, snapshot participants, record codec (persistence, REST, host wiring split to T2.10b) | ALM §7–§9 | T2.09 | ALM-U-036…ALM-U-070 | [#46](https://github.com/Moshizza/Watchpoint/issues/46) | claude-ezza2/T2.10-alarm-lifecycle | done |
| T2.10b | Alarms: rule/instance persistence (AlarmsDbContext, IAlarmRuleStore, migration), TemplateInstaller, REST (alarms + rule CRUD), host module wiring, WP_SYS system alarms, AlarmsLog (split from T2.10, architect 2026-12-09) | ALM §7–§9 | T2.10 | ALM-U-127…ALM-U-134, ALM-I-006 | — | claude-ezza2/T2.10b-persistence-rest-host | done |
| T2.10c | Alarms: integration tests ALM-I-001…005, ALM-I-007…010 (simulator host, restart recovery, SignalR, flood) and REST endpoint tests (split from T2.10b, architect 2026-12-09; CI-only, needs Docker) | ALM §7–§9 | T2.10b | ALM-I-001…ALM-I-005, ALM-I-007…ALM-I-010 | [#46](https://github.com/Moshizza/Watchpoint/issues/46) | claude-ezza2/T2.10c-alarm-integration-tests | done |
| T2.10e | (fix) Priority: the alarm list fails with 500 while alarms are being raised | ALM §7–§8 | T2.10c | ALM-U-139…ALM-U-142 | [#356](https://github.com/Moshizza/Watchpoint/issues/356) | claude-phecda/T2.10e-alarm-readers-snapshot | done |
| T2.10d | (fix) Priority: alarm occurrences are counted twice after a hard kill: the recovery replays the partitions from the last checkpoint and the replayed raise requests are applied again on the alarms restored from the log (count 1→2, extra `alarm.occurred` in the timeline; found with E-015, T2.16) | ALM §5, §9–§10, PIP §7.4 | T2.10c, T2.10e | ALM-U-143…ALM-U-148, ALM-I-003 (count and timeline unchanged after a kill) | [#280](https://github.com/Moshizza/Watchpoint/issues/280) | claude-ezza2/T2.10d-replayed-occurrences | done |
| T2.10f | (fix) Alarms after a crash: the shelving end and the procedure of an alarm are not restored from the log (a shelved alarm may never come back), system alarms are lost or counted twice, a new rule raises for events older than it (split from T2.10d) | ALM §5, §9, §12, PIP §7.4 | T2.10d | ALM-U-149…ALM-U-155, ALM-I-021, ALM-I-022 | [#395](https://github.com/Moshizza/Watchpoint/issues/395) | claude-ezza2/T2.10f-alarm-crash-state | done |
| T2.11 | Alarms: start/end delays, composite rules, escalation, procedures, audience | ALM §10–§13 | T2.10b, T2.08 | ALM-U-071…ALM-U-110 | [#47](https://github.com/Moshizza/Watchpoint/issues/47) | claude-ezza4/T2.11-alarm-delays-escalation-procedures | done |
| T2.12 | Alarms: default rules from device types, alarm actions (commands, pop-ups; notification hook) | ALM §14–§15 | T2.11, T2.03 | ALM-U-111…ALM-U-125, ALM-I-011…ALM-I-014 | [#48](https://github.com/Moshizza/Watchpoint/issues/48) | claude-ezza4/T2.12-alarm-default-rules-actions | done |
| T2.13 | History part 1: writer (events, alarms, commands, property changes, audit placeholder), basic queries | HIS §4–§7 | T1.10 | HIS-U-001…HIS-U-020, HIS-I-001…HIS-I-010 | [#49](https://github.com/Moshizza/Watchpoint/issues/49) | claude-orion/T2.13-history-writer-queries | done |
| T2.14 | UI operation: alarm console, alarm details, procedures runner, sounds, pop-up rules | UIO §7–§9 | T2.10, T2.10b, T1.23 | UIO-U-031…UIO-U-070 | [#50](https://github.com/Moshizza/Watchpoint/issues/50) | claude-ezza3/T2.14-ui-alarm-console | done |
| T2.15 | UI operation: event journal, command buttons with inline status, command journal | UIO §10–§11 | T2.04, T2.05, T1.23 | UIO-U-071…UIO-U-095 | [#51](https://github.com/Moshizza/Watchpoint/issues/51) | claude-ezza3/T2.15-ui-event-command-journals | done |
| T2.16 | E2E scenarios E-010…E-016 | tests/e2e-scenarios | T2.14, T2.15, T2.12, T2.17 | E-010…E-016 | [#52](https://github.com/Moshizza/Watchpoint/issues/52) | claude-moshi1/T2.16-e2e-scenarios-e010-e016 | done |
| T2.16b | M2 contract tests: `X-*-C-*` rows of the integration matrix (split from #52, architect 2026-12-11 — `Watchpoint.ContractTests`/`tests/ui/contract` don't exist until T1.25b lands) | tests/integration-matrix §3 | T1.25b | X-*-C-* rows of §3 | [#270](https://github.com/Moshizza/Watchpoint/issues/270) | claude-ezza5/T2.16b-m2-contract-tests | done |
| T2.17 | Desktop shell part 2: multiple windows and monitors, undocked panels, bring to front, OS notifications, sound leadership, mDNS site discovery | DSK §9–§10 | T1.24, T2.14 | DSK-U-021…DSK-U-029 | [#53](https://github.com/Moshizza/Watchpoint/issues/53) | claude-ezza3/T2.17-desktop-windows-notifications | done |

### M3 — Configure safely, many users

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T3.01 | Configuration: drafts, change sets, validation framework (plain-language problems) | CFG §4–§6 | T1.07 | CFG-U-001…CFG-U-030 | [#54](https://github.com/Moshizza/Watchpoint/issues/54) | claude-orion/T3.01-configuration-drafts-validation | done |
| T3.02 | Configuration: publish, versions, rollback, propagation through the log | CFG §7–§8 | T3.01, T1.09 | CFG-U-031…CFG-U-050, CFG-I-001 (REG), CFG-I-002…CFG-I-006, CFG-I-008 (CFG-I-007 in T3.02b) | [#55](https://github.com/Moshizza/Watchpoint/issues/55) | claude-maia/T3.02-configuration-publish | done |
| T3.02b | Configuration: live documents and `IConfigApplier` of IRT (its write path into the publish transaction); quick edit through `PATCH /devices/{id}` → `IQuickEdit` | CFG §4, §6.4, §7.1 | T3.02, T1.19 | CFG-I-007, CFG-I-001 (IRT part) | — | claude-ezza2/T3.02b-live-documents | done |
| T3.02b2 | Configuration: live documents and `IConfigApplier` of SCH, HIS and RGT user groups (their write paths into the publish transaction); IDN (`identity.user`, `identity.provider`) is T3.02e | CFG §4 | T3.02b | CFG-U-080…CFG-U-091, CFG-I-010…CFG-I-013 | — | claude-ezza4/T3.02b2-sch-idn-his-appliers | done |
| T3.02e | Configuration: live documents and `IConfigApplier` of IDN (`identity.user`, `identity.provider`), with the rules U1–U9 checked for the publisher on the state after the whole change set | CFG §4, §8, IDN §4.1, RGT §8.1 | T3.02b2, T3.14 | CFG-U-092…CFG-U-098, CFG-I-014, CFG-I-015, IDN-U-149…IDN-U-154, RGT-I-009 | — | claude-ezza4/T3.02e-idn-config-documents | done |
| T3.02f | (fix) Deleting a used calendar silently switches off alarm rules and grants: every module that stores a calendar id reports its references, deleting a used calendar is refused with the list of what uses it, and rules and grants whose calendar is already missing are shown as faulty | SCH §7.1, §8; CFG §5, §7.1; ALM §4.2; RGT §5; NOT §4.2; HLT §5; TST §6 | T3.02b2 | SCH-U-032…SCH-U-034, CFG-U-100, CFG-U-101, CFG-I-016, ALM-U-160…ALM-U-162, RGT-U-094, RGT-U-095, NOT-U-071, HLT-U-045, UIF-U-122, ARCH-13 | [#362](https://github.com/Moshizza/Watchpoint/issues/362) | claude-ezza1/T3.02f-calendar-in-use | done |
| T3.02h | (fix) A calendar could be deleted while a rule starts to use it: overlapping deletions opened the guard too early, and unserialised writers could leave half a calendar | SCH §7.1 | T3.02f | SCH-U-032, SCH-U-035 | [#435](https://github.com/Moshizza/Watchpoint/issues/435) | claude-ezza1/T3.02h-calendar-guard-race | done |
| T3.02c | Configuration: ALM object types (`alarms.rule`, `override`, `procedure`, `settings`): live documents and applier | CFG §4, ALM §14 | T3.02, T2.11 | CFG-I-001 (ALM part), CFG-I-005 (rule part) | — | claude-ezza4/T3.02c-alm-config-object-types | done |
| T3.02d | Configuration: REST API over the existing draft/publish/version/lock/import-export services (T3.01–T3.03 delivered the services, never the endpoints — found by claude-ezza4 while blocked on T3.10): drafts list/create/get, `PUT`/`DELETE` entries, `objects/{type}/{id}`, diff, validate (CFG §6.1); publish/schedule/approve/reject (CFG §7); soft locks (CFG §9); import/export (CFG §10); the `drafts` live topic; `ConfigurationEndpoint()` desktop-only per API §5, permissions per object type, OpenAPI + regenerated client | CFG §6.1, §7, §9, §10; API §5 | T3.02, T3.02b, T3.02c, T3.03 | new CFG-I-* API tests (ids per spec as written) + OpenAPI conformance | — | claude-ezza4/T3.02d-configuration-rest-api | done |
| T3.03 | Configuration: import/export (JSON, CSV/XLSX), soft locks, optimistic merge | CFG §9–§10 | T3.02 | CFG-U-051…CFG-U-070 | [#56](https://github.com/Moshizza/Watchpoint/issues/56) | claude-ezza4/T3.03-configuration-import-export | done |
| T3.04 | Rights: permission catalogue, grants, scopes, schedules, constraints, evaluator, visible-set cache, API filtering | RGT §4–§7 | T1.18, T1.07, T2.08, T3.01 | RGT-U-001…RGT-U-050, RGT-I-001…RGT-I-004, RGT-I-008 | [#57](https://github.com/Moshizza/Watchpoint/issues/57) | claude-antares/T3.04-rights-catalogue-evaluator | done |
| T3.05 | Rights: user groups, template users, rights-copy (preview, apply, undo, re-apply), drift indicator, escalation protection | RGT §8–§10 | T3.04, T3.02 | RGT-U-051…RGT-U-090, RGT-I-005…RGT-I-007 | [#58](https://github.com/Moshizza/Watchpoint/issues/58) | claude-ezza5/T3.05-rights-groups-templates | done |
| T3.06 | Audit trail: writer, hash chain, verification, query API | AUD | T2.13 | AUD-U-001…AUD-U-020, AUD-I-001…AUD-I-005 | [#59](https://github.com/Moshizza/Watchpoint/issues/59) | claude-canopus/T3.06-audit-trail | done |
| T3.07 | Identity: LDAP/AD, OIDC sign-in, directory group → template mapping | IDN §8–§9 | T3.05 | IDN-U-031…IDN-U-050, IDN-I-007…IDN-I-012 | [#60](https://github.com/Moshizza/Watchpoint/issues/60) | claude-ezza3/T3.07-ldap-oidc-group-mapping | done |
| T3.08 | Identity: MFA (TOTP, WebAuthn), lockout, session management, break-glass, client kind binding | IDN §10–§12 | T1.18, T1.18s | IDN-U-051…IDN-U-080, IDN-U-130…IDN-U-134 | [#61](https://github.com/Moshizza/Watchpoint/issues/61) | claude-polaris/T3.08-identity-mfa-lockout | done |
| T3.09 | Maintenance mode (site and location scope, session gate, auto-end, notifications hook) | MNT | T3.08, T3.04 | MNT-U-001…MNT-U-020, MNT-I-001…MNT-I-004 | [#62](https://github.com/Moshizza/Watchpoint/issues/62) | claude-moshi1/T3.09-maintenance-mode | done |
| T3.10 | UI configuration: shell, side switch, draft bar, schema-generated forms, validation panel | UIF §4–§6 | T3.02, T3.02d, T1.23 | UIF-U-001…UIF-U-030 | [#63](https://github.com/Moshizza/Watchpoint/issues/63) | claude-ezza4/T3.10-ui-configuration-shell | done |
| T3.11 | UI configuration: integrations catalogue, connection wizard (test, discovery, import), connection details | UIF §7 | T3.10, T1.16 | UIF-U-031…UIF-U-050 | [#64](https://github.com/Moshizza/Watchpoint/issues/64) | claude-ezza3/T3.11-connection-wizard | done |
| T3.11b | (fix) UIF-U-041 fails on main (discovery review, set location): the data grid remounted every cell control when its columns were rebuilt, so a click was lost and keyboard focus dropped | UIF §7 | T3.11 | UIF-U-041 | [#371](https://github.com/Moshizza/Watchpoint/issues/371) | claude-tania/T3.11b-location-selection-lost | done |
| T3.12 | UI configuration: devices, locations, tags, links, bulk edit | UIF §8 | T3.10 | UIF-U-051…UIF-U-070 | [#65](https://github.com/Moshizza/Watchpoint/issues/65) | claude-ezza4/T3.12-ui-configuration-devices-tags | done |
| T3.12b | Device custom fields and geometry writable (follow-up to T3.12): REG custom-field definitions + values and geometry in `DevicePatch`; CFG `registry.device` document carries them; UI device editor inputs editable | REG §API, CFG §4, UIF §8 | T3.12 | UIF-U-054, UIF-U-055 extended to saving + new REG/CFG tests | [#321](https://github.com/Moshizza/Watchpoint/issues/321) | — | todo |
| T3.13 | UI configuration: alarm rules (with CEL editor), procedures editor | UIF §9 | T3.10, T2.11, T2.07 | UIF-U-071…UIF-U-090 | [#66](https://github.com/Moshizza/Watchpoint/issues/66) | claude-ezza4/T3.13-ui-alarm-rules-procedures | in review |
| T3.14 | UI configuration: users, groups, rights editor, rights-copy wizard, sessions, maintenance dialog | UIF §10–§11, IDN §3 U8–U9, §7.2 (server additions), RGT §8, §10 | T3.10, T3.05, T3.09, T3.06 | UIF-U-091…UIF-U-121, IDN-U-143…IDN-U-145, API-U-058…API-U-060, API-U-064, RGT-U-091…RGT-U-093 | [#67](https://github.com/Moshizza/Watchpoint/issues/67) | claude-ezza1/T3.14-ui-configuration-users-rights | done |
| T3.16 | Desktop shell part 3: workstation enrolment and certificate sign-in, kiosk mode | DSK §11–§12 | T2.17, T3.08 | DSK-U-030…DSK-U-034, DSK-U-035 (written, enabled by T9.03) | [#69](https://github.com/Moshizza/Watchpoint/issues/69) | claude-ezza3/T3.16-workstation-enrolment-kiosk | done |
| T3.16b | Workstation enrolment & certificate sign-in — server/node pieces (enrol/sign-in/kiosk-exit-check endpoints, workstation store, CSR signing, admin API; the admin page is UIF-U-121 in T3.14) | DSK §11–§12 (contract from T3.16), API | T3.16, T3.08, T1.18s | IDN-U-137…IDN-U-142, IDN-I-014, API-U-056, API-U-057, API-I-026, HST-U-050 (E2E once the desktop side lands) | [#259](https://github.com/Moshizza/Watchpoint/issues/259) | claude-ezza1/T3.16b-workstation-enrolment-sign-in | done |
| T3.15 | E2E scenarios E-020…E-028 | tests/e2e-scenarios | T3.11…T3.14 | E-020…E-028 | [#68](https://github.com/Moshizza/Watchpoint/issues/68) | — | todo |

### M4 — Real protocols

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T4.01 | Isolated integration host process and gRPC protocol: package loading extracted from IRT, host program, HostLink, context bridges, node-side connector proxy, IRT host resolution (supervision and limits in T4.01b, registry and API in T4.01c) | IHO §4–§6.1 | T1.16, T0.11 | IHO-U-001…IHO-U-011, IHO-U-013, IHO-U-014, IHO-U-016, IHO-U-026, IHO-U-027, IHO-U-030, IHO-I-001 | [#70](https://github.com/Moshizza/Watchpoint/issues/70) | claude-ezza4/T4.01-isolated-integration-host | done |
| T4.01b | Isolated hosts: process supervisor (ready/liveness, restart delays, crash loop, stderr tail, shutdown), session resume, idle stop, resource limiters (Job Object, cgroup v2, managed heap limit fallback), x86 hosts | IHO §5.4, §6.2–§6.4 | T4.01 | IHO-U-015, IHO-U-017…IHO-U-025, IHO-I-002…IHO-I-004, IHO-I-008 | — | claude-ezza4/T4.01b-isolated-host-supervision | done |
| T4.01c | Host registry and API: `IHostRegistry`, `wp_integrations.hosts`/`host_events`, `/api/v1/hosts`, live topic, timeline, inbound HTTP forwarding; development-signed packages default to `Isolated` (IHO §4, moved from T4.01b) | IHO §5.3 (inbound HTTP), §7 | T4.01b | IHO-U-012, IHO-U-028, IHO-U-029, IHO-I-005…IHO-I-007 | [#242](https://github.com/Moshizza/Watchpoint/issues/242) | claude-ezza5/T4.01c-host-registry-api | done |
| T4.01d | (fix) A connection moves to its backup host only once its host has been unavailable for the failover delay, also when the node has not seen that host since it started | IHO §9 | T4.02 | IHO-U-039, IHO-I-013 | [#366](https://github.com/Moshizza/Watchpoint/issues/366) | claude-markab/T4.01d-backup-host-failover | done |
| T4.01e | (fix) Connections that failed because their remote host was away start when it is back, staggered, not at their next retry | IHO §9, IRT §7 | T4.01d | IHO-U-051, IHO-I-015 | [#387](https://github.com/Moshizza/Watchpoint/issues/387) | claude-albireo/T4.01e-start-when-host-returns | done |
| T4.02 | Remote integration host: pairing, mTLS, outbound connection, package push, buffering | IHO §8–§10 | T4.01c, T1.05 | IHO-U-031…IHO-U-050, IHO-I-009…IHO-I-014, ALM-U-126 | [#71](https://github.com/Moshizza/Watchpoint/issues/71) | claude-ezza5/T4.02-remote-integration-host | done |
| T4.03 | Connector conformance suite (`Watchpoint.Integration.Testing`) applied to C-SIM | INT §12 | T1.17 | INT-C-001…INT-C-040 | [#72](https://github.com/Moshizza/Watchpoint/issues/72) | jules-1/T4.03-connector-conformance-suite-4547813729490188497 | done |
| T4.04 | Ping / HTTP check connector | C-PING | T4.03 | PING-U-001…PING-U-020, PING-I-001…PING-I-004, conformance | [#73](https://github.com/Moshizza/Watchpoint/issues/73) | claude-ezza5/T4.04-ping-http-connector | done |
| T4.05 | Modbus TCP connector with mapping templates | C-MODBUS | T4.03 | MODB-U-001…MODB-U-030, MODB-I-004, MODB-I-005, conformance (MODB-I-001, -003, -006 redone in T4.05c; MODB-I-002 in T1.17b) | [#74](https://github.com/Moshizza/Watchpoint/issues/74) | jules-4/T4.05-modbus-tcp-connector-275718167346246961 | done |
| T4.05c | Modbus integration tests to spec: MODB-I-001 (3 units, 200 points, polling), MODB-I-003 (server restart/reset, qualities, recovery), MODB-I-006 (50 units × 100 registers load benchmark); the T4.05 versions test other things | C-MODBUS §tests | T4.05 | MODB-I-001, MODB-I-003, MODB-I-006 | — | claude-achernar/T4.05c-modbus-integration-tests | done |
| T4.05e | (fix) The SNMP connector tests can hang forever or fail now and then: SNMP-U-010, SNMP-U-018, INT-C-013, INT-C-016; same for MODB-I-003 | C-SNMP §6.2, C-MODBUS §tests, INT §6 | T4.05c, T4.07 | SNMP-U-010, SNMP-U-018, SNMP-U-023, SNMP-U-024, SNMP-C, MODB-I-003 | [#370](https://github.com/Moshizza/Watchpoint/issues/370) | claude-algol/T4.05e-snmp-tests-hang | done |
| T4.05f | (fix) Network input: the mDNS loop can end, the trap log can be flooded, a Modbus timeout on the test clock can wait for ever, lengths inside encrypted SNMPv3 | C-SNMP §6, C-MODBUS, HST | T4.05e | DSK-U-028, SNMP-U-014, MODB-U-032 | [#391](https://github.com/Moshizza/Watchpoint/issues/391) | claude-sabik/T4.05f-network-input | done |
| T4.05g | (fix) An older state read by a refresh can replace a newer one: the connectors (simulator, Modbus, SNMP, Ping) report what they read in the order it was read, with the rule in INT §6.1 and a conformance test | INT §6.1, §10, §12, C-SIM §7, C-MODBUS, C-SNMP, C-PING | T4.03 | (fix) CMD-I-005; INT-C-041, INT-U-045, SIM-I-009, SNMP-U-025 | [#413](https://github.com/Moshizza/Watchpoint/issues/413) | claude-ezza5/T4.05g-stale-refresh | in review |
| T4.05h | (fix) A command whose effect comes and goes before a slow system answers counts as not verified: watch from the dispatch (#413 part 3) | CMD §9 | T4.05g | CMD-U-067…CMD-U-070 | [#413](https://github.com/Moshizza/Watchpoint/issues/413) | claude-ezza5/T4.05h-verify-from-dispatch | in review |
| T4.05i | (fix) Connections that start at once can leave the node with an isolated host that refuses every session (`iho.session.refused`) until it restarts: a simulator connection never connects (X-ALM-CMD-C-001) | IHO §6.2 | T4.01b | IHO-U-059, IHO-U-060 | — | claude-schedar/T4.05i-simulator-connects | done |
| T4.06 | MQTT connector | C-MQTT | T4.03 | MQTT-U-001…MQTT-U-022, MQTT-I-001, MQTT-I-002, MQTT-I-003, MQTT-I-005, MQTT-I-006, conformance | [#75](https://github.com/Moshizza/Watchpoint/issues/75) | jules-4049734125398880372-2291d2a8 | done |
| T4.06b | (fix) MQTT connector lacks the diagnostics its spec and manifest promise | C-MQTT §8 | T1.16e | MQTT-U-020 | [#351](https://github.com/Moshizza/Watchpoint/issues/351) | claude-nashira/T4.06b-mqtt-diagnostics | done |
| T4.06c | (fix) MQTT: user name and TLS cannot be configured, and rate-limited events are lost | C-MQTT §4, §6.2 | T4.06b | MQTT-U-027…MQTT-U-031, MQTT-I-007…MQTT-I-009, INT-U-046 | [#423](https://github.com/Moshizza/Watchpoint/issues/423) | claude-mirach/T4.06c-mqtt-settings | done |
| T4.07 | SNMP connector (polling, traps, MIB import, inbound UDP contract) | C-SNMP | T4.03 | SNMP-U-001…SNMP-U-022, SNMP-I-001…SNMP-I-006, conformance | [#76](https://github.com/Moshizza/Watchpoint/issues/76) | claude-ezza5/T4.07-snmp-connector | done |
| T4.09 | Package upgrades per connection: settings migrations, canary, automatic rollback, bulk upgrade | IRT §11 | T4.01 | IRT-U-061…IRT-U-063 | [#78](https://github.com/Moshizza/Watchpoint/issues/78) | — | todo |
| T4.08 | E2E scenarios E-030…E-034 | tests/e2e-scenarios | T4.01…T4.07 | E-030…E-034 | [#77](https://github.com/Moshizza/Watchpoint/issues/77) | — | todo |

### M5 — History, reports, notifications

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T5.01 | History part 2: retention policies, compression, continuous aggregates / aggregation jobs | HIS §8–§10 | T2.13 | HIS-U-021…HIS-U-040, HIS-I-011…HIS-I-020 | [#79](https://github.com/Moshizza/Watchpoint/issues/79) | claude-procyon/T5.01-history-retention-aggregates | done |
| T5.01b | (fix) Priority: HIS_I_013/HIS_I_014 fail with 'columnstore policy failure' | HIS | T5.01 | HIS-I-013, HIS-I-014, HIS-I-021…HIS-I-024, HIS-U-056 | [#368](https://github.com/Moshizza/Watchpoint/issues/368) | claude-talitha/T5.01b-columnstore-policy-failure | done |
| T5.02 | History: archive export (Parquet), privacy purge and pseudonymisation | HIS §11–§12 | T5.01 | HIS-U-041…HIS-U-055 | [#80](https://github.com/Moshizza/Watchpoint/issues/80) | — | todo |
| T5.03 | File store (local + replication interface), file references, quotas | FIL | T1.04, T1.19 | FIL-U-001…FIL-U-020, FIL-I-001…FIL-I-005 | [#81](https://github.com/Moshizza/Watchpoint/issues/81) | — | todo |
| T5.04 | Notifications core: router, recipients, templates, delivery queue, e-mail and webhook channels | NOT §4–§8 | T2.12, T3.02, T3.04 | NOT-U-001…NOT-U-040, NOT-I-001…NOT-I-006 | [#82](https://github.com/Moshizza/Watchpoint/issues/82) | claude-arcturus/T5.04-notifications-core | done |
| T5.04b | (fix) `NOT_I_005`: 119 of 120 notifications arrive: find out whether one is lost, late or counted too early, and fix it | NOT §7 | T5.04 | NOT-U-072…NOT-U-074, NOT-I-005 | [#359](https://github.com/Moshizza/Watchpoint/issues/359) | claude-ezza2/T5.04b-missing-notification | done |
| T5.04c | (fix) A second system event of another item is not notified inside the deduplication window | NOT §4, EVT §6 | T5.04b | NOT-U-075, EVT-U-032 | [#412](https://github.com/Moshizza/Watchpoint/issues/412) | claude-ezza2/T5.04c-system-event-subject | done |
| T5.05 | Notifications: SMS providers, GSM modem, on-call rosters, flood summariser, quotas | NOT §9–§11 | T5.04, T2.08 | NOT-U-041…NOT-U-070 | [#83](https://github.com/Moshizza/Watchpoint/issues/83) | — | todo |
| T5.06 | Reports: template model, HTML rendering, PDF (headless Chromium), XLSX, CSV, standard templates | RPT §4–§7 | T5.01, T5.03, T3.02 | RPT-U-001…RPT-U-030, RPT-I-001…RPT-I-003 | [#84](https://github.com/Moshizza/Watchpoint/issues/84) | — | todo |
| T5.07 | Reports: scheduling and delivery; UI for reports | RPT §8 | T5.06, T5.04 | RPT-U-031…RPT-U-045, RPT-I-004, RPT-I-005 | [#85](https://github.com/Moshizza/Watchpoint/issues/85) | — | todo |
| T5.08 | E2E scenarios E-040…E-044 | tests/e2e-scenarios | T5.02…T5.07 | E-040…E-044 | [#86](https://github.com/Moshizza/Watchpoint/issues/86) | — | todo |

### M6 — Synoptics, video, web

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T6.01 | Synoptics service: document schema, storage, binding validation, migrations of documents | SYN §4–§6 | T3.02, T5.03 | SYN-U-001…SYN-U-025 | [#87](https://github.com/Moshizza/Watchpoint/issues/87) | — | todo |
| T6.02 | Synoptic viewer (Konva, viewport subscriptions, level of detail, alarm focus) | SYN §7–§8 | T6.01, T2.14 | SYN-U-026…SYN-U-055 | [#88](https://github.com/Moshizza/Watchpoint/issues/88) | — | todo |
| T6.03 | Synoptic editor (canvas, layers, import backgrounds, device drag-and-drop, smart symbols, validation, simulation mode) | SYN §9–§11 | T6.02, T3.10 | SYN-U-056…SYN-U-100 | [#89](https://github.com/Moshizza/Watchpoint/issues/89) | — | todo |
| T6.04 | Map synoptics (MapLibre, PMTiles served by the node) | SYN §12 | T6.02 | SYN-U-101…SYN-U-115 | [#90](https://github.com/Moshizza/Watchpoint/issues/90) | — | todo |
| T6.05 | Video module: go2rtc supervision, stream requests, tickets, rights, PTZ arbiter | VID §4–§7 | T0.10, T1.16, T4.01, T5.03 | VID-U-001…VID-U-035, VID-I-001…VID-I-006 | [#91](https://github.com/Moshizza/Watchpoint/issues/91) | — | todo |
| T6.06 | Video UI: tiles, layouts, playback timeline, PTZ controls, joystick | VID §8–§9 | T6.05, T2.14 | VID-U-036…VID-U-060 | [#92](https://github.com/Moshizza/Watchpoint/issues/92) | — | todo |
| T6.07 | Generic RTSP/ONVIF camera connector | C-RTSP | T4.03, T6.05 | RTSP-U-001…RTSP-U-020, RTSP-I-001…RTSP-I-006, conformance | [#93](https://github.com/Moshizza/Watchpoint/issues/93) | — | todo |
| T6.08 | Web client app (operation-only build, session kind, hosting by the node) | WEB | T2.15, T6.02, T6.06 | WEB-U-001…WEB-U-020 | [#94](https://github.com/Moshizza/Watchpoint/issues/94) | — | todo |
| T6.09 | E2E scenarios E-050…E-056 | tests/e2e-scenarios | T6.03, T6.04, T6.07, T6.08 | E-050…E-056 | [#95](https://github.com/Moshizza/Watchpoint/issues/95) | — | todo |

### M7 — Licensing

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T7.01 | Footprint collector (Windows, Linux, VM, container host-id), licence file verification, quotas | LIC §4–§7 | T1.07, T1.16, T1.18 | LIC-U-001…LIC-U-045 | [#96](https://github.com/Moshizza/Watchpoint/issues/96) | claude-mimosa/T7.01-footprint-collector-licence-verification | done |
| T7.02 | Activation requests (online, offline file), licence import, enforcement and restricted mode, UI panel | LIC §8–§12 | T7.01, T3.02, T3.10 | LIC-U-046…LIC-U-080, LIC-I-001…LIC-I-006 | [#97](https://github.com/Moshizza/Watchpoint/issues/97) | — | todo |
| T7.03 | Licensing portal backend: accounts, orders, requests, review queue, issuance with signing key, check-in API | LPT §4–§8 | T0.04 | LPT-U-001…LPT-U-050, LPT-I-001…LPT-I-010 | [#98](https://github.com/Moshizza/Watchpoint/issues/98) | — | todo |
| T7.04 | Licensing portal UI (customers, partners, licensing team) | LPT §9 | T7.03 | LPT-U-051…LPT-U-070 | [#99](https://github.com/Moshizza/Watchpoint/issues/99) | — | todo |
| T7.05 | E2E scenarios E-060…E-064 | tests/e2e-scenarios | T7.02, T7.04 | E-060…E-064 | [#100](https://github.com/Moshizza/Watchpoint/issues/100) | — | todo |

### M8 — Automate

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T8.01 | Automations engine: triggers, conditions, steps, persisted runs, concurrency policies, dry run | AUT §4–§8 | T2.12, T2.07, T3.02 | AUT-U-001…AUT-U-060, AUT-I-001…AUT-I-008 | [#101](https://github.com/Moshizza/Watchpoint/issues/101) | — | todo |
| T8.02 | Automations editor (React Flow) and runs panel | AUT §9–§10 | T8.01, T3.10 | AUT-U-061…AUT-U-085 | [#102](https://github.com/Moshizza/Watchpoint/issues/102) | — | todo |
| T8.03 | Script host process: V8 isolates (ClearScript), limits, gRPC protocol, restart | SCR §4–§6 | T4.01, T3.02 | SCR-U-001…SCR-U-030, SCR-I-001…SCR-I-006 | [#103](https://github.com/Moshizza/Watchpoint/issues/103) | claude-bellatrix/T8.03-script-host-process | done |
| T8.04 | Script API (service side gateway, triggers, devices, commands, alarms, virtual devices, storage, fetch allow-list) | SCR §7–§9 | T8.03, T8.01 | SCR-U-031…SCR-U-070 | [#104](https://github.com/Moshizza/Watchpoint/issues/104) | — | todo |
| T8.05 | Script IDE: Monaco, generated site typings, diagnostics, versions | SCR §10–§11 | T8.04, T3.10 | SCR-U-071…SCR-U-090 | [#105](https://github.com/Moshizza/Watchpoint/issues/105) | — | todo |
| T8.06 | Script test mode and debugging (simulated events, dry-run commands, inspector bridge) | SCR §12–§13 | T8.05 | SCR-U-091…SCR-U-105 | [#106](https://github.com/Moshizza/Watchpoint/issues/106) | — | todo |
| T8.07 | E2E scenarios E-070…E-075 | tests/e2e-scenarios | T8.02, T8.06 | E-070…E-075 | [#107](https://github.com/Moshizza/Watchpoint/issues/107) | — | todo |

### M9 — Cluster, health, federation

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T9.01 | Cluster membership, node roles, lease manager with fencing tokens, `ILeaseGate` implementation (D7), NATS cluster keys; measure R3 lane throughput (D8: below 2,000 records/s per partition, implement atomic batches per worker batch before T9.02) | CLU §4–§6; PIP §5.4 | T0.09, T1.09 | CLU-U-001…CLU-U-035 (028 deferred: CLU §3; 007 certificate part: T9.01b), CLU-U-081, CLU-U-082, CLU-I-001, 002, 004, 006 (003, 005: T9.01b) | [#108](https://github.com/Moshizza/Watchpoint/issues/108) | claude-ezza3/T9.01-cluster-lease-manager | done |
| T9.01b | Cluster join: `POST /api/v1/cluster/join-tokens`, `wpctl cluster join`, node certificate issuance and secrets bundle delivery, licence `Standby`, NATS route TLS and authorization (split from T9.01, architect 2026-12-05) | CLU §4, §12 | T9.01, T4.02, T9.05 | CLU-U-007 (certificate), CLU-I-003, CLU-I-005 | — | — | todo |
| T9.02 | Failover of connections, pipeline partitions, command queues, timers; client node list (`/cluster/nodes/public`, sign-in/refresh); resume-across-nodes safety via a feed epoch tag (foreign sequence forces snapshot, never silent miss) | CLU §7–§8; API §8.4 (feed epoch) | T9.01, T2.03 | CLU-U-036…CLU-U-060, CLU-I-008, CLU-I-009 | [#109](https://github.com/Moshizza/Watchpoint/issues/109) | claude-regulus/T9.02-failover-partitions-connections-queues | done |
| T9.02b | Cross-node forwarding: a connection's partitions can be owned by another node, so observations/commands must forward across nodes (NATS request/reply; the owner subscribes per held partition/connection; fenced) — without it a multi-node cluster silently loses events and duplicates/misses commands (found by claude-regulus while scoping T9.02) | CLU §7 | T9.02 | CLU-I-007, CLU-I-010, CLU-I-011, CLU-I-012, CLU-I-013, CLU-I-015 | — | — | todo |
| T9.02c | Quorum safety: a lease KV conflict (`KvConflictException`) counts as a successful write for quorum, but an isolated stream leader can answer it without a majority, so a cut-off node keeps "quorum" (CLU-I-008 failed on #309); and a renewal conflict can adopt an uncommitted renewal read from that leader, stretching the local deadline (found by claude-regulus after T9.02) | CLU §5, §8 | T9.02 | CLU-U-083, CLU-U-084, CLU-I-008 (repeat) | [#333](https://github.com/Moshizza/Watchpoint/issues/333) | claude-mizar/T9.02c-lease-quorum-safety | done |
| T9.02d | (fix) Node start-up fails when the NATS cluster is still forming: creating the R3 streams answers 10005 until the meta leader sees enough peers | PIP §5.1, CLU §5 | T9.02 | PIP-U-063…PIP-U-065, PIP-I-020, PIP-I-021, HST-U-051 | [#352](https://github.com/Moshizza/Watchpoint/issues/352) | `claude-megrez/T9.02d-cluster-forming-startup` | done |
| T9.02e | (fix) After a slow start one node takes every partition, and a quorum loss may be logged: the settle delay and the quorum timeout count from process start instead of from the join | CLU §4, §6, §8 | T9.02c, T9.02d | CLU-U-085…CLU-U-088, CLU-I-021 | [#358](https://github.com/Moshizza/Watchpoint/issues/358) | claude-ezza3/T9.02e-settle-and-quorum-start | done |
| T9.02h | (fix) After a failover, devices whose server's partition moved keep the old server availability in open views, summaries and counts; after a restart, devices of a lost server get a wrong overall state | STA §8.2 | T9.02, T1.25g | STA-U-063, STA-U-064 | [#450](https://github.com/Moshizza/Watchpoint/issues/450) (point 1) | claude-luna2/T9.02h-server-availability-after-failover | done |
| T9.02i | (fix) A partition gained between the recovery and the start of a node runs without a recovery: what the other node wrote is missing in state, alarms and commands | PIP §7.4 | T9.02, T1.25g | PIP-U-069, PIP-U-070 | [#450](https://github.com/Moshizza/Watchpoint/issues/450) (point 2) | claude-luna2/T9.02i-ownership-change-before-start | done |
| T9.03 | Placement engine, drain (incl. excluding draining nodes from the public node list, which T9.02 owns), rolling upgrade support; Object Store replicator (CLU-I-014 — a file written on one node readable on another) | CLU §9–§10 | T9.02 | CLU-U-061…CLU-U-080, CLU-I-014, DSK-U-035 (enable) | [#110](https://github.com/Moshizza/Watchpoint/issues/110) | — | todo |
| T9.04 | Spike + integration: PostgreSQL HA (Patroni vs pg_auto_failover), witness packaging | CLU §11 | T9.01 | Spike report, CLU-I-016…CLU-I-020 | [#111](https://github.com/Moshizza/Watchpoint/issues/111) | — | todo |
| T9.05 | System health dashboard: collectors, thresholds, capacity advisor, diagnostic bundle | HLT | T9.01 | HLT-U-001…HLT-U-031 | [#112](https://github.com/Moshizza/Watchpoint/issues/112) | claude-ezza5/T9.05-system-health-dashboard | done |
| T9.05b | (fix) Health loop fails at start-up: its system event kinds are not registered yet, and a failing sink loses the transition; contract test over the event kinds of every module | HLT §5, §10; EVT §6 | T9.05 | HLT-U-032…HLT-U-036, EVT-U-030, X-EVT-ALL-C-001, X-HLT-EVT-C-001 | [#364](https://github.com/Moshizza/Watchpoint/issues/364) | claude-ezza3/T9.05b-health-event-kinds | done |
| T9.05d | (fix) A history compression or retention job that keeps failing is not noticed: health items for the history jobs | HLT §5; HIS §8, §9 | T5.01b, T9.05 | HLT-U-042…HLT-U-044, HLT-U-046, HIS-U-057, HIS-I-025, HIS-I-026 | [#374](https://github.com/Moshizza/Watchpoint/issues/374) | claude-rasalas/T9.05d-history-job-health | done |
| T9.05e | (fix) Cluster: every node raises the same site-wide health event; one node reports the site-wide items, also across a failover (no event twice, none lost) | HLT §5, §6; CLU §6 | T9.05b, T9.02e | HLT-U-037…HLT-U-041, HLT-I-001, HLT-I-002, EVT-U-031 | [#396](https://github.com/Moshizza/Watchpoint/issues/396) | claude-ezza3/T9.05e-site-health-events-once | done |
| T9.05f | (fix) `HLT_I_001` fails now and then: a replay of the event log ends early, without an error, while a server of the cluster that came back is still catching up | PIP §5.4 | T9.05e | PIP-U-067, PIP-I-024 | [#419](https://github.com/Moshizza/Watchpoint/issues/419) | claude-ezza3/T9.05f-health-events-after-failover | done |
| T9.06 | Federation links: mTLS gRPC, filters, resume cursors, federation identity | FED §4–§7 | T9.02, T3.04 | FED-U-001…FED-U-040, FED-I-001…FED-I-004 | [#113](https://github.com/Moshizza/Watchpoint/issues/113) | — | todo |
| T9.07 | Federation: central console, remote commands, handover schedules, remote queries | FED §8–§10 | T9.06, T2.11 | FED-U-041…FED-U-070, FED-I-005…FED-I-008 | [#114](https://github.com/Moshizza/Watchpoint/issues/114) | — | todo |
| T9.08 | Load-test programme (k6 + device simulator), capacity sheet | tests/performance-tests | T9.03 | P-001…P-012 | [#115](https://github.com/Moshizza/Watchpoint/issues/115) | — | todo |
| T9.09 | E2E scenarios E-080…E-088 | tests/e2e-scenarios | T9.04, T9.07 | E-080…E-088 | [#116](https://github.com/Moshizza/Watchpoint/issues/116) | — | todo |

### M10 — Mobile

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T10.01 | Mobile app (sign-in, alarms, details, events, notifications settings, profile) | MOB | T2.14, T3.08, T5.04 | MOB-U-001…MOB-U-050 | [#117](https://github.com/Moshizza/Watchpoint/issues/117) | — | todo |
| T10.02 | Push relay service + node push channel | PSH | T5.04 | PSH-U-001…PSH-U-025, PSH-I-001…PSH-I-004 | [#118](https://github.com/Moshizza/Watchpoint/issues/118) | — | todo |
| T10.03 | E2E scenarios E-090…E-093 | tests/e2e-scenarios | T10.01, T10.02 | E-090…E-093 | [#119](https://github.com/Moshizza/Watchpoint/issues/119) | — | todo |

### M11 — Fit any IT, ship it

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T11.01 | SQL Server provider (all four stores), certification suite on SQL Server | STO-MS §4–§8 | T5.02 | STO-MS-I-001…STO-MS-I-030 | [#120](https://github.com/Moshizza/Watchpoint/issues/120) | — | todo |
| T11.02 | Store mapping and `wpctl storage migrate` | STO-MS §9–§10 | T11.01 | STO-MS-U-001…STO-MS-U-020, STO-MS-I-031…STO-MS-I-040 | [#121](https://github.com/Moshizza/Watchpoint/issues/121) | — | todo |
| T11.03 | Installers: Inno Setup (Windows), .deb/.rpm (nfpm), OCI images, Helm chart, client installers | DEP §3–§6 | T9.03 | DEP-I-001…DEP-I-015 | [#122](https://github.com/Moshizza/Watchpoint/issues/122) | — | todo |
| T11.04 | Setup wizard (first run) | DEP §7 | T11.03, T7.02 | DEP-U-001…DEP-U-020 | [#123](https://github.com/Moshizza/Watchpoint/issues/123) | — | todo |
| T11.05 | Signed updates (node, clients, packages), backups and restore, `wpctl` commands | DEP §8–§10 | T11.03 | DEP-U-021…DEP-U-050, DEP-I-016…DEP-I-025 | [#124](https://github.com/Moshizza/Watchpoint/issues/124) | — | todo |
| T11.06 | Security hardening checklist, SBOM and third-party notices generation, penetration test preparation | tests/security-tests | T11.05 | S-001…S-031 | [#125](https://github.com/Moshizza/Watchpoint/issues/125) | — | todo |
| T11.07 | E2E scenarios E-100…E-105 | tests/e2e-scenarios | T11.02, T11.05 | E-100…E-105 | [#126](https://github.com/Moshizza/Watchpoint/issues/126) | — | todo |

### M12 — Vendor integrations (specs completed when vendor documentation is available)

| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |
|---|---|---|---|---|---|---|---|
| T12.01 | Salto Space connector | C-SALTO | T4.03 | SALTO-*, conformance | — | — | blocked (vendor docs) |
| T12.02 | Milestone XProtect connector | C-MILE | T4.03, T6.05, T4.01 | MILE-*, conformance | — | — | blocked (vendor docs) |
| T12.03 | Vanderbilt SPC connector | C-SPC | T4.03 | SPC-*, conformance | — | — | blocked (vendor docs) |

## 3. Documentation tasks (done by the documentation author)

| ID | Task | Status |
|---|---|---|
| D.01 | Architecture README, build order, task sheet | done |
| D.02 | M0 specs (K, TST, SCM) | done |
| D.03 | M1 specs | done |
| D.04 | Cross-module tests (integration matrix, e2e scenarios, performance, security) | done for M1–M11 (M12 with vendor specs) |
| D.05 | M2–M11 specs | done |
| D.06 | M12 specs | blocked (vendor docs) |
