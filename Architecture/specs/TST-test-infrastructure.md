# TST — Shared Test Infrastructure

| | |
|---|---|
| Spec id | TST |
| Projects | `tests/service/Watchpoint.Testing`, `tests/service/Watchpoint.Testing.Containers`, `tests/service/Watchpoint.ArchitectureTests`, `src/service/Watchpoint.Analyzers`, `src/service/Watchpoint.Analyzers.CodeFixes` |
| Milestone | M0 |
| Tasks | T0.05 |
| Design docs | [Architecture README §9](../README.md#9-testing-conventions) |

## 1. Purpose and scope

Give every .NET test project the same tools so tests are fast, deterministic and consistent:

- common helpers (time, ids, logs, async waiting without sleeps);
- real infrastructure in containers (PostgreSQL + TimescaleDB, NATS JetStream), isolated per
  test class;
- architecture tests enforcing project dependency rules;
- Roslyn analyzers enforcing coding rules that tests and reviews otherwise miss.

UI test infrastructure (Vitest, Testing Library, MSW mocks) is specified in
[UIC §10](UIC-ui-core.md); end-to-end infrastructure in
[tests/e2e-scenarios.md](../tests/e2e-scenarios.md).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K (Kernel), xUnit v3, Shouldly, NSubstitute (added by the first task that needs it), Testcontainers for .NET, Npgsql, NATS.Net, NetArchTest.Rules, Microsoft.Extensions.TimeProvider.Testing, Microsoft.Extensions.Logging, Microsoft.CodeAnalysis (analyzers) | All test projects; analyzers by all service and connector projects |

All are free and allow closed-source use (MIT, BSD-3, Apache-2).

## 3. Project layout

```
tests/service/
├── Watchpoint.Testing/
│   ├── Time/TestClock.cs                 FakeTimeProvider wrapper with helpers
│   ├── Time/PassingTime.cs               lets the time of a fake clock pass until something is so
│   ├── Ids/TestIds.cs                    deterministic ids
│   ├── Logging/LogCollector.cs           ILoggerProvider capturing structured logs
│   ├── Logging/SecretLeakDetector.cs
│   ├── Async/Eventually.cs               condition polling driven by a signal or clock
│   ├── Async/TestTimeouts.cs
│   ├── Async/TimingLimits.cs             strict vs shared-CI limits for wall-clock tests
│   ├── Net/TestPorts.cs                  free ports for servers that need one beforehand
│   ├── Json/JsonAssert.cs                semantic JSON comparison
│   └── Json/JsonShape.cs                 a JSON text against the type that is said to describe it
├── Watchpoint.Testing.Api/               the answers of the endpoints against the types they name (API §5.7)
├── Watchpoint.Testing.Containers/
│   ├── PostgresContainerFixture.cs
│   ├── PostgresDatabase.cs               per-test-class database
│   ├── NatsContainerFixture.cs
│   ├── NatsScope.cs                      per-test-class stream/subject prefix
│   ├── ContainerFixtureOptions.cs        Docker probe / require override (TST-I-007)
│   ├── DockerAvailability.cs             skip-or-fail rule (§5.4)
│   └── ContainerImages.cs                pinned image references
├── Watchpoint.ArchitectureTests/
│   ├── ArchitectureRules.cs              ARCH-1…ARCH-8, each returns its violations
│   └── DependencyRulesTests.cs
├── Watchpoint.Testing.Tests/             TST-U-001…TST-U-008
├── Watchpoint.Analyzers.Tests/           TST-U-009…TST-U-013 (in-repo analyzer harness)
└── Watchpoint.IntegrationTests/Testing/  TST-I-001…TST-I-007, TST-I-010
src/service/
├── Watchpoint.Analyzers/                 Roslyn analyzers (netstandard2.0, Roslyn 4.14 so every supported compiler loads them)
│   ├── DefaultResultAnalyzer.cs          WP0001
│   ├── TestNamingAnalyzer.cs             WP0002
│   ├── WallClockAnalyzer.cs              WP0003
│   ├── BlockingWaitAnalyzer.cs           WP0004
│   ├── SleepInTestsAnalyzer.cs           WP0005
│   ├── SyncDatabaseAccessAnalyzer.cs     WP0006
│   └── TimeAsTextAnalyzer.cs             WP0007
└── Watchpoint.Analyzers.CodeFixes/       code fixes (separate assembly: they need Workspaces, which the command-line compiler does not load — RS1038)
    └── WallClockCodeFixProvider.cs       WP0003 fix
```

`Directory.Build.props` adds `Watchpoint.Analyzers` and `Watchpoint.Analyzers.CodeFixes` as analyzer
references to every project under `src/` and `tests/` (except the analyzer projects and their tests),
and sets the compiler-visible property `WatchpointTestCode=true` for projects under `tests/`
(the "Applies to" column of §7 is decided by this property). A project may opt out with
`<WatchpointUseAnalyzers>false</WatchpointUseAnalyzers>`.

## 4. Helpers (`Watchpoint.Testing`)

### 4.1 `TestClock`

```csharp
public sealed class TestClock : FakeTimeProvider
{
    public static readonly DateTimeOffset DefaultStart = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);
    public TestClock(DateTimeOffset? start = null);         // auto-advance disabled, local time zone UTC
    // Advance(TimeSpan by) is inherited from FakeTimeProvider and fires due timers in order
    public void AdvanceTo(DateTimeOffset utc);              // forward only
    public DateTimeOffset? NextTimer { get; }               // null while the code under test waits for no timer
    public void AdvanceToNextTimer();                       // nothing when there is none
}

public static class PassingTime                             // lets the time of a fake clock pass until something is so
{
    public static Task StepUntilAsync(FakeTimeProvider clock, TimeSpan step, Func<bool> condition, string? because = null, CancellationToken ct = default);
    public static Task ToEachTimerUntilAsync(TestClock clock, Func<bool> condition, string? because = null, CancellationToken ct = default);
}
```

Move the clock only when the code under test has done everything it can do without it. A call bounded by a timeout on
this clock may not have had its turn yet on a busy machine; the timeout then ends it, and the test sees another result.
A harness for code with background work offers that wait once, for all its tests (`ConnectionHarness.AdvanceAsync` and
`AdvanceUntilAsync` in `Watchpoint.Integrations.Tests`: no mailbox item, start, stop or inventory under way, and every
upgrade has judged the newest state).

Never move a fake clock in a loop that only counts or yields: the loop is hours ahead before the other thread has had its
turn, and is red on a busy machine only. `PassingTime` moves the clock only when the condition has not come by itself within
5 ms of real time. `ToEachTimerUntilAsync` goes from one timer to the next and stands still while the code waits for none: for
code that does one thing after the other, where what happens is done at exactly the time it was asked for. `StepUntilAsync` goes in
steps: for code that works at several things at once. Both end a test that cannot end after 30 s of real time; no test waits for that.
"It has begun to wait" is `NextTimer is not null`, not a pause.

### 4.2 `TestIds`

`TestIds.Device(1)` → `DeviceId` with value `00000000-0000-7000-8000-000000000001`; one
method per UUID id type (`TestIds.Server(n)`, `TestIds.User(n)`…) plus `TestIds.Uuid(n)`; the sequence
number is written in decimal digits (`Device(42)` → `…-000000000042`) so test failures are readable.

### 4.3 `LogCollector`

```csharp
public sealed class LogCollector : ILoggerProvider, INodeLog
{
    public static event Action<INodeLog>? Created;               // for §5.5
    public IReadOnlyList<string> LastLines(int count);           // Information and above
    public IReadOnlyList<CapturedLog> Entries { get; }
    public IEnumerable<CapturedLog> WithEventId(int id);
    public void Clear();
}
public sealed record CapturedLog(string Category, LogLevel Level, int EventId,
    string MessageTemplate, IReadOnlyDictionary<string, object?> Properties,
    string RenderedMessage, Exception? Exception);
```

### 4.4 `SecretLeakDetector`

```csharp
public sealed class SecretLeakDetector
{
    public void Register(string secretValue);   // e.g. a password used in the test
    public void AssertNoLeak(LogCollector logs); // fails if any rendered message, property or exception text contains a registered value (case-insensitive, also base64 and URL-encoded forms)
}
```

Helper assertions throw `Watchpoint.Testing.TestAssertionException`, so `Watchpoint.Testing` does not
depend on a test framework. The failure message names the entry and field, never the secret.

Every module that handles secrets uses it in at least one test (security layer `S`).

### 4.5 `Eventually`

```csharp
public static class Eventually
{
    // Polls condition every `pollInterval` (real time, default TestTimeouts.PollInterval = 20 ms),
    // until true or `timeout` (default TestTimeouts.Default = 5 s; TestTimeouts.Container = 30 s in CI).
    public static Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null,
                                  string? because = null, TimeSpan? pollInterval = null,
                                  CancellationToken ct = default);
    public static Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null, ...);   // awaits the condition
    public static Task<T> UntilAsync<T>(Func<T?> probe, TimeSpan? timeout = null, ...) where T : class;
}
```

Used only for real asynchronous infrastructure (containers, background services). Unit
tests use `TestClock` and direct calls instead, and `PassingTime` (§4.1) where time must pass meanwhile.

### 4.6 `JsonAssert`

`JsonAssert.Equivalent(expectedJson, actualJson, options)` — compares parsed JSON
(ignores property order and whitespace, numbers by value; `JsonAssertOptions.Ignoring("/traceId")`
ignores JSON pointers). The failure message gives the pointer of the first difference.

### 4.7 `TimingLimits` (wall-clock limits)

A test that asserts real elapsed time against a limit (a performance row of a spec, e.g. TST-I-003,
STO-I-011, REG-I-009) takes its limit from `TimingLimits.For(strict, sharedCiCeiling)`:

| Environment | Limit |
|---|---|
| Developer machine (no `CI`) | `strict`: the spec's number |
| Benchmark run: `WATCHPOINT_STRICT_TIMING=1` (any `CI` value) | `strict` |
| Shared CI runner: `CI=true` (set by GitHub Actions) | `sharedCiCeiling` |

Rules: the ceiling is wide enough for shared-runner CPU and disk I/O noise (about 4× the strict
limit) and narrow enough to catch a broken implementation (an order of magnitude slower). The test
writes the measured value and the limit applied to the test output, so CI runs still record the
numbers. Only the timing limit changes: correctness assertions are identical in every environment.
Unit tests never measure wall-clock time: they use `TestClock`. A performance row of layer U checks a count that is
the same on every machine (bytes allocated, calls) and its time only with `WATCHPOINT_STRICT_TIMING=1` (STA-U-031). No
workflow sets that variable: the strict limits are checked by whoever runs a benchmark by hand. Timeouts that only bound a wait
(`Eventually`, polling deadlines followed by a correctness assertion) are not timing limits.

### 4.8 `TestPorts`

A test server binds **port 0** and tells its port afterwards. When the port must be known before the start (a node's
configuration, a server that comes back on the same port, a port nobody listens on), it comes from `TestPorts.Free()`: free for TCP
and UDP, handed out once per process, from 20000 to 32767. A port looked up with "bind 0, read, release" is in
the range of outgoing connections (Linux: from 32768 up), so any connection can take it before the server binds it.

### 4.9 `MachineWatch`

What a red timing test needs to tell a slow product from a machine that had no time for it. It watches while the time is measured, on a thread of its own, and
`Describe()` gives one line for the output of the test: how long work waited at most for the thread pool, how late a sleeping thread woke, how long garbage
collection stopped the process, the processor time used and the load of the machine. REG-I-009 and API-I-013 write it, with the parts of their time
(queries, rows, snapshot; answer began, answer read). It changes no limit.

## 5. Containers (`Watchpoint.Testing.Containers`)

### 5.1 Images (pinned)

| Purpose | Image | Notes |
|---|---|---|
| PostgreSQL + TimescaleDB | `timescale/timescaledb:<version>-pg17` pinned by digest in `ContainerImages.cs` | Same version as bundled |
| NATS | `nats:<2.x>` pinned by digest, started with `-js` | JetStream enabled, memory storage for speed |
| MediaMTX | `bluenviron/mediamtx:<1.x>` pinned by digest (MIT) | The RTSP server of a camera, with digest sign-in (RTSP-I-001) |

Digests are updated by the dependency-upgrade task, never ad hoc.

The supported PostgreSQL majors 16 and 18 are pinned the same way (`TimescaleDbPg16`,
`TimescaleDbPg18`). `WATCHPOINT_TEST_POSTGRES_MAJOR=16|17|18` makes the fixture use that major
(default 17); the nightly `storage-matrix` workflow runs the storage contract tests
(X-ALL-STO-C-001…) on each.

### 5.2 PostgreSQL fixture

```csharp
public sealed class PostgresContainerFixture : IAsyncLifetime   // xUnit assembly fixture
{
    public static PostgresContainerFixture WithOptions(ContainerFixtureOptions options);
    public string AdminConnectionString { get; }  // after StartAsync
    public Task StartAsync(CancellationToken ct);  // idempotent; applies §5.4
    public Task<PostgresDatabase> CreateDatabaseAsync(string testClassName, CancellationToken ct);
}
public sealed class PostgresDatabase : IAsyncDisposable
{
    public string Name { get; }               // "t_<hash of class name>_<random>"
    public string ConnectionString { get; }   // dedicated database
    // DisposeAsync drops the database (WITH (FORCE))
}
```

- One container per test assembly run (assembly fixture), started lazily by `StartAsync` (called by
  `CreateDatabaseAsync`).
- One **database per test class**, created from a template database that has the
  extensions (`timescaledb`, `pgcrypto`) already installed, so creation takes < 200 ms.
- Migrations are applied by the module's own test setup (so migrations are tested too).
- Container settings for speed: `fsync=off`, `synchronous_commit=off`,
  `full_page_writes=off` (tests only).

### 5.3 NATS fixture

```csharp
public sealed class NatsContainerFixture : IAsyncLifetime
{
    public static NatsContainerFixture WithOptions(ContainerFixtureOptions options);
    public string Url { get; }                     // after StartAsync
    public Task StartAsync(CancellationToken ct);  // idempotent, lazy; applies §5.4
    public NatsScope CreateScope(string testClassName);
}
public sealed record NatsScope(string SubjectPrefix, string StreamPrefix);
// e.g. SubjectPrefix "t1a2b3c4d.wp", StreamPrefix "T1A2B3C4D_" — modules accept prefixes via options
```

Modules using NATS must accept a subject/stream prefix in their options (see PIP §8), so tests
run in parallel on one server.

The store of the shared server is **in memory** (a `tmpfs` of the container, like `fsync=off` of the PostgreSQL fixture). JetStream makes and
deletes streams one after the other: with 60 disk writes a second and 12 tests making streams, a test that uses only a stream in memory waited
13 s for its answer, and a client gives up after 5 s; with the store in memory it waited 0.01 s (#938). What a slow or full disk does is
tested on servers of their own (PIP-I-038, HST-I-014 to HST-I-016).

### 5.4 Docker availability

If Docker is not available locally, container tests are **skipped with an explicit reason**
(`Assert.Skip("Docker not available")`) locally, but CI sets
`WATCHPOINT_REQUIRE_CONTAINERS=1`, which turns the skip into a failure. Tests simulate both cases with
`ContainerFixtureOptions { DockerProbe, RequireContainers }` (TST-I-007).

### 5.5 Logs of the nodes of a failed test

A test of `Watchpoint.IntegrationTests` or `Watchpoint.ContractTests` that fails shows the last 150 lines of each of its nodes in its
output, which the runner prints in the log of the job: nobody has to download a report. `NodeLogs` (`Watchpoint.Testing.Containers`) knows
them: every `LogCollector`, `HostProcess` and `RemoteHostProcess` that the test or a fixture of its class made. Another kind of node
implements `INodeLog` and calls `NodeLogs.Add`. A test that must say why the shared NATS server was not
there calls `NatsContainerFixture.ShowServer()`: its log without the line for every message, and whether its port answered when the test ended (PIP-I-028). Not shown: a node of a fixture that fails itself, and a failure while the test class is
disposed. Everybody can read the log of a job: passwords, tokens, private keys and connection strings are masked first, by the rules of the
diagnostic bundle (HLT §8). For the scenarios `tests/e2e/harness/failure-reporter.ts` does the same, and says which step of the harness
took how long and what every open page showed, as text. What is typed into a field of a page is masked there, whatever the field is called:
the text has a password as it was typed.

## 6. Architecture tests (`Watchpoint.ArchitectureTests`)

Rules, each a test. Type rules (ARCH-4, ARCH-8) use NetArchTest; reference rules read assembly metadata
(`System.Reflection.Metadata`) so that type and assembly matches are exact. The test project references
every `src/service/Watchpoint.*` and `src/integrations/Watchpoint.*` project by pattern.

| Rule | Description |
|---|---|
| ARCH-1 | `Watchpoint.Kernel` depends on no other `Watchpoint.*` assembly |
| ARCH-2 | No assembly depends on `Watchpoint.Host` |
| ARCH-3 | A module assembly may depend on another module only through types in namespaces ending with `.Contracts` or assemblies ending with `.Abstractions`; shared libraries that are not modules (`Watchpoint.Kernel*`, `Watchpoint.Model.Documents`, `Watchpoint.Integrations.Loading`) are exempt |
| ARCH-4 | Types in `*.Internal` namespaces are not public |
| ARCH-5 | Only `Watchpoint.Storage*` assemblies (and the design-time tool `tools/Watchpoint.MigrationsDesign`) reference EF Core **provider** packages (`Npgsql.EntityFrameworkCore.*`, `Microsoft.EntityFrameworkCore.SqlServer`…); modules may reference `Microsoft.EntityFrameworkCore.Relational` (see STO §3) |
| ARCH-6 | `Watchpoint.Integration.Abstractions` depends only on `Watchpoint.Kernel`, `Microsoft.Extensions.Logging.Abstractions` (INT §2) and BCL |
| ARCH-7 | Connector assemblies (`Watchpoint.Integration.<Name>`) do not reference `Watchpoint.*` service modules (only Abstractions, Sdk, Kernel) |
| ARCH-8 | No type named `*Controller` (minimal APIs only) |
| ARCH-9 | Every error code literal passed to `Error.*`/`Errors.*` in a module appears in that module spec's errors section (`Architecture/specs/<ID>-*.md`, codes in backticks; slash forms `a.b.c` / `d` expanded) (T0.17) |
| ARCH-10 | Every `LoggerMessage` event id of a module lies in its README §8 range and appears in its spec's observability table (T0.17) |
| ARCH-11 | Every `Permission("…")` literal is a code of RGT §4.1 or registered by its module (RGT §4) (T0.17); every arm of a `switch` or `?:` counts, and the permissions of an object type (`PermissionFor`) must be written out (T3.02g) |
| ARCH-12 | Every statement under `src/` or `tests/` that calls `UseSqlite(…)` also sets `UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)`, as production contexts do (STO §5): a test harness that tracks hides edit-in-place saves that write nothing on PostgreSQL (T0.21) |
| ARCH-13 | A module other than SCH with a property or positional record parameter `…Calendar`, `…CalendarKey` or `…CalendarId` of type `string` or `CalendarId` has a class that implements `ICalendarReferenceProvider` (SCH §7.1): otherwise the calendar can be deleted while it is used (T3.02f) |
| ARCH-14 | A subscription of a live topic derives from `LiveSubscription<T>` (API §8.4) instead of implementing `ILiveSubscription`; exceptions, listed in the rule with their reason: `devices`, `aggregates`, `events` (T1.25e) |
| ARCH-15 | A migration only adds (STO §6.3): its `Up` removes, renames or alters no table or column, by name or in SQL, and adds no required column without a default. Migrations that may are listed in the rule with their reason (T9.03) |
| ARCH-16 | Every class outside the state store and the pipeline that uses `IStateReader`, `IPartitionStates`, `IStateChangeFeed` or `PropertyRecordBody` is listed in the rule with what it does about personal data (MOD §4.6); an entry that reads nothing any more fails too (#983) |

The module list is discovered by assembly name pattern so new modules are covered
automatically.

## 7. Analyzers (`Watchpoint.Analyzers`)

| Id | Severity | Rule | Applies to |
|---|---|---|---|
| WP0001 | Error | `default(Result)` / `default(Result<T>)` / `new Result<T>()` is not allowed | All |
| WP0002 | Error | A test method (`[Fact]`/`[Theory]` or derived) name must start with a test id: `^[A-Z][A-Z0-9]*(?:_[A-Z][A-Z0-9]*)*_[UICEPS]_\d{3}_` (e.g. `REG_U_012_…`, `X_API_REG_C_001_…`) | Test projects |
| WP0003 | Error | `DateTime.Now`, `DateTime.UtcNow`, `DateTimeOffset.Now/UtcNow`, `Stopwatch.StartNew` outside `TimeProvider` usage are forbidden | `src/` (not tests' infrastructure) |
| WP0004 | Error | `.Result`, `.Wait()`, `.GetAwaiter().GetResult()` on tasks are forbidden | All except `Main` methods |
| WP0005 | Error | `Thread.Sleep` and `Task.Delay` without a `TimeProvider` argument are forbidden in tests | Test projects |
| WP0006 | Error | Synchronous database access: EF Core, ADO.NET and Npgsql methods that have an `…Async` counterpart, and queries (`IQueryable`) run by a LINQ operator or a `foreach`. SQLite files are exempt; an exception needs `#pragma warning disable WP0006` with its reason (T1.10c) | `src/` |
| WP0007 | Error | A time made into text among the arguments of an error or a message (`ToString`, an interpolation, `UtcDateTimeOffsetConverter.Format`): the argument is the `DateTimeOffset` (K §5.4). A text made in a variable first, or passed through a method that takes a text, is not seen | Product projects |

Each analyzer ships with a code-fix where obvious: WP0003 → use the `TimeProvider` in scope (field,
property, parameter or local), else `TimeProvider.System`. A test that checks `default(Result)` on
purpose suppresses WP0001 with `#pragma warning disable WP0001` and a reason (K-U-018).

## 8. Test project conventions

- One test project per module: `tests/service/Watchpoint.<Module>.Tests` (unit).
- Integration tests: `tests/service/Watchpoint.IntegrationTests` with one folder per module;
  contract tests: `tests/service/Watchpoint.ContractTests`.
- Test runner: **Microsoft.Testing.Platform** (opted in via `global.json` `test.runner`; the .NET 10
  SDK no longer runs VSTest through `dotnet test`). Test projects are executables
  (`<OutputType>Exe</OutputType>`) referencing only `xunit.v3` (no `Microsoft.NET.Test.Sdk` or
  `xunit.runner.visualstudio`); run with `dotnet test --solution src/service/Watchpoint.slnx`.
- xUnit v3 with `[assembly: Xunit.v3.Parallelization(MaxThreads = -1)]` (replaces the obsolete
  `CollectionBehavior(MaxParallelThreads)`); tests must be
  safe in parallel (no shared static state, separate databases/prefixes).
  Exception: `Watchpoint.ContractTests` uses `MaxThreads = 4`: each of its tests runs a whole
  node (all modules, its own NATS container), and unbounded it starves the other suites that CI
  runs at the same time.
- A loop in a test that goes on without a pause until something else is done gets a thread of its own (`TaskCreationOptions.LongRunning`).
  On threads of the pool, as many loops as the machine has processors keep everybody waiting, also the work that would end them.
- A class that measures throughput or latency runs alone, in a collection with `DisableParallelization` (`SerialTiming`,
  `SerialLoad`).
- The "Normal" activity of the simulator (C-SIM) is ten times higher from 8 to 18 on weekdays in Europe/Paris: a test that is red only by
  day, or only at night, may depend on it. A latency is taken when the message arrives, from changes that begin after everything is set up (API-I-020).
- Traits: `[Trait("layer", "U|I|C|E|P|S")]`, `[Trait("spec", "REG")]` — CI filters by layer.
- Builders for a module's types live in that module's test project (`Builders/`); builders
  used across modules live in `Watchpoint.IntegrationTests/Builders`.

### 8.1 Test shards in CI

CI runs `Watchpoint.IntegrationTests` and `Watchpoint.ContractTests` (together) and the E2E scenarios in several jobs, each on its own runner
([README §10.1](../README.md#101-how-ciyml-is-split)). `tools/ci/shards.py` plans them:

- The unit of a shard is a **test class** (E2E: a scenario file; the UI contract tests count as one file). Classes go, longest first, to the shard with
  the least measured time. A shard may hold classes of both .NET assemblies; the second one costs it the start of its containers.
  Every shard computes the same plan from the list of tests and the times that the build job wrote.
- **The times keep themselves up to date** (T0.36). Every full run of `main`, at the latest the nightly one, blends its times half
  and half into those before and keeps them in the Actions cache (`test-timings-*`); the build job of each run takes the newest. A red run
  does it too, but a class with a failed or missing test keeps its time. So a new class or one that got slower changes the plan the next day, without a pull request. `tools/ci/test-timings.json` is used when that cache is
  missing or cannot be read, and for a class that `main` has not measured yet (a pull request that adds a long class writes its time there).
- Classes that only prove something when they run **at the same time** (`TOGETHER` in `shards.py`: the eight of TST-I-010) stay in one shard.
- A **new or renamed class** needs no change: without a measured time it is planned with the average, and it always lands in a shard.
- `ci-ok` compares the reports with the list of all tests of all test assemblies: a test that ran in no job or in two jobs, or a
  theory with missing cases, fails CI.
- The step "Measured times" of `ci-ok` prints the times of each run. To renew the committed file from the artifacts `reports-*` and
  `e2e-results-*` of a green run: `python3 tools/ci/shards.py timings --reports <folder> --write`.
- One class cannot be split, so keep a class well under the length of a shard (about 3 minutes); split a longer one by topic, into
  few parts: the classes of a shard all start at once, each with its nodes. Seventeen more of them at once kept password hashes waiting for
  more than their 5 s, and accounts could not be made (`common.rate_limited`).
- A **single test** too long for that is explicit (`[Fact(Explicit = true)]`): no pull request runs it, and `ci-ok` does not expect it. The workflow
  `cluster-nightly` runs every explicit test of `Watchpoint.ContractTests` on `main` each night; today that is CLU-I-015. It fails like any
  scheduled workflow, and also when it finds no test.

## 9. Observability, security

Not applicable (test-only), except `SecretLeakDetector` (§4.4).

## 10. Tests of the test infrastructure

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| TST-U-001 | U | `TestClock.Advance` fires timers in order | Timers at +1 s and +2 s; advance 3 s → callbacks fired in order, each once |
| TST-U-002 | U | `TestIds` are deterministic and version-7 shaped | `TestIds.Device(1)` twice → equal; `Value.Version == 7` |
| TST-U-003 | U | `LogCollector` captures structured properties | Log `"Opened {DeviceId}"` → entry with property `DeviceId` and EventId |
| TST-U-004 | U | `SecretLeakDetector` finds plain, base64 and URL-encoded leaks | Register "p@ss"; log each form → `AssertNoLeak` fails with the location |
| TST-U-005 | U | `SecretLeakDetector` passes when absent | No leak → passes |
| TST-U-006 | U | `Eventually` returns when condition becomes true | Condition true after 3 polls → completes |
| TST-U-007 | U | `Eventually` fails with message | Never true, timeout 100 ms → exception containing `because` text |
| TST-U-008 | U | `JsonAssert` ignores order and listed paths | Same objects different order, differing `/traceId` ignored → equal |
| TST-U-009 | U | WP0001 reports `default(Result<int>)` | Analyzer test (in-repo harness: Roslyn compilation against the runtime's assemblies, offline; Microsoft.CodeAnalysis.Testing's verifiers target xUnit v2 and download reference packages) → diagnostic at location |
| TST-U-010 | U | WP0002 reports a badly named test | `[Fact] void Works()` → diagnostic; `REG_U_001_Works` → none |
| TST-U-011 | U | WP0003 reports `DateTime.UtcNow` | diagnostic + code fix test |
| TST-U-012 | U | WP0004 reports `.Result` | diagnostic |
| TST-U-013 | U | WP0005 reports `Thread.Sleep` in a test project | diagnostic |
| TST-U-014 | U | `TimingLimits` picks the strict limit except on shared CI | `CI` unset/`false` → strict; `CI=true` → ceiling; `CI=true` + `WATCHPOINT_STRICT_TIMING=1` → strict; ceiling below strict → `ArgumentOutOfRangeException` |
| TST-U-015 | U | WP0006 reports synchronous database access | `SaveChanges`, `Find`, `Migrate`, `ToList`/`FirstOrDefault`/`foreach` on a query, `Open`, `ExecuteReader` → diagnostic; async calls, expression trees, in-memory LINQ, SQLite and test projects → none |
| TST-U-016 | U | `Eventually` awaits an asynchronous condition | `async () => …` true after 3 polls → completes then, not at once; a probe returning a plain task → `ArgumentException` |
| TST-U-017 | U | `TestPorts` hands out free ports, each once, below those of outgoing connections | 200 calls in parallel → all different, 20000–32767, can be bound |
| TST-U-018 | U | `TestPorts` passes over a port in use | The next two are taken, one for TCP and one for UDP → neither is returned |
| TST-I-001 | I | PostgreSQL container starts with TimescaleDB | `SELECT extname FROM pg_extension` contains `timescaledb` |
| TST-I-002 | I | Per-class databases are isolated | Two databases; table created in one not visible in the other |
| TST-I-003 | I | Database creation from template under 500 ms | One warm-up creation, then measure 20 creations → p95 < 500 ms on a developer machine or with `WATCHPOINT_STRICT_TIMING=1` (benchmark run); on shared CI runners (`CI=true`) p95 < 2 s (§4.7), and the measured p95 is written to the test output. Shared-runner disk I/O noise alone exceeds 500 ms (seen 557 ms); 2 s still catches a broken template copy |
| TST-I-004 | I | Database dropped on dispose | After dispose, `pg_database` has no row |
| TST-I-005 | I | NATS container has JetStream | Create stream with scope prefix → succeeds |
| TST-I-006 | I | NATS scopes isolate subjects | Publish on scope A not received by consumer of scope B |
| TST-I-007 | I | Missing Docker locally → skip; with `WATCHPOINT_REQUIRE_CONTAINERS=1` → fail | Simulated by fixture option |
| TST-I-008 | I | ARCH-1…ARCH-8 pass on the solution (ARCH-9…ARCH-11 from T0.17, ARCH-12 from T0.21, ARCH-13 from T3.02f, ARCH-14 from T1.25e, ARCH-15 from T9.03, ARCH-16 from #983) | Architecture tests green |
| TST-I-009 | I | ARCH-3 detects a violation | A test-only fixture assembly referencing another module's `Internal` type → rule fails |
| TST-I-010 | I | Parallel test classes do not interfere | 8 classes in parallel each create/drop DB and NATS scope → all pass |
| TST-I-011 | I | The output of a test host keeps its first and last lines | 262 lines → the first 60, "2 lines left out", the last 200 (a slow start shows when it began, not only how it ended) |

## 11. Tasks

| Task | Sections | Tests |
|---|---|---|
| T0.05 | §3–§8 | TST-U-001…TST-U-013, TST-I-001…TST-I-010 |
| T0.13 | §4.7 | TST-U-014 |
| T0.17 | §6 (ARCH-9, ARCH-10, ARCH-11) | ARCH-9…ARCH-11 |
| T0.23 | §8.1 | `tools/ci/test_ci.py` |
| T0.21 | §6 (ARCH-12) | ARCH-12 (TST-I-008, and its violation test with TST-I-009) |
| T3.02f | §6 (ARCH-13) | ARCH-13 (TST-I-008, and its violation test with TST-I-009) |
| T1.10c | §7 (WP0006) | TST-U-015 |
| T0.20f | §4.5 (asynchronous conditions), §4.8 (ports) | TST-U-016…TST-U-018, TST-I-011 |
