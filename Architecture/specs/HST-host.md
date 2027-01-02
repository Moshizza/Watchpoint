# HST — Host (Service Executable, Modules, Supervision)

| | |
|---|---|
| Spec id | HST |
| Projects | `src/service/Watchpoint.Host` (executable `watchpoint`), `src/service/Watchpoint.Hosting` (module abstractions, supervisor), `deploy/dev/` |
| Milestone | M1 |
| Tasks | T1.01 (§4–§6), T1.02 (§7–§9) |
| Design docs | [Core runtime §1](../../docs/modules/core-runtime.md#1-the-service), [Technology stack §4](../../docs/architecture/technology-stack.md#4-processes-on-a-node) |

## 1. Purpose and scope

The Host is the **one process the operating system starts**. It:

- reads node settings, configures logging, metrics and tracing;
- discovers and starts **modules** in a defined order, then exposes the HTTP endpoints;
- runs as a Windows service, a systemd service or a container process;
- **supervises helper processes** (NATS, later go2rtc, integration hosts, script host);
- loads a **development seed** in development mode.

Not in scope: business logic of modules; installers (DEP); cluster membership (CLU).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, ASP.NET Core, Microsoft.Extensions.Hosting.WindowsServices, Microsoft.Extensions.Hosting.Systemd, Serilog (+ sinks Console, File, Async), OpenTelemetry (+ Prometheus exporter, OTLP exporter) | Every module (implements `IWatchpointModule`); IRT, VID, SCR use the supervisor |

## 3. Project layout

```
Watchpoint.Hosting/                  (referenced by modules)
├── IWatchpointModule.cs
├── ModuleContext.cs
├── StartupPhase.cs, IStartupTask.cs, IShutdownTask.cs
├── NodeSettings.cs                  (bound options; validated)
├── NodePaths.cs                     data/log/package folders per OS
├── Supervision/
│   ├── ProcessSpec.cs
│   ├── ISupervisor.cs, Supervisor.cs
│   ├── SupervisedProcess.cs         state machine per child
│   ├── ReadinessProbes.cs
│   ├── ChildOutputPump.cs           bounded capture of stdout/stderr
│   ├── ChildProcessJanitor.cs       pid files, leftover cleanup, Windows Job Object
│   └── UnixChildProcess.cs, WindowsChildProcess.cs   platform launchers (§7.3)
└── HostingLog.cs                    event ids 1100–1199

Watchpoint.Host/
├── Program.cs
├── ModuleCatalog.cs                 static list of modules compiled into the product
├── StartupOrchestrator.cs
├── Nats/NatsProcessSpecFactory.cs   generates nats.conf and ProcessSpec; BundledNatsStartupTask, NatsClientCheck
├── Dev/DevSeedStartupTask.cs        DevSeedReader (schema + references), IDevSeedStep per section
└── appsettings.json, appsettings.Development.json

deploy/dev/
├── compose.yml                      PostgreSQL+TimescaleDB, NATS (JetStream) for developers
├── watchpoint.dev.json              node settings for local development
└── seed/sample-site.json            development seed (see §9)
```

## 4. Node settings

Sources, later overriding earlier: `appsettings.json` (shipped defaults) →
`<config folder>/watchpoint.json` (installation) → environment variables `WATCHPOINT__…`
(double underscore = section separator) → command line `--Section:Key=value`.

`watchpoint.json` is reloaded when it changes. It is watched by the node itself, on its own folder only: the framework's
`PhysicalFileProvider` watcher (10.0) can end the process on a rename anywhere below the folder (#405). For the same
reason the builder's `appsettings.json` sources are not reloaded.

A changed file that cannot be read (missing, empty, half written, not JSON) changes nothing: the last good settings stay, log
1106, and the next change is read again (T0.30, #452). At the start such a file ends the start. The node writes its generated
ids into a temporary file beside `watchpoint.json` and then replaces it in one step (access rights and links are kept, a new
file is readable by the account of the service only). Only a file that cannot be exchanged (mounted by itself, in a read-only
folder; Windows: open in another program) is written in place: the room is taken first, so a full disk is found before anything
is lost; only a power cut during that one write can leave a mixture. After any other failure, a full disk above all, the old
file is unchanged (#927).

**A node whose ids cannot be saved does not start** (#931): log 1105, exit 78, before anything else is made but the lock of the data folder (below). With an id for this
run only, the next start would be another node: a new `Site:Id` no longer fits the registry (REG R1), a new `Node:Id` not the
secrets of the node. The log names the file, the reason and the missing settings with the values just made, also as environment
variables. This holds only for an id that is missing: a node that has both starts with a file it can only read. A file with
comments is read, but not written (they would be lost): there the ids are added by hand. A node that joins an existing site
takes the `Site:Id` of that site, never a new one; the log says so when `Site:Id` is missing.

Without any `Database:Databases` entry the node uses the default
database (STO §8) and says so (log 1107); it does not refuse, because the default is a valid single-machine set-up.

| Key | Type | Default | Validation |
|---|---|---|---|
| `Node:Id` | uuid | generated at first start and written back to `watchpoint.json` | v7 uuid |
| `Node:Name` | string | machine name | NameRules |
| `Node:Roles` | list | `["front","integration","pipeline","history","media"]` | subset of CLU roles |
| `Node:Environment` | enum | `Production` | `Production`, `Development` (refused when running as a service or with the production `Paths:Data`, §12) |
| `Site:Id` | uuid | generated at first start and written back to `watchpoint.json` (T1.18s) | v7 uuid; names the installation as a whole: shared by every node of a site (copied by `wpctl cluster join`, M9), forms the access token issuer (IDN §6.2) |
| `Paths:Data` | path | Windows `C:\ProgramData\Watchpoint`, Linux `/var/lib/watchpoint`, container `/var/lib/watchpoint` | writable at start. In all `Paths:*` a relative path counts from the folder the node was started in |
| `Paths:Logs` | path | `<Data>/logs` (Linux: `/var/log/watchpoint`) | writable |
| `Paths:Packages` | path | `<Data>/integrations` | |
| `Paths:Files` | path | `<Data>/files` | File store blobs (FIL §5) |
| `Paths:Binaries` | path | folder of the executable + `/bin` | contains helper binaries in production |
| `Http:Urls` | list | `https://0.0.0.0:8443` (the Development value `http://localhost:5080` comes from `deploy/dev/watchpoint.dev.json`, not from code) | valid URLs |
| `Http:DesktopSignIn:Port` | int | `8444` | 0 (off) or 1…65535, not a port of `Http:Urls`; the mTLS listener of the desktop certificate sign-in (DSK §11.1, IDN §12.1), bound on the hosts of the `https` entries of `Http:Urls` (none → off) and advertised as `desktopSignInPort` in `/system/info` |
| `Http:Certificate:Path` / `:Password` | path / secret ref | generated site certificate (SEC, from T1.05; self-signed placeholder before) | file exists |
| `Management:Urls` | list | `http://127.0.0.1:9464` (metrics, health) | loopback by default |
| `Database:*` | section | see STO §8 | |
| `Nats:Mode` | enum | `Bundled` | `Bundled`, `External` |
| `Nats:Url` | url | `nats://127.0.0.1:4222` | |
| `Nats:Port` | int | 4222 | 1–65535 |
| `Nats:StorePath` | path | `<Data>/nats` | |
| `Nats:DiskMarginMb` | int | 512 | 0–10240; bundled mode: kept free for a full disk (§7.5), at most 5 % of the disk; 0 = nothing |
| `Nats:ServerName` (M9, T9.01) | string | `Node:Id` | Bundled mode; unique in the cluster |
| `Nats:ClusterPort` (M9, T9.01) | int | 6222 | 1–65535; bundled mode, cluster routes (CLU §4) |
| `Nats:Routes` (M9, T9.01) | url[] | empty | `nats-route://<host>:<port>` of the other members; empty = single node |
| `Nats:Token` | secret | empty | External mode only (the bundled server generates its own); never logged; the development token `devtoken` is refused outside Development |
| `Logging:MinimumLevel` | enum | `Information` | Serilog levels |
| `Logging:Overrides` | map | `{ "Microsoft.AspNetCore": "Warning" }` | |
| `Logging:RetainedFileCount` | int | 31 | 1–365 |
| `Telemetry:Otlp:Endpoint` | url | empty (disabled) | |
| `Dev:SeedFile` | path | empty | only honoured when `Node:Environment = Development` |
| `Shutdown:Timeout` | duration | `PT30S` | PT20S–PT5M; less does not hold what §5.3 needs: refused, exit 78 |

A list set in configuration (`Node:Roles`, `Http:Urls`, `Management:Urls`) replaces its default; it is never merged with it (`NodeSettings.Bind`: the configuration binder alone would append the configured items to the default list, T1.01b).

Settings are bound to `NodeSettings` (options pattern) and validated at start with
`ValidateOnStart()`. Invalid settings → the process logs `HST1101` with all problems and
exits with code **78** (`EX_CONFIG`), so service managers do not restart-loop silently.
A module validates its own section in `ConfigureServices` and throws
`Watchpoint.Hosting.InvalidSettingsException(module, problems)` on a problem; the host treats it
exactly like invalid node settings (`HST1101`, exit 78). The `Site:Id` row is the only setting the
Registry site record must agree with: REG creates the site row with this id (REG R1).

`NodePaths` creates missing folders and sets permissions: owner = service account, no
access for other users (Linux mode `0750`, Windows ACL: SYSTEM, Administrators, service
account).

**One data folder belongs to one running service** (#985). Two would each make ids, keys and a CA, and replace the files of the other.

- The host holds `<Data>/node.lock` open (`DataFolderLock`) from before the first file is written until its process ends. The system releases it, also after a crash or a power
  cut. The file is empty, stays behind and means nothing by itself: nobody has to delete it, and nobody may while the service runs. Helper processes do not inherit it, so one that
  is left over does not hold the folder (§7.3 ends it).
- **The second start** ends at once with log 1109, which names the folder and what to do, and exit 75: a service manager tries again, so a restart that overlaps for a moment
  succeeds. It changed no file. A folder that cannot be written is log 1114 and exit 78.
- **`wpctl`** takes the same lock in every command that writes into the folder (DEP §10).
- **On a network share** a lock may not hold. The host opens the file a second time; where the system allows that, it says that the folder may not be protected (log 1115) and goes
  on. This look cannot see everything: a share can refuse the second time on one computer and not know of another computer. A data folder belongs on a local disk.
- Every node of a cluster has a data folder of its own. Folders outside of it (`Nats:StorePath`, `Paths:Files`, `Paths:Packages`, `Paths:Logs`) are not covered: two nodes never
  share them either. While the service runs, a backup can read the lock file on Windows, and everything on Linux.

## 5. Module system

### 5.1 Contract

```csharp
public interface IWatchpointModule
{
    string Name { get; }                                // "Registry"
    void ConfigureServices(IServiceCollection services, ModuleContext context);
    void MapEndpoints(IEndpointRouteBuilder endpoints) { }   // optional
}

public sealed class ModuleContext
{
    public required NodeSettings Node { get; init; }
    public required IConfiguration Configuration { get; init; }   // full configuration root
    public required NodePaths Paths { get; init; }
    public required bool IsDevelopment { get; init; }
}

public enum StartupPhase
{
    Infrastructure = 0,   // secrets, storage connections, NATS connection
    Schema        = 10,   // database migrations
    Catalogue     = 20,   // type catalogue, permission catalogue
    Configuration = 30,   // load configuration version into memory
    Recovery      = 40,   // state snapshot + log replay
    Runtime       = 50,   // pipelines, engines, background services
    Edge          = 60,   // HTTP endpoints accept traffic (readiness true)
    Connections   = 70    // start integration connections
}

public interface IStartupTask
{
    StartupPhase Phase { get; }
    int Order => 0;                       // within a phase, ascending
    string Name { get; }
    Task ExecuteAsync(CancellationToken ct);   // throwing = fatal start-up failure
}

public interface IShutdownTask
{
    StartupPhase Phase { get; }           // executed in descending phase order
    string Name { get; }
    Task ExecuteAsync(CancellationToken ct);
}
```

Modules register startup and shutdown tasks with
`services.AddStartupTask<T>()` / `AddShutdownTask<T>()`.

### 5.2 Module catalogue

`ModuleCatalog.All` is a **static, ordered list** compiled into the host (no reflection
scanning of folders — modules are product code, not plugins):

```csharp
public static readonly IWatchpointModule[] All =
[
    new KernelModule(), new SecretsModule(), new StorageModule(), new ModelModule(),
    new RegistryModule(), new PipelineModule(), new StateModule(), new IdentityModule(),
    new IntegrationRuntimeModule(), new ApiModule(),
    // M2+: new CommandsModule(), new EventsModule(), new AlarmsModule(), ...
];
```

Target list. Today (`src/service/Watchpoint.Host/ModuleCatalog.cs`) the catalogue holds `Secrets` (added by T1.16:
connection credentials; its start-up task runs `ISecretsStartup` in phase `Infrastructure`, order 5), `Storage`, `Model`,
`Registry`, `Pipeline`, `Identity` and `IntegrationRuntime`; each task adds its module in this order.
`Scheduling` (T2.16b) sits before `Alarms` and `Rights`: without it their calendar adapters fall back to "no calendar",
so calendar-gated alarm rules and calendar-limited grants never apply; it composes SCH in memory for now (SCH §10).

### 5.3 Startup orchestration

`StartupOrchestrator` is an `IHostedLifecycleService` whose startup execution runs after
Kestrel starts listening (in `StartedAsync` via an unblocked background task), ensuring HTTP
health endpoints can serve 503 readiness responses while waiting for dependencies (e.g. database):

1. Group tasks by phase; run phases in ascending order; inside a phase run tasks by `Order`
   **sequentially** (determinism first; parallelism can be added per phase later).
2. Log `HST1110` before each task and `HST1111` after with duration.
3. A throwing task → log `HST1112` (critical) with the exception, then stop the host with
   exit code **70** (`EX_SOFTWARE`).
   The token a task gets is cancelled when the application is stopping; a task that ends with
   that cancellation is not a failure: no further task runs, no log 1112, no exit code.
4. After `Edge`, mark readiness (§6.2), send `READY=1` via `ISystemdNotifier`, and log
   `HST1120 Node ready in {Duration}`.
5. `Connections` phase runs after readiness (connections can take long; they report their
   own health).

Storage (`StorageModule`, first module in the catalogue): `Infrastructure` task `StorageWait`
(`IStorageStartup.WaitForDatabasesAsync`) and `Schema` task `StorageMigrations` (`MigrateAsync`);
`StorageStartupException.ExitCode` becomes the exit code (75 database unreachable for
`Database:StartupWait`, 78 invalid storage settings, 70 otherwise).

Shutdown (`StoppingAsync`): run `IShutdownTask`s in descending phase order, each with the
remaining budget of `Shutdown:Timeout`; a task still running when its budget ends is abandoned
with `HST1131` and the next tasks still run (with a cancelled token once the budget is spent). The same holds when the host itself ends the
stop: no task is left out. A second signal changes nothing.

**What is under way outside** (#924). While a node stops, a door may answer, a camera may take a picture, a provider may take a message. Whoever has such
work implements `IOutsideWork` (K §6.3) and registers it; `OutsideWorkShutdownTask` runs it as the first task of phase `Connections`, with the event log
and the pipeline still there. The host only gives the order, the modules know what is to be done:

1. From the first moment nothing new begins: the HTTP barrier answers 503 with the first line of the stop, then `BeginNothing` is called on all of them.
   A person who sends a command in these seconds hears that it was not taken. What was taken and has not begun stays open for the next owner or start.
2. `FinishAsync` of all at the same time, for **half of `Shutdown:Timeout`** together. One that hangs or fails holds up none of the others (logs 1130–1132 with its name).

| Name | What ends | At most | Spec |
|---|---|---|---|
| `ConnectionsStop` | The connectors; first the commands they have | 5 s for the commands | IRT §7.2 |
| `Commands` | The results of these commands are written down | 7 s | CMD §7 |
| `Automations` | Pictures and bookmarks that were asked for | 5 s + 2 s for the note | AUT §7.9 |
| `TimeTriggers` | The callbacks of the time triggers that run | 5 s, then their token is cancelled | SCH §5 |
| `Deliveries` | The message each channel instance is sending | 5 s + 2 s for the note | NOT §7 |
| `Scripts` | Nothing: the script host ends (SCR §6) | at once | SCR §6 |

The other half is for the pipeline (10 s, and 10 s for side effects), the snapshot, the cluster and the event log server. That gives the least value of 20 s.
With nothing under way none of this waits.

**The whole stop.** After the shutdown tasks the hosted services stop, one after the other in reverse order of their registration: the web server, the loops of
the modules (a licence check-in has up to 7 s: LIC §9), the audit (`Audit:ShutdownTimeout`, 10 s). `HostOptions.ShutdownTimeout` is
`Shutdown:Timeout` + `Audit:ShutdownTimeout` + 10 s, so **50 s** by default. Then the process ends.

## 6. Hosting and endpoints

### 6.1 Process hosting

- `Program.cs` builds a `WebApplication`:
  - `builder.Host.UseWindowsService(o => o.ServiceName = "Watchpoint")` (no-op when not a
    Windows service);
  - systemd: `UseSystemd()` is **not** used (its lifetime sends `READY=1` when the host has
    started, before `Edge`). `StartupOrchestrator` sends `READY=1` after `Edge` and
    `STOPPING=1` when shutdown begins, through `SystemdNotifier` (no-op without
    `NOTIFY_SOCKET`). The hosted service `SystemdWatchdog` sends `WATCHDOG=1` right away and
    then every `WATCHDOG_USEC / 2` (`TimeProvider`) when `NOTIFY_SOCKET` and `WATCHDOG_USEC`
    are set and `WATCHDOG_PID`, if present, is the current pid (log 1121); otherwise it does
    nothing;
  - Kestrel on `Http:Urls` (HTTP/1.1 + HTTP/2; HTTP/3 off in v1), max request body 10 MB
    (larger uploads use dedicated endpoints with their own limits), request header timeout
    30 s.
  - Until `Edge` phase is reached, and from the first moment of a stop, non-health endpoints return 503 as a
    problem body (API §5.4) with the code `api.node.not_ready` and `Retry-After: 5`: nothing of the request was taken
    (the opening of a page, `Accept: text/html`, gets no body, so that a browser or desktop window sees a failed load),
    while `/health/live` returns 200 and `/health/ready` returns 503 with reasons.
  - Management endpoints on `Management:Urls` through a second Kestrel endpoint filtered
    with `RequireHost` (only `/health/*` and `/metrics` respond there).
- Exit codes: 0 normal, 70 start-up failure (a task, or the host itself), 78 invalid settings, 75 (`EX_TEMPFAIL`)
  when a required dependency (database) stayed unreachable for 5 minutes at start, or an address of
  `Http:Urls` or `Management:Urls` is in use by another process (log 1113), or another service runs on the data folder (log 1109, §4). A failed start never ends in an unhandled
  exception, and what had already started is stopped in order.
- Windows service recovery actions (set by the installer, DEP): restart after 10 s, 30 s,
  60 s. systemd unit: `Restart=always`, `RestartSec=5`, `WatchdogSec=60`, `TimeoutStopSec=90`.
- **How long the service manager waits** must be longer than the whole stop (§5.3), else it kills the service in the middle:
  - systemd: `TimeoutStopSec` ≥ `Shutdown:Timeout` + `Audit:ShutdownTimeout` + 20 s. The 90 s of the unit (also the default of systemd) hold for a
    `Shutdown:Timeout` up to 60 s; who sets more raises it in a drop-in file (5 min → 330 s).
  - Windows, stopping the service: the lifetime of .NET asks for the time of `HostOptions.ShutdownTimeout`, nothing to set.
  - **Windows, shutting the computer down**: Windows gives all services about 20 s together (`WaitToKillServiceTimeout`), whatever we ask for, and then
    ends the process. Not changed by us: it is a setting of the whole computer. The first part of the stop ends within 7 s, so that
    the results of commands, pictures and messages are written by then; a pipeline that needs its full time may be cut off. That is a crash like
    any other: the next start reads the event log again (tried on a real machine: Architecture/tests/real-machines.md).

### 6.2 Health

| Endpoint | Meaning | Checks |
|---|---|---|
| `GET /health/live` | Process is alive | Always 200 unless the host is shutting down |
| `GET /health/ready` | Node can serve clients | Tag `ready`: database reachable, NATS connected, startup completed (phase ≥ Edge), not draining |
| `GET /health/details` | JSON detail of every check (management port only) | All checks with status, duration, description |

Response for `/health/ready`: `200 {"status":"ready"}` or `503 {"status":"notReady","reasons":["database"]}`.
Reasons: `database` when the `storage` check (STO §6.4) is unhealthy, `startup` before `Edge` or while
draining, otherwise the name of the failing `ready` check. Messages before Serilog is configured
(elevation, invalid settings, node id) go through a console bootstrap `ILogger`, never `Console.*`.

### 6.3 Logging and telemetry

- Serilog configured from `Logging:*`: async console sink (JSON in containers, text
  otherwise), rolling file sink `<Logs>/watchpoint-.log` (JSON lines, daily, size limit
  100 MB per file).
- Enrichers: `NodeId`, `NodeName`, `Module` (from logger category prefix
  `Watchpoint.<Module>`), `TraceId`, `SpanId`.
- Redaction: a Serilog destructuring policy and enricher drop properties whose names match
  `(?i)(password|secret|token|apikey|authorization|cookie)` and replace them with `"***"`.
- OpenTelemetry: metrics (`Watchpoint.*` meters, ASP.NET Core, runtime, process) exported
  on `/metrics` (Prometheus format, management port); traces exported to OTLP if
  `Telemetry:Otlp:Endpoint` is set.
- **Not measured: `signalr.server.connection.duration`** (#1006). When a client opens its live connection in the moment the node stops, this measurement fails in ASP.NET Core
  (10.0.16, the newest patch, and its main branch): the stop then logs a fatal error although it goes on, all other listeners of the stop included. Nothing here reads it;
  the number of open connections (`signalr.server.active_connections`) is measured.

## 7. Process supervisor

### 7.1 Contract

```csharp
public sealed record ProcessSpec
{
    public required string Name { get; init; }                 // "nats"
    public required string Executable { get; init; }           // absolute path
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; } = Empty;
    public string? WorkingDirectory { get; init; }
    public ReadinessProbe Readiness { get; init; } = ReadinessProbe.None;
    public RestartPolicy Restart { get; init; } = RestartPolicy.Default;
    public TimeSpan StopGracePeriod { get; init; } = TimeSpan.FromSeconds(10);
    public string LogCategory { get; init; } = "Watchpoint.Child";   // child stdout/stderr lines logged here
    public LogLevel StandardErrorLevel { get; init; } = LogLevel.Warning;   // Information for children that log to stderr (nats-server)
    public Func<string, string>? OutputFilter { get; init; }         // every line goes through it before it is logged: hides what a child must not say (go2rtc)
    public ResourceLimits? Limits { get; init; }                     // used by IHO/SCR (M4/M8)
}

public abstract record ReadinessProbe
{
    public static readonly ReadinessProbe None;
    public sealed record Tcp(string Host, int Port, TimeSpan Timeout) : ReadinessProbe;
    public sealed record Http(Uri Url, TimeSpan Timeout) : ReadinessProbe;   // expects 2xx
    public sealed record StdoutLine(string Contains, TimeSpan Timeout) : ReadinessProbe;
}

public sealed record RestartPolicy(TimeSpan InitialDelay, TimeSpan MaxDelay, double Multiplier,
                                   int MaxRestartsInWindow, TimeSpan Window)
{
    public static readonly RestartPolicy Default = new(TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(60), 2.0, MaxRestartsInWindow: 10, Window: TimeSpan.FromMinutes(10));
}

public interface ISupervisor
{
    Task<ISupervisedProcessHandle> StartAsync(ProcessSpec spec, CancellationToken ct);
    IReadOnlyCollection<ISupervisedProcessHandle> Processes { get; }   // start order; stopped processes removed
}

public interface ISupervisedProcessHandle
{
    string Name { get; }
    SupervisedProcessState State { get; }       // see 7.2
    int? Pid { get; }
    int RestartCount { get; }
    DateTimeOffset? LastStartedAt { get; }
    string? LastExitReason { get; }
    event EventHandler<SupervisedProcessState>? StateChanged;
    Task StopAsync(CancellationToken ct);       // graceful then kill
    Task RestartAsync(CancellationToken ct);
}
```

Rules of the contract:

- `StartAsync` completes when the child is `Running` for the first time or `Failed` (the caller checks
  `State`); cancelling `ct` before that stops the child (killed without grace) and throws. It throws
  `SupervisorException` (`host.process.executable_missing`) when the executable does not exist, and
  `InvalidOperationException` for a name already supervised or after shutdown began. `Name` is
  `^[a-z0-9][a-z0-9._-]{0,63}$` (it names the pid file). `Limits` is refused (`NotSupportedException`): isolated integration hosts are supervised and limited by IHO itself (IHO §6.2, §6.3); SCR may use it later.
- `StopAsync` is final (`Stopped` is terminal, the handle leaves `Processes`); it never hangs: graceful signal,
  kill after `StopGracePeriod`, and a process that survives the kill is given up after 5 s (event 1157).
  Cancelling `ct` skips the rest of the grace period (immediate kill) instead of abandoning the child.
- `RestartAsync` works from `Running`, `Starting`, `Backoff` and `Failed`, resets the restart count and completes
  when the child is `Running` again; concurrent calls join the same restart. On a stopped process it throws
  `host.process.not_found`; if the child fails again, `host.process.failed`.
- Shutdown (`Supervisor.StopAllAsync`, shutdown task in phase `Infrastructure`, so after every module): children
  are stopped one by one, last started first. Disposing the supervisor, and the process-exit hook, kill what is left.
- `StateChanged` is raised for every transition, in order, by the single loop that owns the state of a child.

### 7.2 State machine (per supervised process)

```mermaid
stateDiagram-v2
    [*] --> Starting
    Starting --> Running: readiness probe ok
    Starting --> Backoff: exited or probe timeout
    Running --> Backoff: unexpected exit
    Backoff --> Starting: delay elapsed
    Backoff --> Failed: more than MaxRestartsInWindow restarts within Window
    Running --> Stopping: StopAsync / host shutdown
    Starting --> Stopping: StopAsync / host shutdown
    Stopping --> Stopped: exited (or killed after grace period)
    Stopping --> Starting: RestartAsync (manual)
    Backoff --> Starting: RestartAsync (manual, no delay)
    Backoff --> Stopped: StopAsync / host shutdown (no process to stop)
    Failed --> Starting: RestartAsync (manual)
    Failed --> Stopped: StopAsync / host shutdown
    Stopped --> [*]
```

`Failed` is always entered through `Backoff` (no delay). A start that fails (the process cannot be created) and a
probe timeout (the child is then stopped: graceful, then kill) count like an exit.

Delay for restart n (n ≥ 1): `min(InitialDelay × Multiplier^(n-1), MaxDelay)` with ±20 %
jitter (applied after the cap). A process that stayed `Running` for more than `Window` resets its restart count;
so does a manual restart. `RestartCount` is the number of restarts since that reset (it drives the delay);
`Failed` is decided on the exits within the sliding `Window`.

### 7.3 Platform behaviour

| Concern | Windows | Linux |
|---|---|---|
| Children die with the host | All children are assigned to a **Job Object** with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` right after they are started | Children started in a new process group (`posix_spawn` with `POSIX_SPAWN_SETPGROUP`; `System.Diagnostics.Process` cannot); on host start (and before a child of the same name is started), `ChildProcessJanitor` reads `<Data>/run/<name>.pid` files and kills leftover processes whose executable path matches (a reused pid running something else is left alone) |
| Graceful stop | Send `CTRL_BREAK_EVENT` to the child's console group (children started with `CREATE_NEW_PROCESS_GROUP`, sharing the host's console); NATS handles it. Without a console window (Windows service, CI runner) the signal cannot be delivered: the child is killed at once. This is the case verified in CI; delivery of `CTRL_BREAK` with a console is implemented but **not covered by tests**. The kill fallback is acceptable for NATS: acknowledged JetStream writes survive a kill (ADR-001 §5.5) | `SIGTERM` to the process group |
| Hard kill after grace | `TerminateProcess` (process tree) | `SIGKILL` to the process group; descendants left in the group when the child exits are killed too |
| Output | stdout/stderr read line by line; each line logged at Information (stderr at `StandardErrorLevel`, default Warning) with property `Child` = name (event 1156); lines longer than 8 KB (8,192 characters) truncated with a marker. The pipes are always drained; at most 1,024 lines per child wait for the logger, further lines are dropped and counted (event 1155) | same |
| Pid file | `<Data>/run/<name>.pid` (pid, then executable path) written after start, removed after stop | same |

**Known limitation — Linux, host killed (`SIGKILL`, crash):** nothing in the host can run, so the children
survive until the platform or the next start removes them; there is no watchdog process (decided in T1.02).
Isolated integration hosts are no children of this kind: they end by themselves (IHO §6.2).
Production runs under systemd, and the next start cleans up. Under systemd the unit's control group is cleaned when the main process dies, and in a
container the children die with PID 1; elsewhere (a developer's terminal) the janitor kills them at the next start.
`PR_SET_PDEATHSIG` is not used: it is bound to the *thread* that created the child, and .NET thread-pool threads
come and go, which would kill healthy children. DEP sets `KillMode=mixed` in the unit so that `systemctl stop`
signals the host only and the host stops its children in order.

### 7.4 Bundled NATS (`Nats:Mode = Bundled`)

`NatsProcessSpecFactory` writes `<Data>/nats/nats.conf` at every start:

```
listen: 127.0.0.1:<Nats:Port>
server_name: "<Nats:ServerName, default NodeId>"
jetstream { store_dir: "<Nats:StorePath>/store", max_memory_store: 256MB, max_file_store: <bytes: 20% of free disk, min 10GB> }
authorization { users: [ { user: "watchpoint", password: "<token>" } ] }
max_payload: 4MB
cluster { name: "<Site:Id>", listen: "0.0.0.0:<Nats:ClusterPort>", routes: [<Nats:Routes>], no_advertise: true }   # only when Nats:Routes is not empty (CLU §4)
```

- Cluster member (T9.01): with `Nats:Routes` the server joins the other members' JetStream cluster; clients stay on
  loopback (each node's services use their local server). Validation: `Nats:ClusterPort` 1–65535 and different from
  `Nats:Port`, routes are `nats-route://host:port`, `Nats:ServerName` without spaces or quotes. Routes written by hand have
  no TLS and belong on a trusted network. `no_advertise`: the servers do not tell their clients of each other. The services of a node have the password of its own
  server only; told of the others, they went there while it restarted, were refused and did not come back (measured with three nodes on one machine, #886).
- **Known nodes** (T9.01b, CLU §4.2): with `<nats>/peers.json` besides the routes, the configuration also has a system user
  (`<nats>/system-token`; only this node uses it, to have the configuration read again), and `cluster { tls }`
  with `route.crt`, `route.key` and `route-ca.crt` next to it, `verify: true` and the keys of the nodes in `pinned_certs`. All these files are owner-only.
  `max_file_store` is computed once per start, so that a new list changes nothing else.

- **First node** (T9.01c, CLU §4.3): with `Cluster:Enabled` and no routes the start copies the event log to the store of a cluster, once.
- A user, not a token, since T9.01c: a token and a system user do not go together, and a client must not depend on whether the server is a member. The
  streams stay: both are the same account.
- The token stays the same while the node runs, also after the secrets module has taken over its file (SEC §9): a new one would shut the services out when the
  configuration is read again.
- The token is 32 random bytes (base64url) stored in `<Data>/nats/token` (permissions
  owner-only) until SEC exists, then moved into the vault (SEC §9 migration step). `nats.conf` holds the
  token, so it is owner-only too (as is the folder); both are replaced atomically. The token is never passed on
  the command line or in the environment.
- Executable: `<Paths:Binaries>/nats-server(.exe)`. Before the start the host runs `nats-server --version`
  (10 s limit) and refuses a version below **2.12** (ADR-001) or an unreadable one
  (`host.nats.version_unsupported`); a missing binary is `host.process.executable_missing`. Both stop the start-up.
- Readiness: TCP probe on the port (30 s), then a NATS client connects with the user and the token and JetStream answers
  (30 s) — `BundledNatsStartupTask`, phase `Infrastructure`, order 0. PIP gets URL and token from the
  `NatsEndpoint` registered by the host (both modes).
- The server's log (stderr) is logged at Information in category `Watchpoint.Child.Nats`.
- `Nats:Mode = External` (development compose, clusters): the host does not start NATS and
  connects to `Nats:Url` with the token from settings/vault.

### 7.5 A full disk (#868)

Measured with the pinned server (2.15.2): a stream whose write failed because the disk is full takes **no record any more, also when there is
space again**, until the server is restarted. Every acknowledged record is kept, reading works, other streams go on writing as long as they can.

- **Margin**: `<Nats:StorePath>/disk-margin`, `Nats:DiskMarginMb` of really written bytes. It is made before the server starts, also at the first
  start, before the sizes of the streams are planned (PIP §5.1), when the margin and room for twice as much (at most 1 GB) are free. It holds
  nothing: a backup or a copy of the data folder leaves it out. A disk that cannot be measured (a share without a drive letter) has none; nothing about
  the margin keeps the node from starting. What a power cut left of one (`disk-margin.part`) is taken away at the next start.
- **`EventLogDiskGuard`** asks the server of this node every 10 s for its health (system user, `$SYS.REQ.SERVER.<id>.HEALTHZ`). No answer: nothing, the
  supervisor starts a server that is gone. A **write error** (log 1177):
  1. The disk is full when the words say so (Linux and Windows have their own, also a quota) or when less than 256 MB (half the margin when that is
     less) are free. A member of a cluster names only what came of it: "expected sequence does not match store", or "JetStream not enabled" when it
     switched its store off for want of room and goes on without.
  2. Is less free, the margin is given back (log 1178). It is there **once**: it is made again only when there is room for more than it.
  3. With enough free the server is restarted in order through the supervisor (log 1180), once; when that does not help, again after 1, 2, 4 … at
     most 30 minutes. Without room it waits (log 1179, once).
  "JetStream not enabled" with enough free says also a server that is only starting: it counts when the next look, 10 s later, finds it again; the first look
     says and does nothing. A server without its store is so restarted within about 20 s, in a cluster in its minute.
  4. In a cluster never two servers at one time: each has its own minute, by the order of the names, and begins only in the first 25 s of it. No
     lease, because a lease is a record in the log that may not write.
- **Another write error** (a broken disk, a read-only file system): no restart, log 1177 with the words of the server. The sentence about the sequence with
  enough room can be both: three restarts, then none.
- **A start on a full disk** gives the margin back first, so that the server can start.
- **A cluster whose disks are full has no leader of the log, and can give no answer about it** (measured and read in the source of 2.15.2, #917). After a
  write error each copy steps down and never leads again until its server is restarted. In the first 10 s after the stream was made only one server, chosen
  by chance, answers a question about a stream without a leader; a server that switched its store off for want of room drops every question. When it is the same
  one, nobody answers (`STREAM.INFO` runs into its time limit). After the first restart of a server it was silent for up to 15 s. Nothing is lost by it: the log
  takes no record in that time anyway, and the guard asks each server for itself (`HEALTHZ`), not the stream.
- **What is said** (`EventLogWritingWatch`): an event would go through the log that does not write, so everything comes from memory.
  - The line on every screen of the node (`system` topic, `eventLogFull` / `eventLogNotWriting`, API §8) when its server cannot write and no other goes on,
    or when a stream took nothing for 15 s (PIP §7.3). When nobody writes, the line is there at most 23 s after the log went: up to 2 s because the
    node's own mark counts as a sign of life from another node, 5 s until the next mark, 15 s, and 1 s because the line is looked at each second. It stays until the log really takes a message again, also when nobody writes meanwhile (#1014). One full disk of several is said in health only: the others take the records.
  - `log.disk.<node>` in health (HLT §5) is an error whenever the line is there, also when the node's own server is well and the log takes nothing (no
    majority): why, since when, what is free, how many reports were not recorded. A stream can refuse before the guard has looked, or not have been tried again since the
    server writes on the room of the margin: then too the line and health name the full disk, not a log that "takes nothing although the disk is in order" (#906). With the margin made again,
    or for a stream that refuses only since then, it is not the disk. Its event `health.error` waits and is in the journal when the log
    writes again, and alarm rules see it then.
  - `eventLog.notRecorded { node, count, from, to }`, once for each outage and node, a minute after the last report that was refused: the reports of devices that the
    log did not take. A source that delivers again (INT S4) may still bring them. Until then the number is in memory only: a node that stops before
    writes it into its log file (1184).
- **What an operator sees**: a restart takes about a second. The connections of the node to its server come back by themselves; what is written in that second
  waits (PIP §7.3) and is stored afterwards. Health may show the items of the event log as Unknown for one look.
- A server of the customer (`Nats:Mode = External`) is never touched: health says which streams take nothing, and that the server must be restarted.

## 8. Development stack (`deploy/dev/compose.yml`)

```yaml
services:
  postgres:
    image: timescale/timescaledb:<pinned>-pg17
    environment: { POSTGRES_PASSWORD: watchpoint, POSTGRES_USER: watchpoint, POSTGRES_DB: watchpoint }
    ports: ["127.0.0.1:5432:5432"]
    volumes: [pgdata:/var/lib/postgresql/data]
  nats:
    image: nats:<pinned>
    command: ["-js", "-sd", "/data", "-m", "8222", "--auth", "devtoken"]
    ports: ["127.0.0.1:4222:4222", "127.0.0.1:8222:8222"]
    volumes: [natsdata:/data]
volumes: { pgdata: {}, natsdata: {} }
```

`deploy/dev/watchpoint.dev.json` sets `Node:Environment=Development`, `Nats:Mode=External`,
`Nats:Token=devtoken`, database to the compose PostgreSQL, `Dev:SeedFile=deploy/dev/seed/sample-site.json`.
Developers run: `docker compose -f deploy/dev/compose.yml up -d` then
`dotnet run --project src/service/Watchpoint.Host -- --config deploy/dev/watchpoint.dev.json`.

Images are pinned by digest; the pins (with the nats-server release checksums used by the tests) are listed in
`deploy/versions.env` and must equal those of the test fixtures (HST-I-010). Ports are published on loopback
only: the credentials above are development defaults, not secrets. `watchpoint.dev.json` has a fixed `Node:Id`
and `Site:Id`, so a start writes into no file of the repository. It keeps its data in `.watchpoint-dev/` (git-ignored).

The development credentials are refused outside Development (fail closed, HST-U-044): `Nats:Token = devtoken`
fails settings validation (exit 78), `PasswordDev` fails storage settings validation (STO §9, exit 78), the seed
is not applied (`HST1140`), and a seed step asked to run anyway returns `host.seed.not_development`.

## 9. Development seed

`DevSeedStartupTask` (phase `Configuration`, order 1000; only if Development and the
configuration store is empty) reads the seed file and creates objects through the modules'
**public contracts** (never direct SQL), in this order: site, locations, tags, users,
connections (with settings and secrets), then asks IRT to run discovery and import all
devices for connections flagged `"autoImport": true`.

```json
{
  "site": { "name": "Dev site", "timeZone": "Europe/Paris" },
  "locations": [
    { "key": "hq", "name": "HQ", "kind": "site" },
    { "key": "a", "parent": "hq", "name": "Building A", "kind": "building" },
    { "key": "a0", "parent": "a", "name": "Floor 0", "kind": "floor" }
  ],
  "users": [ { "login": "admin", "password": "Dev-Watchpoint-1!", "administrator": true } ],
  "connections": [
    {
      "package": "watchpoint.integration.simulator",
      "serverType": "sim.server",
      "name": "Simulator",
      "location": "a0",
      "settings": { "profile": "office", "doors": 20, "zonesPerArea": 5, "areas": 2, "seed": 42 },
      "secrets": {},
      "autoImport": true
    }
  ]
}
```

Optional `"tags": [ { "family": "criticality", "key": "high", "name": "High" } ]`; a user may have a
`"displayName"`. Unknown properties are rejected.

A connection of the seed whose package is not installed is named at **every** start with what to do (1144), also when nothing is applied any more.

Seed failures are logged (`HST1140`) and do not stop the node. The seed file schema is
`schemas/dev-seed.schema.json`; the document is validated before anything is applied: the schema, then the
references (unique keys, a parent declared before its children, a single root, known location keys) —
error `host.seed.invalid` with the JSON paths. Logs name paths and codes, never values (the seed holds passwords).

Each section is applied by an `IDevSeedStep` (one per section, registered by the host for the modules it
composes), in the order above. "Store empty" means no step reports existing data (`HasDataAsync`; the users step:
none of the seed's logins exists); otherwise nothing is applied (event 1142). A section without a step is skipped
with a warning (event 1141). T1.02 delivers the `users` step (IDN); T1.16 the steps for site, locations and tags (REG,
through `IRegistryWriter`) and for connections and import (IRT, through `IConnectionManager`):

- `site`: never reports data (the default site always exists, REG R1). The registry accepts a batch only with exactly
  one root location (REG R2), so on an empty registry the site update and the seed's locations go in one batch.
- `locations`: data = any location; a seed location whose parent holds one with the same name (NameRules) is kept.
- `tags`: data = a seed tag key exists; families are created by key (cardinality zero-or-more).
- `connections`: data = a connection with a seed name exists; the location is found by the seed's chain of names
  (a connection without `location` goes to the root). Connections are created enabled with their settings and
  secrets (stored in the vault). The import happens at the `Connections` phase: on its first connect a connection
  describes its inventory and, with `autoImport`, the registry imports everything new (IRT §7.4).

Every step is idempotent: applying the seed again creates nothing twice.

## 10. Errors

| Code | Kind | When |
|---|---|---|
| `host.settings.invalid` | Validation | Settings validation failed (start-up only, logged) |
| `host.process.not_found` | NotFound | Supervisor asked about an unknown process |
| `host.process.executable_missing` | Unprocessable | Executable path does not exist |
| `host.process.failed` | Unavailable | A child did not reach `Running`: too many restarts within the window |
| `host.nats.version_unsupported` | Unprocessable | Bundled nats-server older than 2.12 or version unreadable (args `found`, `minimum`) |
| `host.seed.not_development` | Forbidden | A seed step was asked to run outside Development |
| `host.seed.invalid` | Validation | Development seed fails the schema or its references (field errors: JSON paths; `host.seed.reference_unknown`) |

## 11. Observability

| EventId | Level | Message template |
|---|---|---|
| 1101 | Critical | Invalid node settings: {Problems} |
| 1102 | Information (Warning in Development, §12) | Node {NodeId} ({NodeName}) starting, version {Version}, environment {Environment} |
| 1103 | Critical | Refusing to start as a privileged process (root/Administrator) in Production without --allow-elevated |
| 1104 | Warning | Running as a privileged process (root/Administrator) in Production (--allow-elevated) |
| 1105 | Critical | Not started: no {Settings} is set, and a generated one cannot be saved in {Path} ({Reason}). … set in the file or in the environment: {Values} (§4, exit 78) |
| 1106 | Warning | The changed {Path} cannot be read, the last good settings stay in use: {Reason} |
| 1107 | Warning | No database is configured (`Database:Databases` in {Path} or the environment): the node uses the default localhost:5432/watchpoint |
| 1108 | Critical | This node was let into a cluster but the join is not finished ({Folder}) (CLU §4.5) |
| 1109 | Critical | The data folder {Folder} is in use by another running Watchpoint service, or by wpctl. … (§4, exit 75) |
| 1110 | Information | Startup task {Task} (phase {Phase}) starting |
| 1111 | Information | Startup task {Task} completed in {DurationMs} ms |
| 1112 | Critical | Startup task {Task} failed |
| 1113 | Critical | The node cannot listen, it stops: {Reason} |
| 1114 | Critical | The data folder {Folder} cannot be used, the node stops: {Reason} … (§4, exit 78) |
| 1115 | Warning | The data folder {Folder} may not be protected against a second service: its file system does not hold locks as a local disk does … (§4) |
| 1120 | Information | Node ready in {DurationMs} ms |
| 1121 | Information | systemd watchdog enabled, ping every {IntervalMs} ms |
| 1130 | Information | Shutdown task {Task} completed in {DurationMs} ms |
| 1131 | Warning | Shutdown task {Task} abandoned after timeout |
| 1132 | Error | Shutdown task {Task} failed with exception |
| 1150 | Information | Child {Name} started with pid {Pid} |
| 1151 | Warning | Child {Name} exited unexpectedly ({Reason}) with code {ExitCode}; restart {Attempt} in {DelayMs} ms |
| 1152 | Error | Child {Name} failed: {Restarts} restarts within {Window} |
| 1153 | Information | Child {Name} stopped |
| 1154 | Warning | Killed leftover process {Pid} for child {Name} |
| 1155 | Warning | Child {Name} output: {Dropped} lines dropped (logging slower than the child) |
| 1156 | Information / `StandardErrorLevel` | {Child}: {Line} (category = `ProcessSpec.LogCategory`) |
| 1157 | Error | Child {Name} (pid {Pid}) could not be killed |
| 1158 | Warning | Pid file of child {Name} could not be read, written or removed |
| 1159 | Critical | Supervision of child {Name} stopped on an internal error |
| 1160 | Error | StateChanged handler of child {Name} failed |
| 1161 | Information | Bundled NATS server {Version} ready at {Url} (pid {Pid}) |
| 1162 | Information | This node becomes the first one of a cluster: its event log ({Megabytes} MB) is copied once |
| 1163 | Information | Copying the event log for the cluster: {Percent} % ({Copied} of {Total} MB, {Seconds} s) |
| 1164 | Information | The event log is the one of a cluster now ({Streams} streams); the log of before ({Bytes} bytes) is kept |
| 1165 | Error | The event log cannot be copied: {Needed} MB needed in {Folder}, {Free} MB free; the node goes on alone |
| 1166 | Error | The event log could not be copied for the cluster; the node goes on alone |
| 1167 | Error | The event log of before stays in {Folder}: the new one lacks records of {Streams} |
| 1168 | Information | The event log of before the cluster is deleted ({Bytes} bytes) |
| 1169 | Warning | The event log of before the cluster could not be deleted yet: {Folder} |
| 1170 | Information | The stream {Stream} gets {Copies} copies instead of {Before} |
| 1171 | Warning | The event log has fewer copies than there are servers for; tried again every 30 s: {Reason} |
| 1172 | Warning | The cluster of one did not form, tried again: {Reason} |
| 1173 | Warning | The stream {Stream} is copied once more: a consumer is missing ({Consumer}) |
| 1174 | Warning | A start was cut off while the event log was made ready for a cluster, and this node does not found one any more: it goes on with the log of before |
| 1175 | Information | {Megabytes} MB are kept free for the event log on a full disk (§7.5) |
| 1176 | Warning | No disk space can be kept free for the event log on a full disk, with the reason; once (§7.5) |
| 1177 | Critical | The event log does not write: {Words} (§7.5) |
| 1178 | Warning | The {Megabytes} MB kept free for the event log are given back: free disk space now, there is no second margin (§7.5) |
| 1179 | Error | The event log server is restarted as soon as {Needed} MB are free; now {Free} MB are (§7.5) |
| 1180 | Warning | The event log server is restarted so that it writes again ({Free} MB are free); if that does not help, not again for {Pause} (§7.5) |
| 1181 | Information | The event log writes again after {Duration} (§7.5) |
| 1182 | Warning | The disk of the event log could not be looked at (§7.5) |
| 1183 | Warning | {Count} reports of devices could not be recorded between {From} and {To}; the journal has an entry about it (§7.5) |
| 1184 | Warning | {Count} reports of devices could not be recorded between {From} and {To}, and the event log did not take the entry about it (§7.5) |
| 1185 | Warning | It could not be said whether the event log writes (§7.5) |
| 1187 | Error | The event log servers have no leader since {Since}, with the reason: what runs goes on, work that has to start anew does not (CLU §4) |
| 1188 | Information | The event log servers have a leader again (CLU §4) |
| 1189 | Information | There are three event log servers: this node's, {Server}, gets its part of the event log (CLU §4.5) |
| 1190 | Warning | The event log server of this node did not take its part of the event log, tried again: {Reason} (CLU §4.5) |
| 1141 | Warning | Development seed section {Section} skipped: no module of this node handles it |
| 1142 | Information | Development seed not applied: {Section} already has data |
| 1143 | Information | Development seed {Path} applied: {Sections} |
| 1144 | Warning | The development seed needs packages that are not installed: {Packages}. … what to do (§9) |
| 1140 | Error | Development seed failed at {Step}: {Error} |

Metrics (`Watchpoint.Host`):

| Instrument | Type | Unit | Tags |
|---|---|---|---|
| `watchpoint.host.startup.duration` | histogram | ms | `task` |
| `watchpoint.host.child.restarts` | counter | `{restarts}` | `child` |
| `watchpoint.host.child.state` | observable gauge | — | `child`, `state` (1 for the current state, 0 for the others) |

## 12. Security

- Service runs as a dedicated low-privilege account (installer); the host refuses to start
  as root/Administrator in Production unless `--allow-elevated` is passed (logged warning) —
  check `Environment.IsPrivilegedProcess`.
- Management port bound to loopback by default; binding it elsewhere logs a warning.
- NATS bound to loopback in Bundled mode; token never logged.
- Development seed only in Development; refuses to run otherwise (`HST1140` + skip).
- **Development is refused on a production install** (the repository is public, so every development
  relaxation is known: unauthenticated POSTs, `devtoken`, `Log:AllowInsecureRemote`, development keys,
  seed passwords). With `Node:Environment = Development` the host stops at settings validation (exit 78)
  when it runs as a service (Windows service, or systemd: `INVOCATION_ID` set — systemd sets it for every unit; `NOTIFY_SOCKET` alone is what notify tests use, HST-I-004) or when
  `Paths:Data` is the production default of the OS (§4). Every start in Development logs event 1102 at
  **Warning** instead of Information. Installers write `Node:Environment = Production` and the setup
  wizard never offers Development (DEP §4, §7). Implemented in T1.19 (HST-U-048); security test S-031.

## 13. Tests

Unit: `tests/service/Watchpoint.Hosting.Tests`. Integration: `Watchpoint.IntegrationTests/Host`.

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| HST-U-001 | U | Settings defaults per OS | Empty config on Linux → `Paths:Data=/var/lib/watchpoint`; on Windows → `C:\ProgramData\Watchpoint` (OS abstraction injected) |
| HST-U-002 | U | Settings precedence | appsettings < watchpoint.json < env < command line for `Node:Name` |
| HST-U-003 | U | Invalid settings collected | `Nats:Port=0`, bad URL → validation lists both problems |
| HST-U-004 | U | Node id generated and persisted | No `Node:Id` → generated v7, written to `watchpoint.json` once; second start reads it |
| HST-U-005 | U | Phases run in order | Tasks registered out of order across phases → executed by phase then `Order` |
| HST-U-006 | U | Tasks in a phase run sequentially | Two tasks with delays (TestClock) → second starts after first completes |
| HST-U-007 | U | Failing task stops start-up | Task in phase Schema throws → later phases not run; exit code 70 requested |
| HST-U-008 | U | Readiness flips after Edge | Before Edge `/health/ready` 503; after 200 |
| HST-U-009 | U | Connections phase after readiness | Readiness true before Connections tasks start |
| HST-U-010 | U | Shutdown order descending | Shutdown tasks run Edge → … → Infrastructure |
| HST-U-011 | U | Shutdown timeout abandons slow task | Task exceeding budget → abandoned, log 1131, next tasks still run |
| HST-U-012 | U | Redaction enricher | Log with property `Password`, `apiKey` → rendered `***` |
| HST-U-013 | U | Module enricher | Logger category `Watchpoint.Registry.Internal.X` → property `Module=Registry` |
| HST-U-014 | U | Elevated process refused in Production | `IsPrivilegedProcess=true` → exit requested with log; with flag → warning only |
| HST-U-015 | U | Dev seed skipped outside Development | Production + SeedFile → not executed |
| HST-U-016 | U | Restart delay computation | n=1..8 → 1,2,4,8,16,32,60,60 s (±20 % jitter bounds) |
| HST-U-017 | U | Restart window → Failed | 11 exits within 10 min → state Failed, log 1152 |
| HST-U-018 | U | Long run resets restart count | Running 11 min then exit → restart count 1 |
| HST-U-019 | U | Readiness probe timeout → Backoff | TCP probe never succeeds within timeout → Backoff |
| HST-U-020 | U | Stop is graceful then kill | Fake process ignoring SIGTERM → killed after grace period |
| HST-U-021 | U | Output lines logged with child name | stdout "hello", stderr "oops" → Information / Warning entries with `Child` |
| HST-U-022 | U | Long lines truncated | 20 KB line → logged 8 KB + marker |
| HST-U-023 | U | NATS config generation | Settings → nats.conf content (snapshot) with loopback, store path, token from file; with `Nats:Routes`, the `cluster` block (site id as name, cluster port, routes) |
| HST-U-024 | U | NATS token file created owner-only | First start → file exists, 32 bytes entropy, permissions 0600 (Linux) |
| HST-U-025 | U | Seed document validated | Invalid seed (unknown location key) → validation error, nothing applied |
| HST-I-001 | I | Host starts with compose infrastructure | PostgreSQL + NATS containers, Development settings → `/health/ready` 200 within 30 s |
| HST-I-002 | I | Host reports not ready without database | Database unreachable → `/health/ready` 503 with reason `database`; exit 75 after 5 min (shortened via setting in test) |
| HST-I-003 | I | Management endpoints only on management port | `/metrics` on 9464 → 200; on main port → 404 |
| HST-I-004 | I | systemd notify | Run under a fake `NOTIFY_SOCKET` with `WATCHDOG_USEC=2000000` → receives `READY=1` after Edge and `WATCHDOG=1` pings |
| HST-I-005 | I | Bundled NATS starts and restarts | Real `nats-server` binary (official release archive, pinned by version and SHA-256, downloaded by the test; Linux and Windows CI jobs); version check; client with token connects, without it is refused; kill it → restarted, the same client connection recovers and the acknowledged message is still there (publishes carry a JetStream message id, so a retried publish is stored once: the stream holds exactly the two messages); shutdown leaves no process and no pid file |
| HST-I-006 | I | Children die with the host (Windows CI job, every push) | Host process with bundled NATS; kill the host only → nats-server gone within 5 s (Job Object) |
| HST-I-007 | I | Leftover cleanup (Linux) | Host process with bundled NATS killed (`SIGKILL`): nats-server and its pid file stay; next host start on the same data folder → leftover killed, log 1154, fresh server running |
| HST-I-008 | I | Dev seed creates site, users, simulator connection | Development + seed → admin can sign in; simulator devices visible via registry contract |

Added by T1.02 (state machine and platform behaviour in detail):

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| HST-U-028 | U | Start and stop lifecycle | Start → Running, pid file, log 1150; stop → `Starting, Running, Stopping, Stopped`, pid file removed, log 1153, handle removed; restart of a stopped process → `host.process.not_found` |
| HST-U-029 | U | Crash during start | Exit before ready → Backoff; not restarted 1 ms before the delay, restarted at the delay; log 1151 with code, attempt, delay |
| HST-U-030 | U | Start failure retried | Launcher throws → Backoff → next attempt runs |
| HST-U-031 | U | Stop while starting | `Starting, Stopping, Stopped`; no restart, no 1151 |
| HST-U-032 | U | Stop during Backoff or Failed | → Stopped without a process; the cancelled back-off timer starts nothing |
| HST-U-033 | U | Manual restart | From Running (three concurrent calls = one restart), Backoff (no delay, count reset) and Failed |
| HST-U-034 | U | Concurrent stop and restart calls | 16 parallel calls, 25 rounds → Stopped exactly once, only legal transitions, every child stopped once and released |
| HST-U-035 | U | Stop never hangs | Cancelled token → killed at once; unkillable child → given up after the kill timeout, log 1157 |
| HST-U-036 | U | Start errors and cancelled start | Missing executable → `host.process.executable_missing`; bad name, relative path, limits, duplicate name refused; cancelled start kills the child and frees the name |
| HST-U-037 | U | Shutdown order | `StopAllAsync` stops last started first, then refuses starts; disposing kills leftovers without grace |
| HST-U-038 | U | Chatty child, bounded memory | Blocked logger, 5,000 lines → stream read to the end, at most capacity + 1 lines kept, rest counted in 1155 |
| HST-U-039 | U | Leftover cleanup rules | Pid file + same executable → killed, 1154; reused pid, dead pid, own pid, garbage → not killed; files removed; cleanup before a start of the same name |
| HST-U-040 | U | Readiness probes | None; Tcp (retries per interval); Http (503 then 2xx); StdoutLine (timeout, then match) |
| HST-U-041 | U | Child metrics | Restart counter and state gauge per child |
| HST-U-042 | U | NATS binary location and version check | `--version` parsing; < 2.12 or unreadable → `host.nats.version_unsupported`; missing binary → `host.process.executable_missing` |
| HST-U-043 | U | Seed applied in order, once, never fatal | Section order; section without step → 1141; existing data → 1142, nothing applied; failing/throwing step and missing file → 1140, node continues |
| HST-U-044 | U | Development seed and credentials refused outside Development | Production: seed task applies nothing (1140), users step returns `host.seed.not_development`; `watchpoint.dev.json` with `Node:Environment=Production` → `Nats:Token` invalid, `PasswordDev` rejected by storage (exit 78) before any connection |
| HST-U-046 | U | Site id generated once, persisted and validated | First start: `Site:Id` generated (v7) and written back next to `Node:Id`; second start reads it; a non-v7 id fails validation |
| HST-U-047 | U | Module with invalid settings stops the start | `IdentityModule.BindSettings` with a valid context → settings; an invalid or unknown `Identity:*` key, or no `Site:Id` → `InvalidSettingsException` naming the key and code, never the value |
| HST-U-048 | U | Development refused on a production install | `Node:Environment=Development` + service host (Windows service / `INVOCATION_ID`) → exit 78; + `Paths:Data` = OS default → exit 78; console run with a custom data path → starts, 1102 at Warning |
| HST-U-049 | U | Configured lists replace the defaults | `Http:Urls`, `Management:Urls`, `Node:Roles` set in configuration → exactly the configured items (no default URL or role kept); not set → the defaults |
| HST-U-050 | U | Desktop sign-in listener | `Http:DesktopSignIn:Port` default 8444 on the hosts of the https URLs; 0 or no https URL → no listener; out of range or equal to a port of `Http:Urls` → validation error |
| HST-U-051 | U | Shutdown ends a waiting startup task | A task waiting on its token, then `ApplicationStopping` → the run ends; no later task, not ready, exit code 0 |
| HST-U-052 | U | Cause of #405 | The framework's `PhysicalFilesWatcher` throws `ArgumentOutOfRangeException` for a rename without a new name below a root with a one-character sub-folder |
| HST-U-053 | U | `watchpoint.json` reloaded | New value after an edit, a rename over the file and an atomic save |
| HST-U-054 | U | `watchpoint.json` in a folder created later | Loaded once folder and file exist |
| HST-U-055 | U | Changed `watchpoint.json` that cannot be read (T0.30) | Emptied, cut in the middle, or deleted → the settings stay, log 1106; a good file after it is loaded |
| HST-U-056 | U | Ids written in one step (T0.30) | A reader that has the file open reads all of the old one; access rights and a symbolic link stay; no temporary file left |
| HST-U-057 | U | Default database is said (T0.30) | No `Database:Databases` → log 1107; one configured → nothing |
| HST-U-045 | U | Ready line printed at once is not missed | Child whose stdout already holds the `StdoutLine` text when it starts → Running (the probe is registered before the output is read), 50 rounds |
| HST-I-009 | I | Real child process (Linux) | Own process group; 20,000 lines drained; environment, working directory, stderr; child ignoring SIGTERM with a descendant → both killed after the grace period; exit code reported |
| HST-I-010 | I | Development stack pinned and consistent | Compose images pinned by digest and equal to the test fixtures and `deploy/versions.env`; loopback ports; dev settings valid; sample seed valid |
| HST-I-011 | I | Host starts without a synchronous database connection | `Database` with `Pooling=false`: every synchronous access would be refused → host becomes ready, the seeded administrator signs in, nothing refused in its log (#369) |
| HST-I-013 | I | Address in use | Another listener on the address of `Http:Urls` → exit code 75, log 1113 with the address; no unhandled exception, no failed background service |

### 13.1 T1.01 follow-up: systemd watchdog

Unit tests in `tests/service/Watchpoint.Hosting.Tests/SystemdWatchdogTests.cs`; HST-I-004
above also covers the watchdog end to end.

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| HST-U-026 | U | Watchdog pings every half interval | `WATCHDOG_USEC=60000000` (FakeTimeProvider, fake notifier) → `WATCHDOG=1` at start, then every 30 s; none after stop |
| HST-U-027 | U | Watchdog disabled without settings or other pid | No `NOTIFY_SOCKET`, no/invalid `WATCHDOG_USEC`, or `WATCHDOG_PID` ≠ current pid → no ping; no `WATCHDOG_PID` → enabled |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.01 | §4, §5, §6, §10, §11 (host part), §12 | HST-U-001…HST-U-015, HST-U-026, HST-U-027, HST-I-001…HST-I-004 |
| T1.02 | §7, §8, §9, §11 (supervisor part) | HST-U-016…HST-U-025, HST-U-028…HST-U-045, HST-I-005…HST-I-007, HST-I-009, HST-I-010; HST-I-008 written (enabled by T1.16) |
| T1.19 | §12 (Development refused on a production install, 1102 level) | HST-U-048 |
| T3.16b | §4.1 `Http:DesktopSignIn:Port` (desktop mTLS listener) | HST-U-050 |
| T9.02d | §5.3 (shutdown during a startup task) | HST-U-051 |
| T1.10c | §5.3 (no synchronous database access at start-up) | HST-I-011, HST-I-012 |
| T0.29 | §6.1 (failed start) | HST-I-013 |
| T0.30 | §4 (reload and writing of `watchpoint.json`) | HST-U-055…HST-U-057 |
| HST-I-012 | I | Requests refused until the sessions are loaded | `wp_identity.sessions` locked during the start → API with a token (`api.node.not_ready`, `Retry-After: 5`; the opening of a page: no body) and `/health/ready` answer 503; lock released → ready, the token is refused with 401 |

Note: HST-I-008 needs IRT, C-SIM and IDN; it is implemented in T1.02 but enabled when those
tasks are merged (marked `[Trait("requires","T1.16,T1.17,T1.18")]`). T1.17 and T1.18 are merged; what is
missing is T1.16 (connection manager) together with the seed steps for site, locations and tags (REG) and for
connections and import (IRT); the Registry module is already in the catalogue. **T1.16 enabled it** (seed steps, the
simulator staged as a builtin package signed with a development key, the host started with its own NATS server).
