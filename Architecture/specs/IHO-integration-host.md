# IHO — Isolated and Remote Integration Hosts

| | |
|---|---|
| Spec id | IHO |
| Projects | `src/service/Watchpoint.Integrations.Hosting` (node side), `src/service/Watchpoint.IntegrationHost` (host process), `schemas/proto/integration_host.proto` |
| Milestone | M4 |
| Tasks | T4.01 (§4–§6.1), T4.01b (§5.4, §6.2–§6.4), T4.01c (§7), T4.02 (§8–§10) |
| Design docs | [Integrations §6](../../docs/modules/integrations.md#6-integration-hosts-and-isolation), [Security](../../docs/operations/security.md) |
| Spike | T0.11 decision record (latency and crash behaviour; numbers below are the targets it must confirm) |

## 1. Purpose and scope

Run connectors **outside the node process** with the same connector code:

- **Isolated host**: a child process `watchpoint-integration-host` on the node's machine, talking
  to the node over gRPC on a named pipe (Windows) or Unix domain socket (Linux). A crash or hang
  kills only that host.
- **Remote host**: the same program installed on another machine, paired once, connecting
  **outbound** to the cluster over mTLS gRPC, buffering observations while the WAN is down.

Both implement IRT's `IConnectionHost` (§4). The in-process host (IRT) stays the default for
packages declared `inProcessAllowed`.

Not in scope: cluster placement of connections on nodes (CLU, M9 — this spec handles a remote
host's link to "the cluster" through an address list), script host (SCR, M8 — reuses the process
supervisor of §6).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, IRT (connection runtime, package cache, context services), INT (Abstractions), SEC (site CA, secrets, `IssueFromCsrAsync` added by T4.02), PIP (sink ingest), STO (host registry), AUD, Grpc.AspNetCore / Grpc.Net.Client (Apache-2.0), Google.Protobuf (BSD-3), Microsoft.Data.Sqlite (MIT, remote buffer) | IRT (host modes), UIF (*Integrations → Hosts*), HLT (host health), CLU (M9 host failover), SCR (process supervisor reuse), DEP (remote host installer, M11) |

## 3. Layout

```
schemas/proto/values.proto                     package watchpoint.values.v1 (WpValue, errors; shared with SCR)
schemas/proto/integration_host.proto           package watchpoint.host.v1
schemas/proto/descriptors/integration_host.pb  published descriptor set: compatibility baseline (IHO-U-002, schemas/proto/README.md)
Watchpoint.Kernel.Protobuf/                    values.proto messages + WpValueProto / ErrorProto conversions
Watchpoint.Integrations.Loading/               shared by IRT and the host: PackageLoadContext, SharedAssemblies, ConnectorClass,
                                               ConnectorFeatures (+ IReportedFeatures), ConnectorContext and its local services
                                               (scheduler, gate, HTTP, redaction), UdpDispatcher (T4.01c: shared by IRT and the host), integration_host.proto
                                               messages + HostProtocol/ModelProto.cs
Watchpoint.Integrations.Hosting/               (node side, a module referenced by the node)
├── Contracts/IIsolatedHosts.cs (IsolatedConnectorSpec, IsolationGrouping, IsolationGroups), HostingOptions.cs (+ HostingErrors),
│             IIsolatedHostDirectory.cs (T4.01c: IsolatedHostSnapshot, HostIds), HostingServiceCollectionExtensions.cs
├── Internal/
│   ├── Isolated/IsolatedHostManager.cs (hosts per group key, accept/refuse sessions), HostLauncher.cs (ProcessHostLauncher)
│   ├── Protocol/HostLinkServer.cs (Kestrel on the local socket/pipe), HostLinkService.cs (gRPC), NodeHostSession.cs,
│   │            RemoteConnector.cs (node-side proxy of one connector instance)
│   └── (T4.01b: ProcessSupervisor, ResourceLimiter; T4.02: Remote/)
└── HostingLog.cs                              event ids 1950–1999
Watchpoint.Integrations/                       (IRT) T4.01c host registry: Contracts/IHostRegistry.cs, HostEndpoints.cs,
                                               Internal/Hosting/HostRegistry.cs, Internal/Storage/HostStorage.cs, Live/HostsTopic.cs
                                               (IRT owns wp_integrations and references Api and Storage; Hosting references neither)
Watchpoint.IntegrationHost/                    (the host program; console app; remote service/pairing modes: T4.02)
├── Program.cs                                 --isolated --host-id <id> --endpoint <socket|pipe> (token in WATCHPOINT_HOST_TOKEN)
├── HostSession.cs                             Hello, requests, cancellation, status, shutdown
├── HostedInstance.cs, PackageContexts.cs      one connector instance; refcounted package load contexts
├── Context/ (ObservationBatcher, HostSink, HostDeviceMap, HostStore, HostSecrets, HostMetrics, HostLogging, HostInbound)
└── IntegrationHost.Deploy.targets             imported by the node: copies the host's complete build output to integration-host/
```

The host references `Watchpoint.Integration.Abstractions`, `Watchpoint.Integration.Sdk`,
`Watchpoint.Integrations.Loading` (package loading extracted from IRT by T4.01), `Watchpoint.Kernel` and
`Watchpoint.Kernel.Protobuf`; no web stack and no node module (assembly reference rule IHO-U-001; ARCH-3
exempts the shared Loading library). The node deploys the host in its own folder `integration-host/` with
its own `deps.json` and dependencies: the node runs on the ASP.NET Core shared framework, the host does not,
so the host program cannot run from the node's folder.

## 4. Host resolution in IRT

IRT keeps its `IConnectionHost` contract (`Create(Connection) → Result<HostedConnector>`), extended by T4.01
with `bool Supports(HostMode mode)`. Hosts present in the node:

| `HostMode` | `IConnectionHost` | Module |
|---|---|---|
| `InProcess` | `InProcessHost` (package load context in the node) | IRT |
| `Isolated` | `IsolatedHost` → `IIsolatedHosts.CreateConnector(IsolatedConnectorSpec)` | IRT, registered when the Hosting module is |
| `Remote` | — (T4.02) | |

`ConnectionHostRouter` picks the host that supports the connection's `HostMode`; none → `irt.host.unavailable`.

```csharp
public interface IIsolatedHosts   // Watchpoint.Integrations.Hosting.Contracts
{
    IConnector CreateConnector(IsolatedConnectorSpec spec);
}

public sealed record IsolatedConnectorSpec(Guid ConnectionId, string PackageId, string PackageVersion, string PackageDir,
    string ConnectorClass, JsonElement Settings, IReadOnlyList<string> SecretFields, IReadOnlySet<string> Permissions)
{
    public DateTimeOffset? ProtocolTraceUntil { get; init; }
}
```

The connector returned is a **proxy** (`RemoteConnector`): it implements `IConnector` and every optional
feature interface, forwards each call as a request (§5.2) to its instance in the host chosen by the
connection's group key (§6.1), and implements `IReportedFeatures`: the feature set the host reported after
`Initialize` (names of the feature interfaces the real connector implements, plus `ConnectorBase`). IRT tests
features through `ConnectorFeatures.Has<T>(connector)`, never with `is`, so a proxy behaves as the connector
behind it (IHO-U-027). `ConnectionRuntime` drives the proxy exactly as an in-process connector: IRT builds the
same node-side context (sink, device map, store, secrets, health, metrics, logging) and the proxy bridges it
(§5.3); scheduling, request gate, HTTP client and time run **inside the host** (they need no node state).

Each proxy is one **instance** (`instance_id`, a new GUID): a connection's test instance and its running
instance coexist in the same host.

Default `HostMode` of a new connection (or of a test without a connection) when isolated hosts are present:
`Isolated` for `isolatedRecommended` and `isolatedRequired` packages, and for development-signed packages
([ADR-003](../decisions/ADR-003-connector-isolation.md); T4.01c, once inbound endpoints work in isolated hosts and
commands are verified end to end through them, IHO-I-007); `InProcess` for other `inProcessAllowed` ones; without
isolated hosts, `InProcess`. Builtin packages are development-signed in development builds, so development and
end-to-end connections run in isolated hosts unless a test asks for `hostMode: inProcess`.
`isolatedRequired` packages refuse `InProcess` (`irt.connection.isolation_required`, unchanged). IHO-U-026.

## 5. Protocol (`integration_host.proto`)

### 5.1 Shape

The **host is always the gRPC client** (isolated and remote alike); the node exposes
`HostLink` on a local pipe/socket (isolated) and on the node's TLS port `wss`-free HTTP/2
endpoint `/watchpoint.host.v1.HostLink/*` (remote, mTLS required).

```proto
service HostLink {
  rpc Session(stream HostToNode) returns (stream NodeToHost);   // one per host, multiplexed
  rpc FetchPackage(FetchPackageRequest) returns (stream PackageChunk);  // 1 MiB chunks, sha256 checked
}

message HostToNode {
  uint64 seq = 1;                   // per session, monotonic
  oneof body {
    Hello hello = 10;               // first message: host id, version, kind, os/arch, session token or resume
    Reply reply = 11;               // reply to a NodeToHost request (correlation id)
    ObservationBatch observations = 12;   // properties, events, health, inventory changes, with buffer sequence numbers
    HealthReport health = 13;       // ConnectionStatus per connection
    LogBatch logs = 14;             // structured log events (already redacted in the host)
    MetricBatch metrics = 15;
    ContextRequest context = 16;    // secrets get, store get/set/delete, flush, inbound registration
    HostStatus status = 17;         // CPU, memory, connections, buffer usage (every 10 s)
  }
}
message NodeToHost {
  uint64 seq = 1;
  oneof body {
    Welcome welcome = 10;           // session id, resume accepted?, node time, limits, last acked observation seq
    Request request = 11;           // start/stop/describe/test/execute/refresh/diagnostic for a connection
    ContextReply context_reply = 12;
    ObservationAck ack = 13;        // highest observation seq durable in the event log
    DeviceMapUpdate device_map = 14; // full on start, then deltas
    InboundCall inbound = 15;       // forwarded inbound HTTP request (§5.3)
    Shutdown shutdown = 16;
  }
}
```

Every routed message (request, observation, health, log, metric, context request, device map) carries the
`instance_id` of the connector instance (§4). `Hello` → `Welcome` is the handshake: the node checks the host
id and its one-time token (constant-time compare, then forgotten; a wrong, reused or unknown one →
`Welcome{accepted=false, refusal=iho.session.refused}`), negotiates the highest protocol version both speak
(none → `iho.protocol.version_unsupported`) and sends its limits (`max_batch_items`, `log_events_per_second`,
`status_interval_seconds`). A refused host exits with code 3; a lost link, code 4; a shutdown, 0.

Values (`WpValue`) are the `watchpoint.values.v1.Value` `oneof` of `values.proto` (bool, sint64 int, decimal
as invariant string, enum code, string, timestamp in µs since the epoch, duration in ticks, geo, list,
structured as JSON); errors travel as `ErrorValue` (code, kind, args, field errors). Conversions:
`Watchpoint.Kernel.Protobuf` (`WpValueProto`, `ErrorProto`), shared with SCR later. Timestamps are µs: a
sub-µs part is dropped. Round-trip test IHO-U-005 over every `WpValue` kind.

`integration_host.proto` only grows: never renumber, retype or remove a field, message or enum value
(reserve instead). IHO-U-002 compares the current descriptors with the published one in
`schemas/proto/descriptors/`.

### 5.2 Requests and timeouts

| Request (`Request.kind`) | Node timeout | Notes |
|---|---|---|
| `initialize` (spec, settings, secret field ids, device map) | 30 s | Host loads the package (load contexts shared per package version) and calls `InitializeAsync`; reply carries the result and the feature set |
| `start` | 30 s | |
| `stop` | 20 s | INT gives 15 s |
| `dispose` | 20 s | Host disposes the instance and releases its load context |
| `describe`, `discover` | 5 min | |
| `test` | 45 s | IRT tests with a separate instance |
| `execute`, `execute_batch` | command deadline + 5 s | At the deadline the node sends `Request{cancel=id}`; a deadline already past cancels at once |
| `refresh`, `catch_up`, `diagnostics`, `run_diagnostic`, `lookup`, `get_time`, `set_time_us` | 60 s | |

Replies are correlated by request id, in any order. The host sends a reply only once every observation reported
before it is acknowledged, so what a call reported (a refresh, a stop, a command's effects) reaches the node
before the call returns, as in-process. A reply that does not come in time fails the call
(`iho.link.timeout`, `FailureCategory.Timeout`) and the host is asked to cancel the request. A cancelled
request replies `iho.request.cancelled` (the caller sees `OperationCanceledException`); a connector exception
replies `iho.connector.fault` with its masked text; a feature the connector lacks, `iho.feature.not_implemented`.

Lost replies (link drop) → the node treats the request as failed with
`FailureCategory.ConnectionDown` (`iho.link.lost`; a command result `Failed(ConnectionDown, hostLink)`),
and reports the connection `Disconnected` (`hostRestarted`); commands may have been executed: CMD marks them
`Unverified` if not observed (CMD rules), never re-sends automatically (IHO-U-014).

### 5.3 Bridged context services

| Service | Bridge |
|---|---|
| Sink | Host buffers reports of all its instances in one queue (same S1–S6 rules; at most 100 000, the oldest dropped beyond); sends an `ObservationBatch` as soon as the previous one is acknowledged, with what has accumulated (≤ `max_batch_items`, 500; no fixed time window: [ADR-003](../decisions/ADR-003-connector-isolation.md)); node ingests each item through its instance's IRT sink, flushes those sinks, then sends `ObservationAck(batch, counts per instance)` (accepted, rejected, unknown devices — S3). `FlushAsync` in the host completes when everything reported before it is acknowledged, with the instance's counts |
| Device map | Node pushes full map at start, deltas on `Changed` |
| Store | `ContextRequest store.get/set/delete` → node `IConnectionStore` (authoritative, replicated) |
| Secrets | `ContextRequest secret_get(fieldId)` → node checks the field id is declared for that connection (else `iho.secret.undeclared`, event 1959; the connector gets `UnauthorizedAccessException`), returns the value **only over the link** (local socket/pipe for isolated hosts; mTLS for remote); the host copies it into the `ConnectorSecret` and clears the received bytes; never cached longer than the `Use*` call. The host masks every secret value read in its logs |
| Health, metrics, logging | Streamed; node re-emits through the connection's context (its tags, category `Watchpoint.Connector.<packageId>`). Log text is masked in the host; events are capped at `log_events_per_second` (200) per instance and second; the next event shipped carries the count dropped (event 1958) |
| Inbound HTTP (T4.01c) | The connector's `RegisterHttpAsync` in the host sends `ContextRequest inbound_register` (path, auth as JSON); the node registers the route with its own `InboundRouter` (`https://<node>/integrations/<connectionId>/<path>`) and replies with the address, or `iho.inbound.path_in_use` / `iho.inbound.refused`. The node authenticates as declared (secrets never leave the node), forwards each call as `InboundCall` (method, path, query, headers, body, remote address) and waits ≤ `InboundTimeout` (30 s) for `InboundReply` (status, body, content type): none in time → 504, link down → 502, no session → 503. Routes are dropped when the link is lost or the instance disposed; the re-initialized instance registers them again. `inbound_unregister` removes one |
| Inbound TCP/UDP (T4.01c) | Isolated: listener runs in the host process (port declared by manifest). Remote: listener runs on the **remote machine** (that is the point of running near the devices) |
| Scheduler, gate, HTTP, time | Local to the host |

### 5.4 Sessions and resume

- `Welcome` gives the host a resume token (32 random bytes). `Hello` carries `resumeToken` and `lastNodeSeq`
  when reconnecting; the host retries every second. Within 2 minutes (isolated) or `Hosts:ResumeWindow`
  (remote, default 24 h) the node resumes: running connections keep running in the host; the node re-sends what
  it wrote after `lastNodeSeq` (it keeps its last 4096 messages, requests excepted); un-acked observations are
  re-sent from the host's buffer (a batch already ingested is ignored); requests outstanding at the drop are
  failed (§5.2) and the connections report `Disconnected` (`hostRestarted`) until they are back.
- A wrong token is refused (`iho.session.refused`). When the node no longer has what the host missed, or after a
  node restart, the node accepts with `Welcome{resumed=false}` and a new session: the host stops its instances
  and every connection assigned to that host is initialized again from scratch.
- A host that does not come back within the window is killed (`linkLost`) and restarted (§6.2). A link drop
  never ends the session by itself: only a shutdown or the window does. IHO-U-015.

## 6. Isolated hosts (T4.01, T4.01b)

### 6.1 Grouping

```csharp
public enum IsolationGrouping { PerPackage /* default */, PerConnection, Named }
```

Connection settings `isolationGroup` (`perPackage`, default, → key `pkg:<packageId>@<version>`;
`perConnection` → `conn:<connectionId>`; `named` → `grp:<isolationGroupName>`, trimmed; `named` without a
name, or an unknown value, → `perPackage`); packages whose manifest says `hostArchitecture: x86` get `|x86`
after their key (an x86 host never shares a process with x64 instances). One host process per key, started on
first use (IHO-U-016), supervised (§6.2), stopped `Hosts:Isolated:IdleStopDelay` (60 s) after its last
instance is disposed.

### 6.2 Process supervisor (`IsolatedHost`, Watchpoint.Integrations.Hosting)

One state machine per group key (`Stopped`, `Starting`, `Ready`, `Backoff`, `Faulted`, `Stopping`). It does
not reuse HST's `Supervisor` (§7 of HST): readiness is the `Hello` handshake, liveness the `HostStatus`
heartbeat, the crash loop has a cooldown retry, and hosts come and go with their groups.

- Start: `integration-host/Watchpoint.IntegrationHost[.exe] --isolated --host-id <id> --endpoint <socket|pipe>`
  under the node's folder (`Hosts:Isolated:HostProgram`), the one-time token (32 random bytes, single use,
  a new one per start) in its environment only (endpoint ACL: service account only). Architecture variant: a
  package declaring `hostArchitecture: x86` runs in the x86 build, `integration-host-x86/`
  (`Hosts:Isolated:HostProgramX86`), Windows only; elsewhere its start fails (`iho.host.start_failed`).
- Readiness: `Hello` within 15 s (`Hosts:Isolated:ReadyTimeout`), else kill and count a failure.
- Liveness (while instances are attached): `HostStatus` every 10 s; missing for 30 s
  (`Hosts:Isolated:LivenessTimeout`) → host **hung** → kill (process tree) → restart. The heartbeat does not see
  a hung connector thread ([ADR-003](../decisions/ADR-003-connector-isolation.md)): 3 consecutive request
  timeouts (§5.2) of an instance, or a `stop` timeout, also kill the host (event 1953).
- Restart policy (only while instances are attached; a host without instances stays stopped until next use):
  delays 1, 2, 4, 8, 16, 32, 60 s; **crash loop** = 5 failures in 10 min (`Hosts:CrashLoop:*`) → host
  `Faulted` for 10 min (connections `Faulted` with reason `irt.host.crash_loop`), system event
  `integrations.hostCrashLoop` (`host`, `group`, `cooldownSeconds`; severity Fault, alarm-able), then one retry
  (failing again → `Faulted` at once); manual restart (`Restart()`, the API with T4.01c).
- Crash: exit code, reason and last 200 lines of stderr in the host's event timeline (last 200 events: `starting`,
  `startFailed`, `ready`, `readyTimeout`, `hung`, `linkLost`, `resumed`, `exited`, `restartScheduled`,
  `crashLoop`, `idleStop`, `stopped`; observers: `IHostObserver`). Connections report `Disconnected`
  (`hostRestarted`) and initialize (and start) themselves again once the host is back.
- Service stop: `Shutdown` → host stops connections (`ShutdownGrace`, 20 s) → exits; killed 10 s later.

### 6.3 Resource limits

| Setting (per group, defaults from manifest `limits`) | Windows | Linux |
|---|---|---|
| `memoryLimitMb` (default 1024) | Job Object `JOB_OBJECT_LIMIT_PROCESS_MEMORY` + kill on job close | cgroup v2 `memory.max` in `<root>/wp-host-<id>`; `<root>` is `Hosts:Isolated:CgroupRoot`, else the service's own cgroup, and must be delegated with the memory controller available to its children |
| `cpuWeight` (default normal) | Process priority class (BelowNormal for `low`) | cgroup `cpu.weight` 50 / 100 (priority class without the cpu controller) |
| Exceeding memory | Allocation fails → the host ends → counted as a crash with reason `memoryLimit` | Killed by the kernel (`oom_kill` in `memory.events`) → same |

Fallback (no Job Object, no usable cgroup v2): the .NET managed heap hard limit (`DOTNET_GCHeapHardLimit`) at
`memoryLimitMb`, process priority for CPU, warning 1955. `RLIMIT_AS` is not used: the .NET GC reserves far more
address space than it uses. A host that gets an `OutOfMemoryException` while serving a request fails fast; its
stderr makes the exit reason `memoryLimit`. The limiter is chosen at start-up by capability probe (Job Object,
cgroup v2, fallback) and shown in host details; limits that cannot be applied to one host are logged (1968) and
the host runs without them. Instances sharing a host get the largest memory limit and `low` CPU only if all are
`low`. IHO-U-024, IHO-I-004.

### 6.4 Performance targets (confirmed on Linux by spike T0.11, [ADR-003](../decisions/ADR-003-connector-isolation.md))

| Metric | Target | Spike (Linux x64, 4 vCPU) |
|---|---|---|
| Observation throughput per isolated host | ≥ 50,000 property reports/s | 2.0–2.4 M/s |
| Added latency report → event log (p99) | ≤ 5 ms over in-process | +2.8 to +4.0 ms |
| Command round-trip overhead | ≤ 2 ms | p99 0.25 ms |
| Host start to Ready | ≤ 2 s (excluding package load) | 150 ms median |
| Idle memory of an empty host | ≤ 60 MB | 46 MB (spike host) |

Windows was not measured: T4.01 re-runs `tools/spikes/ConnectorIsolation` on the reference Windows
machine before fixing the Windows transport (named pipe or Unix domain socket).

## 7. Host registry and API (T4.01c)

```csharp
public sealed record HostInfo(HostId Id, HostKind Kind, LocalizedName Name, HostState State, string? Version, string? Os, string? Arch,
    string? Machine, DateTimeOffset? LastSeen, IReadOnlyList<ConnectionId> Connections, HostResourceStatus? Resources,
    string? IsolationGroupKey /* isolated */, HostId? BackupHost /* remote */, bool Enabled)
{
    public long RowVersion { get; init; }   // ETag of PATCH
    public int Restarts { get; init; }      // since the node started
}

public sealed record HostResourceStatus(double CpuPercent, long WorkingSetBytes, long ManagedBytes, int Threads, long BufferedObservations,
    int MemoryLimitMb, string Limiter);     // last Status of the host (§5.1) and its limits (§6.3)
public sealed record HostTimelineEntry(DateTimeOffset At, string Kind, string Detail) { int? ExitCode; IReadOnlyList<string> StderrTail; }
public sealed record HostUpdate(LocalizedName? Name, bool? Enabled);

public interface IHostRegistry           // Watchpoint.Integrations.Contracts
{
    IReadOnlyList<HostInfo> All { get; }
    Result<HostInfo> Get(HostId id);
    event Action<HostInfo>? Changed;
    Task<Result> RestartAsync(HostId id, UserId actor, CancellationToken ct);      // isolated: kill+start; remote: Shutdown(restart)
    Task<Result> SetEnabledAsync(HostId id, bool enabled, UserId actor, CancellationToken ct);
    Task<Result<HostInfo>> UpdateAsync(HostId id, HostUpdate update, long? expectedVersion, UserId actor, CancellationToken ct);
    Task<Result<IReadOnlyList<HostTimelineEntry>>> TimelineAsync(HostId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}
```

- **Source**: the isolated hosts of the node come from `IIsolatedHostDirectory` (Hosting; snapshots, `Restart`,
  `SetEnabled`); what they report (timeline events, status) reaches the registry through an `IHostObserver` feed (a
  queue: observers must not block). The registry stores a host the first time it reports; its timeline events are
  appended to `host_events` as they come and kept 30 days (purged daily). The registry is loaded by a startup task
  (`IHostRegistryStartup`, phase Catalogue) before connections start.
- **Ids**: an isolated host's id is stable: UUIDv5 of the machine name and the group key (§6.1), so its name, enabled
  flag and timeline survive node restarts. Isolated hosts of other machines (other cluster nodes) are not listed.
- **Disable**: a disabled isolated host is stopped and is not started again; its connections are `Faulted` with
  reason `irt.host.disabled` until it is enabled; restart is refused (`iho.host.disabled`). The setting is stored and
  applied at node start before any connection starts. Enabling starts it again when it has connections.
- **Name**: defaults to the group key; renaming needs `If-Match` with the row version (`common.version.conflict`).
- T4.02 adds remote hosts (pairing, certificate, `backupHost`); until then `backupHost` in PATCH is refused for
  isolated hosts.

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/hosts` / `{id}` | `config.integrations.view` | Hosts with state, resources, connections (`hostVersion` is the host program's version, `version` the row version) |
| `POST /api/v1/hosts/{id}/restart` | `config.integrations.operate` | 202 with the host; desktop client (configuration endpoint) |
| `PATCH /api/v1/hosts/{id}` | `config.integrations.edit` | name, enabled, backup host (T4.02); `If-Match`; desktop client |
| `DELETE /api/v1/hosts/{id}` | `config.integrations.edit` | Remote only (T4.02); refused while connections assigned (`iho.host.in_use`); revokes certificate |
| `POST /api/v1/hosts/pairing-codes` | `config.integrations.edit` | Remote pairing code (§8, T4.02); desktop client |
| `POST /api/v1/hosts/pair` | anonymous | A remote host pairs with a code and a CSR (§8, T4.02) |
| `GET /api/v1/hosts/{id}/timeline?from&to` | `config.integrations.view` | Starts, crashes, link drops, restarts and enable changes (default: the last 24 h) |

Live topic `hosts` (`config.integrations.view`; filter `{}` or `{ "ids": [...] }`): snapshot then one delta per change
(id, state, enabled, connection count, CPU, working set, memory limit, restarts, last seen). Data `wp_integrations.hosts`
(id, kind, name jsonb, enabled, machine, os, arch, version, cert_thumbprint, cert_not_after, backup_host,
isolation_group_key, last_seen, row_version; T4.02: cert_previous_thumbprint), `host_events` (host_id, at, kind, details jsonb),
`host_pairing_codes` (code_hash, host_id, name, expected_machine, created_by, created_at, expires_at, failed_attempts, used_at)
and `revoked_host_certificates` (thumbprint, host_id, revoked_at, not_after). Logs: IRT 1890–1898
(the registry is in `Watchpoint.Integrations`).

## 8. Remote hosts: pairing (T4.02)

1. Configurator creates a pairing code (`POST /api/v1/hosts/pairing-codes { name?, expectedMachine? }` → 201
   `{ code, hostId, expiresAt }`): 10 characters Crockford base32 (50 random bits) + Crockford mod-37 check character,
   shown as `XXXXX-XXXXX-C` (`PairingCode`, Loading: shared with the host program). Valid `Hosts:PairingCodeLifetime`
   (15 min), single use, bound to an optional name and expected machine name; the host id is allocated with the code.
   The node stores only the SHA-256 of the normalised code (`wp_integrations.host_pairing_codes`); the code is
   returned once and never logged. Audit `integrations.hostPairingCodeCreated` (expected machine, expiry).
2. On the remote machine: `watchpoint-integration-host pair <code> https://<cluster-address>`.
   The host shows the site CA fingerprint fetched from the address (`GET /api/v1/system/ca`) and asks for confirmation
   (or `--ca-fingerprint` for unattended installs; mismatch aborts). The pair request then requires the server
   certificate to chain to the confirmed CA or to the OS trust store (customer certificate), and the returned CA must
   have the confirmed fingerprint.
3. Host generates an ECDSA P-256 key (stored with DPAPI machine scope on Windows / file `0600`
   owned by the host service user on Linux), sends `{ code, csr, machine, os, arch, hostVersion }` to
   `POST /api/v1/hosts/pair` (anonymous, body ≤ 16 KiB). Limits: 10 requests per minute per client address
   (429 `iho.pairing.rate_limited`, `Retry-After`); a request refused with a **valid** code (machine not the expected
   one, CSR unusable) counts against that code, and the 5th refusal burns it. Input is normalised (case, separators,
   `I`/`L`→`1`, `O`→`0`) and a wrong check character is refused before any lookup. Unknown, used or burnt codes →
   `iho.pairing.code_invalid`; expired → `iho.pairing.code_expired`. Refusals are logged (1894) and audited
   (`integrations.hostPaired`, outcome failure).
4. Node validates the code → `SEC.IssueFromCsrAsync(csr, spec{ CN = host id, usage Client, validity
   1 year })` (only the CSR's public key is used) → consumes the code atomically (of two concurrent requests one
   wins) → returns `{ hostId, certificate, caCertificate, addresses }` (addresses: `Hosts:Remote:PublicAddresses`, else
   `https://<machine>:<port>` of each `Hosts:Remote:Urls` listener) → host stored as `Remote`, state `Unavailable`
   until the first session, with its certificate thumbprint and end; audit `integrations.hostPaired`, log 1893.
5. Certificates renew automatically at 2/3 of validity over the existing session (`RenewCertificate`
   request carrying a new CSR). The node keeps the previous thumbprint until the host's first handshake with the new
   certificate.

`RemoteHostAuthenticator`: TLS client certificate must chain to the site CA, have a host id CN
known, enabled and not revoked (revocation list = deleted hosts, checked per handshake).

## 9. Remote hosts: packages and placement (T4.02)

- Packages are **pushed by request**: on `StartConnection`, if the host's cache lacks
  `(id, version, sha256)`, it calls `FetchPackage` and verifies the signature **again** locally
  with the same trusted keys (embedded at build time + site keys sent in `Welcome`). Cache keeps
  the last 3 versions per package.
- A connection with `HostMode = Remote` names `HostId`; optional **backup host**: if the primary
  is `Unavailable` for `Hosts:FailoverDelay` (default 2 min) the connection starts on the backup
  host; it moves back only manually (avoids flapping). Store state is node-side so cursors
  survive the move.
- Remote hosts connect to the first reachable address in their list (cluster nodes in M9;
  single node before) with 5 s connect timeout and backoff 1…60 s.

## 10. Remote hosts: buffering (T4.02)

- `ObservationBuffer` (SQLite WAL in `<hostData>/buffer.db`): every observation batch is written
  before being sent; deleted when acked.
- Limits `Hosts:BufferMaxMb` (default 512) and `BufferMaxAge` (default 7 days). When full:
  property reports are **coalesced latest-per-(device, path)** (older values for the same path
  are dropped and counted), events are kept until the age limit; oldest events dropped first
  beyond it with a counter reported at reconnect (`bufferDropped`), shown as a warning in host
  details and a system event.
- While the link is down, connectors keep running (the host is autonomous): commands are
  impossible (node unreachable) and `FlushAsync` in the host completes when data is **in the
  buffer** (durable locally) — so S4 (flush before cursor) still holds.
- On reconnect: replay in sequence order at up to 20,000 observations/s; observations keep their
  `sourceTime` (the buffered time when the connector gave none), so histories are complete and
  ordered by source time; STA applies its normal rule (older observations do not overwrite newer
  values) so states converge to the latest values. Replayed events older than
  `Hosts:ReplayAlarmCutoff` (default 15 min) are flagged `replayed` in their payload metadata
  and ALM does not raise new event-type alarms for them (they appear in the event journal;
  ALM §5, test ALM-U-126).

## 11. Settings

| Key | Default |
|---|---|
| `Hosts:Isolated:ReadyTimeout` / `LivenessTimeout` | 15 s / 30 s |
| `Hosts:Isolated:HostProgramX86` | empty: `integration-host-x86/Watchpoint.IntegrationHost.exe` under the node's folder (Windows) |
| `Hosts:Isolated:CgroupRoot` | empty: the service's own cgroup v2 (Linux) |
| `Hosts:Isolated:Endpoint` | empty: a socket `wp-hostlink-<pid>-<random>.sock` in the temp folder (Linux, macOS, mode 0600) or a pipe `watchpoint-hostlink-<pid>-<random>` of the current user (Windows) |
| `Hosts:Isolated:HostProgram` | empty: `integration-host/Watchpoint.IntegrationHost[.exe]` under the node's folder; a `.dll` runs with the current `dotnet` |
| `Hosts:Isolated:IdleStopDelay` | 60 s |
| `Hosts:CrashLoop:Count` / `Window` / `Cooldown` | 5 / 10 min / 10 min |
| `Hosts:ResumeWindow` (remote) | 24 h |
| `Hosts:FailoverDelay` | 2 min |
| `Hosts:BufferMaxMb` / `BufferMaxAge` | 512 / 7 days |
| `Hosts:ReplayAlarmCutoff` | 15 min |
| `Hosts:PairingCodeLifetime` | 15 min |

## 12. Errors

`iho.host.not_found`, `iho.host.unavailable`, `iho.host.in_use`, `iho.host.crash_loop`,
`iho.host.start_failed`, `iho.pairing.code_invalid`, `iho.pairing.code_expired`,
`iho.pairing.rate_limited`, `iho.package.transfer_failed`, `iho.package.signature_invalid`,
`iho.protocol.version_unsupported`, `iho.session.refused`, `iho.link.timeout`, `iho.link.lost`,
`iho.secret.undeclared`, `iho.host.disabled` (restart of a disabled host; its connections fault with `irt.host.disabled`).
Inbound HTTP forwarding (§5.3): `iho.inbound.path_in_use`, `iho.inbound.refused`. Host replies (§5.2): `iho.request.cancelled`, `iho.connector.fault`,
`iho.feature.not_implemented`, `iho.instance.exists`, `iho.instance.not_found`, `iho.instance.not_initialized`.
Context requests a node cannot serve: `iho.context.unknown` (kind unknown to this node), `iho.context.failed` (store
failure without a code of its own; store limits keep `irt.store.limit`).

## 13. Observability

| EventId | Level | Message |
|---|---|---|
| 1950 | Information | Host {HostId} ({Kind}) ready, version {Version}, pid {Pid} |
| 1951 | Warning | Host {HostId} exited with code {ExitCode} ({Reason}); restart in {Delay} |
| 1952 | Error | Host {HostId} crash loop; faulted for {Cooldown} |
| 1953 | Warning | Host {HostId} hung ({Reason}); killing |
| 1955 | Warning | Resource limiter {Limiter} unavailable; using {Fallback} |
| 1956 | Information | Host {HostId} session {SessionId} ended |
| 1957 | Warning | Host session refused for host {HostId}: {Code} |
| 1958 | Warning | Connection {ConnectionId}: {Count} log events dropped by the host's rate cap |
| 1959 | Warning | Connection {ConnectionId} asked for undeclared secret field {Field}; refused |
| 1961 | Information | Remote host {HostId} session {Resumed} from {Address} |
| 1962 | Warning | Remote host {HostId} link lost |
| 1963 | Warning | Remote host {HostId} dropped {Count} buffered observations |
| 1964 | Information | Host {HostId} starting for group {GroupKey} |
| 1965 | Debug | Host {HostId}: ignored message {Kind} |
| 1966 | Information | Host link listening on {Endpoint} |
| 1967 | Warning | Host {HostId}: a host observer failed |
| 1968 | Warning | Host {HostId}: limits not applied by {Limiter}: {Reason} |
| 1969 | Warning | Host {HostId}: system event {Kind} not published |
| 1971 | Warning | Remote host link refused a client certificate from {Address}: {Reason} (subject {Subject}, thumbprint {Thumbprint}) |
| 1972 | Warning | Remote host link: server certificate not renewed; keeping the current one |
| 1973 | Error | Remote host link cannot listen on {Urls}; remote hosts cannot connect to this node |

Metrics: `watchpoint.hosts.state` (gauge per host), `watchpoint.hosts.restarts` (counter),
`watchpoint.hosts.link.rtt` (histogram), `watchpoint.hosts.buffer.bytes` (gauge),
`watchpoint.hosts.observations` (counter).

## 14. Security

- Pipe/socket restricted to the service account; one-time start token; isolated hosts run under
  the same service account (v1) — a separate low-privilege account is a later option.
- Remote: mTLS only, TLS 1.3, site-CA client certificates, revocation on delete, pairing codes
  single-use with attempt limits, CA fingerprint confirmation.
- Secrets travel only on demand over the encrypted link and are never written to the host's disk
  (buffer excludes them; test IHO-U-044).
- Packages re-verified on the remote host; a host never executes unsigned code (dev-signed
  allowed only when the site allows dev packages).

## 15. Tests

Unit tests use an in-memory gRPC transport (`Grpc.Net.Client` with `TestServer`) and the
`FakeConnector` from `Watchpoint.Integration.Testing`.

| Id | Layer | Test |
|---|---|---|
| IHO-U-001 | U | Architecture: host project references only Abstractions, Sdk, Loading, Kernel (+ Protobuf); Loading no node module |
| IHO-U-002 | U | Proto backward compatibility: field numbers unchanged vs committed descriptor (buf breaking-style check) |
| IHO-U-003 | U | Hello/Welcome handshake, version negotiation, unsupported version refused |
| IHO-U-004 | U | Request/reply correlation, timeouts per request kind |
| IHO-U-005 | U | WpValue protobuf round trip for every kind (incl. decimal precision, timestamps µs) |
| IHO-U-006 | U | Observation batching (one batch in flight, ≤ 500 items, bounded buffer) and ack-driven FlushAsync |
| IHO-U-007 | U | S3 unknown devices counted through the bridge |
| IHO-U-008 | U | Device map full push and deltas |
| IHO-U-009 | U | Store bridge get/set/delete and size limits |
| IHO-U-010 | U | Secret bridge: undeclared field refused; value zeroed after use |
| IHO-U-011 | U | Health, metrics, logs streamed with tags; log rate cap |
| IHO-U-012 | U | Inbound HTTP forwarded and replied; 30 s timeout → 504 |
| IHO-U-013 | U | Execute with cancellation at deadline |
| IHO-U-014 | U | Lost reply on link drop → ConnectionDown failure; no automatic resend |
| IHO-U-015 | U | Resume within window keeps connections; after window restarts them |
| IHO-U-016 | U | Grouping keys PerPackage/PerConnection/Named |
| IHO-U-017 | U | Host idle stop after last connection |
| IHO-U-018 | U | Supervisor: start args, one-time token, ready timeout |
| IHO-U-019 | U | Supervisor: liveness timeout kills process tree |
| IHO-U-020 | U | Restart delays sequence |
| IHO-U-021 | U | Crash loop → Faulted, system event, cooldown retry |
| IHO-U-022 | U | Crash captures exit code and stderr tail into timeline |
| IHO-U-023 | U | Shutdown sequence with kill after 30 s |
| IHO-U-024 | U | Limiter selection by capability probe (fakes) |
| IHO-U-025 | U | x86 host build selected for `hostArchitecture: x86` |
| IHO-U-026 | U | ConnectionRuntime host resolution by HostMode; isolatedRequired refuses InProcess |
| IHO-U-027 | U | Features set reported by the host matches the connector's interfaces |
| IHO-U-028 | U | Host registry state changes and live topic |
| IHO-U-029 | U | Hosts API permissions and errors |
| IHO-U-030 | U | Conformance suite INT-C-001…040 passes for C-SIM running in an isolated host (host session in the test process, real local link) |
| IHO-U-031 | U | Pairing code format, check character, lifetime, single use |
| IHO-U-032 | U | Pair endpoint rate limit and attempts per code |
| IHO-U-033 | U | CA fingerprint confirmation; mismatch aborts |
| IHO-U-034 | U | CSR issued with host id CN, client usage, 1 year |
| IHO-U-035 | U | Authenticator: unknown, disabled, deleted (revoked) host refused |
| IHO-U-036 | U | Certificate renewal at 2/3 validity |
| IHO-U-037 | U | Package fetch by hash, chunk integrity, local signature verification |
| IHO-U-038 | U | Package cache keeps last 3 versions |
| IHO-U-039 | U | Backup host failover after delay; no automatic move back |
| IHO-U-040 | U | Address list connect order and backoff |
| IHO-U-041 | U | Buffer write-before-send and delete-on-ack |
| IHO-U-042 | U | Buffer limits: property coalescing, event age drop, counters |
| IHO-U-043 | U | FlushAsync offline completes on local durability |
| IHO-U-044 | U | Secrets never written to buffer or host disk |
| IHO-U-045 | U | Replay order and rate; source times kept; `replayed` flag beyond cutoff; ALM skips raising for flagged events |
| IHO-U-046 | U | Delete host refused while in use; revokes certificate |
| IHO-U-047 | U | Remote host service install/uninstall commands (Windows service / systemd unit files generated) |
| IHO-U-048 | U | Dev-signed packages refused on remote host unless site allows |
| IHO-U-049 | U | Audit records for pairing, deletion, restart |
| IHO-U-050 | U | Translations of host states and errors |
| IHO-I-001 | I | Real isolated host process runs C-SIM; states reach the node |
| IHO-I-002 | I | Kill -9 the host: connections back within 5 s; no lost acked observations |
| IHO-I-003 | I | Hung host (test connector blocks all threads) detected and restarted |
| IHO-I-004 | I | Memory limit: test connector allocating beyond limit is killed (Windows Job Object / Linux cgroup or fallback) |
| IHO-I-005 | I | Two packages with conflicting dependency versions in one PerPackage host each |
| IHO-I-006 | I | §6.4 targets with a real host: start to Ready, command round trip p99, idle working set, 200,000 property reports through one host (strict limits on a developer machine or with `WATCHPOINT_STRICT_TIMING=1`, wider ceilings on shared CI; report → event log latency stays with the spike tool) |
| IHO-I-007 | I | Commands through isolated host with verification (CMD end-to-end) |
| IHO-I-008 | I | Service stop shuts hosts down cleanly |
| IHO-I-009 | I | Pair a remote host (second container) with code; session established over mTLS |
| IHO-I-010 | I | Remote host receives package push and runs C-SIM |
| IHO-I-011 | I | Network cut 10 min (Toxiproxy container `ghcr.io/shopify/toxiproxy`, added to `Watchpoint.Testing.Containers` as `ToxiproxyFixture` by T4.02): host buffers, replays on reconnect; event count equal |
| IHO-I-012 | I | Buffer overflow behaviour with small limit |
| IHO-I-013 | I | Backup host failover |
| IHO-I-014 | I | Revoked host cannot reconnect |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T4.01 | §4–§6.1, §11–§14 (isolated parts) | IHO-U-001…IHO-U-011, IHO-U-013, IHO-U-014, IHO-U-016, IHO-U-026, IHO-U-027, IHO-U-030, IHO-I-001 |
| T4.01b | §5.4, §6.2–§6.4 | IHO-U-015, IHO-U-017…IHO-U-025, IHO-I-002…IHO-I-004, IHO-I-008 |
| T4.01c | §5.3 (inbound HTTP), §7 | IHO-U-012, IHO-U-028, IHO-U-029, IHO-I-005…IHO-I-007 |
| T4.02 | §8–§10 | IHO-U-031…IHO-U-050, IHO-I-009…IHO-I-014, ALM-U-126 |
