# IRT — Integration Runtime (Packages, Connections, In-Process Hosting)

| | |
|---|---|
| Spec id | IRT |
| Projects | `src/service/Watchpoint.Integrations` |
| Milestone | M1 (in-process), M4 (isolated/remote hosts via IHO, package upgrades) |
| Tasks | T1.15 (§4–§6), T1.16 (§7–§10), T4.09 (§11) |
| Design docs | [Integrations](../../docs/modules/integrations.md) |

## 1. Purpose and scope

- Discover integration **packages** in folders, verify their signatures and manifests,
  register their types with MOD, load their code in isolated load contexts.
- Manage **connections** (configured connector instances): settings, secrets, lifecycle,
  state machine, watchdog, inventory reconciliation, command execution.
- Implement the **connector context** (INT §7) on top of PIP, REG, SEC and STO.

Not in scope: isolated and remote host processes (IHO, M4 — this spec defines the
`IConnectionHost` abstraction they implement), command queues and lifecycle (CMD).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, STO, SEC, MOD, REG, PIP, INT (Abstractions), SCM (manifest reader), NSec (Ed25519, MIT) | CMD (command channel), API, UIF, VID (video provider), HLT, CLU (placement), LIC (feature keys) |

## 3. Project layout

```
Watchpoint.Integrations/
├── Contracts/
│   ├── PackageInfo.cs, PackageState.cs, PackageJson.cs, IPackageCatalog.cs, IPackageWatcher.cs
│   ├── IntegrationsOptions.cs, IntegrationsServiceCollectionExtensions.cs
│   ├── Connection.cs (model, state, status, requests), IConnectionManager.cs (+ IConnectionCommandChannel,
│   │   IConnectionAdmission, IConnectionsLifecycle), ConnectionsOptions.cs, ConnectionEndpoints.cs,
│   │   EndpointResults.cs (problem details, loopback-only filter)                       (T1.16)
│   ├── ConnectionSettingsSchema.cs
│   └── IntegrationErrors.cs
├── Internal/
│   ├── Packages/PackageWatcher.cs, FolderChangeSource.cs, PackageUnpacker.cs, PackageVerifier.cs,
│   │            SignatureVerifier.cs, TrustedKeys.cs, ConnectorCodeChecker.cs, PackageCatalog.cs,
│   │            PackageLoadContext.cs, PackageLoadContextPool.cs, SharedAssemblies.cs,
│   │            PackageProblems.cs, PackageSeams.cs
│   ├── IntegrationsMetrics.cs, PackageScanHealthCheck.cs
│   ├── Connections/ConnectionManager.cs (also the watchdog timer), ConnectionRuntime.cs (state machine
│   │               per connection), InventoryCoordinator.cs, ConnectionStateRecorder.cs, LazyServices.cs (T1.16)
│   ├── Hosting/ConnectionHost.cs (IConnectionHost, InProcessHost)                      (T1.16)
│   ├── Context/ConnectorContext.cs, ConnectorContextFactory.cs, ObservationSink.cs, DeviceMap.cs,
│   │           ConnectionStore.cs, RequestGate.cs, ConnectorServices.cs (secrets, scheduler, HTTP, metrics,
│   │           logging), InboundEndpoints.cs (+ the inbound HTTP router)               (T1.16)
│   └── Storage/IntegrationsDbContext.cs, ConnectionStorage.cs (+ Postgres subclass, migrations)
├── Contracts/PackageEndpoints.cs  the package endpoints (§10), mapped by the host module
└── IntegrationLog.cs              event ids 1800–1949 (IHO: 1950–1999)

The host module (`Watchpoint.Host/Modules/IntegrationRuntimeModule.cs`) registers the services, the
start-up task (phase `Catalogue`, order 10) and maps the endpoints. Test helpers that build packages
(signed with a test key, connectors compiled at test time, the simulator staged from its build output)
live in `tests/service/Watchpoint.Integrations.Testing`.
```

## 4. Packages

### 4.1 Folders

| Folder | Purpose |
|---|---|
| `<install>/integrations-builtin/` | Packages shipped with the product (simulator, ping, Modbus, MQTT, SNMP from M4); read-only |
| `Paths:Packages` (default `<Data>/integrations/`) | Packages installed by users (`.wpkg` files or unpacked folders) |
| `<Data>/integrations/.cache/<packageId>/<version>/` | Unpacked, verified copies used for loading |

`PackageWatcher` scans both folders at start (phase `Catalogue`, order 10) and watches the
user folder (`FileSystemWatcher` + a 30 s periodic rescan as safety net; changes debounced
2 s). Uploads through the API (§10) write into the user folder.
Names starting with a dot (`.cache`, upload temp files) and `dev-keys/` are never packages. A file
another process still writes (locked, or unreadable) is retried after the next quiet period, never
declared invalid. Lost watcher events (buffer overflow) trigger a full rescan. A rescan verifies only
sources whose fingerprint (size, last write, file count) changed; the manifest SHA-256 identifies the
content, so a rewritten file with the same content changes nothing. A second file providing an id and
version already present is `Invalid` (`irt.package.version_conflict`); a changed file under a version
that connections run on is refused the same way and the loaded version stays.

### 4.2 Package states

```mermaid
stateDiagram-v2
    [*] --> Found
    Found --> Invalid: unpack/manifest/signature/compatibility error
    Found --> Verified: all checks passed
    Verified --> Active: types registered with MOD (automatic)
    Active --> Disabled: user disables
    Disabled --> Active: user enables
    Active --> Removed: DELETE (user package), or an update drops it (builtin)
    Invalid --> Found: file changed
```

```csharp
public enum PackageState { Found, Invalid, Verified, Active, Disabled, Removed }

public sealed record PackageInfo(PackageId Id, SemVersion Version, PackageState State,
    string Vendor, string Category, string Source /* builtin | user */, string? FilePath,
    IReadOnlyList<ConnectorInfo> Connectors, LicenceRequirement Licence,
    IReadOnlyList<string> Platforms, string Isolation, IReadOnlyList<DocumentProblem> Problems,
    bool SignedByDevelopmentKey, DateTimeOffset DiscoveredAt);

public sealed record ConnectorInfo(string ServerType, IReadOnlyList<string> Features,
    string SupportedVendorVersions, bool HasLocator);

public interface IPackageCatalog
{
    IReadOnlyList<PackageInfo> List();
    Result<PackageInfo> Get(PackageId id, SemVersion version);
    Result<PackageInfo> GetLatestActive(PackageId id);
    Task<Result<PackageInfo>> InstallAsync(Stream wpkg, string fileName, UserId actor, CancellationToken ct);
    Task<Result> SetEnabledAsync(PackageId id, SemVersion version, bool enabled, UserId actor, CancellationToken ct);
    Result<ConnectionSettingsSchema> GetSettingsSchema(PackageId id, SemVersion version, string serverType);
    Result<IReadOnlyList<SettingsMigrationDoc>> GetSettingsMigrations(PackageId id, SemVersion version, string serverType);   // §11
    event EventHandler<PackageChangedEventArgs>? Changed;
}
```

### 4.3 Verification steps (in order; first failure → `Invalid` with problem codes)

1. **Unpack** (`.wpkg` = zip): reject entries with absolute paths, `..`, symlinks, total size
   > 500 MB, > 10,000 files, compression ratio > 100 (zip bomb). Unpack to a temp folder, then
   move into the cache.
2. **Read manifest** (`manifest.json`, SCM §5.3) and the package `types/`, `i18n/`, `symbols/`.
3. **Signature** (§4.4).
4. **File hashes**: every file listed matches its SHA-256; no unlisted files (except
   `manifest.json`, `signature.sig`).
5. **Compatibility**: `contract` range satisfied by the runtime (`^1.0`), `minWatchpointVersion`
   ≤ product version, current platform in `platforms`.
6. **Library validation**: SCM `ILibraryValidator` on the package documents together with the
   standard library and other active packages.
7. **Code check** (once per version, in a throw-away collectible load context): each
   connector class exists, is public, non-abstract, implements `IConnector`, has a public
   parameterless constructor and a `[Connector(serverType)]` attribute matching the
   manifest. The context is unloaded afterwards.

### 4.4 Signature format

`signature.sig` (JSON):

```json
{ "alg": "Ed25519", "keyId": "wp-release-2026", "signature": "<base64 of 64 bytes>" }
```

The signed message is the exact bytes of `manifest.json`. Because the manifest lists every
file's SHA-256, the signature covers the whole package. `TrustedKeys` contains the public keys
embedded in the product (release keys, with validity dates) and, **only when
`Node:Environment = Development`**, development keys from `<Data>/integrations/dev-keys/*.pub`.
Packages signed with a development key show `SignedByDevelopmentKey = true` (red badge in
clients, HLT warning). Unsigned packages are always `Invalid` (`irt.package.unsigned`), even
in Development (developers sign with a dev key using `wppack`).

The release keys are the `TrustedKeys.EmbeddedReleaseKeys` list; the verification code is complete
(release key, validity dates, signature), but **the list is empty until the release process adds the
first key** (key ceremony, `wppack` signing; tracked with T6.x release engineering). Until then every
package is `untrusted_key` outside Development, which is the intended fail-closed behaviour.
Development keys are read from `dev-keys/<keyId>.pub` (base64 of the 32-byte public key; the key id is
the file name). A package whose id starts with `watchpoint.` (first-party, exempt from MOD's `vendor.`
namespace rule) is accepted with a development key **only from the builtin folder**; from the user
folder it is `Invalid` (`irt.package.reserved_id`).

### 4.5 Activation

`Verified` → MOD `RegisterPackageAsync` with the package's documents → `Active`. Several
versions of the same package may be active at the same time (connections pin a version).
Disabling a package version stops its connections (state `Disabled` by package) and keeps
types registered (devices keep working as definitions).

**Until T4.01 (isolated host) only builtin packages run outside Development.** Connectors run in-process
until M4 (ADR-003) and an in-process connector can stop the node. Outside Development a package becomes
`Active` only if it is builtin or signed by a release key (§4.4); development keys are trusted only in
Development and `TrustedKeys.EmbeddedReleaseKeys` is empty, so in production builds every user or vendor
package is refused (`irt.package.untrusted_key`) until T4.01 ships release keys with isolation. Do not plan a pilot with a third-party package before M4 (2026-11 review, D14).

### 4.6 The same packages on every node (T9.02s)

A user package is installed for the whole site, on one node as on a cluster.

- **Content** is in the database: `package_contents` (one row per id and version: manifest and content hashes, enabled,
  removed) and `package_chunks` (4 MB pieces, so no package is in memory as a whole). The database, not a NATS object store:
  it needs no replica set-up, is in the backups and adds no dependency. **Backups grow by the size of the installed packages.**
  Builtin packages are not stored: they come with each node.
- **An upload succeeds only when the content is stored** (`irt.package.not_stored` otherwise). A file or folder put into the
  user folder is stored too (a folder as a zip); what could not be stored is tried again.
- **The first content wins**: the same manifest from two nodes is one installation; another content under the same version is
  `irt.package.version_conflict`, also when nothing uses the version yet. To replace it, delete the version and upload again.
  A refused upload leaves the file that was in use.
- **Every 2 s** each node compares the rows with what it has, in the background, one run at a time. It writes what it lacks
  into its user folder, complete or not at all and never over a file that came meanwhile (STO §7.6), and verifies it as any file found there (§4.3, §4.4): the database gives bytes, never a verdict. So each
  start verifies again, and a node may refuse what another accepted (development key, platform); its verdict is its own and
  never changes the shared row. Packages refused because one they need had not arrived are looked at again.
  Enabling and disabling follow. Without the database a node keeps what it has.
- **One entry in the audit** for a package found in a folder (`integrations.packageInstalled`, by the system, `source: folder`): the node whose call stored the content writes it. An upload
  is written by the node that took it, with who uploaded.
- **A deleted file is never a removal.** The package stays loaded from the cache and the file is put back (log 1905, health
  degraded for a day).
- **Removal** is `DELETE /api/v1/packages/{id}/versions/{version}` (`config.integrations.install`, audited
  `integrations.packageRemoved`): refused for a builtin version (`irt.package.builtin`) and while a connection is configured on
  it or upgrades from or to it (`irt.package.in_use`; the connections are named only to a caller with
  `config.integrations.view`). Every node unloads it and moves its file to `.removed/`; types stay (MOD §5.2). A file of a
  removed version found in the folder is moved there too; only an upload brings the version back. 30 days after the removal
  any node deletes the stored content, never of a version a connection or an open upgrade uses; the row stays, so that a node
  that was off does not bring the version back. A connection made while the version was being removed wins: the node that
  removes looks again, and any node that finds a removed version in use takes the removal back.
- Two who bring a removed version back at once: the first content wins, as at a new installation.
- A version a node refuses is not copied again. A fetch that fails is tried after 2 s, then twice as long each time up to
  5 minutes, and logged once until it works.

**A connection whose package version is not here** (another node named it, or this node refuses it) waits as `configured` and
says why: `irt.connection.packageFetching`, `packageRefused` (args `code`), `packagePlatform`, `packageDisabled` or
`packageUnavailable`. The reason follows what the node learns, and the connection starts by itself once the version is
`Active`. A node that holds the lease of a connection it cannot run keeps it (handing it on: CLU §6).

**A node that does not know a type yet** catches up before it needs it:

- The registry re-reads the stored type documents (`wp_model.documents`, MOD §5.2) before it puts in force, or accepts, a
  device or server of an unknown type. So no record of such a device is refused, also on a node that refuses the package:
  types are data, only code needs the verified file.
- A publish brings the packages up to date first (`ISelfRevisionedPart` `Packages`, STO §7.4) and is checked again when they
  moved. What cannot be got within its time limit goes on in the background; a publish that needs it is refused by its
  checks, and nothing is dropped.

## 5. Load contexts

```csharp
internal sealed class PackageLoadContext : AssemblyLoadContext
{
    // isCollectible: true. One instance per (package, version) per host process.
    // Load(AssemblyName): shared assemblies → null (fallback to Default context);
    //                     otherwise resolve with AssemblyDependencyResolver(<cache>/lib/<main>.dll).
    // LoadUnmanagedDll(name): <cache>/native/<rid>/<name> (rid = current RuntimeInformation.RuntimeIdentifier family).
}
```

**Shared assemblies** (always loaded from the host so types are identical across the
boundary): `Watchpoint.Kernel`, `Watchpoint.Integration.Abstractions`, `NodaTime`,
`Microsoft.Extensions.Logging.Abstractions`, `System.*` and `Microsoft.*` framework
assemblies. A package shipping its own copy of a shared assembly gets a warning
(`irt.package.shared_assembly_shadowed`) and the host's copy is used.

Packages must ship `<MainAssembly>.deps.json` (produced by `dotnet publish`); `wppack`
enforces it.

In-process connections of a package version share one load context. Unloading happens
when no connection uses it (best effort; collectible contexts may stay alive if references
leak — HLT reports load contexts not collected after 5 minutes).

Limits measured by spike T0.11 ([ADR-003](../decisions/ADR-003-connector-isolation.md)): an
unhandled exception on a connector-owned thread, a stack overflow or a native abort **terminates the
node process** — load contexts isolate types, not faults. The in-process host logs the owning
package/connection from `AppDomain.UnhandledException` (load context name) before the process ends.
A connector thread that hangs cannot be stopped: the connection goes `Faulted` and HLT asks for a
service restart. Shared assemblies must expose no static events, caches or registries reachable from
package code (they root the load context and prevent unloading).

## 6. Data (`wp_integrations` schema)

| Table | Columns | Keys |
|---|---|---|
| `packages` | id text, version text, state text, source text, file_path text null, problems jsonb, signed_by_dev bool, enabled bool, discovered_at, updated_at | PK (id, version) |
| `package_contents` | id text, version text, manifest_sha256 text null, content_sha256 text null, enabled bool, removed_at timestamptz null | PK (id, version) (T9.02s) |
| `package_chunks` | id text, version text, seq int, bytes bytea | PK (id, version, seq) |
| `connections` | id uuid, name jsonb (LocalizedName), package_id text, package_version text, server_type text, settings jsonb, secrets jsonb (`{ fieldId: secretId }`), location_id uuid, host_mode text (`inProcess` \| `isolated` \| `remote`), host_id uuid null, enabled bool, auto_import bool, describe_interval interval, protocol_trace_until timestamptz null, row_version bigint, created_at, updated_at | PK id; index (package_id, package_version) |
| `connection_upgrades` | id uuid, connection_id uuid, from_version, to_version, phase text, reason jsonb null, started_by uuid null, started_at, finished_at null, old_settings jsonb null, old_secrets jsonb, new_secrets jsonb (both `{ fieldId: secretId }`, never a value), store jsonb, starts int, connected bool, cancel_requested bool, events_missing_since timestamptz null, old_degraded bool, orderly_stops int, instance_abandoned bool, secrets_pending bool, run_version bigint (concurrency token: one writer per version) | PK id; unique (connection_id) where finished_at is null; FK connection_id ON DELETE CASCADE (T4.09) |
| `connection_upgrade_batches` | id uuid, package_id, to_version, status text, items jsonb (connection, status, upgrade id, was connected, secret ids), neighbours jsonb, requested_by, requested_at, approved_by null, expires_at null, stopped_at null, reason jsonb null, next_at null, finished_at null, cancel_requested bool, open bool, run_version bigint (concurrency token) | PK id; index requested_at (T4.09) |
| `connection_store` | connection_id uuid, key text, value bytea, updated_at | PK (connection_id, key); FK connection_id ON DELETE CASCADE |
| `connection_events` | id bigint identity, connection_id uuid, at timestamptz, state text, reason jsonb (`{ key, args }`) | PK id, index (connection_id, at) — two transitions can share a millisecond; retained 30 days (purged daily by the watchdog), the newest event of each connection for as long as it exists (T4.09) — used by the connection *Health* timeline |

## 7. Connections (T1.16)

### 7.1 Model and contract

```csharp
public sealed record Connection(ConnectionId Id, LocalizedName Name, PackageId PackageId, SemVersion PackageVersion,
    string ServerType, JsonElement Settings, IReadOnlyDictionary<string, SecretId> Secrets, LocationId LocationId,
    HostMode HostMode, HostId? HostId, bool Enabled, bool AutoImport, TimeSpan DescribeInterval,
    DateTimeOffset? ProtocolTraceUntil, long Version);
public enum HostMode { InProcess, Isolated, Remote }

public enum ConnectionState { Configured, Disabled, Starting, Connected, Degraded, Reconnecting, Faulted, Stopping }

// Reason: a Kernel Message — a connector's reason is qualified (ConnectorMessage.ToMessage → "packages.<packageId>.<key>"),
// the runtime's own reasons are "irt.connection.<reason>" (faulted, initializeRefused, reconnectTimeout, flooding, restart,
// settingsChanged, packageDisabled, packageUnavailable, hungCommand, deleted, shutdown). What the runtime or the host of a connector
// answers in its place ("deadlineExceeded", "connectorError", "hostLink", …) is qualified like a connector's own message.
// Every one has a text in each language under `config.integrations.reasons`: what happened and, where there is something to do, what.
public sealed record ConnectionStatus(ConnectionId Id, ConnectionState State, Message? Reason,
    DateTimeOffset Since, int RestartCount, DateTimeOffset? LastConnectedAt, ConnectionCounters Counters)
{ public SemVersion? UpdateAvailable { get; init; }  public bool Upgrading { get; init; }   // §11
  public bool Deleting { get; init; }   // §7.1
  public ConnectionInventory? Inventory { get; init; }   // §7.4
  public ConnectionLosses? Losses { get; init; }         // §8.4
  public bool Flooding { get; init; }  public bool Silent { get; init; } }   // §7.3
public sealed record ConnectionInventory(InventoryRun? Run, InventoryFailure? Failure)
{ public InventoryLeftOut? LeftOut { get; init; } }   // REG §8
public sealed record InventoryRun(DateTimeOffset Since, InventoryProgress? Progress);   // REG §8
public sealed record InventoryFailure(DateTimeOffset At, Message Reason);
public sealed record ConnectionCounters(long ObservationsAccepted, long ObservationsRejected,
    long UnknownDevices, long CommandsSucceeded, long CommandsFailed, double CommandLatencyP95Ms, long SourceTimesBack);

public interface IConnectionManager
{
    IReadOnlyList<Connection> List();
    Result<Connection> Get(ConnectionId id);
    ConnectionStatus GetStatus(ConnectionId id);
    Task<Result<ConnectionId>> CreateAsync(NewConnection request, ChangeContext ctx, CancellationToken ct);
    Task<Result> UpdateAsync(ConnectionId id, ConnectionUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct);
    Task<Result> DeleteAsync(ConnectionId id, bool deleteDevices, ChangeContext ctx, CancellationToken ct);
    Task<Result> StartAsync(ConnectionId id, CancellationToken ct);       // also sets Enabled = true
    Task<Result> StopAsync(ConnectionId id, CancellationToken ct);        // sets Enabled = false
    Task<Result> RestartAsync(ConnectionId id, CancellationToken ct);
    Task<ConnectionTestResult> TestAsync(TestConnectionRequest request, CancellationToken ct);  // unsaved settings allowed
    Task<Result<InventorySnapshot>> DiscoverAsync(ConnectionId id, IProgress<DiscoveryProgress>? progress, CancellationToken ct);
    Task<Result<ReconciliationResult>> DescribeAndReconcileAsync(ConnectionId id, CancellationToken ct);
    Task<Result> SetProtocolTraceAsync(ConnectionId id, TimeSpan duration, CancellationToken ct);  // max 1 h
    Result<string> GetProtocolTrace(ConnectionId id);                                              // §8.1
    Result<IReadOnlyList<ConnectorDiagnosticAction>> GetDiagnosticActions(ConnectionId id);        // the manifest's (SCM §5.3), running or not
    Task<IReadOnlyList<ConnectionEvent>> GetEventsAsync(ConnectionId id, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
    Task<Result<IReadOnlyList<DiagnosticItem>>> GetDiagnosticsAsync(ConnectionId id, CancellationToken ct);
    event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged;   // in order per connection
}
public enum UpgradePhase { Requested, Switching, Canary, RollingBack, Upgraded, RolledBack, Refused }
public sealed record ConnectionUpgrade(ConnectionId Connection, SemVersion FromVersion, SemVersion ToVersion, UpgradePhase Phase, Message? Reason,
    UserId? StartedBy, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt)
{ public DateTimeOffset? EventsMissingSince { get; init; } }
public enum UpgradeRight { Start, Approve, View }
public interface IUpgradePolicy     // implemented by CFG
{
    bool RequiresApproval { get; }
    ValueTask<bool> IsAllowedAsync(UserId user, ConnectionId connection, UpgradeRight right, CancellationToken ct);
}
public enum UpgradeBatchStatus { AwaitingApproval, Running, Completed, Stopped, Cancelled, Rejected, Expired }
public interface IUpgradeBatches    // §11: CreateBatchAsync, ApproveBatchAsync, RejectBatchAsync, CancelBatchAsync, GetBatchAsync, ListBatchesAsync
public sealed record UpgradePreview(SemVersion FromVersion, SemVersion ToVersion, JsonElement Settings);
public interface IConnectionUpgrades     // §11
{
    Result<UpgradePreview> Check(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues);
    Task<Result<ConnectionUpgrade>> StartUpgradeAsync(ConnectionId id, SemVersion toVersion, IReadOnlyDictionary<string, string> secretValues, ChangeContext ctx, CancellationToken ct);
    Task<Result> CancelUpgradeAsync(ConnectionId id, ChangeContext ctx, CancellationToken ct);
    Task<ConnectionUpgrade?> GetUpgradeAsync(ConnectionId id, CancellationToken ct);
}
public sealed record ConnectionUpdate(LocalizedName? Name = null, JsonElement? Settings = null,
    IReadOnlyDictionary<string, string>? SecretValues = null /* "" clears an optional field */, LocationId? LocationId = null,
    bool? Enabled = null, bool? AutoImport = null, HostMode? HostMode = null, TimeSpan? DescribeInterval = null);
    // Settings, SecretValues or HostMode → a running connector restarts with them
public sealed record TestConnectionRequest(PackageId PackageId, SemVersion? PackageVersion, string ServerType, JsonElement Settings,
    IReadOnlyDictionary<string, string> SecretValues, ConnectionId? ExistingConnection = null /* its stored secrets fill the rest */);
public sealed record ConnectionEvent(ConnectionId ConnectionId, DateTimeOffset At, ConnectionState State, Message? Reason);

public interface IConnectionsLifecycle   // the host's start-up and shutdown tasks
{
    Task LoadAsync(CancellationToken ct);      // phase Catalogue, order 20 (after the package scan, before the dev seed)
    Task ActivateAsync(CancellationToken ct);  // phase Connections: staggered starts, watchdog
    Task StopAllAsync(CancellationToken ct);   // shutdown, phase Connections (before the pipeline drains): work outside (HST §5.3)
}

public sealed record NewConnection(LocalizedName Name, PackageId PackageId, SemVersion? PackageVersion /* null = latest active */,
    string ServerType, JsonElement Settings, IReadOnlyDictionary<string, string> SecretValues /* plain, stored to vault */,
    LocationId LocationId, bool AutoImport, bool StartNow) { public HostMode? HostMode { get; init; } }   // null: default (IHO §4)

public interface IConnectionCommandChannel     // used by CMD
{
    ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, CancellationToken ct);
    ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, CancellationToken ct);
    // Fenced by the connection's lease token (CLU §5, T9.01); the default implementations ignore the token.
    ValueTask<ConnectorCommandResult> ExecuteAsync(ConnectionId connection, ConnectorCommand command, ulong? fencingToken, CancellationToken ct);
    ValueTask<IReadOnlyList<ConnectorCommandResult>> ExecuteBatchAsync(ConnectionId connection, IReadOnlyList<ConnectorCommand> commands, ulong? fencingToken, CancellationToken ct);
    bool SupportsBatch(ConnectionId connection);
}

public interface IConnectionVideoChannel       // used by VID (T6.05): a call of IVideoProvider, encoded by VideoCalls (VID §5)
{
    Task<Result<VideoMessage>> CallAsync(ConnectionId connection, VideoMessage request, CancellationToken ct);
}
```

Validation on create/update (all field errors in one `common.validation.failed`): name (NameRules, `/name`);
package version `Active` (`irt.package.not_active`); server type declared (`/serverType`,
`irt.connection.server_type_unknown`); settings valid against the settings schema (SCM §4.4) → field errors with paths
`/settings/...`; secrets: declared fields only (`/secrets/<id>`, `irt.connection.secret_unknown`), required fields present
on create (`irt.connection.secret_required`) — values stored with
`ISecretVault.CreateAsync(owner = ("Integrations", connectionId))`, never in the row (it holds `{ fieldId: secretId }`);
a replaced secret is stored first and the old one deleted once the new row is committed; location exists
(`/locationId`, `irt.connection.location_unknown`); host mode
allowed by the package (`isolatedRequired` → `InProcess` refused with
`irt.connection.isolation_required`; a mode no host of the node serves — `Remote` until T4.02, `Isolated`
without the Hosting module — refused with `irt.host.unavailable`; no `hostMode` given → the default of
[IHO §4](IHO-integration-host.md#4-host-resolution-in-irt)). Licence feature check is added by LIC (M7) through an
`IConnectionAdmission` hook (M1 implementation allows all). Updates take the version read (`expectedVersion`; else
`common.version.conflict`) and are serialised per connection; the row is written with an optimistic concurrency check.

**Deleting a connection** (#883). The connector stops first, and a part of an import that is being written is waited for. Then the connection and, with
`deleteDevices`, its servers with their devices and links are deleted in **one transaction** of the configuration database, through
`IRegistryTransactionalWriter` (REG §6), and nothing is in force on the node before the commit. So:

- After a failure, or a cut in the middle, everything is as before: the connection has its devices and runs again (log 1912; after a cut, when the
  node is back). The same deletion can be sent again.
- It goes on when the person who asked leaves: a large connection takes seconds.
- A server that another node created meanwhile goes too: what is staged is looked at before the commit, and the deletion is made again (at most 3 times).
- The node that runs the connection learns of a deletion on another node up to 2 s later (§7.6). What it still imports is refused by the registry
  (REG §6 step 1a, #893), and its import ends. For this the deletion locks the registry also when the connection has no servers yet.
  Tried with two whole nodes: before, a deletion during the first part left a server with 1,999 devices.
- When the answer to the commit is lost, the stored row says whether it was deleted. The secrets are deleted after the commit.
- When that question is not answered either (the database is away), the request fails and the connection runs on, although it may be deleted. The node
  asks again every `RefreshInterval` (2 s) until the database answers. If the row is gone, the node reads the registry again, stops the connection and
  deletes its secrets; if it is there, nothing changes. If the node stops before that, it starts with what is stored; the secrets then stay in the vault.
- Other writes of the registry wait while it writes: 4.4 s for 50,000 devices, on another node at most 10 s (REG §6 step 0). A publish that
  holds the registry and waits for the same connection gives up after 30 s with `registry.write.busy`; its draft is open again.
- Measured on a real node, 50,092 devices with 10,000 links: 4.4 s to 5 s in the database, and before that the stop of the connector (at most 15 s, §7.2).
- **Never devices without their connection** (#894). Without `deleteDevices` a connection that has servers is refused with `irt.connection.not_empty`
  (`servers`, `devices`): before the connector stops with what this node knows, and again in the transaction, where a server of another node counts too.
  A draft is refused the same way: when it is checked (CFG §5), and by `IConnectionTransactionalWriter.PrepareAsync` for the servers the publish leaves.
  It deletes a connection only together with its servers, their devices and the links of these (each an entry of the draft).
- Its discovered devices (`discovered_items`, REG §8) go in the same transaction, whichever way it is deleted.
- While it runs, the connection answers with `deleting: true`, on the node that deletes it. Another node of a cluster does not know it until the connection is gone.
- `GET /connections/{id}/deletion` says before how many servers and devices go and what names them: every object of the configuration with a hard or a
  soft reference, through the port `IConnectionUses` that CFG implements. All are counted, at most 100 are named, and only those the reader may see.
  Servers, devices and links of the registry do not count: they go too. Rights given on single devices are not references, and are not named.
- Devices that lost their connection before this rule are removed with `POST /registry/batch` and `{ "op": "deleteServer", "id": …, "deleteDevices": true }`
  for each server (REG §11; `config.registry.edit`), servers below another one first. No page offers it: nothing is installed that could have some.

### 7.2 State machine (`ConnectionRuntime`)

| From | Trigger | To | Actions |
|---|---|---|---|
| Configured | start (auto at phase `Connections` if Enabled, staggered 200 ms; or manual) | Starting | Create connector instance in its host; `InitializeAsync`; `StartAsync` |
| Starting | connector reports `Connected` | Connected | `DescribeAndReconcile` (first connect of this runtime instance, or if `DescribeInterval` elapsed); runtime calls `IStateRefresh` + `IEventCatchUp` only if the connector does **not** derive from `ConnectorBase` (base class does it) |
| Starting | `InitializeAsync` failure (Result) | Faulted (no automatic restart; reason = validation problem) | |
| Starting / Connected / Degraded | exception from connector call, or host crash | Faulted | Dispose instance; schedule restart with back-off (1 s doubling to 5 min, ±20 %) |
| Connected | reports `Degraded` | Degraded | |
| Degraded | reports `Connected` | Connected | |
| Connected / Degraded | reports `Disconnected` or `Connecting` | Reconnecting | (connector reconnects by itself) |
| Reconnecting | reports `Connected` | Connected | describe if interval elapsed |
| Reconnecting | still not connected after `Connections:FaultAfter` (default 5 min) | Faulted (connector keeps trying; state only for display/alarms) | |
| Faulted | restart timer / manual restart | Starting | New instance |
| any running | stop / settings update / package disabled / delete | Stopping | `StopAsync` with 15 s token, then `DisposeAsync`; abandoned if hung (log 1851; in-process: instance dropped, isolation recommended in UI) |
| Stopping | done | Configured or Disabled | |

Implementation rules (T1.16):

- Every operation, connector report and timer of a connection is a message of its **mailbox**, processed one at a time;
  the mailbox never awaits connector code. Connector calls run on their own tasks (`Task.Run`, so a connector blocking
  before its first `await` is bounded too), each bounded with the node's `TimeProvider`: `InitializeAsync` 30 s,
  `StartAsync` 5 s (the "hung start" of §7.3: log 1861, `Faulted`, restart with back-off), `StopAsync` 15 s then
  `DisposeAsync` 15 s. A new instance starts once the previous one is stopped or abandoned;
  whether an abandoned one can still be running by then depends on where it runs (below).
- **Once torn down, an instance records nothing.** Whatever it still reports or writes after its `DisposeAsync`
  returned or was given up (observations, events, health, inventory, a late description, store writes) is refused,
  counted as a rejected observation and logged once per instance (1817); a store write throws. A command result that
  arrives after the teardown began is discarded. In process an abandoned instance goes on running beside its
  successor (ADR-003): this is what keeps it mute, not its device connection closed.
- **An instance that does not end by itself** (its `StopAsync` or `DisposeAsync` is abandoned, or its `InitializeAsync`
  or `StartAsync` has still not returned `StopTimeout` after the teardown began), by where it runs:
  - *In process*: it cannot be ended. A new instance starts beside it, and it records nothing (above).
  - *Isolated host*: its process is killed, and the successor starts only once that process has ended (IHO §6.2). The wait
    has no limit; after 30 s it is logged (1818) and the connection's reason says so (`irt.connection.oldInstanceStillEnding`).
  - *Remote host*: the host is asked to end it, restarting itself if it has to and can (IHO §9, "Ending an abandoned
    instance"). The successor starts once the instance is gone. Where that is not known (an older host, a host that
    cannot restart, no answer in 60 s), it starts and the connection's reason says that the old instance may still run
    (`irt.connection.oldInstanceMayRun`, log 1974) until the host says it is gone, the settings change or the node
    restarts. A host that still runs one says so again when the connection next starts there, also after a node restart.
- The instance accepts calls (commands, reconciliation) before `Connected` or `Degraded` is visible, and stops
  accepting them before another state is: whoever reads the status can act on it (T4.05k).
- `Starting` + connector reports `Connecting` stays `Starting`; `Starting` + `Disconnected` → `Reconnecting` (the
  `FaultAfter` timer runs). `Degraded` is reached from `Starting`/`Reconnecting` like `Connected`.
- A host refusal (package not active, server type gone) is like an `InitializeAsync` failure: `Faulted`, no automatic
  restart; start, restart or a settings update clears it.
- A connection waiting in its back-off because its remote host was unavailable starts when the host is back
  ([IHO §9](IHO-integration-host.md#9-remote-hosts-packages-and-placement-t402), "Host back"); the attempt is not reset.
- The back-off attempt resets when the connector reports `Connected`; `RestartCount` counts the restarts after faults.
  `Faulted` reached through `FaultAfter` keeps the instance (display only); its next `Connected` report clears it.
- "First connect of this runtime instance": the first connect after the node started or after a settings change.
- A stop (or restart, delete, package disable, shutdown) completes when the teardown it caused completes, even if a
  later start runs the connection again. Operations that arrive meanwhile are applied in order (desired state
  `Enabled`, restart requested, package available) once the teardown is done: nothing is lost or applied twice.
- **Shutdown of the node** (#924): as at a handover, the commands the connector has may end for up to 5 s before it stops. One that comes meanwhile, or that still
  waited at the request gate, is answered with `cluster.fence.stale_token`: not given to the connector, so the next owner or the next start sends it (CMD §7).

Every transition: update in-memory status, append a `connection.state` record to `WP_SYS`
(`{ connectionId, state, reason }`), insert into `connection_events`, raise `StatusChanged`.
The root server's health is reported by the connector; in addition, when the runtime moves a
connection to `Faulted`/`Stopping`/`Disabled`, it ingests `Health(Unknown, reason)` for the
connection's root servers so devices become stale (STA §6.1). It does the same at once when the link to the remote host of the
connection is cut: what the connector there reports does not arrive (#77). Its root servers keep their faults then, and one that is `Offline`
stays so: a short cut ends no alarm and raises none again. The state of the connection, and the alarm on it, go on as in §7.2 (`FaultAfter`). When the
connection is back, the root servers have the health again that the connector reported last. After the crash of an isolated host nothing is marked during the few
seconds until it runs again; when it does not, the connection becomes `Faulted`. These side effects run on the connection's ordered
recording queue (each step's failure is logged, 1822), never on the mailbox. `connection.state` is registered with the
log (`ILogRecordTypeRegistry`, schema 1, body `{ connectionId, state, reason }`, origin `connection`).

Settings update while running → Stopping → Starting with the new settings. Commands queued in
CMD wait (or expire) during the restart.

### 7.3 Watchdog

A timer of the manager (every 10 s, the node's `TimeProvider`) posts a check to each connection's mailbox, so a hung
connector never delays the others:

| Check | Condition | Action |
|---|---|---|
| Hung command | A command call exceeded its deadline + 30 s (the caller already got `Timeout` at the deadline; the call stays tracked until it really ends) | Log 1860; restart connection |
| Hung start | `StartAsync` not returned after 5 s (detected by the start's own timer, §7.2) | Log 1861; Faulted, restart with back-off |
| Hung stop, dispose, initialize or start (teardown) | See §7.2 | In process: abandoned and muted. Isolated: the process is killed before the next start; from the second time within an hour the connection runs in a process of its own (reason `irt.connection.isolatedDidNotStop`) until its settings change or the node restarts. Remote: the host is asked to end it (IHO §9); where that fails, says that it may still run |
| Silent connector | Connected, no health report and no observation for `Connections:SilenceTimeout` (default 30 min; the per connector type override is the manifest's `connectors[].limits.silenceTimeout`, an ISO 8601 duration > 0, which replaces the node setting for connections of that type) | Log 1862 (warning) once per silence; a warning in the health while it lasts (`ConnectionStatus.Silent`, HLT §5) |
| Describe interval | Connected or Degraded and `DescribeInterval` elapsed since the last describe | Describe and reconcile |
| Timeline retention | Once a day | `connection_events` older than 30 days deleted |
| Flooding | PIP flooding signal (PIP §8, `IIngestFloodingListener`) | Report fault `flooding` on root server health; status reason; a warning in the health while it lasts (`ConnectionStatus.Flooding`, HLT §5) |

`ConnectionStatus.Flooding` and `Silent` (#918) are found when the status is read, like the counters, on the node that runs the connection; the status of a change of state
(`StatusChanged`) does not have them. `Flooding` is the last signal of the ingest and does not depend on the reason, which the next state replaces. `Silent` ends with the
next report, not only at the next check. A report on a device or server that nobody imported counts as a sign of life, its later replay or end does not. A connector on
a system where nothing happens reports its health regularly while it has a proof that all is well (`ReportAlive`, INT §9): a repeated equal health report only sets the
time of the last sign of life, without a change of state, a record or an entry in the timeline. All packages of the product do so.

### 7.4 Inventory coordination

- `DescribeAndReconcileAsync`: calls `DescribeAsync` (timeout 5 min), converts to REG
  `InventoryReport` (type refs resolved with MOD; unknown types → reconcile warning
  `irt.inventory.type_unknown` and item skipped), calls `IInventoryReconciler.ReconcileAsync`
  with `AutoImportNew = connection.AutoImport`, default location = connection location.
- Triggers: first connect, every `DescribeInterval` (default 1 h) while connected, connector
  `ReportInventoryChanged`, manual "rediscover".
- Mapping INT → REG (owned by IRT, `InventoryCoordinator`; REG §8 keeps `InventoryReport`):

  | INT (`InventorySnapshot`) | REG (`InventoryReport`) | Rule |
  |---|---|---|
  | `Servers` / `Devices` / `IsComplete` | `Servers` / `Devices` / `IsComplete` | Copied; `IsComplete = false` never orphans missing items (REG §8) |
  | `*Item.NativeId`, `ParentNativeId`, `ServerNativeId` | same names | Copied |
  | `TypeId` + `TypeVersion` (strings) | `Type` (`TypeRef`) | Resolved with MOD; unknown → `irt.inventory.type_unknown`, item skipped |
  | `VendorName`, `VendorAttributes` | same names | Copied |
  | `UnsupportedOptionalCapabilities` (strings) | same name (`IReadOnlySet<CapabilityId>`) | Parsed; an invalid id → item skipped with the same warning |
  | `InventoryLinkItem(Kind, ToNativeId, ToServerNativeId)` | `InventoryLink(Kind, ToNativeId, ToServerNativeId)` | Copied; `Kind` is the link kind string (`cameraViews`, `memberOf`, `controls`, `powers`, `partOf`) |
- Mapping rules (T1.16): `TypeVersion` may be loose (`"1.0"`, `"1"`): an exact version is used when MOD has it,
  otherwise the latest version of that major. **An item skipped for any reason makes the report partial**
  (`IsComplete = false`), so the registry never orphans an existing server or device because the runtime could not
  map it. A snapshot that fails `InventorySnapshot.Validate` is not reconciled (`irt.inventory.invalid`, log 1831). Describes
  and reconciliations of a connection run one at a time; a reconcile failure is logged (1831), not a connector fault — an
  automatic one is tried again by the watchdog 30 s later; an exception or a hang of `DescribeAsync` is a connector fault.
- **A long import** (#872): the registry writes an inventory in parts (REG §8). A reconciliation belongs to the instance that
  it began with: when that stops, is replaced or loses its lease, it ends before the next part, and the next instance describes
  again and goes on. One that failed or was ended is due again 30 s later, whoever asked for it; with
  `registry.reconcile.too_many_refused` only after the usual interval, because the same report ends at the same place. A person who asked for
  it and leaves ends only their own wait. The device map follows each part, so events and commands of the devices that are in work
  during the import.
- **What a person sees of it** (#872): `ConnectionStatus.Inventory`, in the REST status as `inventory`: `run` (since when, and how
  many of the reported devices and links are done; no numbers while the connector still describes) and `failure` (when, and the
  error as a message `errors.<code>`). A failure stays until a reconciliation succeeds, also while the next one runs.
  `leftOut` says how many items the registry refused, how many hang on them, and the first 10 with their reasons; it stays until a
  reconciliation succeeds with nothing refused.
  `null` when nothing runs and the last one succeeded with nothing refused. One that ends with its instance did not fail, and a `DescribeAsync` that fails is told by the
  state of the connection. As the counters, it is that of the node that answers and not on the live topic: a node that does not
  run the connection says `null`.
- Measured (#872; 4 cores, PostgreSQL, NATS and the node on one machine; simulator with 20 doors that report all the time, a command
  to a door at a time): 20,058 devices in about 13 s, 50,242 devices and 10,000 links in about 34 s, about 1 s for a part of
  2,000. Of 20,058 devices the commands took 0.8 s (median) and 6.5 s at most. Of 50,242 they took up to 20 s and more: the
  first state of all devices passes at `Ingest:ConnectionRate` (2,000/s, PIP §8), and the result of a command and the state that
  confirms it wait behind it. It is the same at every start with nothing to import, so it is not the import.
- **The first state of new devices** (#872) does not depend on what the sink holds: `ConnectorBase` reads the state again of the devices that
  a rebuild adds to the map (INT §9, INT-C-037). Measured with 50,242 new devices, once with the first import and once on a connection that
  ran without them: 3 s after the import every device had its values (readers of the simulator have none), also with 46,742 held
  reports dropped. A person who renamed a device again and again during the import waited 1.3 s (median) and 1.7 s at most.
- Device map (`IDeviceMap`) for the connector is rebuilt from REG on `Changed` events concerning
  servers/devices and after each reconciliation, off the registry's thread, and pushed to the instance
  (event `Changed`). One rebuild at a time: requests made during one lead to one more, so an older read of the registry
  never replaces a newer map; a rebuild that fails (log 1833) does not hold up the next.
- **Reports before the import** (T1.16c, T1.16d): the sink holds a report whose device or server is not in the map and
  replays it, in report order, after the rebuild that contains its target; a newer report of a target never overtakes
  its held ones. It covers property, event and health reports.
  - *Before the first rebuild after a whole reconciliation since connect* (a part of an import replays what it brings, but does not end
    this time, #872), everything unresolved is held (the connector's refresh and catch-up race
    the first reconcile), up to the sink's capacity (2 × `SinkBuffer`); beyond it the oldest is dropped and counted
    **rejected** and lost (§8.4). The first rebuild replays all of it; what still does not resolve is held under the next rule.
  - *After it*, a connector may report a device it has just discovered before the inventory that creates it (C-MQTT
    §6.1). Such a report is held for at most 30 s (inventory debounce, reconcile and rebuild, with margin; node's
    `TimeProvider`, no further report needed), at most 10,000 per connection (never more than the sink's capacity) and
    100 per device or server. A rebuild that does not contain the target leaves the report held. When the time ends, the
    report is dropped and counted **unknown**; a report that arrives when a limit is reached is counted **unknown** at
    once and evicts nothing, so first reports are kept.
  - A target whose hold ended is remembered (at most 10,000; beyond that the memory is emptied): its next reports are
    counted unknown at once until a rebuild contains it. Reports of known devices never wait for held ones.
  - When the connection stops, what is still held after the first rebuild is counted **unknown** and logged with its
    number (1849).
  - A held report keeps its source time. Without one, the sink stamps it with the time it was reported (its source time
    when it is replayed), since the ingest would only see it up to 30 s later. A report that is not held is timed by the
    ingest as before.
  - A flush for given devices (`FlushAsync(devices, ct)`, INT S4) waits until none of their reports made before the call is
    held, then until what was delivered is durable. A report refused by the limits above is not held, so nothing waits for
    it: a source beyond the limits is acknowledged although its reports are unknown (counted). Closing the sink cancels the
    waits.

### 7.5 Command execution (`IConnectionCommandChannel`)

- Resolves the device handle; rejects if the connection is not `Connected`/`Degraded`
  (`FailureCategory.ConnectionDown`) or the connector lacks `ICommandExecutor`
  (`NotSupported`). The device map follows the registry a moment later: for a device that the registry has (enabled, not orphaned) and the map
  not, the command waits for a reload of the map that begins after it came; all that wait share it (#920). It waits for half of the time to its deadline
  at most. Any other device, a reload that fails and one that is too slow → `Failed(InvalidState)` with the message `deviceNotImported`: the command was not
  given to the connector, so it never ends as timed out for this. A batch goes to `IBatchCommandExecutor` (deadline =
  earliest of the batch) when the connector has it and every target resolves, one by one otherwise.
- Calls the connector through `RequestGate.RunAsync(priority from command)` with a
  cancellation token cancelled at `Deadline`; maps exceptions: `OperationCanceledException` at
  deadline → `Failed(Timeout)`; other exceptions → `Failed(InternalError)` + connector fault
  handling (L4).
- Counts and measures (`ConnectionCounters`).
- Cluster (CLU §5–§6, T9.01): the connection manager runs a connection only while `IWorkOwnership` (K §6.2) says it is
  owned here (it declares its enabled connections after load, create, delete and enable changes; on loss the runtime
  stops with reason `irt.connection.notOwned`, on gain it starts). The fenced overloads run a command only when the
  connection is owned here and the token equals `IWorkOwnership.ConnectionFence`; otherwise every command answers
  `Failed(ConnectionDown)` with message `cluster.fence.stale_token` and log 1870. A single node is never fenced.

### 7.6 Changes made on other nodes (cluster, T9.02l)

A connection is created, changed, enabled or deleted on the node that gets the request, and every node must follow: its lease
can be on any of them, now or after a failover. The table `connections` is the only source; nothing goes over NATS.

- **Every 2 s** each node compares the ids and versions of the rows with its own list and reads the rows that differ. So a read
  covers all that was missed, however long the node could not read (log 1871, once per outage).
- **Before it starts a connection it gained**, a node reads that row: a connection disabled or deleted elsewhere does not start,
  a changed one starts with its current settings. Without an answer within 5 s it starts as this node knows it (log 1872),
  because its devices are unsupervised until then; the list is then at most 2 s older than the outage. A lease lost during the
  read wins.
- **Before a change** (update, start, stop, delete, trace, configuration publish) the row is read too, so that the change
  starts from the current version.
- A running connector stops when its connection was disabled or deleted, and restarts when its settings, secrets, host mode or
  host changed. Another change (name, location, import) applies without a restart. The declared connections follow (§7.5).
- The node where the change was made and the owner record the transitions (`connection_events`, `connection.state`). A node that
  only follows records nothing (log 1873), else each change would be there once per node.
- Not covered: a restart by hand, discovery and diagnostics act on the node that gets the request.

### 7.7 Video calls in a cluster (T6.05)

`IConnectionVideoChannel` works on every node (`NodeVideoChannel`): here when this node runs the connection, else as a question (PIP §8.4, topic `video`, key = the
connection) to the node that does. That node listens for exactly the connections it owns; it looks at every change of ownership and every 5 s. What goes wrong there
is logged (1907) and tried again; a subscription that was given up answers nobody any more, also when its end failed.

- **Sealed** both ways (SEC §6.5): an answer can hold the password of a camera. A question carries its time and a one-time value; the node that is asked refuses one that is
  more than 19 s old or that it has answered before, and the answer opens only for that question. Refusals are logged (1906), without an answer.
- **No node runs it** (or it is moving): `irt.connection.not_running`, at once. No answer within 17 s: `video.source.failed`; the 15 s of a call count on the node that runs it.
- **Pictures and parts of exports** do not travel this way: the node that runs the connection stores them (VID §5). `StoreAsync` asks it to run a call and to give the picture to its
  `IVideoPictures`, with a note of the asking node; the answer is the id of the file.

### 7.8 Moving cameras (T6.05)

`IPtzChannel` (rules: VID §7) works on every node like §7.7, over the same sealed questions: move, let go, and who has the camera. The lock (`PtzLocks`) is in the
connection manager of the node that runs the connection, before the request gate of the connector. `IConnectionVideoChannel` refuses a move (an error of the caller), and
the dispatcher sends the commands of the capability `ptz` with `IConnectionCommandChannel.MoveCameraAsync`, never in a batch; a camera that somebody else has fails the
command with `Conflict` and `errors.video.ptz.locked`.

## 8. Connector context implementation

| Service | Implementation notes |
|---|---|
| Settings | Validated JSON with defaults (`ParameterSchema.ApplyDefaults`); `GetSettings<T>` uses the package's source-generated type info |
| Secrets | `ISecretVault.ReadAsync(secretId, owner=("Integrations", connId), purpose="connector")`; returns `ConnectorSecret` |
| Sink | Bounded buffer (`Connections:SinkBuffer`, default 50,000 items); background flusher every 50 ms (age of the oldest item) or 500 items calls `IObservationIngest.IngestAsync`, one batch at a time, in a cluster one for each partition (below); maps `DeviceKey` → ids via device map (not in the map → held for a rebuild that contains it, §7.4; not imported in time → counted unknown, dropped, log 1840 at most once a minute; an invalid path → rejected, log 1842); `FlushAsync` awaits completion of all items enqueued before the call and returns the counts since the previous flush — it does not wait for held reports nor for first states (§8.3), which a later flush counts; `FlushAsync(devices, ct)` waits for those of the given devices (§7.4, §8.3); when the buffer is full `Report*` still accepts (spills into an overflow as large as the buffer — 2× buffer in all — after which property reports are coalesced latest-per-(target, path), keeping their place, and events and health are kept) and `FlushAsync` waits — mirrors PIP §8 so connectors never block on `Report*`. An ingest exception (only cancellation is expected, PIP §6) is logged (1841) and the batch retried after 1 s with the same ids. At stop the sink closes (L6), drains for at most 5 s, then drops the rest (1843) |
| Device map | Immutable dictionary swapped on changes; `All` excludes disabled and orphaned devices |
| Store | `connection_store` table with an in-memory write-through cache (one per connection, kept across instances); writes of a connection are serialised and the cache changes only after the row is committed; limits: key ≤ 256 characters, value ≤ 64 KB, keys + values ≤ 1 MB — a write beyond throws `InvalidOperationException` carrying `irt.store.limit` (arg `limit`: `key`, `value`, `total`). `IConditionalStore.ReplaceAsync` (remote hosts, IHO §10) reads the entry from the database and replaces it in one statement only while it is one the writer knows |
| Scheduler | `PollingLoop` from the SDK; registrations disposed at stop; paused when status not Connected unless `RunWhenDisconnected` |
| Gate | The runtime's own gate (`Internal/Context/RequestGate.cs`): at most `MaxConcurrency` requests at once, waiting ones start Critical > High > Normal > Background, first come first served within a priority; `MaxConcurrency` = the connection's settings field `maxConcurrency` if present (a number > 0), else the manifest's `connectors[].limits.maxConcurrency` (1–256), else 4 |
| Health | Feeds the state machine (§7.2) |
| SecureHttp | `SocketsHttpHandler` with `SslOptions.RemoteCertificateValidationCallback` implementing pin/custom-CA/system policies; never returns true on errors other than accepted pin/CA; `AllowHttp` only if the connection settings field `allowInsecureHttp` is true (logged warning on start) |
| Inbound | HTTP: routes mapped under `/integrations/{connectionId}/{**path}` on the main Kestrel endpoint (any method), auth enforced before calling the handler (shared secret header and HMAC-SHA256 — hex, optional `sha256=` prefix, or base64 — compared in constant time with the connection's secret field, which must be declared; client certificate SHA-256 pin; source CIDRs) → 401 and log 1846 otherwise, unknown path → 404, body limit 1 MB → 413, handler exception → 500 and log 1847; TCP: listener on requested port only if the manifest declares the `inboundTcp` permission (top-level `permissions`, SCM §5) and the connection settings field `inboundTcp` is true (a package that declares no permissions is granted none); a listener keeps at most 256 connections open, one more is closed at once (the listener goes on; log 1854 at most once a minute, connector gauge `inbound_tcp_refused`); UDP (T4.07): `RegisterUdpAsync` needs only the manifest permission `inboundUdp` (no settings flag: the port is part of the connector's own settings); the node-level `UdpDispatcher` (in `Watchpoint.Integrations.Loading` since T4.01c, so an isolated host runs its own: IHO §5.3) keeps one socket per (bind address, port), fans each datagram out to every registration with the same share key (a different or no share key on a bound port is refused), queues at most 1,024 datagrams per registration (drops logged as 1848) and gives handlers `UdpDatagram.Reply` on the shared socket. Registrations are released when the instance stops. In an isolated host, HTTP routes are registered on the node and forwarded to the host; TCP and UDP listen in the host (IHO §5.3) |
| Logging | Logger category `Watchpoint.Connector.<packageId>`; scope properties `ConnectionId`, `Package`; only the formatted, masked text is passed on (never the structured state): declared secret field names (`name=…`, `"name": "…"`) and every secret value the connection read are replaced by `***`, an exception is logged as its type and masked message; also, for a value of **4 characters or more** (shorter ones would blank out ordinary text, e.g. every `1`; §8.1 for the trace), the encoded forms of the value a protocol carries (JSON, URL and XML escaped, Base64 at any alignment, hexadecimal) and the credentials of HTTP headers (`Authorization`, `Cookie`, `X-Api-Key`…); trace level enabled only while the protocol trace is on (§8.1) |
| Metrics | Instruments under meter `Watchpoint.Connector` with tags `connection`, `package`: `watchpoint.connector.requests` (+ `operation`, `success`), `watchpoint.connector.request.duration`, gauge `watchpoint.connector.gauge` (+ `name`) |

**In a cluster** (T9.02u) a partition can be without an owner for up to about 20 s after the loss of a node (PIP §8.1). It holds up its own
devices only:

- One batch at a time **for each partition**, so the order in a partition is kept and the others go on. The buffer and its bounds are one
  for the connection. A single node keeps the one batch.
- A partition that has not taken its batch for 1 s is held back: `FlushAsync(ct)` does not wait for it, as for the held reports of §7.4.
  `FlushAsync(devices, ct)` waits for the partitions of these devices, so no cursor passes and no message is acknowledged before its
  reports are in the log. A device that is not in the map can be in any partition: then it waits for all.
- When `SinkBuffer` items wait, a flush waits for everything again but first states: that is the back-pressure (INT S2).

### 8.1 Protocol trace (T1.16e)

- `SetProtocolTraceAsync` takes effect on the running connector **without a restart**, and the trace ends by itself at
  `ProtocolTraceUntil` (`TimeProvider`); duration zero stops it. The trace belongs to the connection, not to the connector
  instance: a restart of the connector during a trace continues it. The runtime tells an instance in a host process through
  `IHostedInstance.SetProtocolTrace` (IHO §5.3).
- While it is on, every log level is enabled for the connector, and everything it logs goes to a buffer of the connection
  **whatever the node's log level**; the node's log still gets only what its own level lets through. A connector writes its
  exchanges with `logger.LogProtocolTrace(logger.IsEnabled(LogLevel.Trace), …)` (INT §10).
- The buffer is in memory only, on the node that runs the connection, and holds **only text that is already masked** as
  above. Secret values of 1–3 characters, which the logs do not mask, are masked in it where they stand alone (not inside a word or a number). Text is
  masked before it is cut.
- Bounds per connection: 5,000 entries and 2 MiB (the oldest entries go first; the download says how many), 16,384
  characters per entry. From a host process at most 200 events per second arrive (IHO §5.3); the gap is an entry (1958).
- It is **cleared** when a trace starts after the last one ended (prolonging a running trace keeps it), one hour after the
  trace ended (watchdog and every download), when the connection is deleted and when the node stops. Stopping a trace keeps
  it for the download.

### 8.2 Source times that go back (T4.05j)

The sink compares the source time of each property value with that of the value reported before it for the same property. An older
one is counted (`ConnectionCounters.SourceTimesBack`, in the diagnostics of the connection) and logged with the
property and both times (1899), at most once an hour per connection. The value is kept (INT §6.1). A count
that grows means a connector that reports out of order, or a source whose clock jumps. Values without a source time are not compared.

### 8.3 First states (#884)

After a start, a lost connection or a takeover a connector reports every property of every device once: about 70,000 reports for 50,000
devices. The sink keeps them apart, so that nothing else waits behind them. No connector does anything for it.

- **What a first state is**: the first report of a property or of the health of a device since the connection became `Connected` or `Degraded`, or
  the same value again while that one waits (it takes its place). **Whatever is not certain is fresh**: every event, a changed value, everything about a
  server, a report that names a command, every report of a device with a fresh one on its way, and every report of a device within 1 minute of a command to it.
- **Order**: that of each device is kept, that between devices is not. A fresh report takes the waiting first states of its device with it, before
  itself. If one of them is being sent, it waits for that batch only.
- **Pace**: first states have a batch of their own under way, at most 500 per connection; in a cluster the partitions share it (each gets at least 50, those without
  an owner do not count). There is no rate: there is one for each property, so they cannot flood, and they do not count for the quota (PIP §8) nor for
  `SinkBuffer`.
- **Flush**: `FlushAsync(ct)` does not wait for them, or the receive loop of a connector would stand still until all are in. `FlushAsync(devices, ct)` waits
  for those of its devices, so nothing is acknowledged to a source before it is in the log (INT S4). A stop drains them like the rest.
- **What was reported** is remembered as (device, property), and forgotten when the connection is lost and when the device leaves the map.
- First states that take more than 10 s are logged once when they are in (1911, Information). They are never `flooding`.

Measured on a real node (4 cores, simulator, 50,440 devices, about 70,900 reports, a command and a forced door every 1 s before and every 0.1 s after; median / longest).
Script: `tests/e2e/bench/first-states`.

| | Command answered, before → after | Forced door in the state, before → after | All states in | Peak memory of the node |
|---|---|---|---|---|
| In process, connection restarted | 49 / 58 ms → 60 / 536 ms | 14.6 / 28.6 s → 0.10 / 0.39 s | 28.8 → 1.7 s | 1.45 → 1.54 GB |
| In process, node restarted | 52 / 66 ms → 80 / 1,249 ms | 14.3 / 28.2 s → 0.13 / 1.1 s | 28.1 → 3.6 s | 1.16 → 1.12 GB |
| Isolated, connection restarted | 14.1 / 27.1 s → 0.36 / 1.3 s | 14.1 / 27.0 s → 0.27 / 1.3 s | 27.3 → 2.1 s | 1.39 → 1.34 GB |
| Isolated, node restarted | 14.0 / 27.9 s → 1.8 / 3.6 s | 13.9 / 27.9 s → 1.5 / 3.4 s | 28.2 → 4.0 s | 1.17 → 1.14 GB |

In process a command was answered at once before as well, but 18 of 29 ended as unverified, because the state that confirms it came after more than 10 s; now it is
there after 0.14 s (longest 1.2 s). The longest answer in process is longer than before: the node does the work of 28 s in 2 to 4 s.
A second connection of the same node does not suffer from it: in process its commands took 86 / 530 ms (before 15 / 696), its events 106 / 468 ms (before 103 / 330);
isolated, where both share a host, 0.3 / 1.4 s (before 13.9 / 27.4). The same holds beside a connection of 50,000 devices that is restarted every 5 s.

The queue of the isolated host (IHO §5.3, #890) does not change these times: three runs each, all states in after 1.6–2.0 s before and 1.6–1.9 s after it (connection restarted),
3.3–4.5 s and 2.9–4.0 s (node restarted). With 100,200 devices (inputs, outputs and analogs at 20,000 each) a restart of the connection brought 101,269 reports to the log before, and about 40,000 first states were
missing without a word; now it is all 141,173, in 12.6 s.

What stays:

- **A door that was forced while the connection was down**, and that the source reports only as a property without an event, cannot be told from a
  first state. It is late by the time the first states take: up to the values of the column "All states in". A comparison with the known state would tell some of
  them, but after an outage many values differ.
- **An isolated host has one queue** for all it reports (its bounds: IHO §5.3): a command or an event in the first moments waits until the host has handed over what was before it (about 1 s, in the
  table). From a remote host 70,000 reports took about 3 s in a measurement of its buffer alone, because it sends 20,000 per second at most (IHO §10); no whole remote node was measured.
- **When a node is lost**, the partitions it owned take nothing until they have their next owner (up to about 20 s, PIP §8.1): first states and fresh reports of those devices alike.

### 8.4 Reports that are lost (#890)

Two places before the sink's buffer can lose reports: the queue of an isolated host (IHO §5.3) and what the sink holds before the first import (§7.4). They count as rejected, and
`ConnectionStatus.Losses` has how many since the node started and when the last one was. The connection is a warning in the health for an hour after it
(HLT §5), and the log says it (1913) at once and then at most once an hour, with the number since the last time. The losses of a remote host's buffer are said for the host (IHO §10).

### 8.5 Events read again (#1060)

An instance that starts from a stored cursor may read events an earlier one has recorded already (INT S4). Those with a key have the same record
id (INT S7), and `RecordedEvents`, between the sink and the ingest, drops them before they reach the log: so nobody who follows it has to know.

- Only an event whose source time is earlier than 10 minutes after the start of the instance can be one. The first such event has the **events** of the
  log read from its source time (10 minutes earlier, for the clock of the device) to the end, once for the instance; an older event later has the part
  from its time on read again. Later on nothing
  is read and nothing looked up: in the first ten minutes after the start each event with a key is compared with what was read, after that none.
- The reading goes to the end the log has at that moment and no further, and keeps only the ids of this connection. It ends after 30 s in all or with
  1,000,000 ids; the reports of the connection wait meanwhile. Past a limit, events that were not compared are recorded, maybe twice (1918).
- Measured with 1,000,000 records since the cursor, on a 4-core machine busy with other tests: with 1,000 events among them 0.2–0.9 s and no memory
  worth naming; when all are events of this connection, about 30 s, so at the limit of time, and 37 MB while the instance lives.
- It belongs to the instance: it is the same after a start of the node, a restart of the connection and a takeover by another node.
- If the log cannot be read, the sink tries the batch
  again: nothing is recorded unchecked.
- What was dropped counts as unchanged, and is logged (1917).
- The duplicate window of the log (2 minutes, PIP §5.1) stays for the same id sent twice by the same instance or its host.

## 9. Settings

| Key | Default |
|---|---|
| `Integrations:BuiltinPath` | `<install>/integrations-builtin` |
| `Integrations:RescanInterval` | `PT30S` |
| `Connections:StartStagger` | `PT0.2S` |
| `Connections:FaultAfter` | `PT5M` |
| `Connections:SilenceTimeout` | `PT30M` |
| `Connections:SinkBuffer` | 50000 |
| `Connections:MaxRestartBackoff` | `PT5M` |
| `Connections:DiagnosticActionTimeout` | `PT1M30S` |
| `Upgrade:HealthWindow` | `PT2M` (PT10S–PT30M) |
| `Upgrade:Stability` | `PT30S` (PT0S–PT10M) |

`Integrations:BuiltinPath` and `Integrations:RescanInterval` are bound by the host module
(`Watchpoint.Host/Modules/IntegrationRuntimeModule.cs`). Not settings: the watcher debounce is fixed
at 2 s (`IntegrationsOptions.Debounce`), and the product version compared with
`minWatchpointVersion` is the host assembly version (`IntegrationsOptions.ProductVersion`). The
`Connections:*` keys (durations in ISO 8601) are bound by the same module into `ConnectionsOptions` (T1.16).

## 10. API (owned by IRT)

| Method and path | Permission (M3) | Description |
|---|---|---|
| `GET /api/v1/packages` | `config.integrations.view` | Package list (`PackageInfo`) |
| `GET /api/v1/packages/{id}/versions/{version}` | same | Details incl. problems and docs index |
| `GET /api/v1/packages/{id}/versions/{version}/docs/{path}` | same | Package documentation (Markdown) |
| `GET /api/v1/packages/{id}/versions/{version}/connectors/{serverType}/settings-schema` | same | Settings schema + secrets fields + UI hints |
| `POST /api/v1/packages` (multipart, ≤ 500 MB) | `config.integrations.install` | Install `.wpkg` → verification result; audited `integrations.packageInstalled`, refused too |
| `POST /api/v1/packages/{id}/versions/{version}/enable` / `disable` | `config.integrations.install` | Audited `integrations.packageEnabled` / `packageDisabled` (Sensitive) when it changed |
| `DELETE /api/v1/packages/{id}/versions/{version}` | `config.integrations.install` | Removes the version from the site (§4.6) → 204 |
| `GET /api/v1/connections` | `config.integrations.view` (operators see status via HLT later) | List with status |
| `GET /api/v1/connections/{id}` | same | Connection + status (secrets shown as `{ "fieldId": "set" }`) |
| `POST /api/v1/connections` | `config.integrations.edit` | Create (`NewConnection`) |
| `PATCH /api/v1/connections/{id}` | same | Update (settings, secrets replacement, name, location, enabled, autoImport, hostMode, `hostId` of a remote host — IHO §9) with `If-Match` |
| `DELETE /api/v1/connections/{id}?deleteDevices=true` | same | With its servers and devices or not at all (§7.1); without `deleteDevices` 409 `irt.connection.not_empty` while it has servers |
| `GET /api/v1/connections/{id}/deletion` | same | What a deletion takes with it: `{ servers, devices, uses: { count, references: [{ kind, id, name }], more } }` (§7.1) |
| `POST /api/v1/connections/{id}/start` / `stop` / `restart` | `config.integrations.operate` | Audited with who did it when it did something: `integrations.connectionEnabled`, `connectionDisabled` (Sensitive, also for `enabled` in `PATCH`), `connectionRestarted` (also a start of one that is faulted). So are `connectionCreated`, `connectionUpdated` (the names of the fields, of the settings and of the secrets that differ, at most 50, and their number; no value) and `connectionDeleted` (with the servers and devices that went with it; written by who finds out, when the answer of the database got lost) |
| `POST /api/v1/connections/{id}/upgrade/check` | `config.integrations.edit` | What an upgrade would do, without changing anything (§11) |
| `POST /api/v1/connections/{id}/upgrade` | `config.integrations.edit` and `config.publish` | Start an upgrade (§11) → `202` |
| `POST /api/v1/connections/{id}/upgrade/cancel` | same | Give it up → `204` |
| `GET /api/v1/connections/{id}/upgrade` | `config.integrations.view` | The newest upgrade; `204` when there was none |
| `POST /api/v1/connections/upgrades` | `config.integrations.edit` and `config.publish` | Bulk upgrade or request (§11) → `202` |
| `POST /api/v1/connections/upgrades/{id}/cancel` | same | → `204` |
| `POST /api/v1/connections/upgrades/{id}/approve` / `reject` `{ reason? }` | `config.approve` | Second person |
| `GET /api/v1/connections/upgrades?status=` | `config.integrations.view` or `config.approve` | With `config.approve` only: the waiting requests that hold a connection the caller may approve |
| `GET /api/v1/connections/upgrades/{id}` | `config.integrations.view` or `config.approve` | With `changes` (§11), each with the connection's `name`, `packageId` and `serverType` |
| `POST /api/v1/connections/test` | `config.integrations.edit` | Test unsaved settings (secrets in body, not stored) → `{ success, failure, message, identity }`; `identity` is `{ model, version, serial }` (each may be null) as the connector reports it, else null (T3.11) |
| `POST /api/v1/connections/{id}/discover` | `config.integrations.edit` | Starts discovery job → `202` with job id; progress on live topic `jobs`: the connector's `DiscoveryProgress` as a percentage when it knows the total (100 % is the end of the job), with its stage text when that takes no arguments, else `jobs.irt.discovery.running`; an isolated or remote connector reports none (the host link carries no progress). The result lists servers and devices, each device with its `serverNativeId` and `parentNativeId` (T3.11) |
| `POST /api/v1/connections/{id}/rediscover` | same | Describe + reconcile now |
| `GET /api/v1/connections/{id}/events?from=&to=` | `config.integrations.view` | State timeline |
| `GET /api/v1/connections/{id}/diagnostics` | `config.integrations.operate` | `{ items: [{ id, label { key, args }, value (`WpValue`), level (info, warning, error) }], actions: [{ id, parameters?, writesToDevice }] }`: the `IDiagnostics` items of the running connector (none when it does not run or has no diagnostics) and the actions its manifest declares (SCM §5.3), known also while the connection is stopped (T3.11) |
| `POST /api/v1/connections/{id}/diagnostics/{actionId}` | same | Runs an action: body `{ "args": { … }, "confirm": true }` → `{ message { key, args } }`, or the connector's refusal; at most `Connections:DiagnosticActionTimeout`. Only declared actions run (`irt.connection.action_unknown`); the arguments are completed with the defaults of the parameter schema and checked against it before the connector is asked (paths under `/args`); an action with `writesToDevice` needs `confirm: true` (`irt.connection.confirmation_required`), whoever calls. Every run that reached the connector is audited (`integrations.diagnosticActionRun`: action, arguments, writesToDevice, error) (T3.11) |
| `POST /api/v1/connections/{id}/protocol-trace` | `config.integrations.operate` | `{ "duration": "PT10M" }`; `PT0S` stops it (§8.1) |
| `GET /api/v1/connections/{id}/protocol-trace` | `config.integrations.operate` | The trace as a download (`text/plain; charset=utf-8`, attachment `protocol-trace-<id>.txt`, `Cache-Control: no-store`): two header lines starting with `#`, then one entry per line, `<UTC time> <level> <event>: <text>`, further lines of an entry indented. Header alone when nothing was traced (§8.1) |

Since T1.19 the endpoints run on the API framework: the permissions above (M1 fallback: `config.*` needs an
administrator), changes from the desktop client only (API §5.3), `If-Match` on `PATCH`, the 500 MB upload limit (413
`api.request.too_large`), problem details with `code`, `args` and, for validation, `errors: [{ path, code, args }]`.
`discover` is a job (API §5.6): `202` with the job id, the inventory is the job result. The connectors' inbound route
`/integrations/{connectionId}/{**path}` is always mapped (§8).
Package rows (§6) hold only verified packages; invalid ones are not persisted (the file is the source
of truth and is verified again at the next scan).

Live stream topic `connections` (API §8): status changes.

## 11. Package upgrades (T4.09)

- **Update available**: the connection status carries the highest `Active` version above the connection's that serves its
  server type (`updateAvailable` in the API, else null).
- **Settings migrations** (manifest `settingsMigrations`, SCM §5.3) of the *target* version turn the stored settings into
  its own. In list order, a migration applies when its `from` range holds the version the settings are at and that version
  is below its `to`, which must not be above the requested version; the settings are then at `to`. So one step is never
  applied twice, and `^1.0 → 2.0.0` can follow `^1.0 → 1.2.0`. Going back to an older version runs none: it must accept
  the settings as they are. Secrets are not in the settings, so no migration reaches them. An operation that does not apply
  (`test` included), or a result above 256 KiB, is `irt.upgrade.migration_failed` (args `to`, `operation`, `op`; never a
  value).
- **Check** `POST /api/v1/connections/{id}/upgrade/check { "toVersion": "1.5.0", "secrets": {…} }` →
  `{ fromVersion, toVersion, settings }`, nothing changed or stored: the version is `Active` and serves the server type and
  host mode, the licence admits it, the settings migrate and are valid for it, and every secret it requires is stored or
  given. A stored secret field the version no longer declares stays stored.
- **Start** `POST /api/v1/connections/{id}/upgrade` (same body; `config.integrations.edit` **and** `config.publish`, audited)
  → `202` with the upgrade. Where `Configuration:ApprovalRequiredFor` lists `integrations.connection` it is refused
  (`irt.upgrade.approval_required`): a live change does not go around the four-eyes rule. The connection must be enabled, and
  has one upgrade at a time (`irt.upgrade.in_progress`, also the answer to update, delete, start, stop, restart and a
  configuration publish meanwhile). `GET …/upgrade` gives the newest one; `POST …/upgrade/cancel` gives it up while it is
  not finished. After it was kept there is no rollback: going back is an upgrade to the older version, if that accepts the
  settings. Secrets given are stored in the vault at once and deleted again unless the upgrade is kept.
- **Phases** (`connection_upgrades`), carried out by the node that runs the connection; the row of the connection and the
  phase are written in one transaction, so no version is started that the row does not name:

  | Phase | Does | Then |
  |---|---|---|
  | `requested` | Checks again (the settings may have changed) | `switching`, keeping the old settings and secret ids; or `refused` |
  | `switching` | The old instance takes no new call, its commands in flight end (each by its deadline), then stop and dispose; the connector store is copied | One transaction: new version, settings and secrets, `canary`. An instance that does not stop (abandoned) ends the upgrade: the new version is never started |
  | `canary` | Counts the start, then runs the new version. Until it is kept, a reconciliation neither imports nor orphans | `upgraded`, or `rollingBack` |
  | `rollingBack` | Stops it | One transaction: old version, settings and secrets exactly as they were, `rolledBack` (log 1880); old version starts |

- A node that runs the connection and is still getting the target version waits for it in `requested`, up to 10 minutes,
  instead of refusing. It first asks why the version is not here, then whether the upgrade is possible: so one that arrives at any moment of the
  wait goes on. Every other refusal stays one.
- **The trial** (facts an operator reads): within `Upgrade:HealthWindow` the connection is `Connected` **and** its inventory
  reconciled, then stays so for `Upgrade:Stability`. Where the old version was `Degraded` at the switch, `Degraded` counts
  as `Connected`. It is rolled back with reason `irt.upgrade.notConnected`, `faulted` (also one the runtime already restarted; it goes before `connectionLost`),
  `connectionLost`, `cancelled` or `startedTooOften`: a third start of the trial that no orderly stop accounts for (the
  version takes the node down). A restart of the node or a failover goes on from the phase, with a fresh window; a start cut
  short by an orderly stop (or an orderly loss of the lease) does not count. While a remote host may
  be restarting to end another connection's instance (IHO §9) the trial is not judged, and its window starts again after.
- **Kept**: replaced secrets are deleted. At the end of every upgrade the record drops the old settings and store; the ids
  of the secrets to delete stay until they are deleted, and the next start of the node finishes what was cut short.
- **Store** (cursors): a rollback puts the copy back only when it is certain the new version never reached `Connected`: the
  record does not say so and the trial was started once. That it connected is stored before any store write it makes after
  reporting it, so before a cursor can move. Of the events read again only those with a key are dropped (INT S7), so otherwise the store stays as it is:
  nothing is lost (INT S4) and nothing recorded twice.
- **Cursor the older version cannot read**: the package author's duty (INT §7.3). The connector starts from now and reports
  `cursorGap`; the upgrade gets `eventsMissingSince` (the start of the upgrade) and log 1885 says events may be missing.
- **During it** the connection shows `upgrading` (status, API; its stop reason `irt.connection.upgrading` reaches the root
  servers' health). Commands: CMD §7. Events between the two versions come back only from connectors with `IStateRefresh`
  or `IEventCatchUp`.
- A new version that does not stop during a rollback is abandoned as any hung instance (§7.2), the old one starts (the
  devices do not stay unwatched), and the record says so (`instanceAbandoned`).
- **Known limit**: secrets given to an upgrade are stored in the vault before the record that names them; a crash in between
  leaves them in the vault, owned by the connection and referenced by nothing.
- The version an upgrade may go back to cannot be disabled (`irt.package.in_upgrade`), and both versions count as in use.
- **Bulk upgrade** `POST /api/v1/connections/upgrades { "toVersion", "connectionIds": [], "canaryId"?, "secrets"? }` → `202`
  with a **batch** (`connection_upgrade_batches`). The connections are of one package (at most 500). Everything is checked
  first (rights, state, the check above): one refusal and nothing starts. Secrets are accepted only for a single connection:
  one that needs new ones is upgraded by itself. With several, the first upgraded is the **canary**, a connected one, chosen
  or the first connected (`irt.upgrade.canary_not_connected`).
- One connection at a time, so never two of one isolated host at once. After one is kept the trial window
  (`Upgrade:HealthWindow`) passes before the next. Then those already upgraded that were connected at the start, and the
  connections that shared an isolated host of the package then, must still be connected. The requester's right is checked
  again at each turn. The batch **stops** at the first refusal or rollback, lost connection (`irt.upgrade.connectionLost`) or
  lost right (`rightLost`), says where (`stoppedAt`, log 1886) and why; those upgraded stay. `…/cancel` starts no further
  one; the one under way finishes. Any node moves a batch on, each move a compare-and-swap, so it survives a restart.
- **One package at a time**: only the oldest running batch of a package moves, and its next connection waits while any
  upgrade of the package is under way. A single upgrade asked by hand is not held back.
- Who was connected, the canary's connection included, is taken when the batch starts to run (at the approval, which is
  refused with `irt.upgrade.canary_not_connected` while the canary is down; the request stays open). For a connection of
  another node it is its newest recorded event, however old: the purge keeps that one.
- **Known limit**: no test runs a batch over two real nodes.
- **Second person**: where approval is required, a bulk request and the single `POST {id}/upgrade` answer `202` with a batch
  `awaitingApproval`. Someone else than the requester (`config.approval.self_forbidden`) with `config.approve` for every
  connection approves or rejects within 24 h, else it expires; the upgrade is checked again at approval. Audited as the
  approval of a draft (`config.approvalRequested`, `config.approved`, `config.rejected`). Secrets given are stored at the
  request and deleted when it is rejected, expires or stops before they are used. A batch is not a CFG draft: the package
  of a connection is not part of its document.
- **What it would change**: `GET …/upgrades/{id}` (view or `config.approve`) adds `changes` for the connections not yet
  upgraded that the caller may view or approve: `current` and `next` settings as checked **now**, `problem` (the code of a
  refusal), `newSecrets` (field names a new value is given for, never more) and `changedSinceRequest`.
- Old package versions become `Removed` when they are deleted (§4.6); their types stay resolvable (MOD §5.2).

## 12. Errors

| Code | Kind | When |
|---|---|---|
| `irt.package.not_found` | NotFound | |
| `irt.package.not_stored` | Unavailable | The content could not be stored for all nodes (§4.6) |
| `irt.package.in_use` | Conflict | DELETE while connections use the version |
| `irt.package.builtin` | Unprocessable | DELETE of a builtin version |
| `irt.package.removed` | Validation (package problem) | A file of a removed version |
| `irt.package.unsigned` / `signature_invalid` / `untrusted_key` | Validation (package problem) | §4.4 |
| `irt.package.unsafe_archive` | Validation | §4.3 step 1 |
| `irt.package.hash_mismatch` / `file_unlisted` | Validation | §4.3 step 4 |
| `irt.package.contract_unsupported` / `product_too_old` / `platform_unsupported` | Validation | §4.3 step 5 |
| `irt.package.connector_invalid` | Validation | §4.3 step 7 (args `class`, `reason`) |
| `irt.package.not_active` | Unprocessable | Creating a connection on a non-active version |
| `irt.package.version_conflict` | Validation (package problem) | §4.1: another file already provides this id and version |
| `irt.package.unreadable` | Validation (package problem) | The source could not be read or processed (details in `reason`) |
| `irt.package.file_missing` | (warning) | §4.1: file deleted while connections use the version |
| `irt.package.reserved_id` | Validation (package problem) | §4.4: `watchpoint.*` id with a development key outside the builtin folder |
| `irt.package.file_name_invalid` | Validation | Upload file name is not `<name>.wpkg` |
| `irt.package.shared_assembly_shadowed` | (warning) | §5 |
| `irt.connection.not_found` | NotFound | (T1.16) |
| `irt.connection.not_empty` | Conflict | (#894) `servers`, `devices`: deleted without its servers and devices (§7.1) |
| `irt.connection.isolation_required` | Validation | (T1.16) §7.1 |
| `irt.host.unavailable` | Unprocessable | (T1.16) Host mode served by no host of the node (remote until T4.02; isolated without the Hosting module) |
| `irt.host.crash_loop` | (connection state reason) | (T4.01b) The connection's isolated host is in crash loop: the connection is `Faulted` until its instance reports `Connected` again (IHO §6.2) |
| `irt.host.disabled` | (connection state reason) | (T4.01c) The connection's isolated host was disabled through the host registry (IHO §7): `Faulted` until the host is enabled again |
| `irt.connection.not_running` | Unprocessable | (T1.16) Discover/diagnostics on a stopped connection |
| `irt.store.limit` | Validation | (T1.16) Store size limits |
| `irt.inventory.type_unknown` | (warning) | (T1.16) §7.4 |
| `irt.inventory.invalid` | Validation | (T1.16) §7.4: the snapshot fails `InventorySnapshot.Validate` |
| `irt.upgrade.same_version` | Unprocessable | (T4.09) §11: the connection already runs the version (arg `version`) |
| `irt.upgrade.migration_failed` | Unprocessable | (T4.09) §11: a settings migration does not apply (args `to`, `operation`, `op`) |
| `irt.upgrade.in_progress` | Conflict | (T4.09) §11 (arg `connection`) |
| `irt.upgrade.not_in_progress` | Unprocessable | (T4.09) Cancel without an upgrade under way |
| `irt.upgrade.approval_required` | Unprocessable | (T4.09) §11: connections change only through an approved publication |
| `irt.package.in_upgrade` | Conflict | (T4.09) §11: disabling the version an upgrade may go back to (args `package`, `version`) |
| `irt.upgrade.batch_not_found` | NotFound | (T4.09) §11 (arg `batch`) |
| `irt.upgrade.batch_not_open` | Conflict | (T4.09) Approve, reject or cancel of a batch no longer waiting or running (args `batch`, `status`) |
| `irt.upgrade.mixed_packages` | Unprocessable | (T4.09) The connections of a batch are of one package |
| `irt.upgrade.canary_not_connected` | Unprocessable | (T4.09) (arg `connection`) |
| `irt.connection.server_type_unknown` | Validation (field `/serverType`) | (T1.16) §7.1 |
| `irt.connection.secret_required` / `secret_unknown` | Validation (field `/secrets/<id>`) | (T1.16) §7.1 |
| `irt.connection.location_unknown` | Validation (field `/locationId`) | (T1.16) §7.1 |
| `irt.connection.not_supported` | Unprocessable | (T1.16) The connector lacks the feature (arg `feature`) |
| `irt.connection.action_unknown` | NotFound | (T3.11) The manifest declares no such diagnostic action (arg `action`) |
| `irt.connection.confirmation_required` | Unprocessable | (T3.11) The diagnostic action writes to a device and the request has no `confirm: true` (arg `action`) |

## 13. Observability

| EventId | Level | Message |
|---|---|---|
| 1801 | Information | Package {Package}@{Version} found ({Source}) |
| 1802 | Warning | Package {Package}@{Version} invalid: {Problems} |
| 1803 | Information | Package {Package}@{Version} active |
| 1804 | Warning | Package {Package}@{Version} signed with a development key |
| 1805 | Information | Package {Package}@{Version} {State} by {Actor} |
| 1806 | Information | Package {Package}@{Version} removed |
| 1807 | Warning | Package {Package}@{Version}: file {Path} is missing but connections still use it |
| 1808 | Warning | Package folder watcher lost events for {Folder}; rescanning |
| 1809 | Debug | Package source {Path} is still being written; retrying |
| 1810 | Error | Package scan failed |
| 1811 | Warning | Package state of {Package}@{Version} could not be saved |
| 1812 | Error | A handler of the package catalogue Changed event failed |
| 1813 | Warning | Development key {File} ignored: {Reason} |
| 1814 | Warning | Package {Package}@{Version} ships its own copy of shared assembly {Assembly}; the host's copy is used |
| 1815 | Information | Package {FileName} installed by {Actor} |
| 1816 | Debug | Load context {Context} unloaded |
| 1817 | Warning | Connector {ConnectionId} still reports after its instance ended; refused and counted |
| 1818 | Warning | Connection {ConnectionId}: the old instance has not ended after {Patience}; no new one starts until it has |
| 1820 (T1.16) | Information | Connection {ConnectionId} ({Name}) state {From} → {To}: {Reason} |
| 1821–1826 (T1.16) | Error/Warning | StatusChanged handler failed; state not recorded; runtime operation failed; connection created/updated/deleted by actor (Information); connection not loaded; plain HTTP allowed |
| 1831–1833 (T1.16) | Warning | Reconciliation failed; inventory item skipped (type unknown); device map not rebuilt |
| 1854 (T1.16h) | Warning | Inbound TCP connections over the limit of a listener (once a minute) |
| 1841–1847 (T1.16) | Warning | Ingest failed (retrying); observation rejected; buffered observations dropped at stop; store failed; secret unavailable (code only); inbound request refused; inbound handler failed |
| 1849 (T1.16d) | Warning | Connection {ConnectionId} stopped with {Count} held reports of devices not imported; counted unknown |
| 1848 (T4.07) | Warning | UDP datagram dropped: the registration's queue is full |
| 1852–1853 (T1.16) | Warning | Initialisation refused; restart scheduled (delay, attempt) |
| 1830 (T1.16) | Information | Connection {ConnectionId} reconciled: {Summary} |
| 1840 (T1.16) | Warning | Connection {ConnectionId} dropped {Count} reports for unknown devices in the last minute |
| 1850 (T1.16) | Error | Connector {ConnectionId} faulted: {Exception} |
| 1851 (T1.16) | Error | Connector {ConnectionId} did not stop within timeout; instance abandoned |
| 1860–1862 (T1.16) | Warning/Error | Watchdog findings |
| 1863–1864 (T1.16) | Warning/Error | Flooding changed; watchdog check failed |
| 1870 (T9.01) | Warning | Command for connection {ConnectionId} refused: fencing token {Token} is not the connection's lease token {Current} |
| 1880 (T4.09) | Warning | Upgrade of {ConnectionId} to {Version} rolled back: {Reason} |
| 1881 (T4.09) | Information | Upgrade of {ConnectionId} from {From} to {To} started by {Actor} |
| 1882 (T4.09) | Information | Upgrade of {ConnectionId} to {Version} kept |
| 1883 (T4.09) | Warning | Upgrade of {ConnectionId} to {Version} refused before anything changed: {Reason} |
| 1884 (T4.09) | Error | Upgrade of {ConnectionId} could not go on; trying again |
| 1885 (T4.09) | Warning | Connection {ConnectionId} cannot read its event cursor after a rollback: events since {Since} may be missing |
| 1887 (T4.09) | Error | Bulk upgrade {BatchId} could not be moved on; trying again |
| 1886 (T4.09) | Warning | Bulk upgrade {BatchId} stopped at connection {ConnectionId}: {Reason} |
| 1871 (T9.02l) | Warning | What other nodes changed on {What} could not be read; trying again (§7.6, IHO §9; once per outage) |
| 1872 (T9.02l) | Warning | Connection {ConnectionId} taken over as this node knows it: its stored settings could not be read (§7.6) |
| 1873 (T9.02l) | Information | Connection {ConnectionId} {Action} on another node (§7.6) |
| 1890 (T4.01c) | Information | Host {HostId} restarted by {Actor} (host registry, IHO §7) |
| 1891 (T4.01c) | Information | Host {HostId} {Change} by {Actor} (enabled, disabled, renamed) |
| 1892 (T4.01c) | Warning | Host registry: storing what host {HostId} reported failed |
| 1893 (T4.02) | Information | Remote host {HostId} paired from {Machine} ({Address}) (IHO §8) |
| 1894 (T4.02) | Warning | Remote host pair request from {Address} refused: {Reason} |
| 1895 (T4.02) | Information | Pairing code for host {HostId} created by {Actor}, valid until {ExpiresAt} |
| 1896 (T4.02) | Information | Remote host {HostId} deleted by {Actor}; {Count} certificate(s) revoked |
| 1897 (T4.02) | Information | Remote host {HostId} certificate renewed, valid until {NotAfter} |
| 1898 (T4.02) | Information | Connection {ConnectionId} failed over to backup host {HostId}: its host {PrimaryHostId} is unavailable since {UnavailableSince} |
| 1899 (T4.05j) | Warning | Connection {ConnectionId}: the source time of {Count} property values went back, last {Property} from {Previous} to {SourceTime}; the value that arrives last is kept |
| 1906 (T6.05) | Warning | A video message about connection {ConnectionId} between nodes was refused: it is old, or not from a node of this cluster |
| 1907 (T6.05) | Warning | This node cannot take the video questions of the other nodes; trying again: {Error} |
| 1908 (T6.05) | Information | Camera {Camera} of connection {ConnectionId} is moved by {Actor} (priority {Priority}) |
| 1909 (T6.05) | Warning | Camera {Camera} of connection {ConnectionId} did not take the stop of a move nobody continued; the limit of the move holds in the connector: {Error} |
| 1910 (T6.05) | Error | {Action} of camera {Camera} of connection {ConnectionId} by {Actor} is not in the audit trail: {Error} |
| 1911 (#884) | Information | Connection {ConnectionId}: the first states of its devices are taken ({Count} in {Seconds} s) |
| 1912 (#883) | Warning | Connection {ConnectionId} was not deleted ({Reason}); it is as before with its servers and devices, and can be deleted again |
| 1913 (#890) | Warning | Connection {ConnectionId}: {Count} reports of its connector were lost because they came faster than this node takes them; further losses are logged once an hour |
| 1915 (#1033) | Warning | The audit did not take a record about a package or a connection; it is tried again |
| 1916 (#1033) | Error | The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start |
| 1917 (#1060) | Information | Connection {ConnectionId}: {Count} events read again after a restart were in the event log already and are not recorded a second time |
| 1918 (#1060) | Warning | Connection {ConnectionId}: the event log since {From} holds too much to compare all of it with the events read again after the restart; {Count} events were compared, and one after them may be recorded twice |
| 1914 (#1031) | Information | Remote host {Before} is switched off: {HostId} was paired in its place, and the licence has no room for both |
| 1900 (T9.02s) | Warning | The packages of the other nodes could not be read; this node keeps what it has |
| 1901 (T9.02s) | Warning | Package {PackageId} {Version} could not be fetched; trying again |
| 1902 (T9.02s) | Information | Package {PackageId} {Version} fetched from the store |
| 1903 (T9.02s) | Information | Package {PackageId} {Version} removed by {Actor} |
| 1904 (T9.02s) | Warning | Package {PackageId} {Version} was removed: {Path} is set aside and not loaded |
| 1905 (T9.02s) | Warning | The file of package {PackageId} {Version} was missing and is put back: {Path} |

Metrics (`Watchpoint.Integrations`): `watchpoint.integrations.connections` (gauge by `state`),
`watchpoint.integrations.restarts` (counter by `connection`), `watchpoint.integrations.sink.buffer`
(gauge by `connection`), `watchpoint.integrations.command.duration` (histogram by `connection`,
`outcome`), `watchpoint.integrations.packages` (gauge by `state`).

Health check (`ready`): package catalogue scan completed (connections are not part of readiness); degraded for a day after a missing
package file was put back (§4.6).

## 14. Security

- Only signed packages load; archive unpacking is hardened (§4.3).
- Connections can only report for their own devices (PIP) and read their own secrets (SEC owner).
- Inbound endpoints always authenticated; plain HTTP to vendors only by explicit setting.
- Package upload limited to `config.integrations.install` permission; files scanned before use.

## 15. Tests

Unit: `tests/service/Watchpoint.Integrations.Tests` (fake MOD/REG/PIP/SEC, test packages
built at test time by `tests/service/Watchpoint.Integrations.Testing`: signed `.wpkg` files with a test
key, connector assemblies compiled with Roslyn, the simulator package staged from its build output).
Integration: `Watchpoint.IntegrationTests/Integrations` (real PostgreSQL, NATS, simulator package).

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| IRT-U-001 | U | Scan finds builtin and user packages | Two folders → both listed with sources |
| IRT-U-002 | U | Watcher picks up a new file (debounced) | Copy package → found once after 2 s |
| IRT-U-003 | U | Unpack rejects `..` path entries | → `unsafe_archive` |
| IRT-U-004 | U | Unpack rejects symlinks, too many files, too large, zip bomb ratio | each → `unsafe_archive` |
| IRT-U-005 | U | Valid signature accepted | Test key trusted → Verified |
| IRT-U-006 | U | Unsigned package invalid even in Development | → `irt.package.unsigned` |
| IRT-U-007 | U | Tampered manifest | Byte changed after signing → `signature_invalid` |
| IRT-U-008 | U | Unknown key | → `untrusted_key` |
| IRT-U-009 | U | Dev key only in Development | Production + dev key → `untrusted_key`; Development → Verified with `SignedByDevelopmentKey` |
| IRT-U-010 | U | Hash mismatch / unlisted file | → respective codes |
| IRT-U-011 | U | Contract `^2.0` unsupported | → `contract_unsupported` |
| IRT-U-012 | U | Platform unsupported | Manifest without current RID → `platform_unsupported` |
| IRT-U-013 | U | Product too old | `minWatchpointVersion` higher → error |
| IRT-U-014 | U | Library validation errors surface as problems | Type missing capability → package invalid with SCM codes |
| IRT-U-015 | U | Connector class checks | Missing class / abstract / no attribute / attribute mismatch → `connector_invalid` with reason |
| IRT-U-016 | U | Code check context unloaded | Weak reference to check context collected after GC (best effort, retried) |
| IRT-U-017 | U | Activation registers types with MOD | Verified → MOD called; state Active; `Changed` raised |
| IRT-U-018 | U | Two versions active simultaneously | 1.0 and 1.1 both Active |
| IRT-U-019 | U | Disable stops its connections | Disable 1.0 → connections on 1.0 stop with reason `packageDisabled` |
| IRT-U-020 | U | Shared assemblies resolved from host | Package with its own Kernel copy → warning; connector sees host `WpValue` type |
| IRT-U-021 | U | Private dependency isolation | Packages A and B with different versions of the same library → each gets its own |
| IRT-U-022 | U | Native library resolution by RID | `native/linux-x64/libfoo.so` loaded on linux-x64 |
| IRT-U-023 | U | Install via API path writes file and returns verification | |
| IRT-U-024 | U | Settings schema exposed with secrets fields and UI hints | |
| IRT-U-025 | U | Removed when a builtin package is gone and unused | Used version stays (state Active, file missing warning); a stored user package is never removed by its file (§4.6) |
| IRT-U-026 | U | Create connection validates settings | Invalid port → field error `/settings/port` |
| IRT-U-027 | U | Create stores secrets in vault with owner | Vault fake receives owner (Integrations, newId); DB stores only secret id |
| IRT-U-028 | U | Required secret missing → validation error | |
| IRT-U-029 | U | Isolation required refused in-process | |
| IRT-U-030 | U | Isolated/remote refused in M1 | → `irt.host.unavailable` |
| IRT-U-031 | U | Enabled connections start at Connections phase, staggered | 3 connections → start times 0, 200, 400 ms (TestClock) |
| IRT-U-032 | U | Starting → Connected on health report | |
| IRT-U-033 | U | First connect triggers describe and reconcile | REG reconciler called with AutoImport flag |
| IRT-U-034 | U | Initialize failure → Faulted without restart | |
| IRT-U-035 | U | Exception → Faulted, restart with back-off | Delays 1, 2, 4… ≤ 5 min |
| IRT-U-036 | U | Reconnecting → Faulted after FaultAfter | |
| IRT-U-037 | U | Settings update restarts connection | New instance gets new settings |
| IRT-U-038 | U | Stop timeout abandons instance | Connector ignoring cancellation → abandoned after 15 s, log 1851 |
| IRT-U-039 | U | State transitions recorded | `WP_SYS` record, `connection_events` row, `StatusChanged` event per transition |
| IRT-U-040 | U | Faulted/stopped connection marks root servers Unknown | Health observation ingested with reason |
| IRT-U-041 | U | Watchdog: hung command → restart | |
| IRT-U-042 | U | Watchdog: silent connector → warning only | |
| IRT-U-043 | U | Flooding signal → root server fault `flooding` | |
| IRT-U-044 | U | Describe interval triggers rediscovery | |
| IRT-U-045 | U | `ReportInventoryChanged` triggers reconcile with partial flag | |
| IRT-U-046 | U | Unknown type in inventory → warning, item skipped | |
| IRT-U-047 | U | Device map excludes disabled and orphaned devices; `Changed` raised on import | |
| IRT-U-048 | U | Sink maps keys and counts unknown devices | |
| IRT-U-049 | U | Sink auto-flush cadence | 600 reports → flush at 500 items; remaining 100 within 50 ms |
| IRT-U-050 | U | `FlushAsync` waits for prior items only | |
| IRT-U-051 | U | Sink never blocks Report when full | Ingest stalled; 120,000 reports → `Report*` returns immediately; properties coalesced beyond overflow; events kept |
| IRT-U-052 | U | Store limits | 65 KB value → `irt.store.limit`; total 1 MB enforced |
| IRT-U-053 | U | Scheduler paused when disconnected | |
| IRT-U-054 | U | Gate priority and concurrency | |
| IRT-U-055 | U | Secret accessor uses vault with owner and purpose | |
| IRT-U-056 | U | SecureHttp: pin, CA, system trust, plain HTTP rules | |
| IRT-U-057 | U | Inbound HTTP auth enforced before handler | Missing/invalid header → 401, handler not called; valid → called |
| IRT-U-058 | U | Inbound TCP requires manifest permission and setting | |
| IRT-U-059 | U | Command channel: not connected → ConnectionDown | |
| IRT-U-060 | U | Command channel: deadline → Timeout; exception → InternalError + fault | |
| IRT-U-064 | U | Inbound TCP granted by the manifest permissions (T1.16b) | Manifest without `permissions` or with `inboundUdp` only → TCP refused even when the connection enables it; `inboundTcp` declared and enabled → allowed; declared but not enabled → refused |
| IRT-U-065 | U | Manifest `limits.silenceTimeout` overrides the node setting (T1.16b) | Limit 2 min, node 30 min → warning 1862 at about 2 min; limit 3 h → no warning after 35 min |
| IRT-U-066 | U | Gate size precedence (T1.16b) | Settings `maxConcurrency` 2 > manifest `limits.maxConcurrency` 7 > default 4; a setting of 0 or of the wrong type is ignored |
| IRT-U-070 | U | A device created after `DeviceMap.Ready` is already true (T1.16d) | Report for a device not yet in the map, with `Ready` already true from an earlier rebuild → deferred, not counted unknown, until a rebuild that contains it has run, then replayed in order. Variants: the hold ends through the clock alone and counts unknown; limits per target and in all keep the first reports; memory stays bounded; a newer report never overtakes; closing counts and logs what is held |
| IRT-U-071 | U | Trace on a running connection (T1.16e) | Started, ended by the clock, started again, stopped by hand → the running connector's trace level follows, no restart |
| IRT-U-072 | U | Trace of an instance in a host (T1.16e) | Isolated and remote (host clock two hours off): starts, stops and ends without a restart; a change during the initialization or before a host restart is not lost; a new instance takes a running trace over |
| IRT-U-073 | U | Trace buffer (T1.16e) | Bounded in entries, bytes and entry length; cleared as §8.1 says; independent of the node's log level; a payload cannot pass for an entry |
| IRT-U-074 | U | Secrets never in the download (T1.16e) | Declared secrets (with separators, one the prefix of another, one of 2 characters) logged plain, escaped, encoded, in headers, in an exception and at the cut of an entry → none in the text |
| IRT-U-075 | U | Declared diagnostic actions (T1.16e) | Manifest actions through `GetDiagnosticActions`, connection stopped; unknown connection → `irt.connection.not_found` |
| IRT-U-076 | U | Diagnostics listed with the declared actions; actions run and audited with their result (T3.11) | Stopped → no items, the actions; unknown / forbidden / web client / undeclared action / refused arguments / write not confirmed → refused, not audited; a run (defaults filled in), a refused action and a confirmed write → one audit record each, with `writesToDevice` |
| IRT-U-077 | U | A connector without `IDiagnostics` (T3.11) | GET → no items, no actions; POST → `irt.connection.not_supported` |
| IRT-U-078 | U | Connection test returns the system's identity (T3.11) | Model and version given, serial null; a connector that reports none → `identity: null` |
| IRT-U-079 | U | Discovery job progress and parents (T3.11) | 1 of 4 → 25 %; unknown total keeps the percentage; the end of the count is 99 %; `parentNativeId` in the result |
| IRT-U-080 | U | Restarting reports the root server available again | Stop marks the root server Unknown; the next connect ingests Online for it |
| IRT-U-085 | U | Two nodes: created on one, the other declares it and runs it after a takeover | Also when it is gained before the next read (T9.02l) |
| IRT-U-086 | U | Two nodes: settings changed on one | The other takes over with them; running, it restarts with new settings, not for a new name |
| IRT-U-087 | U | Two nodes: disabled or deleted on one | The other stops it, does not start it when gained, no longer declares it |
| IRT-U-088 | U | A node that only follows a change records nothing | No `connection_events` row, no `connection.state` |
| IRT-U-089 | U | A change on a node that has not seen the last ones | Starts from the current row; a deleted connection is not found |
| IRT-U-090 | U | Database down | A known connection is taken over, log 1871 once; what was missed is read afterwards |
| IRT-U-091 | U | Database hangs | The takeover waits 5 s at most; a lease lost meanwhile does not start |
| IRT-U-081 | U | A flush for devices waits for their held reports only (T1.16f) | Completes when the device is imported and its reports are durable, or when the hold ends (unknown); other devices do not wait; the first rebuild keeps the wait of what it does not contain; closing the sink cancels it |
| IRT-U-082 | U | A held report keeps its time and id (T1.16f) | Without a source time it gets the time of the report; one given an id by a host keeps it |
| IRT-U-083 | U | Package folder watcher error (T0.25) | Error reported, folder watched again, a throwing subscriber does not leave the handler |
| IRT-U-084 | U | Open connections of an inbound TCP listener are capped | The 257th is closed, counted and logged once; a place is free again when one ends |
| IRT-I-001 | I | Builtin simulator package verified and active at start | |
| IRT-I-002 | I | Package rows persisted | `wp_integrations.packages` has state |
| IRT-I-003 | I | Upload `.wpkg` through API | 201 + Verified; invalid package → 422 with problems |
| IRT-I-004 | I | Load context isolation with two real packages | Two test packages using different versions of a NuGet library work side by side |
| IRT-I-005 | I | Connection create → start → connected → devices imported | Simulator connection with autoImport → registry devices created, states flowing |
| IRT-I-006 | I | Secrets stored encrypted and readable by connector | |
| IRT-I-007 | I | Restart node: connections restarted, cursors kept | Test connector: events numbered from its stored cursor, flushed before the cursor is saved → after a node restart, events 1…10 each once in the log |
| IRT-I-008 | I | Connection store survives restart | |
| IRT-I-015 | I | Rows changed by another node on PostgreSQL (T9.02l) | Disabled → stops; inserted → known and declared; deleted → gone |
| IRT-I-009 | I | Command through channel reaches simulator | |
| IRT-I-010 | I | Stop connection → devices stale | Stop through the API → `disabled`; root server health `unknown` in the log (STA marks the devices stale; the state API comes with T1.11/T1.19) |
| IRT-I-011 | I | Inbound webhook end-to-end | Test connector registers a webhook authenticated by its secret → POST with the wrong header 401; with the secret header 204 → event in log (the simulator has no webhook mode) |
| IRT-I-012 | I | Connection events timeline API | States with reasons over a fault/restart cycle |
| IRT-I-013 | I | A connector's dynamically-created device never loses its first report (T1.16d) | Test connector creates a device well after connect (`DeviceMap.Ready` already true) and reports a property on it in the same reconcile cycle that imports it → the property reaches STA, not counted unknown |
| IRT-I-014 | I | Protocol trace download (T1.16e) | Running connection: off → nothing; started through the API → the next exchange is in the text file with its secret masked; stopped → kept; unknown connection 404, no token 401; the simulator package's actions reach the runtime |
| IRT-U-061 | U | Upgrade migrates settings with JSON Patch | (T4.09) |
| IRT-U-062 | U | Upgrade rolls back when not connected within window | (T4.09) |
| IRT-U-063 | U | Bulk upgrade stops at first failure | (T4.09) |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.15 | §4, §5, §6 (packages table), §10 (package endpoints), §12–§14 (package parts) | IRT-U-001…IRT-U-025, IRT-I-001…IRT-I-004 |
| T1.16 | §6 (connections tables), §7, §8, §9, §10 (connection endpoints) | IRT-U-026…IRT-U-060, IRT-I-005…IRT-I-012; enables HST-I-008 (written in T1.02, skipped: adds the dev-seed steps for site, locations, tags, connections and import, HST §9) |
| T4.09 | §11 | IRT-U-061…IRT-U-063 |
| T1.16b | §3 (gate, silence, inbound permission) | IRT-U-064…IRT-U-066 (with INT-U-041, MOD-U-036, MOD-U-037) |
| T1.16d | §7.4, §8 dynamic device created after connect never loses its first report | IRT-U-070, IRT-I-013 |
| T1.16e | §8.1, §10 protocol trace of a running connection and its download, declared diagnostic actions | IRT-U-071…IRT-U-075, IRT-I-014 (with SCM-U-041, SCM-U-042) |
| T9.02l | §7.6 changes made on other nodes | IRT-U-085…IRT-U-091, IRT-I-015 |
| T3.11 | §10 diagnostics, test identity, discovery progress | IRT-U-076…IRT-U-079 |
