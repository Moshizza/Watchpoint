# Watchpoint — Implementation Architecture

This folder contains the **implementation specifications** of Watchpoint: what to build,
in which order, with which interfaces, data structures, behaviour and tests. It is written
so that a developer or an AI coding agent can implement a task **without guessing**.

The **why** (product design, choices, trade-offs) lives in [`docs/`](../docs/README.md).
Specs link to it instead of repeating it. When a spec and `docs/` disagree, the spec wins
for implementation, and the discrepancy must be reported (issue labelled `docs-mismatch`).

## 1. Contents

| Document | Purpose |
|---|---|
| [README.md](README.md) (this file) | Conventions: repository layout, versions, coding rules, errors, logging, testing, CI, Git workflow, definition of done |
| [build-order.md](build-order.md) | Milestones in build order; each ends with something runnable |
| [tasks.md](tasks.md) | Task sheet: one file per planned task in `tasks/` (dependencies, specs, tests, owner, status), one per agent in `agents/` |
| [specs/](specs/) | One specification per module or connector |
| [tests/](tests/) | Cross-module test specifications: [integration matrix](tests/integration-matrix.md), [end-to-end scenarios](tests/e2e-scenarios.md), [performance tests](tests/performance-tests.md), [security tests](tests/security-tests.md), [what only a real machine can show](tests/real-machines.md) |

## 2. How to read a spec

Every spec follows the same template:

| Section | Content |
|---|---|
| 0. Header | Module id, project names, milestone, owner tasks, design document links |
| 1. Purpose and scope | What the module does and explicitly does **not** do |
| 2. Dependencies | Modules it uses; modules that use it |
| 3. Project layout | Projects, folders, main files |
| 4. Public contract | Interfaces and types other modules use (C# or TypeScript sketches, no bodies) |
| 5. Internal design | Main internal classes, state machines, algorithms |
| 6. Data | Tables (columns, types, keys, indexes), JSON schemas, log messages |
| 7. API | REST endpoints and live-stream messages owned by the module |
| 8. Configuration | Settings with types, defaults and validation |
| 9. Errors | Error codes the module returns |
| 10. Observability | Logs (event ids), metrics, health checks |
| 11. Security | Permissions checked, data protection, threats handled |
| 12. Tests | Test cases with ids, layer, setup, steps, expected result |
| 13. Tasks | Task ids from [tasks.md](tasks.md) that implement the spec |

The tables of sections 12 and 13 are **frozen**: edit a row there, never add one. A new row goes in
`Architecture/specs/tests/<spec file name>/<task-id>.md` (for example `specs/tests/HLT-health/T1.02.md`), under
`## Tests` or `## Tasks`, in a table with the columns of the spec's table. `tools/spec_tests.py table HLT` shows
old and new rows together; `next HLT-U` and `next-event HLT` name a free test id and log event id, also
counting what is pushed on other branches. A branch that added rows to a frozen table runs
`tools/spec_tests.py move`, commits, then merges `main`. A new spec writes its own two tables.

An id of a task with the status `done` must stand in a test, in its name or in a comment where it is proven. Where it does not,
its row says why, and `tools/spec_tests.py check` is red until it does: the id of the test that proves it (`tested as API-I-014`),
the task that it comes with (`with T6.04`: red again when that one is done), `real-machines.md`, or the word `withdrawn`, `free`
or `not built`. A row of several ids says it for the number it means: `033: comes with T6.04`, `027…030 are free`.

Code blocks in specs are **sketches**: they fix names, signatures, fields and semantics.
Implementers may add private members, overloads and helper classes, but must not change
public names or semantics without updating the spec in the same pull request.

Words used with precise meaning: **must** (mandatory), **should** (expected unless there is
a documented reason), **may** (optional).

## 3. Repository layout

```
/                                   repository root
├── Architecture/                   implementation specs (this folder)
├── docs/                           product and design documentation
├── global.json, Directory.Build.props, Directory.Packages.props   .NET SDK pin, shared build settings, central package versions (root, so tests/ and tools/ inherit them)
├── package.json, pnpm-workspace.yaml, .npmrc, .nvmrc            pnpm workspace root, Node pin
├── .editorconfig, .gitattributes, .gitignore, CLAUDE.md, AGENTS.md  style, line endings, ignores, rules for AI agents
├── src/
│   ├── service/                    the node (.NET)
│   │   ├── Watchpoint.slnx         solution (XML solution format)
│   │   ├── Watchpoint.Kernel/      shared primitives (ids, results, errors, clock, paging); Kernel.Protobuf, Kernel.Testing (test helpers)
│   │   ├── Watchpoint.<Module>/    one project per module (e.g. Watchpoint.Registry); its public contract is the folder Contracts/
│   │   ├── Watchpoint.<Module>.<Part>/  a part with other dependencies (Audit.Contracts, Licensing.Format, Integrations.Loading, …)
│   │   ├── Watchpoint.Model.Documents/  type, capability and manifest documents and their reader (MOD, wptypes)
│   │   ├── Watchpoint.Storage.Postgres/ PostgreSQL storage provider
│   │   ├── Watchpoint.Hosting/     host infrastructure (module contract, start-up/shutdown tasks, node settings, process supervision)
│   │   ├── Watchpoint.Host/        the service executable (module catalogue)
│   │   ├── Watchpoint.Analyzers/, Watchpoint.Analyzers.CodeFixes/  Roslyn analyzers WP0001… (TST §7)
│   │   ├── Watchpoint.IntegrationHost/  isolated integration host executable
│   │   ├── Watchpoint.ScriptHost/  script sandbox executable
│   │   └── Watchpoint.Ctl/         wpctl command-line tool
│   ├── integrations/
│   │   ├── Watchpoint.Integration.Abstractions/  connector contract (published)
│   │   ├── Watchpoint.Integration.Sdk/           helpers for connectors
│   │   ├── Watchpoint.Integration.Testing/       conformance suite and simulator base
│   │   ├── Watchpoint.Integration.Simulator.Engine/  simulation engine shared by the simulator connector and wpsim
│   │   └── Watchpoint.Integration.<Name>/        one project per integration package
│   ├── ui/                         TypeScript
│   │   ├── packages/<name>/        @watchpoint/<name> libraries (operation and configuration hold the pages)
│   │   └── apps/
│   │       ├── desktop/            Electron shell
│   │       ├── desktop-ui/         the UI the node serves to the shell (operation and configuration)
│   │       └── web/                web client (operation only)
│   ├── portal/                     licensing portal of the company (LPT): a product of its own with its own solution `Portal.slnx`, never shipped to a site
│   ├── pushrelay/                  push relay of the company (PSH): a product of its own with its own solution `PushRelay.slnx`, never shipped to a site
│   └── mobile/                     React Native + Expo app (planned, M10)
├── schemas/                        JSON Schemas (device types, capabilities, manifest, synoptic…), gRPC definitions in proto/
├── types/                          standard library: capabilities, device types, default alarm rules, symbols, texts (JSON documents)
├── tests/
│   ├── service/                    Watchpoint.<Module>.Tests (unit), Watchpoint.IntegrationTests, Watchpoint.ContractTests, Watchpoint.ArchitectureTests,
│   │                               helpers Watchpoint.Testing, Watchpoint.Testing.Api, Watchpoint.Testing.Containers, Watchpoint.Integrations.Testing,
│   │                               Watchpoint.Storage.Certification (provider certification suite)
│   ├── integrations/               connector tests
│   ├── portal/                     tests of the licensing portal
│   ├── pushrelay/                  tests of the push relay
│   ├── tools/                      tests of tools/
│   ├── e2e/                        end-to-end scenarios: scenarios/, harness/, bench/ (measurements of the plan screen), stage/ (signs the simulator package)
│   ├── ui/contract/                TypeScript contract tests against a harness node (integration matrix §2.12)
│   └── expressions/, vectors/      test vectors read by both the C# and the TypeScript tests
├── tools/                          wptypes (type validator), wpsim (simulator CLI), wphostid, export-openapi, answer-types, script-api-schemas, task sheet scripts, ci/, semgrep rules, spikes
├── deploy/                         development stack (dev/) and pinned versions (versions.env); installers and charts later (M11)
└── .github/                        workflows, issue and pull-request templates
```

Rules:

- A module project may reference `Watchpoint.Kernel`, other modules' **public contract**
  (a `Contracts` folder/namespace, or a `.Contracts` or `.Abstractions` project), never their
  internals. This is enforced by an architecture test (see §9.4).
- `Watchpoint.Host` composes all modules; it is the only project that references them all.
- No project references `Watchpoint.Host`.

## 4. Versions and tools

| Tool | Version policy |
|---|---|
| .NET SDK | **.NET 10 (LTS)**, C# latest stable; `global.json` pins the SDK feature band |
| Node.js | **Node 24 LTS** (`.nvmrc`), **pnpm 10** (`packageManager` field) |
| TypeScript | 6.x, pinned; `strict: true` |
| React | 19.x |
| Electron | Latest stable at project start, pinned; upgraded each quarter |
| React Native / Expo | Latest Expo SDK at project start, pinned |
| PostgreSQL | **17** bundled; 16–18 supported |
| TimescaleDB | Latest 2.x compatible with the bundled PostgreSQL |
| NATS server | Latest 2.x (≥ 2.12, [ADR-001](decisions/ADR-001-nats-jetstream-event-log-and-leases.md)) |
| go2rtc, FFmpeg (LGPL build) | go2rtc latest 1.x, FFmpeg latest release series ([ADR-004](decisions/ADR-004-media-gateway-go2rtc.md)) |
| Docker / Podman | For tests (Testcontainers) and container images |

Exact versions are pinned in `global.json`, `Directory.Packages.props`, `package.json`,
`pnpm-lock.yaml` and `deploy/versions.env`. Upgrades are tasks of their own.

## 5. Coding conventions — .NET

### 5.1 Build settings (`Directory.Build.props`)

- `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`,
  `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<AnalysisLevel>latest-recommended</AnalysisLevel>`,
  `<InvariantGlobalization>false</InvariantGlobalization>` (ICU needed for localisation).
- `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>`; `.editorconfig` at the root.
- Deterministic builds, SourceLink, `<GenerateDocumentationFile>true</GenerateDocumentationFile>`
  for contract projects.

### 5.2 Naming and style

- Namespaces = project names: `Watchpoint.Registry`, `Watchpoint.Registry.Contracts`,
  `Watchpoint.Registry.Internal`.
- Interfaces `IThing`; async methods end with `Async` and take a `CancellationToken ct` as
  the last parameter (mandatory, no default value in contracts).
- Records for immutable data (`sealed record`), classes for services. File-scoped
  namespaces. One public type per file.
- No static mutable state. Services are registered in DI with explicit lifetimes.
- `internal` by default; `public` only for the contract.

### 5.3 Shared primitives (`Watchpoint.Kernel`, see [spec K](specs/K-kernel.md))

- **Identifiers**: strongly typed record structs wrapping a UUID v7
  (`DeviceId`, `ServerId`, `UserId`…), created with `Guid.CreateVersion7()`. Serialised as
  lowercase UUID strings.
- **Results**: operations that can fail for business reasons return `Result<T>` /
  `Result` carrying an `Error`. Exceptions are for programming errors and infrastructure
  failures only.
- **Errors**: `Error(string Code, string MessageKey, IReadOnlyDictionary<string, object?> Args, ErrorKind Kind)`.
  Codes are lowercase dotted: `<module>.<entity>.<problem>`, e.g. `registry.device.not_found`.
  The translation key is `errors.<code>`. `ErrorKind` maps to HTTP status (§6.2).
- **Time**: inject .NET `TimeProvider` (tests use `FakeTimeProvider`); always UTC
  `DateTimeOffset` with millisecond precision; NodaTime for time zones and calendars.
- **Paging**: `PageRequest(int Limit, string? Cursor)`, `Page<T>(IReadOnlyList<T> Items, string? NextCursor)`;
  default limit 100, maximum 1,000.

### 5.4 Asynchrony and concurrency

- All I/O is async. No `.Result`/`.Wait()`.
- Producer/consumer queues use `System.Threading.Channels` with **bounded** capacity and an
  explicit full mode.
- Background work runs in `BackgroundService` implementations registered by the module.
- Every loop that waits must be cancellable and must back off on errors.

### 5.5 Serialisation

- **System.Text.Json** with source generators for every serialised type; camelCase names;
  enums as camelCase strings; no polymorphic type names from input (no `TypeNameHandling`
  equivalents). Unknown properties: ignored on reading API inputs only where the spec says
  so; rejected for configuration documents.
- Event log records are JSON (UTF-8) with an envelope (see [spec PIP](specs/PIP-pipeline.md)).

### 5.6 Data access

- Only through `Watchpoint.Storage` store interfaces (see [spec STO](specs/STO-storage.md)).
- EF Core for configuration; provider-specific bulk paths for history.
- Migrations per provider, generated then reviewed; names `YYYYMMDDHHmm_<Description>`.

## 6. Conventions — API

### 6.1 REST

- Base path `/api/v1`. JSON bodies, camelCase. Plural resource names.
- `GET /things?limit=&cursor=&sort=&filter...` → `{ "items": [...], "nextCursor": "..." }`.
- `GET /things/{id}`, `POST /things` (201 + `Location`), `PATCH /things/{id}` (JSON Merge
  Patch, RFC 7396), `DELETE /things/{id}` (204).
- Concurrency: responses carry `ETag: "<version>"`; updates require `If-Match`; mismatch →
  412 with error `common.version.conflict`.
- Idempotency: `Idempotency-Key` header on non-idempotent POSTs; same key + same body
  within 24 h returns the original response.
- Every endpoint declares its permission(s) in its spec and in code via an endpoint filter.

### 6.2 Errors (RFC 9457 problem details)

```json
{
  "type": "https://watchpoint.dev/errors/registry.device.not_found",
  "title": "Device not found",
  "status": 404,
  "code": "registry.device.not_found",
  "messageKey": "errors.registry.device.not_found",
  "args": { "deviceId": "0192…" },
  "traceId": "00-…"
}
```

| ErrorKind | HTTP |
|---|---|
| `Validation` | 400 (with `errors` array of field problems) |
| `Unauthenticated` | 401 |
| `Forbidden` | 403 |
| `NotFound` | 404 |
| `Conflict` | 409 |
| `PreconditionFailed` | 412 |
| `Unprocessable` (business rule) | 422 |
| `TooManyRequests` | 429 |
| `Unavailable` (dependency down) | 503 |
| `Internal` | 500 (no details leaked) |

Validation errors: `"errors": [{ "path": "/settings/port", "code": "common.value.out_of_range", "args": { "min": 1, "max": 65535 } }]`.

### 6.3 Live stream

SignalR hub at `/hub/v1`, MessagePack protocol. Message envelope and subscription model in
[spec API](specs/API-api-and-live.md).

## 7. Conventions — TypeScript / UI

- pnpm workspace; packages `@watchpoint/<name>`; ESM only; `strict` TypeScript; ESLint
  (typescript-eslint), Prettier.
- React function components and hooks; state with Zustand for UI state, TanStack Query for
  server state; no business logic in components (put it in hooks/services).
- All user-visible strings through `@watchpoint/i18n` (no literals in JSX). CSS with
  Tailwind **logical** utilities only (`ms-`, `me-`, `ps-`, `pe-`, `start-`, `end-`), so RTL
  works.
- API types are **generated** from the OpenAPI document (`pnpm gen:api`), never hand-written.
- Tests: Vitest + Testing Library for units, Playwright for end-to-end.

## 8. Observability conventions

- **Logs**: Serilog, structured message templates, no string concatenation. Each module owns
  an EventId range (see table) so logs can be filtered by number.
- Never log secrets, tokens, passwords, personal data (cardholder names, plates) except
  through the redaction-aware helpers.
- **Metrics**: OpenTelemetry `Meter` named `Watchpoint.<Module>`; instrument names
  `watchpoint.<module>.<what>` with units (`{events}`, `ms`, `By`).
- **Traces**: `ActivitySource` named `Watchpoint.<Module>`; propagate trace context through
  API calls, the event log envelope and gRPC.
- **Health checks**: each module registers ASP.NET Core health checks tagged `live` and/or
  `ready`.

| Module | EventId range | Module | EventId range |
|---|---|---|---|
| Kernel | 1000–1099 | Commands | 2400–2499 |
| Host | 1100–1199 | Events / Alarms | 2500–2549 / 2550–2699 |
| Storage / SQL Server provider | 1200–1249 / 1250–1299 | Identity | 2700–2799 |
| Configuration | 1300–1399 | Rights / Audit | 2800–2849 / 2850–2899 |
| Model | 1400–1499 | Automations | 2900–2999 |
| Registry | 1500–1599 | Scripting | 3000–3099 |
| Pipeline | 1600–1699 | Notifications | 3100–3199 |
| State | 1700–1799 | History / Reports | 3200–3249 / 3250–3299 |
| Integrations runtime / Integration host | 1800–1949 / 1950–1999 | Video / Synoptics | 3300–3359 / 3360–3399 |
| API | 2000–2199 | Licensing | 3400–3499 |
| Secrets | 2200–2299 | Cluster / Federation | 3500–3599 / 3600–3699 |
| Files / Scheduling | 2300–2349 / 2350–2399 | Health / Maintenance | 3700–3749 / 3750–3799 |
| Connectors | 5000–5999 (100 per package, assigned in each connector spec) | Licensing portal / push relay (separate products) | 6000–6099 / 6100–6199 |

Each spec states its range in §3; a module never logs outside it.

## 9. Testing conventions

### 9.1 Test layers

| Layer | Code | What | Where | Runs |
|---|---|---|---|---|
| Unit | `U` | One class or function, no I/O (fakes for dependencies) | `tests/service/Watchpoint.<Module>.Tests`, `*.test.ts` | Every push |
| Integration | `I` | A module with its real infrastructure (PostgreSQL, NATS via Testcontainers) | `tests/service/Watchpoint.IntegrationTests/<Module>` | Every push |
| Contract | `C` | The agreement between two modules or processes (interface behaviour, API schema, gRPC messages), run against the real provider | `tests/service/Watchpoint.ContractTests`; TypeScript clients in `tests/ui/contract` | Every push |
| End-to-end | `E` | Full node + client scenarios | `tests/e2e` | Every push |
| Performance | `P` | Throughput, latency, capacity ([P-001…P-012](tests/performance-tests.md)) | `tests/perf` (planned, T9.08); the plan screen: `tests/e2e/bench` | Before releases on reference hardware; the plan screen nightly |
| Security | `S` | Hardening, authorisation, injection, secrets in logs ([S-001…S-030](tests/security-tests.md)) | In the test projects above; scanners in `ci.yml`; the whole list with T11.06 | Every push; the whole list before releases |

### 9.2 Test ids

`<SPEC>-<LAYER>-<NNN>`, e.g. `REG-U-012` (Registry unit test 12), `PIP-I-003`,
`X-API-REG-C-001` for cross-module contract tests (in [tests/](tests/)). Test method names
include the id: `REG_U_012_Rediscovery_matches_devices_by_native_id`. A test id is never
reused; deleted tests leave a gap.

### 9.3 Test case format in specs

```
REG-U-012 — Rediscovery matches devices by native id
Layer: Unit
Given: device D1 (nativeId "door-7", name "Lobby") registered on server S1
When:  connection reports inventory with nativeId "door-7", name "Main lobby"
Then:  no new device is created; D1.vendorName = "Main lobby"; D1.name unchanged if user-overridden
```

### 9.4 Rules

- Every public contract method has at least one unit test for success and one per error
  code it can return.
- Every module has integration tests against PostgreSQL (and NATS where used).
- Architecture tests (NetArchTest, MIT) enforce project dependency rules (§3).
- Tests are deterministic: time through `FakeTimeProvider`, randomness seeded, no sleeps
  (use clocks and signals).
- Test data builders in `Watchpoint.Testing` (shared test helpers project).
- Coverage target: 80 % lines for modules, 90 % for Kernel, Rights and Commands. Coverage is
  a signal, not a goal: the listed test cases are mandatory regardless of coverage.

## 10. Continuous integration (GitHub Actions)

Workflows in `.github/workflows/`:

| Workflow | Trigger | Jobs |
|---|---|---|
| `ci.yml` | Every pull request; pushes to `main`; nightly; by hand | See §10.1: one .NET build shared by unit, service (integration and contract tests, shards) and E2E (shards) jobs; UI lint, type-check, unit tests, build; Windows-only tests; secret scan; Semgrep; `ci-ok` |
| `web-nightly.yml` | Nightly, manual; a pull request that changes it | The scenarios of the web client in Firefox and WebKit (WEB-U-020); in Chrome they run with every pull request |
| `cluster-nightly.yml` | Nightly, manual | The contract tests too long for a pull request ([TST §8.1](specs/TST-test-infrastructure.md#81-test-shards-in-ci)): failovers of complete nodes back and forth |
| `storage-matrix.yml` | Nightly, manual | The storage contract tests on every supported PostgreSQL version |
| `ui-bench.yml` | Nightly, manual | Measurements of the plan screen ([SYN §14](specs/SYN-synoptics.md)) |

Workflows for load tests (T9.08) and releases (M11) come with their tasks.

The repository is public: standard GitHub-hosted runners are free.

### 10.1 How `ci.yml` is split

Target: the whole workflow in **8 minutes or less**, with every test running once.
Measured on 2026-12-31: **16.5 minutes**, with the integration tests in nine parts (the longest 11.3) and the scenarios in six (the longest
10.8) at the same time, after the build. The longest part decides. That is up to 19 jobs at once of the 20 that the account runs.

| Job | Runs | Notes |
|---|---|---|
| `changes` | Always | `tools/ci/changes.py` decides what the pull request needs; also runs the tests of the CI helpers and checks the task files (`tools/tasks.py check`), the test rows of the specs and dead links (`tools/ci/links.py`) |
| `build` | Code changes | Restore, build (warnings as errors), list of all tests; `bin/Release` of every project becomes the artifact `dotnet-output`, without the native libraries of other systems and processors |
| `unit` | Code changes | Every test assembly except the two below; type library validation |
| `service` | Code changes, not on a draft | `Watchpoint.IntegrationTests` and `Watchpoint.ContractTests` together in shards, one runner each ([TST §8.1](specs/TST-test-infrastructure.md#81-test-shards-in-ci)) |
| `e2e` | Changes to the product, the harness or the build, not on a draft | E2E scenarios and UI contract tests in shards, on the output of `build` |
| `specs` | Documentation-only changes under `Architecture/specs/` | The architecture tests that read the specs (ARCH-9 to ARCH-11) |
| `portal` | Changes to `src/portal`, `tests/portal`, `Watchpoint.Licensing.Format`, the kernel, the analyzers or the build | The licensing portal ([LPT §3](specs/LPT-licensing-portal.md)): own solution, own tests; a change of nothing else runs none of the product's jobs |
| `ui` | Code changes | Independent of `build`. The advisories (§10.2) come last and also after a failure, so that neither hides the other |
| `dotnet-windows` | Code changes, not on a draft | Independent of `build` |
| `secret-scan`, `semgrep` | Always | |
| `ci-ok` | Always | The one required check |

- **`ci-ok`** fails when a job failed or was cancelled, when a job was skipped although `changes` asked for it
  (`tools/ci/ci_ok.py`), or when the reports of the jobs together do not hold every test exactly once
  (`tools/ci/shards.py verify-dotnet` / `verify-e2e`). An E2E or UI contract file that is in no Playwright project is in no list
  either, so the planning step of `e2e` compares the list with the files on disk and fails for it.
- **Drafts** run the quick jobs only (about 9 of the 60 runner minutes of a full run). The unit job of a draft also checks the texts of the
  error codes (API-I-014). Marking the pull request ready for review starts the
  full run, and so does every push after that. When both come in the same second, the later run cancels the earlier one, whichever that is: so a
  run that was started as a draft asks whether the pull request still is one, and is a full run when it is not. `ci-ok` stays red on a draft with code changes and says why: a commit that had only the
  quick jobs is never green. For the full run on a draft, start the workflow by hand on its branch:
  `gh api -X POST repos/Moshizza/Watchpoint/actions/workflows/ci.yml/dispatches -f ref=<branch>`. It tests the branch as it is, not merged
  with `main`.
- **Documentation-only** means that every changed file is under `docs/`, a Markdown file under `Architecture/`, or a Markdown file at
  the root, in `.github/` or in `deploy/`. Markdown under `src/`, `tests/`, `tools/` or `types/` is code: connectors ship theirs.
- **Pushes to `main`** run everything, whatever changed, because a push can replace a queued run whose changes were never tested. The one
  exception: a green full run of **exactly the same content** (the same git tree) exists, which is so when `main` did not move between the
  last run of a pull request and its merge. Then only the scanners run. `ci-ok` of a full run leaves the artifact `tested-<tree>`;
  `tools/ci/proof.py` looks for it and asks whether that run ended green. A red, cancelled, unfinished or draft run, a run that left out
  a job, a run of a fork, or an error is no proof.
- **Every night** `main` runs in full, whatever was tested before.
- **Downloads** from GitHub releases are cached by version and checksum, and the checksum is verified on every use: nats-server
  (`tools/ci/fetch-nats-server.sh`, pins in `deploy/versions.env`) and Electron (its installer, checksums in its package). A download that
  stalls is given up and tried again, also that of `dotnet-output`; a test never is.
- Tests are never retried.

### 10.2 Packages with known security holes

The .NET build refuses a vulnerable package (`NuGetAudit`). For npm, the job `ui` runs `tools/ci/audit.py` (`pnpm audit`): every
advisory is listed; severity high or critical in a package that ships fails the job, everything else is a warning. In the nightly run
high and critical fail for tools too: nobody reads the warnings of a green job, and a pull request is not held up for them. The architect looks at every
nightly run that is red and makes an issue of it. A package ships when
it is a runtime dependency of a workspace package (the tool packages `testing` and `eslint-plugin-watchpoint` excepted) or Electron. A registry that cannot
be asked is a warning, never a failure.

To accept one advisory for a limited time, add `{"id": "GHSA-…", "reason": "why it cannot reach us", "until": "YYYY-MM-DD"}` to
`tools/ci/audit-exceptions.json` (90 days at most). After that date it counts again.

`pnpm audit` sees the packages of the lockfile, not copies that a package ships inside itself. Monaco ships DOMPurify this way:
`apps/desktop-ui/vite.config.ts` puts the npm package in its place and fails the build if the copy gets in.

## 11. Git workflow

- `main` is the reference branch; it must always build and pass `ci.yml`.
- Branch protection on `main` (the repository is public): the `ci-ok` check is required before merging
  and force pushes and branch deletion are blocked. Changes reach `main` only through pull requests.
- **How a change goes from the branch to the merge** is in [`CLAUDE.md`](../CLAUDE.md): one branch and one pull request
  per task, approval and green CI before the squash merge. People work the same way, with their GitHub username in
  the branch name.
- Commit messages: Conventional Commits (`feat(#941): …`, `fix(…)`, `test(…)`, `docs(…)`, `wip(…)` for unfinished
  steps); the body says why.
- Specs change in the same pull request as the code when behaviour changes.

## 12. Definition of done (every task)

1. Code implements the spec sections listed in the task.
2. All test cases the task names exist, pass, and carry their ids. A range of test ids (`REG-U-001…REG-U-030`)
   never crosses the kind letter (U, I, C, E): write one range per kind.
3. CI green; no new warnings; no `TODO` without an issue reference.
4. Public contract documented (XML docs / TSDoc).
5. Logs, metrics and health checks from the spec's observability section exist. Every error code and event id the code
   emits is listed in the spec (ARCH-9, ARCH-10 check it).
6. User-visible strings have translation keys in `en`, `fr`, `ar` (machine translation
   allowed for `fr`/`ar` until reviewed; marked `needs-review` in Weblate).
7. Spec updated if anything changed; status in the [task's file](tasks.md#1-a-task-file), if it has one, set to *done*.
8. Reviewed and approved by the architect.
