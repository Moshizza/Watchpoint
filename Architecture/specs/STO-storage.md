# STO — Storage (Store Interfaces and PostgreSQL Provider)

| | |
|---|---|
| Spec id | STO |
| Projects | `src/service/Watchpoint.Storage` (contracts, manager), `src/service/Watchpoint.Storage.Postgres` (provider), `tests/service/Watchpoint.Storage.Certification` (provider-agnostic suite) |
| Milestone | M1 |
| Tasks | T1.03 (§4–§6), T1.04 (§7–§8) |
| Design docs | [Data storage](../../docs/modules/data-storage.md) |

## 1. Purpose and scope

All database access goes through this module. It provides:

- the **store model**: four stores (configuration, state, history, audit), each mapped to a
  database through settings;
- the **provider contract** implemented once per database technology, and the PostgreSQL
  provider (default);
- connections (pooling, credentials, TLS), **migrations** (ordered, locked, versioned),
  health checks;
- the **configuration store** foundation used by every module's EF Core context, and the
  **state store** (snapshots) used by STA, ALM and CMD.

The history and audit store **contracts** are declared here; their behaviour and tables are
specified in [HIS](HIS-history.md) and [AUD](AUD-audit.md).

Not in scope: SQL Server provider and store migration (STO-MS, M11).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST (`IStartupTask`), SEC (bootstrap secrets, from T1.05), EF Core 10 (Relational), Npgsql + Npgsql.EntityFrameworkCore.PostgreSQL | Every module with persistent data |

## 3. Project layout

Log event ids: 1200–1249 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Storage/
├── Contracts/
│   ├── StoreKind.cs                 Configuration, State, History, Audit
│   ├── IStorageProvider.cs
│   ├── ProviderCapabilities.cs
│   ├── IStoreConnectionFactory.cs
│   ├── IModuleStorageRegistration.cs
│   ├── IStateStore.cs
│   ├── IHistoryStore.cs, HistoryRows.cs, HistoryFilters.cs   (history store contract; see HIS)
│   ├── IAuditStore.cs               audit rows, checkpoints, verification state (behaviour: AUD)
│   ├── StorageErrors.cs             error codes + StorageStartupException (exit codes)
│   ├── ConfigurationDbContextBase.cs, EntityConventions.cs (IVersioned, ITimestamped, StorageContextInfo)
│   ├── IStorageStartup.cs           wait for databases + migrations (called by HST start-up tasks)
│   ├── ModuleStorageServiceCollectionExtensions.cs   AddModuleStorage
│   └── StorageServiceCollectionExtensions.cs         AddWatchpointStorage
├── Internal/
│   ├── StorageSettings.cs, StoreMap.cs   settings → provider + connection per store (validated)
│   ├── StorageStartup.cs, MigrationRunner.cs, EfModuleMigrator.cs, ModuleContextActivator.cs
│   ├── StorageHealthCheck.cs
│   └── StorageMetrics.cs            meter + database size poller
└── StorageLog.cs

Watchpoint.Storage.Postgres/
├── PostgresProvider.cs
├── PostgresDataSources.cs           NpgsqlDataSource per database definition
├── PostgresStateStore.cs            (T1.04)
├── PostgresMigrationLock.cs         advisory lock
├── Sql/                             embedded SQL for state tables (T1.04)
└── PostgresStorageServiceCollectionExtensions.cs   AddPostgresStorage

Each module (example Registry):
Watchpoint.Registry/Storage/
├── RegistryDbContext.cs             provider-neutral model (inherits ConfigurationDbContextBase)
├── Postgres/RegistryPostgresDbContext.cs   empty derived class (own migration set)
└── Postgres/Migrations/…            EF Core migrations generated for PostgreSQL
```

Modules reference `Microsoft.EntityFrameworkCore.Relational` only. Provider packages
(`Npgsql.EntityFrameworkCore.PostgreSQL`, later `Microsoft.EntityFrameworkCore.SqlServer`)
are referenced only by `Watchpoint.Storage.*` and by the design-time tool project
`tools/Watchpoint.MigrationsDesign` (used by developers to generate migrations). ARCH-5
(TST §6) is adjusted accordingly: modules may reference EF Core *Relational*, not providers.

Everything modules and providers use is public in the `Watchpoint.Storage.Contracts` namespace
(ARCH-3: modules use other modules' types only from `.Contracts`; ARCH-4: nothing public in
`.Internal`), including `ConfigurationDbContextBase`. The host (T1.01) wires `IStorageStartup` into
its start-up phases (`Infrastructure`: `WaitForDatabasesAsync`, `Schema`: `MigrateAsync`) and maps
`StorageStartupException.ExitCode` to the process exit code.

## 4. Store model

```csharp
public enum StoreKind { Configuration, State, History, Audit }

public sealed record StoreBinding(StoreKind Kind, string ProviderId, string DatabaseKey);
// ProviderId: "postgres" (M1), "sqlserver" (M11)…
// DatabaseKey: key of a database definition in settings (Database:Databases:<key>)
```

Default mapping: all four stores → database key `default` → provider `postgres`.

### 4.1 Naming in the database

| Store | PostgreSQL schema | Tables |
|---|---|---|
| Configuration | one schema per module: `wp_<module>` (lowercase, e.g. `wp_registry`, `wp_identity`) | owned by the module's EF context |
| State | `wp_state` | `items`, `checkpoints` (§7.3) |
| History | `wp_history` | see HIS |
| Audit | `wp_audit` | see AUD |
| of all three but State | `wp_bi` | views for BI tools, no tables (RPT §7.1) |

Providers without schemas (MySQL, later) use table prefixes `<schema>__<table>`;
`IStorageNaming` hides this from modules.

Column naming: snake_case (EF Core naming convention configured by the base context);
timestamps `timestamptz` (UTC, millisecond precision); ids `uuid`; JSON documents `jsonb`.

## 5. Provider contract

```csharp
public interface IStorageProvider
{
    string ProviderId { get; }                         // "postgres"
    ProviderCapabilities Capabilities { get; }         // static values
    ProviderCapabilities CapabilitiesFor(DatabaseInfo info);   // with probed values (TimeSeriesExtension…)
    Task<Result<DatabaseInfo>> ProbeAsync(DatabaseDefinition db, CancellationToken ct); // version, edition, extensions, size
    void ConfigureDbContext(DbContextOptionsBuilder builder, DatabaseDefinition db, string migrationsHistorySchema);
    ValueTask<DbConnection> OpenConnectionAsync(DatabaseDefinition db, CancellationToken ct);   // pooled
    IStorageNaming Naming { get; }
    IMigrationLock CreateMigrationLock(DatabaseDefinition db);  // AcquireAsync(timeout, ct) → held lock or null on timeout
    Task BootstrapAsync(DatabaseDefinition db, IReadOnlyCollection<string> schemas,
        IReadOnlyCollection<StoreKind> stores, CancellationToken ct);  // §6.3 step 2; state tables when stores has State
    Task<IReadOnlyList<string>> MissingAsync(DatabaseDefinition db, IReadOnlyCollection<string> schemas,
        IReadOnlyCollection<StoreKind> stores, CancellationToken ct);  // T9.03: only looks, for an older program (§6.3)
    PoolStatistics? GetPoolStatistics(DatabaseDefinition db);  // null when the driver publishes its own pool metrics
    string Sanitize(string connectionString);           // password removed, for logs
    IStateStore CreateStateStore(DatabaseDefinition db);
    IHistoryStore CreateHistoryStore(DatabaseDefinition db);   // T2.13 (HIS §4–§7)
    IAuditStore CreateAuditStore(DatabaseDefinition db);   // T3.06 (AUD)
    IRevisionStore CreateRevisionStore(DatabaseDefinition db);   // T9.02m (§7.4)
    IBiAccess CreateBiAccess(DatabaseDefinition db, IReadOnlyCollection<StoreKind> stores);   // #943 (RPT §7.1)
}

public sealed record ProviderCapabilities(
    bool Schemas,                 // PostgreSQL true
    bool JsonDocuments,           // jsonb with indexing
    bool TimeSeriesExtension,     // TimescaleDB present (probed, not static)
    bool NativeCompression,
    bool ContinuousAggregates,
    bool Partitioning,
    BulkInsertMethod BulkInsert,  // BinaryCopy, BulkCopy, MultiRowInsert
    long? MaxDatabaseSizeBytes);  // null = unlimited (SQL Server Express: set)

public sealed record DatabaseDefinition(string Key, string ProviderId, string Host, int Port,
    string Database, string Username, string? PasswordRef, TlsMode Tls, string? ExtraOptions,
    IReadOnlyList<string> AdditionalHosts,            // multi-host failover (PostgreSQL)
    int MaxPoolSize)
{ public string? PasswordDev { get; init; } }        // ToString() prints provider://user@host:port/db, never a password

public interface IDatabasePasswordProvider            // default: PasswordDev; SEC (T1.05) registers the real one
{ ValueTask<string?> GetPasswordAsync(DatabaseDefinition db, CancellationToken ct); }

public enum TlsMode { Disable, Prefer, Require, VerifyCa, VerifyFull }

public sealed record DatabaseInfo(string ServerVersion, string? Edition,
    IReadOnlyList<string> Extensions, long SizeBytes);
```

`PasswordRef` is a SEC reference (`SecretRef` once SEC exists), resolved through
`IDatabasePasswordProvider` when a connection opens. Before T1.05, the password may be given in
clear in settings for Development only (`Database:Databases:default:PasswordDev`), refused
outside Development.

### 5.1 PostgreSQL provider specifics

- One `NpgsqlDataSource` per database definition (built with `NpgsqlDataSourceBuilder`),
  `Pooling=true`, `Maximum Pool Size` from settings (default 50), `Timeout=15`,
  `Command Timeout=30`, `Keepalive=30`. With `AdditionalHosts` there is one for each server, with other times (§7.8).
- The probe lists installed extensions; **optional** `timescaledb` sets the `TimeSeriesExtension`
  capability (and compression/continuous aggregates). Missing `timescaledb` is a warning
  (`STO1203`), not an error. `pgcrypto` is not required: `gen_random_uuid()` is built into
  PostgreSQL since 13.
- Connections open asynchronously only (the password provider is asynchronous). A synchronous access works only while the
  pool has an idle connection, so the analyzer refuses it in `src/` (WP0006, TST §7); modules with synchronous reads
  load what they need into memory at start-up (#369).
- Pool statistics are not exposed by Npgsql's API: pool usage comes from Npgsql's own meter
  (`Npgsql`, `db.client.connections.usage`), exported with the node's metrics.
- Minimum server version: 16. Lower → `storage.provider.unsupported_version`.
- EF Core 10.0.16 or newer: several parts of a node can be the first to use a context at the same moment, and older versions could fail then (#891).
- EF Core: `UseNpgsql(dataSource, o => o.MigrationsHistoryTable("__ef_migrations", schema))`,
  `UseSnakeCaseNamingConvention()` (EFCore.NamingConventions, Apache-2), no lazy loading,
  `QueryTrackingBehavior.NoTracking` by default. An entity that is loaded and then edited in place
  must be loaded with `AsTracking()` (or passed to `Update`): otherwise `SaveChanges` writes nothing.
  Test contexts on SQLite set `NoTracking` too, so the unit tests catch a missing `AsTracking()`
  (ARCH-12, T0.21).

## 6. Connections, migrations, health

### 6.1 `IStoreConnectionFactory`

```csharp
public interface IStoreConnectionFactory
{
    DatabaseDefinition GetDatabase(StoreKind store);
    IStorageProvider GetProvider(StoreKind store);
    ValueTask<DbConnection> OpenConnectionAsync(StoreKind store, CancellationToken ct);   // pooled
}
```

### 6.2 Module registration

```csharp
public interface IModuleStorageRegistration
{
    string Module { get; }                    // "Registry" → schema wp_registry
    Type DbContextType { get; }               // RegistryDbContext (neutral)
    IReadOnlyDictionary<string, Type> ProviderContexts { get; }  // "postgres" → RegistryPostgresDbContext
    int Order { get; }                        // migration order (ModuleCatalog order by default)
}

// in a module's ConfigureServices:
services.AddModuleStorage<RegistryDbContext>("Registry", providers => providers
    .Add<RegistryPostgresDbContext>("postgres"));
// registers IDbContextFactory<RegistryDbContext> that creates the provider-specific subclass.
// Contexts have the constructor (DbContextOptions options, StorageContextInfo info) and override
// OnModuleModelCreating(ModelBuilder); StorageContextInfo = (Module, IStorageNaming, TimeProvider).
```

`ConfigurationDbContextBase`:

- sets default schema from the module name;
- applies conventions: `uuid` ids with value converters for Kernel id types
  (`DeviceId` ↔ `uuid`), string-id converters, `DateTimeOffset` UTC enforcement (values with
  non-zero offset throw on save) and precision 3 (milliseconds), `LocalizedName` as JSON
  `{"default": …, "translations": {…}}` (`jsonb` on PostgreSQL; `LocalizedNameJsonConverter`);
- adds a `row_version bigint` concurrency token to entities implementing `IVersioned`
  (incremented by the base `SaveChangesAsync`, never by the database), used for ETags;
- adds `created_at`, `updated_at` to entities implementing `ITimestamped`.

### 6.3 Migration runner (startup phase `Schema`)

1. For each database used by any store: acquire the **migration lock**
   (PostgreSQL: `pg_try_advisory_lock(hashtext('watchpoint.migrations'))` polled every 250 ms on
   a dedicated connection; timeout 10 minutes → `storage.migration.lock_timeout`, exit 70).
   The configuration database comes first.
2. In the configuration database, before anything is written: do the versions fit (below)? Then write down this node and, when it is newer, the version.
3. Create schemas if missing; run provider bootstrap SQL (state tables §7.3) idempotently.
   Each statement in a transaction of its own: other nodes write these tables meanwhile, so a start never holds the lock of one
   table while it waits for another.
4. For each module registration in `Order`: `context.Database.MigrateAsync()`. Then, in the configuration database, the
   revisions and their triggers (§7.4).
5. Release the lock. Log each applied migration (`STO1210`).

Rules:

- **A migration only adds** (tables, indexes, columns that are nullable or have a default). What it makes useless is removed one **minor** version later at the
  earliest, when no program uses it any more. Nodes of two neighbouring minor versions work on one database while a cluster is updated (CLU §10), and only this rule
  makes that safe. ARCH-15 (TST §6) checks it; a migration that removes something is entered there with its reason.
- **Which version may start** (T9.03, `VersionCompatibility`): `wp_config.program_version` keeps the newest version that migrated the database,
  `wp_config.running_programs` the nodes that run on it: written at the start and every minute, removed at the stop, not counted after 3 minutes of silence. Times are the
  database's. Like `module_revisions` (§7.4) both belong to the storage itself: no module's model has them. Major and minor version count, also on a single node without a cluster:

  | This program | What happens |
  |---|---|
  | Older than the database by more than one minor version, or of an older major version | It stops: 1227, `storage.version.program_too_old`, exit 70. Install the version of the database, or restore a backup made with this version |
  | Older, by one minor version or only by the build | It starts and logs 1231. It uses the tables, functions and settings as the newer version made them (below). It does not set the version back |
  | Newer, by any number of versions (an update, a restored backup) | It migrates as usual, |
  | … but a node of a version more than one minor version older, or of another major version, runs now | It stops: 1228 with the names and versions of these nodes, `storage.version.nodes_too_old`, exit 75. Update or stop them first |

  A refusal changes nothing in any database: what starts before the migrations and writes by itself (the audit writer) waits for `DatabaseGate`, which the check opens. The version is written before the first migration, because one that stops half way has changed the database as well. A node that
  was cut off from the database for more than 3 minutes and finds it too new afterwards logs 1227 and stops; until its next beat (a minute) it can still write.
- **An older program changes the shape of nothing** (`DatabaseGate.IsNewerAsync`): its scripts are idempotent, but `CREATE OR REPLACE`, triggers, indexes and
  compression settings would come back in their older form. So the runner makes no schemas, tables, migrations or triggers; it looks whether the schemas, tables and its own
  migrations are there. The audit and the history store do the same with their scripts, and read the version again each time, under their lock, because another node can be
  updated while this one runs. Only the partitions of the coming months are still made: they are room for data. If something is missing, the update of the newer version has not finished:
  1230, `storage.version.database_incomplete`, exit 75; the audit and the history store wait for it and try again.
- **Views for BI tools** (`wp_bi`, RPT §7.1) hold on to the columns they read. When PostgreSQL refuses a migration for that reason (2BP01, 0A000), the runner drops
  them (`IStorageProvider.MakeWayAsync`) and runs the module's migrations once more; the history and the audit store do the same with their scripts. The node makes
  the views again by itself.
- A migration failure stops start-up (`StorageStartupException`, exit 70) and leaves the lock released.
- Start-up wait (`IStorageStartup.WaitForDatabasesAsync`): probes each database, retrying after
  1, 2, 4, 8, then every 15 s (`STO1202`) until `Database:StartupWait`; then
  `storage.unavailable` with exit 75. An unsupported version stops at once (exit 70); invalid
  settings stop with exit 78.
- Start-up loads (`IStorageStartup.LoadAsync`: registry, stored types, users and sessions) follow the same rule: while the
  database is unavailable (transient driver error, connection failed without SQLSTATE, class 57P) the load runs again with
  these delays until `Database:StartupWait`, then exit 75; any other failure stops the start at once (exit 70).
- Downgrades are not supported beyond the neighbouring minor version (above); restore from backup instead (DEP).

### 6.4 Health checks

`StorageHealthCheck` (tags `ready`): for each database, `SELECT 1` with 2 s timeout;
reports provider, server version, pool statistics. Unhealthy → node not ready.

## 7. Configuration and state stores

### 7.1 Configuration store

Modules use `IDbContextFactory<TModuleContext>` (short-lived contexts per operation).
Transactions across modules are **not** allowed (each module owns its schema); cross-module
consistency uses the configuration publish process (CFG) or the event log.

Entity conventions every module follows:

| Convention | Rule |
|---|---|
| Primary key | `id uuid` from Kernel ids (generated in code) |
| Concurrency | `row_version bigint` via `IVersioned` |
| Timestamps | `created_at`, `updated_at timestamptz` via `ITimestamped` |
| Soft delete | Not used by default; modules that need history of deletions use the event log |
| JSON columns | `jsonb` for validated documents (attributes, settings, translations) |
| Foreign keys | Within a module schema: real FKs. Across modules: plain `uuid` columns validated by the owning module's contract (no cross-schema FKs) |

### 7.2 State store contract

```csharp
public interface IStateStore
{
    // Writes a batch of item upserts/deletes and the consumer checkpoint for one partition, atomically.
    // false: the stored checkpoint is newer than batch.CollectedAt (another node owns the partition), nothing written.
    Task<bool> WriteSnapshotAsync(StateSnapshotBatch batch, CancellationToken ct);

    // Reads all items of a kind for given partitions (recovery); streamed.
    IAsyncEnumerable<StateItem> ReadItemsAsync(string kind, IReadOnlyCollection<int> partitions, CancellationToken ct);

    Task<IReadOnlyDictionary<int, long>> ReadCheckpointsAsync(string consumer, CancellationToken ct);
}

public sealed record StateSnapshotBatch(string Consumer, int Partition, long Sequence,
    IReadOnlyList<StateItem> Upserts, IReadOnlyList<StateItemKey> Deletes)
{
    public long CollectedAt { get; init; } = Sequence;   // higher than Sequence in the batches before the last one
}

public sealed record StateItem(string Kind, Guid Key, int Partition, ReadOnlyMemory<byte> PayloadJson, long Sequence);
public sealed record StateItemKey(string Kind, Guid Key);
```

- `Kind` values: `device` (STA), `alarm` (ALM), `command` (CMD), `rule-window` (ALM), others
  added by modules; lowercase, ≤ 32 chars.
- `Consumer` is the logical owner of checkpoints (e.g. `state`, `alarms`, `commands`).
- `Sequence` in items = event-log sequence of the last change reflected (debug/consistency).
- The `IStateStore` resolved from DI wraps the provider's store: it validates batches
  (`StateStoreRules`: ≤ 5,000 items → else `StorageException` `storage.state.batch_too_large`; kinds
  and consumers `^[a-z][a-z0-9-]*$`, ≤ 32 chars → else `ArgumentException`; items in the batch's
  partition) and records the snapshot metrics and `STO1220`.
- `ConfigurationDbContextBase.SaveChanges*` turns `DbUpdateConcurrencyException` into
  `StorageException` with `storage.concurrency.conflict` (arg `entity`).

### 7.3 State tables (PostgreSQL)

```sql
CREATE SCHEMA IF NOT EXISTS wp_state;

CREATE TABLE IF NOT EXISTS wp_state.items (
  kind        text        NOT NULL,
  key         uuid        NOT NULL,
  partition   smallint    NOT NULL,
  payload     jsonb       NOT NULL,
  sequence    bigint      NOT NULL,
  updated_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (kind, key)
);
CREATE INDEX IF NOT EXISTS items_kind_partition ON wp_state.items (kind, partition);

CREATE TABLE IF NOT EXISTS wp_state.checkpoints (
  consumer    text        NOT NULL,
  partition   smallint    NOT NULL,
  sequence    bigint      NOT NULL,
  written_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (consumer, partition)
);
-- Which event-log stream a checkpoint belongs to (#469). NULL: written by an older version.
ALTER TABLE wp_state.checkpoints ADD COLUMN IF NOT EXISTS stream bigint;

-- The streams of the event log as last seen (PIP §5.6): one row per stream, read through IEventLogIdentityStore.
CREATE TABLE IF NOT EXISTS wp_state.log_streams (
  stream               text        NOT NULL PRIMARY KEY,
  generation           int         NOT NULL,   -- how many times it was found replaced
  created              bigint      NOT NULL,   -- ticks of the stream's creation time
  sequence             bigint      NOT NULL,   -- the newest record seen, its message id and time
  record_id            text,
  record_time          timestamptz,
  replaced_at          timestamptz,            -- the last replacement and what was lost
  newest_had           timestamptz,
  newest_now           timestamptz,
  acknowledged_at      timestamptz,
  acknowledged_by      text,
  recreate_claim_until timestamptz,            -- one node creates a missing stream again
  resume_from          bigint,                 -- where followers go on in the new stream (PIP §5.6)
  known_as             bigint                  -- the creation time positions were stored with, for a stream that moved to the store of a cluster (CLU §4.3)
);
```

A batch carries the stream its sequences belong to. A batch of another stream than the stored one is not written. After the event log was
lost or restored, a batch with `ResetFrom` lowers the checkpoint (and takes the new stream) only while the stored checkpoint is still the one
that was read, so a node that had the partition before cannot do it again (#469).

`WriteSnapshotAsync` (PostgreSQL): one transaction; first the checkpoint upsert, `sequence = GREATEST(stored, new)` where the stored one is
not newer than `CollectedAt`: no row means that another node wrote later, and nothing is written (#447). Its row lock lets one node at a
time write a partition of a consumer. Then upserts via a single
`INSERT … SELECT FROM unnest(@kinds, @keys, @partitions, @payloads, @sequences) ON CONFLICT
(kind,key) DO UPDATE …`; deletes via `DELETE … WHERE (kind,key) IN (SELECT * FROM unnest(…))`;
commit. Several upserts of the same key in one batch: the last wins. Batches up
to 5,000 items; larger inputs are split by the caller
(STA) into several batches, **with the checkpoint written only in the last one**.

Tables are created by the provider bootstrap (§6.3 step 2), not EF migrations (they are
provider-owned infrastructure).

### 7.4 The configuration on every node (T9.02m)

Modules keep their configuration in memory, so a node of a cluster has to learn what another node wrote, published or not.
There is one mechanism for all of them, in the configuration database.

- **`wp_config.module_revisions`** has one row per part: `module`, `revision`, `written_by` (the last transaction that raised it),
  `revision_before` (the revision before that transaction).
- **The database raises it.** Every table of the list below has a trigger `wp_module_revision` that raises the revision of its part
  before each statement that writes. So no write can be forgotten, whatever its way. The migration runner creates the triggers from
  the list (`ConfigurationParts.Tables`); it leaves a trigger that is as it should be, and a new or changed one raises the revision.
- **Columns that say nothing about the configuration do not count.** The trigger names the others, so a column added later counts.
  A migration that drops a column named there first drops the trigger; the runner creates it again.
- **The row stays locked until the transaction ends.** A transaction that writes several parts does it in the order of the module
  catalogue (CFG §7.1), and does nothing slow after its first write.
- **Every 2 s** a node of a cluster compares the revisions (`ConfigurationRevisions`) and asks the modules whose part moved to read
  it again (`IConfigurationPart`). The first comparison reads every part: what was written while the node started may have been
  missed. A node on its own compares nothing.
- **A part that cannot be read** keeps its last good state, is tried again every 2 s and holds up no other part (log 1222). After
  60 s, or 60 s without the revisions, health says so (HLT §5, log 1223). Rights are stricter (RGT §11.1).
- A publish uses the same revisions to notice what it did not know: CFG §7.1.
- **A direct write**, without a publish, of alarm rules, overrides, procedures, alarm settings, channels, notification templates, contacts and
  subscriptions does the same (`IConfigurationWriter`): it brings the node up to date with the part and holds it, checks and writes in one transaction,
  and asks before the commit whether another node wrote the part since. If so, everything is rolled back and the check runs again (log 1225), three
  times at most, then `common.version.conflict` (409). A node that cannot read what another one wrote refuses the write: `storage.unavailable`
  (log 1226). What is in memory changes after the commit, never before. The writes of one part take turns on a node, also on a node on its own.
- Other direct writes do not need it: users, grants, maintenance periods, history policies and health thresholds compare the stored version in the
  database, and a user changes only their own notification settings.

| Part | Tables | Does not count |
|---|---|---|
| `Alarms` | `wp_alarms`: `rules`, `rule_overrides`, `procedures`, `settings` | |
| `Scheduling` | `wp_scheduling`: `calendars`, `holiday_sets` | |
| `Notifications` | `wp_notifications`: `channels`, `templates`, `contacts`, `rosters`, `subscriptions` | |
| `NotificationSettings` | `wp_notifications`: `user_settings`; apart, so that no publish makes a user wait who changes their own settings | |
| `History` | `wp_historyconfig`: `policy_overrides`, `settings` | |
| `Health` | `wp_health`: `settings` | |
| `Maintenance` | `wp_maintenance`: `periods` | `last_notice_at`: when a reminder was sent |
| `Reports` | `wp_reports`: `templates` | |
| `Synoptics` | `wp_synoptics`: `documents` | |
| `Automations` | `wp_automations`: `definitions` | |
| `Scripts` | `wp_scripting`: `scripts`, `http_endpoints` | |
| `Identity` | `wp_identity`: `users` | `last_sign_in_at`, `row_version`, `updated_at`: a sign-in writes them |

**Not in the list** (STO-I-020 fails for a table that is in neither):

| Tables | Why |
|---|---|
| `wp_rights` | A revision of its own, raised in the same transaction, with a stricter rule when it is unread (RGT §11.1) |
| `wp_registry` | A revision of its own with a journal of changes, compared every 2 s (REG §7.1); a publish and health treat it as a part (`ISelfRevisionedPart`) |
| `wp_integrations` | Connections, hosts and their settings are compared every 2 s by the runtime itself (IRT §7.6) |
| `wp_identity`, the others | Sessions have their own comparison (IDN §6.2). Identity providers, lockouts, second factors, passwords used before, workstations and external identities are read from the database when they are needed |
| `wp_licensing` | Every node checks the licence again every 10 min |
| `wp_model`, packages in `wp_integrations` | Each node compares the stored packages every 2 s and registers the types itself; a publish and health treat them as a part (IRT §4.6) |
| `wp_secrets`, `wp_files`, `wp_audit`, `wp_api`, `wp_commands`, `wp_maintenance.impact_tokens` | Read from the database when they are needed |
| `wp_reports`: `schedules` | Read from the database when they are needed; SCH asks for their triggers every minute (RPT §8.2) |
| `wp_config` | Drafts, versions and locks are read from the database when they are needed |
| `wp_notifications`: `requests`, `messages`, `roster_calls`, `quota_counters`, `modems`, `verifications`; `wp_scheduling`: `trigger_state`; `wp_reports`: `runs`; `wp_video`: `exports` | Work in progress, read from the database |
| `wp_automations`: `versions`, `engine` | A version never changes and is read when a run needs it; the snapshot of the engine is read once at the start, afterwards every node follows the log (AUT §7.1) |
| `wp_history`, `wp_state`, `wp_health.metrics_5m`; `wp_automations`: `runs`, `run_steps`, `history`; `wp_scripting`: `kv`, `storage` | Data, not configuration |

### 7.5 Two transactions that meet (#953)

PostgreSQL ends one of two transactions that wait for each other (`40P01`), that cannot be put in an order (`40001`) or that waited too long for a lock (`55P03`). Then
**nothing** of the ended one is written, and nothing is wrong with the database or the program. `WriteCollision.Is` is the one place that knows these codes, wherever
in the chain of exceptions they are. The rule for every write of configuration and registry:

- The whole transaction is refused with `409` and a code that ends in `.write.busy` (`registry.write.busy`, else `storage.write.busy`): never `500`, never "the database is away".
- **The server does not repeat it**, neither a statement nor the whole write. The person, or the client with its key, sends it again: the refused attempt has left no row, no
  entry of the audit trail and no event, and its answer is not kept under the `Idempotency-Key` (API §5.5).
- One exception: a direct write that is refused because another node changed the part runs its check again, as §7.4 says.
- Only these codes count: with them the database itself says that it ended the transaction. When nobody knows how it ended (the connection is lost at the commit), the answer stays
  what it was (`500`, or `config.publish.unconfirmed`, CFG §7.3), never "send it again". A request that writes in several transactions may have done an earlier one:
  so the text of `storage.write.busy` asks the person to look first.
- What a collision ends *after* the commit (a reader, a follow-up) does not make a done write "busy".

Who decides: `ConfigurationWriter` (1232), `RegistryWriter` (REG §6), the publish (CFG §7.3); for every other endpoint the pipeline of the API (API §4, 2038).

### 7.6 A file that never replaces another one (#953)

`FinalName` is the one place for a file that must be complete or absent and must not replace another one: the master key (SEC §6.2), files of the history archive (HIS), packages fetched
from the shared catalogue (IRT §4.6).

1. The content goes into a file with a name of its own (`<name>.<random>.tmp`) in the same folder and is flushed.
2. `TryGiveName` gives it the name in **one step that the system refuses when the name is taken**: on Windows the move without replacing; on Linux a hard link, and where the file
   system has none a rename that may not replace (`renameat2`). So of several processes exactly one gets the name, and the others still have their content and are told.
   `File.Move` alone looks first and renames then on Linux.
3. `FlushFolder` makes the name last through a power cut.
4. `OpenRead` reads it. On Windows a file has its name a moment before step 2 is over, and until then only a reader that shares the deletion is let in. A package shares the deletion
   too, but not writing: a person may still be copying one into the folder.

An `IOException` of 2 and 3 carries the error number of the system in `HResult`, as those of .NET do: who tells a full or a read-only disk apart (RPT §8.6) does so at the last step too (#970).

A file system that knows neither (some network and cloud folders) can only look first: there two that finish in the same moment are not kept apart.

### 7.7 A write that only one of two servers has (T9.04, ADR-006)

With two database servers a commit waits until both have it. PostgreSQL gives the wait up when the command takes longer than its time, when its caller cancels it, or when somebody
ends it on the server. It then answers **success**, with a warning beside it: the write is on one server only. When that one is lost, the write is gone. So such a write is **unanswered**:
never told as done, and never simply done again.

**One place asks.** `UnconfirmedWrite` (contract) and the provider of PostgreSQL look after every write whether the warning came, and throw `UnconfirmedWriteException`. It is a
`DbException` that passes (`IsTransient`): who knows a connection that is lost at the commit treats it the same. The warning is known by the function of the server that writes it, not by its
text, which is in the language of the server.

| Write | Who asks |
|---|---|
| EF Core: `SaveChanges`, a transaction, `ExecuteUpdate`, `ExecuteDelete`, SQL | an interceptor in every context; a module does nothing. The exception comes without the `DbUpdateException` that EF Core puts around it, because most who catch that one take it as "another one stored the row first" |
| The driver: a transaction | `CommitConfirmedAsync` instead of `CommitAsync` |
| The driver: a command of its own | `ExecuteConfirmedAsync` instead of `ExecuteNonQueryAsync`, on a connection of `OpenAsync` |

The analyzer refuses the three calls of the driver that go around it (WP0008, TST §7).

**What is found is not yet done.** After an unanswered write everybody can read the row. Who tries again finds it "already there", writes nothing, and a commit that wrote nothing does not
wait: the same write would be told as done although one server has it. So the process remembers for each database that something is **owed**. Until it is paid, every commit, every update that finds nothing
to change and every insert that meets an existing row first writes a small mark into the log of the database, which waits for the second server and so for everything before it. Who looks for
a write of before without writing calls `ConfirmEarlierAsync` (the head of the audit chain, the version of a publish). Who only reads does not wait. With two servers a commit that failed
in any other way (the connection was lost) is owed too. While nothing is owed this costs the look at two numbers: no query, no commit that waits longer.

**Who repeats, and who must not:**

| Group | Writers | After an unanswered write |
|---|---|---|
| Requests of a person or a program | every endpoint of the API: configuration, rights, users, sessions, secrets, files, drafts, maintenance, exports | **Not repeated.** `503 storage.write.unconfirmed` (2040); the text asks to look first. The `Idempotency-Key` keeps this answer, so the same request does not run again (API §5.5) |
| Direct writes of the configuration | `ConfigurationWriter` (§7.4) | **Not repeated**: its own write has raised the revision and must not be taken for one of another node |
| Publish | `PublishOrchestrator` | **Not repeated.** It asks under the publish lock whether the version is there, confirmed; without an answer `config.publish.unconfirmed` (CFG §7.3) |
| Commands | none in the database: they are in the event log | **Never sent again** because of the database. The first record in the history is written by the group "History" |
| Notifications | the outbox (NOT) | The request is stored again under its id, which makes one of it. A message goes out only after its claim is **confirmed**. An unanswered "sent" stays as it is; when it is lost with the server, the claim ends and the message goes out a second time: rather twice than never |
| Audit trail | `AuditWriter` (AUD §5) | The batch is written again **only when it is known not to be there**. It asks the head of the chain until there is an answer, and takes what it finds only when it is confirmed |
| History | the consumers of the event log (HIS) | Repeated: the event is acknowledged after the commit only, and a record that is there is left as it is |
| State and positions | snapshots (§7.2), the engine and the run history of automations, `recorded`, positions of schedules | Repeated with the next snapshot; an older one never replaces a newer one |
| Housekeeping | retention, archive, aggregates, erasure, collection of files, cleaning | Repeated by the next pass, which looks anew at what is left |
| Claims between nodes | exports, schedules of reports, upgrades, warnings of the licence | The claim counts as not taken; the next round finds it taken or free, confirmed |
| Start | tables, migrations, revisions, running versions | The start waits and tries again (§6.3); every step may run twice |

**Limits.** Who only reads can see a write that one server has, and it can be gone after a change of server. The memory of what is owed is that of the process: another node that finds the
row does not know of it. When a node is stopped while the audit trail waits for an answer, the batch goes to its file and may be in the trail twice, never not at all.

### 7.8 Which of several servers a node works with (T9.04, ADR-006)

Only with `AdditionalHosts`. With one server nothing of this section runs: the same data source, the same settings, no query more.

- The node chooses the server itself (`PostgresServers`), not the driver. It asks each one every 2 s, on a connection of its own (`watchpoint-watch`), whether it is a primary and on which **timeline**:
  each promotion begins a new one with a higher number. Connections go to the **primary of the newest timeline** the node knows, and to no other one. An old primary that
  nobody has stopped still answers, with old rights and old settings; it is not used, not even when the new one is away, and the log says so (1242).
- A new connection is asked the same before it is used. When the server changes, the idle connections to the old one are closed, and the others when they are given back. A context of EF Core
  that was made before gets a connection to the new one when it opens the next time.
- A server without an answer for 6 s is not used any more. Who needs a connection while there is none waits up to 3 s, which is enough for an ordered change, and then gets a failure that passes, as
  with a database that is away. A node that starts asks all servers once before it takes one.
- **Every commit waits for the second server**: each connection starts with `synchronous_commit=on`, which counts more than the setting of the server, the database or the user. A server with `off` would answer without
  waiting, and without the warning of §7.7. Whether there is a second server to wait for is the setting of the server.
- **A write that hangs** on a server that is gone is given up before the other one takes its place: `Command Timeout` 20 s instead of 30, and 5 s instead of 15 to connect. The driver
  tries to end the command on the server on a new connection first, so it is over after 25 s, at most 27 s. A commit waits 7 s at most for a standby that has just lost its network (ADR-006 §4.1). `ExtraOptions` can change both times. What was
  given up is unanswered (§7.5, §7.7), and its connection does not go back to the pool.

**Limits.** An old primary can be read for up to 2 s after a promotion, longer by what was already being read. What the node knows is in its memory: one that starts while only the old primary can be reached
takes that one. After a restore into a new server, whose timelines begin again at 1, the nodes have to be started again.

## 8. Settings

| Key | Type | Default | Notes |
|---|---|---|---|
| `Database:Databases:<key>:Provider` | string | `postgres` | |
| `Database:Databases:<key>:Host` | string | `localhost` | |
| `Database:Databases:<key>:Port` | int | 5432 | |
| `Database:Databases:<key>:Name` | string | `watchpoint` | |
| `Database:Databases:<key>:Username` | string | `watchpoint` | |
| `Database:Databases:<key>:PasswordRef` | string | `bootstrap:database.default` | SEC bootstrap secret reference |
| `Database:Databases:<key>:PasswordDev` | string | — | Development only |
| `Database:Databases:<key>:Tls` | enum | `Prefer` (Production bundled: `Require`) | |
| `Database:Databases:<key>:AdditionalHosts` | list | [] | `host:port` of the other servers of the same database (§7.8) |
| `Database:Databases:<key>:MaxPoolSize` | int | 50 | 5–500 |
| `Database:Stores:Configuration` / `State` / `History` / `Audit` | string | `default` | database key |
| `Database:StartupWait` | duration | `PT5M` | How long start-up waits for the database before exit 75 |

## 9. Errors

| Code | Kind | When |
|---|---|---|
| `storage.unavailable` | Unavailable | Database unreachable (args `store`) |
| `storage.provider.unknown` | Validation | Settings reference an unknown provider |
| `storage.provider.unsupported_version` | Unprocessable | Server version too old (args `minimum`, `actual`) |
| `storage.migration.failed` | Internal | Migration error (args `module`, `migration`) |
| `storage.migration.lock_timeout` | Unavailable | Could not get migration lock |
| `storage.version.program_too_old` | Conflict | The database was migrated by a version this program does not understand (args `program`, `database`; §6.3) |
| `storage.version.nodes_too_old` | Conflict | Running nodes would not understand the database after this program migrated it (args `program`, `nodes`; §6.3) |
| `storage.version.database_incomplete` | Conflict | A newer version began to update the database and did not finish (args `database`, `missing`; §6.3) |
| `storage.concurrency.conflict` | PreconditionFailed | `row_version` mismatch on save (mapped by modules to `common.version.conflict`) |
| `storage.write.busy` | Conflict | Another write was in the way and the database ended this one; nothing of that transaction is written (§7.5) |
| `storage.write.unconfirmed` | Unavailable | One of two database servers has the write, the second one did not answer in time: it may stay, and it may be lost (§7.7). Not sent again without looking |
| `storage.state.batch_too_large` | Validation | > 5,000 items in one batch (args `count`, `max`) |
| `storage.module.context_missing` | Validation | A module registered no context for the configured provider (args `module`, `provider`); start-up stops with exit 78 |
| `storage.settings.invalid` | Validation | Storage settings invalid; field errors name the keys (unknown database key, `PasswordDev` outside Development, insecure remote TLS, port/pool out of range, bad `StartupWait`) |

## 10. Observability

| EventId | Level | Message |
|---|---|---|
| 1201 | Information | Database {Key} ({Provider} {Version}) reachable |
| 1202 | Warning | Database {Key} unreachable, retrying in {DelayMs} ms |
| 1203 | Warning | TimescaleDB extension not available on {Key}; history uses plain partitioning |
| 1204 | Warning | Storage settings: {Warning} (e.g. TLS disabled for a remote host with `AllowInsecureRemote`) |
| 1210 | Information | Applied migration {Migration} for module {Module} |
| 1211 | Error | Migration {Migration} for module {Module} failed |
| 1212 | Information | Waiting for the migration lock of database {Key} |
| 1220 | Debug | State snapshot written: consumer {Consumer}, partition {Partition}, {Upserts} upserts, {Deletes} deletes, sequence {Sequence} |
| 1221 | Warning | The revisions of the configuration cannot be read (once per outage, §7.4) |
| 1222 | Warning | Configuration of {Part}, changed on another node, could not be read; tried again every 2 s (once per outage) |
| 1223 | Error | Configuration of {Part} not up to date for 60 s: this node goes on with the last good state |
| 1224 | Information | Configuration of {Part} up to date again |
| 1225 | Information | A direct write of {Part} runs again: another node wrote it since the check (§7.4) |
| 1226 | Warning | Direct write of {Part} refused: what another node changed could not be read (§7.4) |
| 1227 | Critical | This program is too old for the database: both versions and what to do (§6.3) |
| 1228 | Critical | Nodes still run on a version too old for this program: their names and versions and what to do (§6.3) |
| 1229 | Warning | The other nodes could not be told in the database whether this program runs |
| 1230 | Critical | The update of the database to a newer version has not finished: what this program misses (§6.3) |
| 1231 | Information | The database is of a newer version: this program changes none of its tables (§6.3) |
| 1232 | Warning | Nothing written in {Part}: the database ended the write because of another one (§7.5) |
| 1240 | Information | Database {Key} is used on server {Server} (timeline {Timeline}), §7.8 |
| 1241 | Warning | Server {Server} is not the primary any more, and no other one is yet |
| 1242 | Error | Server {Server} still answers as the primary with an old timeline; it is not used |

Metrics (`Watchpoint.Storage`): `watchpoint.storage.snapshot.duration` (ms, tag `consumer`),
`watchpoint.storage.snapshot.items` (counter), `watchpoint.storage.pool.busy` (gauge, tag
`database`), `watchpoint.storage.database.size` (gauge, bytes, polled every 10 min).

## 11. Security

- Passwords from SEC references (or Development settings); never logged (connection strings
  logged with `Password` removed via `NpgsqlConnectionStringBuilder` sanitisation).
- Production default TLS `Require` for non-local hosts; `Disable` allowed only for
  `localhost`/Unix socket (validation error otherwise unless
  `Database:AllowInsecureRemote=true`, logged warning).
- Database roles (created by DEP installer): `watchpoint_app` (DML on wp_* schemas,
  DDL only through migration role), `watchpoint_migrate` (DDL), `watchpoint_report`
  (read-only views, M5). In M1 a single role may be used in Development.

## 12. Tests

Unit: `tests/service/Watchpoint.Storage.Tests`. Integration and certification:
`tests/service/Watchpoint.Storage.Certification` (`StorageCertificationTests`: STO-I-007…014, and
the `CertificationContext` module whose provider migration each provider supplies) with
`Watchpoint.IntegrationTests/Storage/PostgresCertificationTests` deriving from it for PostgreSQL
(plus STO-I-015). STO-I-001…006 are PostgreSQL-specific and live in
`Watchpoint.IntegrationTests/Storage/PostgresStorageTests`.

| Id | Layer | Test | Given / When / Then |
|---|---|---|---|
| STO-U-001 | U | Default store mapping | No settings → four stores → `default` → `postgres` |
| STO-U-002 | U | Unknown database key rejected | Store History → `archive` (undefined) → settings validation error |
| STO-U-003 | U | Unknown provider rejected | `Provider: oracle` (not installed) → `storage.provider.unknown` |
| STO-U-004 | U | Dev password refused in Production | Production + `PasswordDev` → validation error |
| STO-U-005 | U | Insecure remote refused | Host `10.0.0.5`, `Tls: Disable` → validation error; `localhost` → ok |
| STO-U-006 | U | Naming: schema per module | Module "Registry" → `wp_registry` |
| STO-U-007 | U | Naming: table prefix fallback | Provider without schemas → `wp_registry__devices` |
| STO-U-008 | U | Id value converter round-trip | `DeviceId` ↔ `Guid` |
| STO-U-009 | U | Non-UTC DateTimeOffset rejected on save | Entity with +01:00 → `InvalidOperationException` |
| STO-U-010 | U | `row_version` increments on modification | Modified entity saved → version +1; unchanged → no change |
| STO-U-011 | U | Timestamps set | New entity → created=updated=now (TestClock); modified → updated changes |
| STO-U-012 | U | Migration order follows registrations | Three registrations orders 3,1,2 → migrated 1,2,3 |
| STO-U-013 | U | Migration failure stops and releases lock | Fake provider throwing in module 2 → exception; lock released; module 3 not run |
| STO-U-014 | U | Connection string sanitised in logs | Log contains host/db but not password |
| STO-U-015 | U | Startup wait then exit code 75 | DB never reachable, StartupWait PT1M (TestClock) → `storage.unavailable` and exit request 75 |
| STO-U-016 | U | State batch over 5,000 rejected | → `storage.state.batch_too_large` |
| STO-U-017 | U | State kind validation | Kind `Device` (uppercase) or > 32 chars → argument exception |
| STO-U-018 | U | Module registration requires provider context | `AddModuleStorage` without `postgres` context while provider postgres configured → startup validation error naming the module |
| STO-U-019 | U | DbContext factory creates provider subclass | postgres configured → `RegistryPostgresDbContext` instance |
| STO-U-020 | U | NoTracking default | Queried entity not tracked |
| STO-U-021 | U | LocalizedName JSON column mapping | Round-trip in model (in-memory SQLite provider used only for this mapping test) |
| STO-U-022 | U | `IVersioned` mismatch → concurrency error | Simulated stale version → `storage.concurrency.conflict` |
| STO-U-023 | U | Health check reports provider and version | Fake provider → data contains `provider`, `version` |
| STO-U-024 | U | Capabilities: TimescaleDB probed | Probe without extension → `TimeSeriesExtension=false`, warning 1203 |
| STO-U-025 | U | Version below 16 rejected | Probe "15.4" → `storage.provider.unsupported_version` |
| STO-U-026 | U | A start-up load follows the wait rule | 57P01, then connection refused, then success → third attempt loads, 1202 twice; never back → exit 75; missing table, defect or refused synchronous open → thrown at the first attempt (T1.10c) |
| STO-I-001 | I | Probe real PostgreSQL | Container → version ≥ 16, `timescaledb` in extensions |
| STO-I-002 | I | Migrations create module schema and history table | Test module context with one table → `wp_testmod.__ef_migrations` row exists |
| STO-I-003 | I | Migrations idempotent | Run twice → no error, no duplicate rows |
| STO-I-004 | I | Concurrent nodes: only one migrates at a time | Two runners in parallel on same DB → both complete; migrations applied once; second waited on advisory lock |
| STO-I-005 | I | Health check unhealthy when DB stops | Stop container → unhealthy within 5 s; restart → healthy |
| STO-I-006 | I | Pool exhaustion surfaces as timeout, not hang | MaxPoolSize 5, 6 long-running connections → 6th fails within `Timeout` |
| STO-I-007 | I | State tables bootstrapped | `wp_state.items`, `wp_state.checkpoints` exist after start |
| STO-I-008 | I | Snapshot upsert and read back | Write 3 items + checkpoint 10 → read items for partition → 3; checkpoints → {p: 10} |
| STO-I-009 | I | Snapshot update and delete | Second batch updates 1, deletes 1 → read returns 2 with new payload |
| STO-I-010 | I | Snapshot atomicity | Fault injected after upserts (test hook throwing before commit) → neither items nor checkpoint changed |
| STO-I-011 | I | Large snapshot performance | 5,000 items batch, p95 of 20 runs after one warm-up batch → p95 < 500 ms on a developer machine or with `WATCHPOINT_STRICT_TIMING=1` (benchmark run); on shared CI runners (`CI=true`) p95 < 2 s (TST §4.7), and the measured p95 is written to the test output. The certification class runs in a non-parallel collection so the measurement is not shared with other tests; shared-runner disk I/O noise still exceeds 500 ms, while 2 s still catches a batch written row by row. All 5,000 items are read back in every environment |
| STO-I-012 | I | Recovery stream ordering independence | Items read for partitions {1,3} only return those partitions |
| STO-I-013 | I | Concurrency token enforced in database round-trip | Two contexts load same entity; both save → second gets `storage.concurrency.conflict` |
| STO-I-014 | I | UTC precision | Save `…:30.1234567Z` → read `…:30.123Z` |
| STO-I-015 | I | Certification suite skeleton runs for postgres | Abstract certification tests (this table's I tests are the first members) executed via `PostgresCertificationTests` |
| STO-I-016 | I | A snapshot older than the stored one is not written (#447) | Checkpoint 100 stored; batch collected at 90 → false, items and checkpoint unchanged; collected at 120 with checkpoint 10 → written, checkpoint stays 100 |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.03 | §4, §5, §6, §9, §10, §11 | STO-U-001…STO-U-015, STO-I-001…STO-I-006 |
| T1.04 | §7, §8 | STO-U-016…STO-U-025, STO-I-007…STO-I-015 |
| T9.02g | §7.2, §7.3 (checkpoint never goes back, #447) | STO-I-016 |
| T1.10c | §6.3 (start-up loads) | STO-U-026 |
