# CFG — Configuration (Drafts, Validation, Publish, Versions)

| | |
|---|---|
| Spec id | CFG |
| Projects | `src/service/Watchpoint.Configuration` |
| Milestone | M3 |
| Tasks | T3.01 (§4–§6), T3.02 (§7–§8), T3.03 (§9–§10) |
| Design docs | [Configuration management](../../docs/modules/configuration-management.md) |

## 1. Purpose and scope

One safe way to change configuration across all modules: **drafts** of changes, **continuous
validation** with plain-language problems, **atomic publish** of a change set across modules,
**versions** with diff and **rollback**, optional **approval** and **scheduled publish**,
**optimistic concurrency** with merge, **soft locks**, **import/export**.

Modules keep owning their data; CFG orchestrates through a registry of **configurable object
types** that each module implements.

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, STO (configuration database transaction), PIP (`config.published` on WP_CFG), RGT (permissions per object type), SCH (scheduled publish), AUD (audit of publishes) | REG, IRT, ALM, SCH, RGT, IDN (users), NOT, SYN, AUT, SCR, HIS settings… (every module with configuration), UIF |

## 3. Layout

```
Watchpoint.Configuration/
├── Contracts/
│   ├── IConfigurableObjectType.cs, ConfigObjectRef.cs, ConfigDocument.cs
│   ├── ConfigModel.cs (refs, documents, Draft, DraftEntry, Problem, ChangeSet), Ports.cs (authorizer, licence hook, approval policy, publish seam, draft repository, document source)
│   ├── IDraftService.cs, IPublishService.cs (in Ports.cs), IDraftPublisher.cs (publish/approve/reject/rebase, config.published body, audit and sink ports), IVersionService.cs (+ IConfigApplier), ILockService.cs (+ ISoftLockNotifier, ISoftLockStore), IImportExportService.cs (bundle, report, TabularMapping), ConfigBundleJson.cs
│   └── ConfigurationErrors.cs
├── Adapters/DocumentObjectType.cs, ModuleObjectTypes.cs   object types of the existing modules (REG, IRT, SCH, IDN, HIS): schema + references
│   └── RegistryConfig.cs             REG live documents (RegistryConfigSource) and applier (RegistryConfigApplier), T3.02
├── Internal/
│   ├── ObjectTypeRegistry.cs
│   ├── Validation/DocumentSchemaValidator.cs, DraftValidator.cs, DraftView.cs, JsonPatch.cs   (pure; reference checks in DraftValidator)
│   ├── Drafts/DraftService.cs, InMemoryDraftRepository.cs, DraftSecrets.cs, ValidationJob.cs, QuickEdit.cs
│   ├── Publish/PublishOrchestrator.cs, DraftPublisher.cs (approval, scheduled publish, rebase), PublishStore.cs, PublishAdapters.cs (WP_CFG sink, SCH scheduler, fallback authorizer)
│   ├── Storage/ConfigDbContext.cs (wp_config + migration), PostgresDraftRepository.cs, PostgresPublishStore.cs, ConfigJson.cs
│   ├── Versions/VersionService.cs, JsonDiff.cs, ThreeWayMerge.cs
│   ├── Locks/SoftLockService.cs (+ in-memory store); Storage/PostgresSoftLockStore.cs (wp_config.locks)
│   ├── ImportExport/ImportExportService.cs, BundleExporter.cs, BundleImporter.cs, BundlePackage.cs (ZIP), BundleFiles.cs, BundleUploadPolicy.cs, TabularImporter.cs, TableFiles.cs (CSV/XLSX), JsonPointers.cs
│   └── QuickEdit.cs
│   ├── Api/ConfigApiDtos.cs, DraftsTopic.cs (+ DraftChangeFeed, NotifyingDraftRepository)   REST DTOs and the `drafts` live topic (T3.02d)
├── ConfigurationEndpoints.cs        REST API (T3.02d)
├── ConfigurationModule.cs
└── ConfigurationLog.cs              event ids 1300–1399
```

## 4. Configurable object types (T3.01)

```csharp
public readonly record struct ConfigObjectRef(string Type /* "registry.device" */, Guid Id);

public sealed record ConfigDocument(ConfigObjectRef Ref, long Version, JsonElement Content);   // Content = module's JSON document of the object

public interface IConfigurableObjectType
{
    string Type { get; }                                   // "<module>.<object>", e.g. "alarms.rule"
    string Module { get; }
    PermissionCode PermissionFor(ConfigAccess access);     // View | Edit | Publish
    JsonElement? Schema { get; }                           // document schema (DocumentSchema subset, §5): replaces DocumentTypeInfo
    bool SupportsSoftLock { get; }                         // synoptics, scripts, procedures, automations, connections, devices, locations
    IReadOnlyList<string> LockFreeMembers => [];           // what a quick edit may change under somebody else's lock (§9)
    bool Tabular { get; }                                  // CSV/XLSX import/export supported (TabularMapping: T3.03)

    Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct);
    IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct);

    JsonElement Respell(JsonElement content) => content;   // the document in the spelling the type writes ("One spelling", #992)

    // Validate one entry in the context of the whole draft (other entries visible through `draft`): module rules beyond the schema.
    // Deterministic; problems are data (code, args, path), never message text; CFG adds the object reference.
    ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct);

    // References this document makes to other objects (for delete checks and import mapping).
    IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content);

    // T6.01, all optional. Objects the document points at without needing them: mapped on import like references, never blocking
    // a delete or a publish (the module reports what is missing); an import warns when a target is not there.
    IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) => [];
    // Files the document uses, each with the category it must be of. While a draft can be published it references them
    // (owner `configuration`, entity `draft`), written by the draft store in the transaction of the draft change, so that an
    // upload only a draft uses is not collected (FIL §7). Published versions are referenced by the module's applier.
    IReadOnlyList<ConfigFileUse> GetFiles(JsonElement content) => [];
    // The property of the document that holds its location id, for types whose grants can be limited to locations.
    string? LocationProperty => null;
    bool ExportedWithReferrers => false; // §10.1: an export takes it along with what points at it (smart symbols)
}
// IDraftView also says whether the draft undoes or restores a version (IsRollback: what it brings back may name things that
// are gone, a warning for the module), gives the live document of an object (GetLiveAsync) and names who makes the draft
// (Editors: the owner and whoever saved an entry, `DraftEntry.UpdatedBy`; null for entries of older drafts, the owner's).

// T3.02: applying is per module, not per type (one optional applier per module; a type whose module has none is not
// publishable: config.publish.not_supported, args type, module).
public interface IConfigApplier
{
    string Module { get; }
    // Transactional apply: write within the given transaction; return new versions. No in-memory changes yet.
    Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection,
        DbTransaction transaction, ConfigApplyContext context, CancellationToken ct);
    // After commit: update in-memory snapshots, publish module records if any. Must not fail (log only).
    ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct);
    // The transaction was rolled back after a successful prepare (another module refused, or a failure): forget it.
    ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct) => ValueTask.CompletedTask;
    // Self-healing (§7.1): reload the listed objects from the database into memory.
    ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct);
}
public sealed record ConfigApplyContext(UserId Actor, ChangeSetId ChangeSet, long Version, string? Comment);   // + Entries: the whole change set;   // Origin "publish:<changeSetId>"
```

**Registry (T3.02).** `RegistryConfigApplier` turns the `registry.*` entries into one registry batch written through
`IRegistryTransactionalWriter.PrepareAsync` (REG: the registry writer stages and persists the batch, revision and
`registry.changed` outbox record included, in the publish transaction; `Complete` swaps the snapshot after the commit,
`Abort` after a rollback; other registry writes wait meanwhile). The documents hold what an operator configures: devices
and servers are created by their integration, so configuration updates (name, location, tags, enabled, maintenance) and
deletes them (`type`, `serverId`/`connectionId`, `parentId` are owned by the integration and must not change; a connection goes only with all its
servers, else `irt.connection.not_empty` with their number, IRT §7.1, #894); sites are
updated; locations, tag families, tags, custom fields and links are created, updated and deleted. Location kinds and link
kinds use the registry's values (camelCase). The other modules' appliers come with T3.02b (IRT), T3.02b2 (SCH, HIS, RGT groups), T3.02e (IDN) and T3.02c
(ALM).

**One spelling (#992).** A document leaves the service spelled the same on every way out: read on its own, as the object of a draft, in a comparison, in a
version and in an export. Values of enums are camelCase, as in the whole API (K §9.1). Drafts and versions hold documents as text, also from before a change of
the spelling or from a client that spells otherwise: CFG gives every document that comes into a draft or an import, and every one it reads back from
`draft_entries` and `version_entries`, to `Respell` of its type. A type that stores a typed document implements it with `DocumentSpelling.Take`, which reads the
document and writes it again and takes only the case of the texts: what the type does not know, leaves out or adds stays as it was, and a document it cannot read
stays whole. Nothing is rewritten in the database. Two types need it: those of NOT and `reports.template`, which stored the names of the code (`Monday`, `A4`).
REG, IRT, IDN, SCH, HIS and ALM write camelCase from the start; AUT and SYN keep the document as it was published, so it leaves as it came. One exception: the
categories and the kinds of clients of a grant (`rights.grants`) are the names of the code on every way out and are read by exactly these names; they stay so.

**Modules that bring their documents (T3.02b2).** SCH, HIS and IDN (T3.02e, as an adapter in CFG) implement `IConfigModuleDocuments`: the live documents
(`LoadAsync`, `ListAsync`) and the module rules (`ValidateAsync`) of the types described in `ModuleObjectTypes`. `RegisterPublishableTypes`
registers their types when the module has registered that service, next to its `IConfigApplier`. Module rules run for deletes too.
In a reference pointer, `*` stands for every item of an array (`/holidaySets/*/set`). A rule that only all the entries decide together (T3.02e)
is `ValidateDraftAsync`, called once per module at every validation; its problems have no object, so they never outlive the entry that caused them.

**Identity (T3.02e).** `IdentityConfigDocuments` and `IdentityConfigApplier` (`Adapters/IdentityConfig.cs`; IDN cannot depend on CFG) work on
IDN's `IIdentityConfiguration` (IDN §4.1), which checks rules U1–U9 on the accounts as they are after **the whole change set**, for the editor
in the draft and for the **publisher** in the publish transaction. Permissions `config.users.view` / `edit` and `config.publish`.
- `identity.user` is the whole account: `{ login, displayName, email?, phone?, language?, timeZone?, kind, enabled, administrator, authSource,
  externalId?, externalProvider?, validFrom?, validUntil?, allowedClients, allowedWorkstations, sessionPolicy { maxConcurrentSessions,
  idleLockMinutes, maxSessionLengthMinutes }, mfa, notes? }` (values as in the user JSON of IDN §7.2). Password, hash, password dates,
  must-change flag, second factor and last sign-in are **not** in it, so they are in no draft, version, diff or audit entry. `login` is the import
  match key and does not change on an update. The version is a hash of these fields (52 bits): a sign-in or a password change is no conflict.
- A local account that a publish creates, or that a rollback brings back (same id), has **no password** and cannot sign in until an administrator
  sets one; the draft lists each as the warning `identity.user.no_password` (`login`).
- `identity.provider` is `{ name, kind, enabled, order, provisioning, mappings, ldap | oidc, hasSecret }`; `hasSecret` is read-only. A new secret is
  sent as `secret: { "$secret": … }` (§6.3) and moved to IDN's own vault secret; none keeps the one in use, for the same target (IDN §8.1); settings that need none remove it.
  Mappings refer to `identity.user` (template) and `rights.userGroup`. Disabling or deleting a provider warns with the number of accounts that
  sign in through it (`identity.provider.users_affected`, `count`). Undoing a deletion needs the secret again (`/secret`, `common.value.required`);
  undoing a change of the secret alone does not bring the old one back.
- The break-glass account is not published: `config.publish.not_supported`.

**Scheduling (T3.02b2).** `scheduling.calendar` is `{ key, name, timeZone?, weekly: { monday…sunday: [{ start, end }] }, exceptions:
[{ date, mode, ranges?, note? }], holidaySets: [{ set, mode, ranges? }], validFrom?, validUntil? }` (`mode` `closed`, `open` or `custom`,
which needs `ranges`; times `HH:mm` or `HH:mm:ss`, `end` also `24:00`); `scheduling.holidaySet` is `{ name, country?, days: [{ date, name?,
yearly }] }` (a day without a name is named by its date). They hold the whole object, so a rollback loses nothing. Rules beyond the schema:
readable dates, known time zone, `scheduling.range.invalid` / `scheduling.range.overlap` at the range, one exception per date, a unique key
(`scheduling.calendar.key_taken`), and a calendar in use after the draft (SCH §7.1) is neither deleted nor renamed
(`scheduling.calendar.in_use`, with the objects that use it, §5). `SchedulingConfigApplier` writes `wp_scheduling` in the publish transaction; publishing is the only writer of
these tables, so nothing is locked; from its prepare to the complete or abort nobody starts to use a calendar that goes (SCH §7.1). A row version that differs from the live one fails the publish (`storage.concurrency.conflict`).

**History (T3.02b2).** `history.settings` is one document of the site (fixed id `b157b157-5e77-4000-8000-000000000001`),
`{ retentionDays: { events, alarms, commands, propertyChanges, aggregates, personalFields } }` with the days in force, defaults included;
it is updated only (create and delete are `config.publish.not_supported`) and its problems are `history.retention.invalid` at the category.
`history.policyOverride` is `{ scope: device | type, deviceId | typeId, path, mode, kind?, threshold?, interval? }`: `deadband` needs
`threshold`, `periodic` needs `interval` (PT1S to P1D), and there is one override per device or type and property. The rows are in the
**configuration store** (`wp_historyconfig`, HIS §4), because the history store may be another database and a publish is one transaction. After the commit the
history service reads the overrides again with its next batch and applies the retention at once. A shorter retention deletes
history that a rollback does not bring back: the draft has a warning per category (`history.retention.shortened`), which the publish dialog shows.

**Rights (T3.02b2).** `rights.userGroup` is `{ name, description?, members, managers }` (references to `identity.user`, which the type
checks itself while that type is not registered; permissions `config.users.view` / `edit`); a group holds no rights. `rights.grants` documents (T3.04) are listed, and their version is a hash of the
grants (52 bits; the same grants in any order have the same version), so an edit that keeps their number is a conflict too.
`RightsConfigApplier` applies both; every change of grants passes the escalation guard for the publishing user (RGT §10), and direct writes
of groups and grants (REST, directory sign-in) wait from the prepare to the complete or abort. The server sets `createdBy` and `createdAt` of a grant: the document's values count only for a
grant that had them, with the same id and content, in an earlier version (rollback) or has them now; any other gets the publisher and the time.

**Integrations (T3.02b).** `IntegrationsConfigApplier` writes `integrations.connection` entries through
`IConnectionTransactionalWriter.PrepareAsync` (IRT: validates as `UpdateAsync` does, writes the row in the publish transaction
with its row version, and locks the touched connections until `CompleteAsync` after the commit reconfigures or removes the runtimes —
a connector whose settings changed restarts — or `Abort`). The document is `{name, package "<id>@<version>", serverType, locationId,
settings, hostMode, enabled, autoImport, describeInterval}`; `package` and `serverType` are owned by the connection and must not change.
Connections are *created* by their wizard (package, connector and secrets: `POST /connections`), so configuration updates and deletes them
(`create` is `config.publish.not_supported`); secrets are not part of the document and keep their value (`$secret` fields of connection
documents come with the wizard integration). A delete removes the connection and its secrets; its servers and devices stay in the registry.

**Alarms (T3.02c).** The ALM types are described by the alarms module (`Watchpoint.Alarms/Internal/Configuration`) and registered by it
at load when CFG is installed. A rule, override or procedure document is the module's stored JSON of the object without `id` and
`version` (they are the document's reference and version); `alarms.settings` is one document of the site (fixed id
`a1a7a1a7-5e77-4000-8000-000000000001`) `{ priorityBands: [{ name, min, max }] }`, updated only (create and delete are
`config.publish.not_supported`), its version stored next to the bands (`wp_alarms.settings` key `priorityBands.version`; the direct
`PUT /alarm-settings` bumps it too). No JSON schema: validation is the module's own (rule compiler, override checks, `ProcedureRules`,
bands covering 1–1000) as problems with the module's codes and paths, except `alarms.rule.procedure_unknown`, which CFG checks as a
reference against the draft. References: a rule names its procedure and the registry objects of its scope (`devices`,
`locationsSubtree`, `servers`, `tags*`); an override names its rule, its procedure and the registry objects of `appliesTo`; procedures
use soft locks; rules import-match on `/key`. `AlarmConfigApplier` takes the procedure then the rule write gates in `PrepareApply` and
keeps them until `CompleteApply` or `Abort` (a direct REST write waits meanwhile), computes the new versions, and writes everything in the
publish transaction (deletes of overrides and rules first, so a new rule may take a deleted rule's key; a deleted rule takes its overrides
with it; a procedure gets a new version row, a deleted one is flagged). `CompleteApply` puts procedures, bands, then rules and overrides
in force (procedures first: a rule naming one compiles only when it exists), and dismisses the template of a deleted template rule.
`Reload` reads the bands, procedures and rules back from the store.

```csharp

public sealed record AppliedEntry(ConfigObjectRef Ref, EntryOperation Operation, long NewVersion, JsonElement? Before, JsonElement? After);
```

Every type needs `config.publish` to be published; to view and edit it names codes of the catalogue (RGT §4.1): `config.registry.*` (REG), `config.integrations.*` (IRT),
`config.calendars.*` (SCH), `config.users.*` (IDN, user groups), `config.history.*` (HIS), `config.alarms.*` (ALM), `config.rights.*` (grants), `config.notifications.*` (NOT). The codes are
written out, not put together, so that ARCH-11 checks them (T3.02g).

`IConfigurationAuthorizer` answers from the grants (RGT §6.2; a node without RGT falls back to administrators only): `IsAllowedAsync` for a permission,
of an object or anywhere, and `MayChangeAsync` for a change, which needs the permission where the object is now and where the draft puts it.

Modules register their object types at start-up (phase `Catalogue`) with `IConfigObjectTypeRegistry.Register`; registration order is
the order publishing applies them in. T3.01 describes the types of the modules that exist (REG, IRT, SCH, IDN, HIS) in `Adapters/`: a
`DocumentObjectType` is an object type declared by an `ObjectTypeDefinition` (schema, references by JSON pointer, optional module rule)
that reads live documents through an `IConfigDocumentSource`; each module's service becomes that source (or implements the type itself)
when it refactors its write path in T3.02. The ALM and RGT types are described in their own tasks (T3.04 for rights). v1 object types:

| Module | Types |
|---|---|
| REG | `registry.site`, `registry.customField`, `registry.location`, `registry.tag`, `registry.tagFamily`, `registry.server`, `registry.device`, `registry.link` (custom fields before what carries them: one publish can define a field and give it values) |
| IRT | `integrations.connection` (secrets handled as write-only fields, §6.3) |
| ALM | `alarms.rule`, `alarms.override`, `alarms.procedure`, `alarms.settings` |
| SCH | `scheduling.calendar`, `scheduling.holidaySet` |
| IDN / RGT | `identity.user`, `identity.provider`, `rights.userGroup`, `rights.grants` (one document per user: all grants) |
| HIS | `history.settings`, `history.policyOverride` |
| AUT | `automations.automation` (AUT §4) |
| SCR | `scripts.httpEndpoint` (SCR §9), `scripts.script` (SCR §6) |
| later | `notifications.*` (M5), `synoptics.synoptic` (M6), `scripts.library` (M8), `federation.link` (M9)… |

The REG documents carry what configuration owns: a `registry.device` document has `name`, `type`, `serverId`, `parentId`, `locationId`,
`tags`, `enabled`, `maintenance` and `attributes` (an object of full-form `WpValue`s, `{"k":…,"v":…}`; publishing merges it into the
device, a live attribute the document no longer has is removed, and a document without `attributes` leaves them as they are; T3.12);
`customFields` (values by the key of their definition) and `geometry` (`latitude`, `longitude`, `azimuth`, `fieldOfView`, `range`) are each the
whole of it: a value or member left out is removed, `{}` clears, a document without the member leaves the device's as they are (T3.12c);
a `registry.location` document has `name`, `kind`, `parentId`, `timeZone`, `address` (T3.12)
and `customFields`, like the device's (T3.12e). `registry.site` (`name`, `timeZone`, `address`) and `registry.location` have `coordinates` (`latitude`,
`longitude`, T1.26), the whole of it as a geometry: `{}` clears, a document without the member leaves them as they are; both or neither, in their bounds, else a
problem at `/coordinates/<member>`. The tables of locations have a column for each.
`registry.site` also has `appearance`, `{"skin": "<name>"}` (#937): `{}` is the standard look, a document without the member leaves the look as it is. A name
that this version does not know is a problem at `/appearance/skin` when the draft brings it; one that is published already, from another version, stops nothing:
neither another change of the site nor a restore.
`appearance.colours`, `{"dark": {"state-alarm": "#rrggbb", …}, "light": {…}}`, are the colours of the site on top of the skin (REG §4). `{}` takes them away; a
look without the member leaves them, so that a client or a document that does not know them deletes nothing unseen. A version of the site that had none says
`{}`, so a restore takes them away again. What could not be read is a problem at `/appearance/colours/<theme>/<name>`, in the draft and again at the publish.

A draft that gives the site another time zone gets the warning `registry.site.time_zone_moves` (`from`, `to`) at `/timeZone` (T1.26). It says what follows from
the publish on (times on the screens, automations at fixed times, alarm rules, calendars and rosters without a time zone of their own, new reports) and what does
not (report schedules that exist); whoever publishes confirms it, as every warning.

**A draft creates a device only from a discovered one** (T3.02i). The document of a device names `connectionId` and `nativeId`; neither ever changes, and
documents from before that lack them stay valid for updates and rollbacks. For a device to create, the document decides `locationId`, `name`, `tags`,
`enabled`, `maintenance`, `customFields` and `geometry`; type, vendor name, attributes and parent are those of the discovered device (REG §8). The
document says `type` and `serverId`, and `parentId` when the parent is known, so that an approver sees them; when they are not (or no longer) those of the
discovered device the entry is refused (`registry.discovered.changed`; another minor version of the type is the same type). Also refused, at validation and
again in the publish's transaction, where the discovered device is locked and set to `imported`:

- none with that native id on that connection, or not any more, or whoever edits or publishes may not see connections (`config.integrations.view`): always
  the same `registry.discovered.not_found`;
- one that is ignored (`registry.discovered.ignored`) or registered (`registry.device.duplicate_native_id`);
- a child whose parent is neither in the registry nor in the draft (`registry.discovered.parent_missing`);
- a document with `attributes` or without connection and native id, and a rollback that would bring a deleted device back: `config.publish.not_supported`.

A `registry.customField` document has `key`, `name`, `target`, `valueType` (`string`, `integer`, `decimal`, `boolean`, `date`, `enum`), `options` (`enum`
only) and `required`. The draft checks what REG §4 and §6 step 9 demand, against the definitions as the draft leaves them (T3.12c):

- a value that changes against its definition, at `/customFields/<key>`; the geometry when it changes, at `/geometry/<member>`;
- a required field without a value: an error (`common.value.required`) when the entry changes the custom fields of the device or location, a warning otherwise, so
  that nobody has to know the value to move a device or put it in maintenance;
- a changed definition: `registry.custom_field.in_use` (`key`, `target`, `count`), devices and locations the draft itself changes not counted; a key another definition of the
  target has, also one this draft deletes, is `common.value.duplicate`;
- a deleted definition: the warning `registry.custom_field.values_deleted` (`key`, `target`, `count`). The values go with the publish and a rollback does not bring
  them back; the audit record of the publish has the number per definition (`customFieldValuesDeleted`).

Modules that previously applied changes directly (REG `ApplyAsync`, IRT `CreateAsync`, ALM rule
CRUD) refactor their write path into `PrepareApply` + `CompleteApply`; their direct REST endpoints
become **quick edits** (§6.4).

## 5. Drafts (T3.01)

```csharp
public enum EntryOperation { Create, Update, Delete }

public sealed record DraftEntry(Guid EntryId, ConfigObjectRef Ref, EntryOperation Operation,
    long? BaseVersion /* version the edit started from; null for Create */, JsonElement? Content /* full new document */,
    DateTimeOffset UpdatedAt);

public sealed record Draft(DraftId Id, LocalizedName Name, UserId Owner, IReadOnlyList<UserId> Collaborators,
    DraftStatus Status, IReadOnlyList<DraftEntry> Entries, IReadOnlyList<Problem> Problems,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? PublishAt, ApprovalInfo? Approval, long Version);
public enum DraftStatus { Open, AwaitingApproval, Scheduled, Publishing, Published, Discarded, Failed /* only before #899, §7.1 */ }

public sealed record Problem(ProblemSeverity Severity /* Error | Warning */, string Code, IReadOnlyDictionary<string, object?> Args,
    ConfigObjectRef? Object, string? Path /* JSON pointer in the document */, IReadOnlyList<FixSuggestion> Fixes);
public sealed record FixSuggestion(string Code, IReadOnlyDictionary<string, object?> Args, JsonElement? Patch /* JSON Patch to apply */);
```

- A user may have several open drafts; a draft has an owner and optional collaborators
  (same permissions required: adding a collaborator needs the edit permission of everything in the draft; a collaborator's
  edits are checked with the collaborator's own rights; only the owner adds collaborators or discards). A user who is neither owner
  nor collaborator gets `config.draft.not_found`; a discarded draft is gone for everyone.
- **Optimistic concurrency.** `Draft.Version` increases with every change (entry, collaborator, status). Every change names the
  version the editor read; if the stored version differs nothing changes and the answer is `common.version.conflict` (412, args
  `expected`, `actual`); the editor reloads and retries. The store replaces a draft only if it still has the expected version
  (compare and swap), so concurrent changes with the same expected version give exactly one success. Validation results are
  stored without changing the version, and only if the version they were computed for is still current.
- **Change sets.** A draft is isolated from the live configuration: editing, validating, overlay reads and `BuildChangeSetAsync`
  never write live data. `BuildChangeSetAsync` validates the draft, refuses one with errors (`config.publish.invalid`, `errors`) or one
  that is not open, and freezes the entries as a `ChangeSet(id, draftId, draftVersion, entries)`: creates and updates in catalogue
  order (then object id), deletes after them in reverse catalogue order. Modules apply it with change context origin
  `publish:<changeSetId>` and `ChangeSet` (REG §6); publishing itself is T3.02 (`IPublishService`).
- Entry rules: replacing the entry of an object keeps its `EntryId` and `BaseVersion`; a create that is deleted cancels out; a delete
  followed by a create is an update. `config.entry.invalid` (args `reason`: `unknown_type`, `content_required`, `content_not_allowed`,
  `already_exists`, `not_found`) for malformed entries.
- **Validation is pure and deterministic**: a function of the entries and the live configuration; problems are data (`Code`, `Args`,
  `Path` = JSON pointer, `Object`, `Fixes`), never message text or exception text; they are ordered by object type, object id, path,
  code, and `Problem` compares by value. Checks, in order: type known; operation/content consistency; document schema (below);
  the module's `ValidateAsync`; references (`config.reference.missing`, args `type`, `id`, `deletedInDraft`); for deletes the
  live referrers the draft does not touch (`config.reference.in_use`, args `count`, `references`, §5); outdated
  base version (`config.entry.outdated`, warning, args `baseVersion`, `liveVersion`); then, for the whole draft, the licence hook
  (`config.licence.quota_exceeded`, args `allowed`, `projected`, `unit`; no object).
- **DocumentSchema** (the JSON Schema subset of `IConfigurableObjectType.Schema`): `type`, `properties`, `required`,
  `additionalProperties` (`false`, or a schema for the values of every other name), `items`, `enum`, `minimum`, `maximum`, `minLength`, `maxLength`, `pattern`, `format: uuid`,
  `default`. Problems: wrong type or format → `common.value.invalid_format` (`expected`); missing → `common.value.required` at the
  pointer of the missing field; out of range → `common.value.out_of_range` (`min`, `max`); length → `common.value.too_short` /
  `too_long`; not in enum or unknown field → `common.value.not_allowed` (`allowed`).
- **Fix suggestions** carry a JSON Patch (RFC 6902 `add`, `remove`, `replace`): a missing field with a default → `config.fix.set_default`
  (add); a number out of range → `config.fix.set_nearest` (replace with the nearest bound); an unknown field → `config.fix.remove_field`.
  Applying a patch to the entry's content makes its problem go away. Modules add their own fixes.
- On every change the changed entry, the entries that refer to it and all delete entries are checked again (others keep their
  problems); drafts with more than `ValidationChunkSize` (100) entries are validated as a background job with progress
  (`IValidationJob`: `Total`, `Done`, `Completion`).
- Adding/updating an entry for an object already in the draft replaces the entry (keeping the
  original `BaseVersion`).
- Draft size limit: `MaxDraftEntries` (10,000): as many as one publish takes, because the registry writes it as one batch (REG §6); a larger setting counts
  as 10,000 (#885). Adding the next entry is `config.draft.too_large`; the import of a bundle or a table says the same as soon as it has read that many
  changes, also in a dry run, and creates nothing. A draft that was stored with more has it as a problem of the whole draft: it is not published and stays `Open`.
  Measured on a node with 50,000 devices: a table of 10,000 changes is read in 13 s and published in 11 s; other writes of the registry wait for most of that.
  The registry's record of it has 870 kB, so a publish of 20,000 would not fit the log (1 MB) as one record.
- Validation runs after every change for the changed entries **and** entries that reference them
  (ReferenceChecker), within 1 s for typical drafts (≤ 100 entries); larger drafts validate in a
  background job with progress.
- Generic checks done by CFG for every entry: document schema (type info), permission to edit
  this object type and object scope (RGT, e.g. can edit devices of Building A only), references to
  objects deleted in the draft or missing → `config.reference.missing`, deleted objects still
  referenced by live objects not in the draft → `config.reference.in_use` (lists what refers to it, see below).
- The time of a check grows with the number of changes, not with changes times objects (#904): what refers to what is read once for all the deletions of a draft, and what an
  import needs once for all its devices. Measured with 100,000 devices and 30,000 locations, 10,000 changes: devices deleted 3.1 s (before 150 s), locations deleted 3.1 s (163 s), discovered devices
  imported 1.0 s (106 s).
- An object that cannot go because others use it, live references or its module's knowledge (`ObjectsInUse`, T3.02f): the problem has the args `count` (all)
  and `references` (`[{ kind, id, name }]`, at most 100). A draft has several readers, so it keeps the permission each object needs, and the API
  answers each reader with the objects they may see and `more`, how many are missing from the list; never which.
- Licence check hook (LIC, M7): projected device units after publish → error if over quota.

## 6. Editing paths (T3.01)

### 6.1 Draft API (configuration side of the desktop client)

| Method and path | Description |
|---|---|
| `GET /api/v1/drafts?mine=true` / `POST /api/v1/drafts` `{ name }` | List / create |
| `GET /api/v1/drafts/{id}` | Draft with entries summary and problems |
| `PUT /api/v1/drafts/{id}/entries` | Body `{ ref, operation, baseVersion?, content? }` → entry + problems |
| `DELETE /api/v1/drafts/{id}/entries/{entryId}` | Revert one object |
| `GET /api/v1/drafts/{id}/objects/{type}/{objectId}` | The object as seen in the draft (draft content or live) — editors read through this so they show draft state |
| `GET /api/v1/drafts/{id}/diff` | Per-entry diff vs live (§7.4 format) |
| `POST /api/v1/drafts/{id}/discovered` `{ connectionId, nativeIds, overrides, defaultLocation }` | Import 1 to 500 discovered devices with the draft (§4; `If-Match`), body as for the direct import (REG §11): `{ draft, added, refused: [{ nativeId, code, args }] }`. One change of the draft; a device that cannot go in holds up only its own children |
| `POST /api/v1/drafts/{id}/validate` | Force full validation (job for large drafts) |
| `POST /api/v1/drafts/{id}/publish` `{ comment, publishAt? }` | Publish now / schedule / request approval (depending on settings) |
| `POST /api/v1/drafts/{id}/approve` / `reject` `{ reason }` | Approvers |
| `DELETE /api/v1/drafts/{id}` | Discard |

All draft endpoints are `ConfigurationEndpoint()` (desktop only) with the object types' permissions.

**REST API as built (T3.02d, `ConfigurationEndpoints`).** Every endpoint is `RequireAuthentication()` + `ConfigurationEndpoint()`;
the services check the permission of each object type (and scope), so a refusal is `403 common.forbidden` (arg `permission`).
Changes to a draft name the draft version the editor read in `If-Match` (`Versioned()`; required on `PUT`/`DELETE`, and on the
`POST`s that change the draft: `428 common.version.required` without it); answers that return a draft carry its version as
`ETag`. Drafts expose entry summaries (no documents); documents are read per entry or per object.

| Method and path | Description |
|---|---|
| `GET /api/v1/drafts?mine=` · `POST /api/v1/drafts {name}` | Summaries (newest first) · create (`201`, name as text or localized name) |
| `GET` · `DELETE /api/v1/drafts/{id}` | Draft (entries summary, problems, `errors`/`warnings` counts) · discard (owner, `204`) |
| `PUT /api/v1/drafts/{id}/entries` · `GET`/`DELETE …/entries/{entryId}` | Set entry → `{ draft, entry, problems }` · entry with document · revert |
| `POST …/entries/{entryId}/rebase {resolved?}` | §8 → `{ merged, conflicts, liveVersion, draft, base, live, mine }` (the three documents feed the UI's conflict resolver, UIF §5.6; T3.10) |
| `GET …/objects/{type}/{objectId}` | `{ source: draft|live|deleted|missing, document, liveVersion }` |
| `GET …/diff` | `{ items: [{ entryId, ref, operation, baseVersion, liveVersion, changedMeanwhile, changes }], hiddenEntries }` against live (§7.4); `hiddenEntries` also in the draft (§8) |
| `POST …/validate` | Draft; above `ValidationChunkSize` entries `202` with an API job (progress; result = draft summary) |
| `POST …/collaborators {user}` | Owner adds a collaborator |
| `POST …/publish {comment, publishAt?, stepUpToken?}` · `…/approve` · `…/reject {reason}` | `200 {status: published, version}` or `202 {status: awaitingApproval|scheduled}` · same · `204`; a blank comment is `400` (`/comment`, `common.value.required`) when `Configuration:PublishCommentRequired` |
| `GET /api/v1/config/settings` | `{ publishCommentRequired, approvalRequiredFor }`: what the publish dialog shows (UIF §5.4; T3.10) |
| `GET /api/v1/config/versions` (paged; `type`, `objectId`, `from`, `to`) · `GET …/{version}` | Versions (caller views at least one type) · entries and diff of the objects the caller may view |
| `POST …/{version}/rollback {restore?}` · `GET …/{version}/objects/{type}/{id}` | Rollback / restore draft (`201`) · document right after the version |
| `GET`/`POST /api/v1/config/locks/{type}/{id}` · `POST …/locks/{lockId}/renew` · `DELETE …/locks/{lockId}` · `POST …/locks/{type}/{id}/break {reason}` | §9 (renew/release only by the holder of that id, else `404`; `GET` answers `204` when there is no lock); a lock names its holder (`userName`), as a version its author (`authorName`): who configures may not list the users |
| `POST /api/v1/config/export` · `POST /api/v1/config/import {bundle or file, mode, dryRun, mapping, draftName}` | Bundle file (JSON, or ZIP with files) · import report (§10.1) |
| `GET`/`POST /api/v1/config/tables/{type}?format=csv|xlsx` (`culture`, `dryRun`) | Table file · table import of the request body (§10.2) |

The `drafts` topic (`DraftsTopic`, fed by a decorator of `IDraftRepository`) accepts `{}` (the caller's drafts and those awaiting
its approval) or `{ "ids": [...] }` (at most 500); items are `{ id, name, owner, status, entryCount, errors, warnings, updatedAt,
version }`, sent as one MessagePack field with that JSON (`DraftLiveItem`, as `events` does); a draft that leaves the caller's view (discarded, collaborator removed) gets one last delta; other client kinds than
desktop are refused (`api.client_kind.not_allowed`). Per-node sequence, no resume.

Live topic `drafts` (registered through API `ILiveTopic`): filter `{ "ids": [...] }` (drafts the
user owns or collaborates on, or awaiting the user's approval); snapshot = draft summary
`{ id, name, status, entryCount, errors, warnings, version }`; deltas on entry changes,
validation completion, status changes (publishing, published with version, open again after a publish that failed).

### 6.2 Reading live configuration

Module read endpoints (REG, ALM…) stay unchanged and return live objects. The UI shows draft
overlays by reading through `/drafts/{id}/objects/...` when a draft is active.

### 6.3 Secrets in drafts

Write-only fields (connection passwords, provider secrets) are submitted in the entry content as
`{ "$secret": "new value" }`; CFG stores them **encrypted in the draft** (SEC vault, owner
`Configuration`, entity = draft id) and replaces them by `{ "$secretRef": "<id>" }`; at publish
the owning module moves the value to its own secret (owner = module/entity; `ConfigApplyContext.Draft` names the draft) and the draft secret
is deleted (a failure to delete it is logged, 1308, and does not undo the publish). Draft secrets are deleted when the draft is discarded or published. Sending `{ "$secretRef": "<id>" }` back keeps the secret;
replacing an entry without it deletes the secret; a `$secret` that is not text is `config.secret.invalid` and nothing is stored.

### 6.4 Quick edits

Direct module endpoints (e.g. `PATCH /devices/{id}`, `POST /alarm-rules`) and UI "apply now"
actions call `QuickEdit.ApplyAsync(entries, actor, comment)`: create a hidden draft, validate,
publish immediately (approval rules still apply — if approval is required for the type, the quick
edit returns `202` with the draft id awaiting approval; errors in the changes return `422` with the problems and publish nothing). The hidden
draft is not listed; editing and publishing permissions of every touched type are required.

**Routing (T3.02b).** A module endpoint reaches the quick edit through a seam defined in the module itself, because CFG depends on the
modules and not the other way round: `PATCH /devices/{id}` resolves the optional `IRegistryQuickEditRouter` (REG) and, when CFG registers
its `RegistryQuickEditRouter`, applies the patch to the live `registry.device` document and calls `IQuickEdit` (a stale `If-Match` is
`409`, approval `202 {draftId}`, problems `422 config.publish.invalid`); without a router the endpoint writes directly. Attribute merges take the same way
(T3.02g; they went to the registry directly before, and the configuration pages always send them); the endpoint checks them against the type first (`400`, `/attributes/<key>`).
**`POST /registry/batch`** makes no version, so the router lets a person's batch pass only with the publish permission of every type in it (`common.forbidden`) and when none of them needs
approval (`403 config.approval.required`, args `types`: use a draft), and audits it (`config.changedDirectly`: who, comment, objects). The import of discovered
devices is asked for by a person and follows the same rule; where devices need approval they are imported with a draft (§4, `POST /drafts/{id}/discovered`). Later endpoints (ALM rules…) follow the same pattern.

## 7. Publish and versions (T3.02)

### 7.1 Publish algorithm

1. Take the **publish lock** (one publish at a time per site: a PostgreSQL advisory lock of the publish's own connection on the configuration database), then
   mark the draft `Publishing`. The lock is held until step 6 is done and ends with the connection, so with the node.
2. Re-validate the whole draft against current live state; any error → status back to `Open`,
   return problems (`422 config.publish.invalid`), or, when an object cannot go because others use it (§5), `409` with the code of that
   problem and the member `problems`: those problems, for the caller (also for an approval).
3. Concurrency check: each `Update`/`Delete` entry's `BaseVersion` equals the live version; else
   `config.publish.conflict` with the list of conflicting objects (UI offers merge §8).
4. Open one connection + transaction on the configuration database; for each module in
   module-catalogue order, call `PrepareApplyAsync` with its entries; build the **inverse change
   set** (from `Before` documents) and the diff. The registry writes a location after the one it is in and deletes locations and devices after what is under
   them, whatever their ids (T3.02i).
5. Insert `wp_config.versions` row (next version number, author, comment, draft id, summary,
   inverse JSON, diff JSON) and `wp_config.version_entries` rows; commit.
6. After commit: `CompleteApplyAsync` per module (in-memory swaps), append `config.published`
   to `WP_CFG` `{ version, draftId, changes: [{ type, id, operation, newVersion }], changeCount }`, audit record,
   system event `configuration.published`, draft status `Published`.
7. Failure in step 4–5 → rollback transaction, nothing applied, draft `Open` again with every change and the reason (see *A publish that fails*).

**Step-up** (T8.01): an object type can ask that who publishes an entry confirms it (`RequiresStepUpAsync`), because what it does later happens without
anybody: an automation that sends critical commands (AUT §5). `POST …/publish` then needs `stepUpToken`, a proof of the caller's session
(IDN §5), else `403 identity.stepup.required` and the draft stays open. It is needed when publishing is asked for, also when the draft
then waits for approval or for its time. A quick edit (§6.4) carries no proof and is refused for such an object.

Details (T3.02): a type without applier refuses the publish before anything is locked (`config.publish.not_supported`).
A draft already `Publishing` → `config.publish.in_progress`; the change set must have been built from the draft's current
version (`common.version.conflict`). Steps 2–3 put the draft back to `Open` (with the new problems). A module that refuses in step 4 with a
**conflict** (something changed since step 2, T3.02f) does the same: the modules that prepared are aborted, the transaction is rolled back, the draft
is `Open` with its problems as they are now, and the caller gets the module's error. A module refusing otherwise in
step 4 or an exception → the modules that prepared are aborted (`AbortApplyAsync`), the transaction is
rolled back and the draft is open again (see *A publish that fails*), log 1303. In step 6 a failing
`CompleteApplyAsync` is logged (1304) and followed by `ReloadAsync` of the affected objects (1305 if that fails too); the
`config.published` record and the audit (`IConfigAudit`) never undo a committed version (1306). The system event `configuration.published` comes with AUD. The
publish lock key is a constant of `wp_config` (`pg_advisory_lock`; the lock of the transaction before #555). `config.published` also carries `nodeId`.
It lists at most 5,000 changes, so that it fits the log (1 MB); `changeCount` is how many there were (#885).
**In a cluster (T9.02m)** a publish first brings its node up to date with what other nodes wrote (STO §7.4) and keeps the modules it touches as they are
until it ends. If a module it touches cannot be read, nothing is published: `storage.unavailable`, the draft stays `Open` (1334). After step 4 and before
the commit it compares the revisions its transaction sees with those it started from. If another node wrote meanwhile, or a module refused while another
node wrote, everything is rolled back and the publish starts again from step 2 (1335) in a new transaction under the same publish lock, so the checks always see the configuration the version is made on.
After three such rounds the answer is `config.publish.conflict` and the draft stays `Open`. The registry takes part with its own revision (T9.02n, REG §7.1).
The check before the publish that finds errors is done again after the node has read what the others wrote.
A publish that does not touch it is not started again for a device added meanwhile, only when a module refused: like on a single node, where a device can go right after the check.

**Audit (T3.02g).** `ConfigAuditTrail` writes AUD's `config.published`, right after the commit and before anything else of step 6, so neither a failing module or
WP_CFG nor a caller who left loses it; and `config.approvalRequested`, `config.approved` and `config.rejected` (a failure is logged, 1309). The actor of
`config.published` is who asked for the publish, the version's author; details: `draftId`, `version`, `summary`, `objectCount`, `requestedBy`/`requestedAt` and
`approvedBy`/`approvedAt` when it was approved or scheduled (`ApprovalInfo` keeps the approver until the scheduled time). Objects are type and id, all of
them: a step with more than 1,000 is written as several records of at most 1,000 with the same action, reason and correlation id, whose details say `part` and `parts` (#885);
the correlation id is the draft's; the reason is the comment, or the reason of the rejection. Documents, and so secrets, are never in a record.
The publish of a rollback draft (`Draft.Rollback`) also writes `config.rolledBack` (`undoneVersion` or `restoredVersion`). `config.lockBroken` (`heldBy`), `config.imported` (into a
draft; not a dry run) and `config.exported` have the objects and, for files, `format` (`bundle`, `csv`, `xlsx`) and the number per type; the import of a bundle with files also `filesStored` and `filesReused`. An export writes its record before the data
leaves: when that fails, there is no export.

Metrics: `watchpoint.config.publishes` by `outcome` (`published`, `invalid`, `conflict`, `rejected`, `failed`, `unconfirmed`).

**A publish that fails (#899).** No publish makes a draft `Failed`. When nothing was written, the draft is `Open` with every change, without a time and without an
approval: an approval counts for the publish it was given for. The caller gets the reason and the draft keeps it as a warning, in place of the reason of an earlier try:

- a module refused → the module's own error (for example `registry.write.busy`);
- another write was in the way and the database ended this one → `409 storage.write.busy` (STO §7.5);
- the database went away → `503 config.publish.database_lost`;
- the caller left → `config.publish.interrupted`; anything else → `config.publish.failed` (arg `reason`).

The hidden draft of a quick edit is `AwaitingApproval` again when it had been approved, else `Discarded` with its secrets. If the draft cannot be opened yet because the database is still away
(1340), it stays `Publishing` and the recovery below opens it.

A draft that waits for an approval stays `AwaitingApproval` until its publish has taken it (`Publishing`). So when the database goes away or the node stops before that, it is not left open and
unseen: its approvers still find it and approve it again; the reason is then only in the answer and the log (1344). Two who approve in the same moment are both in the audit trail; it is published once.

The commit is never cancelled. When its **answer is lost** (1338), nobody guesses: the publish takes the publish lock anew on a new connection, which it only gets when the lost
connection has let go of it, so the commit is over by then, and looks for the version of the draft. There → published, and the publish goes on with step 6. Not there → nothing was written, as
above. No answer within 10 s (1339) → `503 config.publish.unconfirmed`: the draft stays `Publishing`, neither offered again nor called published, until the recovery finds the version or
opens the draft. A version that is written is a success, also when the draft cannot be marked as published yet (1341): the recovery makes up for it. The node that published then only ends the
draft; when another node is faster, it cannot know what was done, and the audit and `config.published` records exist twice, as after a node that stopped.

A **scheduled** publish that fails is told to the person who scheduled it (`IConfigNotices`, notification `config.publish_failed`, NOT §4), once each time; it is not told while the outcome is
unknown, or when the recovery tries it again. Its time is over only when the publish is decided: when there is no database at that time, the draft stays `Scheduled` and is
tried again every minute until there is one (SCH, `FireOnce`); the same while the outcome is unknown. If the message cannot be sent (1343), or the site has no Notifications, the draft alone says it.

Drafts that are `Failed` from **before** #899 are settled by the recovery too: a version exists → `Published`; else open again with the old problem as a warning and without the old time (1342).
A quick edit of a type that needs an approval waits for it again; any other quick edit is `Discarded`.

**Interrupted publishes (T3.02g, #555).** A draft is `Publishing` only while its node holds the publish lock; whoever gets the lock and finds one knows that nobody works on
it. Every node looks at its start (phase `Runtime`) and then every minute (`PublishRecovery`), without waiting for the lock:

- a version of the draft exists → step 6 is made up for on this node, which first follows the version as any write of another node (§7.2): audit, `ReloadAsync` of the modules, `config.published`, the draft `Published`, its secrets deleted (1331). A
  node that stopped between two of these steps did the first ones already; the audit or the `config.published` record then exists twice, with the same version, rather than not at all;
- none, and it was scheduled → `Scheduled` again and tried at once through the normal way, with all its checks (1332);
- none otherwise → `Open` with the warning `config.publish.interrupted` (1332). The hidden draft of a quick edit (§6.4), which nobody would find open, is `Discarded` with its secrets instead: its
  author got an error and still has the change in the editor. One that had been approved is `AwaitingApproval` again with the warning, where its approvers see it.

A node that was only slow changes nothing any more: its connection is gone, and with it its transaction, and the draft has another version. A draft that fails (1337) holds up
neither the others nor the rest of the round, and is tried again in the next one. Round failed: 1333.

Atomicity relies on all configuration stores being in the **same database** (STO default; the
store mapping keeps Configuration in one database by design).

### 7.2 The other nodes (T9.02m)

A publish raises the revisions of the modules it touches, like any other write, and the other nodes read these modules again
within about 2 s (STO §7.4). `config.published` in WP_CFG is for those who want to know that something was published; no node
relies on it for its own configuration. `IConfigApplier.ReloadAsync` is only for the node that published (§7.1, step 6).

### 7.3 Versions and rollback

```csharp
public interface IVersionService
{
    Task<Page<ConfigVersion>> ListAsync(VersionQuery query, PageRequest page, CancellationToken ct);
    Task<Result<ConfigVersionDetail>> GetAsync(long version, CancellationToken ct);      // entries + diff
    Task<Result<DraftId>> CreateRollbackDraftAsync(long version, UserId actor, bool restore, CancellationToken ct);  // restore = false: inverse of version v; true: inverse of every version after v
    Task<Result<JsonElement>> GetObjectAtVersionAsync(ConfigObjectRef obj, long version, CancellationToken ct);
}
```

- Rollback creates a **draft** containing the inverse entries of the chosen version (or of all
  versions after a point — "restore to version v"); it is validated (objects may have changed
  since) and published like any draft.
- "Restore to version v" folds the inverses per object: the document is the state right after v, the base version the
  live one; an object created after v is deleted, one deleted after v created again. `ListAsync` pages with an offset
  cursor, newest first; `GetObjectAtVersionAsync` answers `config.version.not_found` when the object did not exist then.
- Versions are kept forever by default (they are small); `Configuration:VersionRetention` can
  limit to N days (default unlimited).

### 7.4 Diff format

Per entry: `{ ref, operation, changes: [{ path, before, after }] }` computed by a JSON structural
diff (objects by key, arrays by index or by `id` field when items have one); the UI renders it with the labels the fields have in
the editor of the type, and with the names of the objects (§7.5).

### 7.5 Names of objects

Records keep the ids of objects. `IConfigObjectNames.ResolveAsync(reader, language, objects)` gives their names, for a whole page in
one call, to the lists that show such records (first the audit trail, AUD §7):

- The objects of one type are read together (`IConfigurableObjectType.LoadManyAsync`): one query for a type that keeps nothing in memory,
  and one for the last names of all deleted objects.
- The name of a document is `IConfigurableObjectType.NameOf(content)`: by default its `name`, else its `displayName`, else its `key`,
  in the reader's language. The grants of a user go by the name of the user (`NamedBy`).
- A deleted object has its last published name, marked as deleted. A deleted person (`IsPerson`: a user, a contact) has none (IDN §4).
- A name is only for a reader who may view the object (the view permission of its type, at its place); for a deleted object the
  permission is needed for the whole site. Everybody else has the type and the id.
- A version, a draft's diff and a rebase have `names: { "<id>": { name, deleted } }` for the objects in them and those they refer to.
  The objects of a draft or a version have the name they have there.

### 7.5 Names of objects

Records keep the ids of objects. `IConfigObjectNames.ResolveAsync(reader, language, objects)` gives their names, for a whole page in
one call, to the lists that show such records (first the audit trail, AUD §7):

- The objects of one type are read together (`IConfigurableObjectType.LoadManyAsync`): one query for a type that keeps nothing in memory,
  and one for the last names of all deleted objects.
- The name of a document is `IConfigurableObjectType.NameOf(content)`: by default its `name`, else its `displayName`, else its `key`,
  in the reader's language. The grants of a user go by the name of the user (`NamedBy`).
- A deleted object has its last published name, marked as deleted. A deleted person (`IsPerson`: a user, a contact) has none (IDN §4).
- A name is only for a reader who may view the object (the view permission of its type, at its place); for a deleted object the
  permission is needed for the whole site. Everybody else has the type and the id.

## 8. Concurrency and merge (T3.02)

- Conflict at publish (or when the user opens an object in a draft whose base is outdated —
  warning `config.entry.outdated`): `ThreeWayMerge(base, mine, theirs)` computes a merged document
  and a list of conflicting paths (same path changed differently). Non-conflicting changes merge
  automatically; conflicting paths are presented to the user ("keep mine / keep theirs" per
  field). Resolving updates the entry with `BaseVersion = theirs.Version`.
- Endpoint `POST /api/v1/drafts/{id}/entries/{entryId}/rebase` → `{ merged, conflicts[] }`;
  `PUT …/entries` with the resolved content.
- T3.02: `IDraftPublisher.RebaseEntryAsync(draft, actor, expectedVersion, entryId, resolved?)` is the service behind the
  endpoint (API in T3.03/UIF). Base = the document published with the entry's base version (`version_entries`); for an object not
  published until then (an imported device), what the first publish after it replaced. Unknown when neither is there: then every difference conflicts. Objects merge by key; other values (arrays
  included) as a whole. Without conflict, or with `resolved`, the entry takes the result and `BaseVersion` = live version.
- Publish, approval and scheduling go through `IDraftPublisher`: `PublishDraftAsync(draft, actor, expectedVersion, comment,
  publishAt?)` (publish permission of every type and edit permission of every entry, T3.02g; approval when `Configuration:ApprovalRequiredFor` lists a type →
  `AwaitingApproval`; `publishAt` in the future → `Scheduled`, an SCH one-shot trigger, armed again at the start and on the node that takes over; missed while no node ran → published late, SCH §5),
  `ApproveAsync` (`config.approve`, which `config.publish` does not include; the requester, the owner and the collaborators cannot, `config.approval.self_forbidden`; then published or scheduled, author = who asked for
  the publish), `RejectAsync(reason)` (draft `Open` again with the warning `config.approval.rejected`, args `reason`, `by`).
  Without SCH, a scheduled publish is `common.unavailable`.
- **Four eyes (T3.02g).** Whoever changed an entry cannot approve the draft, **also after being removed from it**. Today a collaborator cannot be removed, so checking the owner,
  the collaborators and the requester is enough; whoever builds the removal must record who changed an entry and check that.
- **What an approver sees (T3.02g).** Holders of `config.approve` list and read the drafts awaiting approval (`IDraftService.ReadAsync`): the draft, its entries and its diff, without the
  entries of objects they may not view and with their number (`hiddenEntries`). Before and after that a draft is its makers' only, and changing it always is.
- **Who publishes (T3.02e).** Rules on the publisher (IDN U4–U9, RGT §10) are checked for the user who asked, never for the draft's owner: an
  approved or scheduled draft is published in the name of the requester (`Approval.RequestedBy`, kept while it is `Scheduled`). A scheduled
  draft stays `Scheduled` until its node holds the publish lock and keeps its comment (`Approval.Comment`), so a restart loses neither (#555). Otherwise a
  collaborator could publish with the owner's rights. The requester's publish and edit permissions are checked again when the approval is given (refused, the draft keeps
  waiting) and when the scheduled time comes (the draft is `Open` again with the warning `common.forbidden`, log 1307). A draft scheduled by an earlier version, without a requester, is published for its owner.

## 9. Soft locks (T3.03)

```csharp
public sealed record SoftLock(Guid Id, ConfigObjectRef Ref, UserId User, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);

public interface ILockService
{
    Task<Result<SoftLock>> AcquireAsync(ConfigObjectRef obj, UserId user, CancellationToken ct);   // 30 min, renewable; the holder acquiring again gets a new id
    Task<Result<SoftLock>> RenewAsync(Guid lockId, CancellationToken ct);                          // config.lock.not_found once expired, released, broken or acquired again
    Task<bool> ReleaseAsync(Guid lockId, CancellationToken ct);                                   // false when there is no such lock
    Task<SoftLock?> GetAsync(ConfigObjectRef obj, CancellationToken ct);                           // null when none or expired
    Task<Result> BreakAsync(ConfigObjectRef obj, UserId admin, string reason, CancellationToken ct);  // permission config.locks.break, reason required
}
```

Only for types with `SupportsSoftLock` (else `config.lock.not_supported`); acquiring needs the type's edit permission. A lock
does not prevent others from viewing or from adding the object to their drafts in read-only mode; draft edits of the object
(`SetEntry`, rebase, imports) by anyone but the holder are refused while the lock lasts (`config.lock.held_by`, 409, args
`user`, `since`), and quick edits too, but for the `LockFreeMembers` of the type: a quick edit that changes only `maintenance` or
`enabled` of a device passes, because that must be possible at any time; the open editor finds the newer version when it saves (T3.12e). Duration `Configuration:SoftLockDuration` (30 min). Locks live in `wp_config.locks` (one per object; every
change is a compare and swap on the lock the caller saw; in memory without the configuration database). Expiry has no timer:
an expired lock is removed when it is next read. Every change (`Acquired`, `Renewed`, `Released`, `Broken` with admin and
reason, `Expired`) goes to `ISoftLockNotifier`, which the live topic `config` implements (API, T1.20/UIF; not broadcast
without it). Breaking is logged (1320).

**Two windows of one person.** Acquiring by the holder gives the lock a **new id** and keeps `AcquiredAt`; only a renewal keeps the id. The
window that acquired last holds the lock. Renewing or releasing an old id changes nothing and says so (`config.lock.not_found`, 404), so a
release that arrives late never frees a lock taken after it. The other window learns it at its next renewal, becomes read-only and
never acquires again by itself: the person chooses there to go on (UIF §5.8). A renewal updates the row in place, so that a release at
the same moment waits for it and still finds the lock.

## 10. Import and export (T3.03)

### 10.1 Bundle (JSON)

```json
{ "format": "watchpoint.config-bundle", "version": 1, "exportedAt": "…", "site": { "id": "…", "name": "…" },
  "objects": [ { "type": "registry.location", "id": "…", "version": 3, "content": { … } }, … ] }
```

- Export: selection by types and ids, or "everything under location X" (with dependencies:
  devices, links, rules scoped there, the plans placed there…). Secrets are never exported (fields exported as
  `{ "$secretRequired": true }`). The devices that scripts define stay out, with their server and links (SCR §8): the script goes instead. Who chose one by name sees that the bundle is incomplete.
- Files (T6.01c): the files the exported documents use go with them, each once; the types say which, and for each use the file categories it may be of (`GetFiles`, §4). A file keeps the category it has, with the limits and the cleaning of that; one of a category the use does not name is not referenced by the draft, not exported and refused at the import. See below.
- Import: creates a draft. Modes: **same site** (ids kept: updates existing objects) or **other
  site** (new ids generated; references re-mapped; name-based matching for objects that must
  exist in the target (device types, calendars by key, tags by key) with a mapping report). A
  dry-run report lists creates, updates, conflicts, unmapped references, secrets to provide.

T3.03 details (`IImportExportService`, `ConfigBundleJson`):

- "Under location X" = X, then every live object that refers to an exported one **or is placed at an exported location**
  (`LocationProperty`, §4: the plans), transitively (sub-locations, servers and devices there, their child devices and links). What is
  only pointed at (`GetSoftReferences`), such as a plan of another location that a plan links to, stays out. **Dependencies** = the objects of name-matched
  types the selection refers to, transitively. A type is name-matched when it declares `IConfigurableObjectType.ImportMatchKey`
  (a JSON pointer): `registry.tagFamily`, `registry.tag`, `registry.customField`, `scheduling.calendar` (`/key`),
  `identity.user` (`/username`). Device types are strings in device documents, not objects: nothing to map. A dependency is
  also an object of a type with `ExportedWithReferrers` that an exported document points at: the smart symbols of a plan, which have no key
  and come as new objects.
- Every object is exported only when the user may view it. What is left out brings no dependency along, and the bundle then has
  `"incomplete": true` beside `site` (absent otherwise, `ConfigBundle.Incomplete`): something was left out, without its name, type or number.
- What is outside of the location is not in the bundle: the location above X, the connection of a server. An import into another site names them as
  unmapped references, and the user says with `Mapping` what they are there. The same for servers and devices: a site has those that its own connectors
  found, and a bundle creates none (§4). Mapped to those, they are moved to the new locations and the plans show them; not mapped, their entries are
  refused (`config.publish.not_supported`), and must go from the draft with what uses them.
- Secret fields are objects with a `$secret…` member in the live document; the export writes them as
  `{ "$secretRequired": true }`. Order: catalogue order, then id.
- Import (`ImportRequest(Mode, DryRun, Mapping, DraftName)`): needs the edit permission of every type in the bundle. Same site:
  target id = bundle id. Other site: an object of a name-matched type whose key exists on the target is **matched** (mapped to the
  target object, not imported); other objects get a new id. `Mapping` (bundle id → target id) is applied first: it is how the user
  answers the unmapped references of a dry run (a bundle object mapped to an existing object updates it). Every UUID string of a
  document that is a mapped id is replaced. Per object: no live object → `Create`; live document equal → `Unchanged` (no entry);
  else `Update` with `BaseVersion` = live version, `Conflict` when same site and the live version differs from the bundle's.
  A `$secretRequired` placeholder takes the live value at that path when there is one (the secret is kept), else it is listed in
  `Secrets` and stays in the entry, where validation reports `config.secret.required` (error, at its path) until a `$secret` is
  given. A reference (by the type's `GetReferences`) to an object neither in the bundle nor live on the target is
  `config.import.unmapped_reference` (args `type`, `id`; object = the importing object, path = the field). The report counts
  creates, updates, unchanged, matched and conflicts. Not a dry run: a new draft (owner = the user) gets the entries in one
  change (`DraftService.AddEntriesAsync`: same rules per entry as `SetEntry`); drafts up to `ValidationChunkSize` entries are
  validated at once, larger ones through the validation job. Bundle errors: `config.import.invalid_bundle` (args `reason`:
  `json`, `format`, `version`, `objects`, `object` + `index`, `unknown_type`, `duplicate`, `files`, `zip`, `entries`). Log 1321.

**Files (T6.01c, `BundlePackage`, `BundleFiles`).** A selection that uses no file is the JSON above, version 1, as before; such bundles import
as before, whatever node wrote them. With files the export is a ZIP (`application/zip`): `bundle.json`, which is the same document with
`"version": 2` and the list below, and one entry `files/<id>` for each file.

```json
"files": [ { "id": "…", "category": "synoptic.plan", "name": "floor.png", "contentType": "image/png", "size": 1234, "sha256": "…" },
           { "id": "…", "category": "synoptic.plan", "missing": true } ]
```

- **Export.** Whoever may see a document may see its files (§4). A file that was gone, or is not of the category the document needs, is
  listed as `missing` and imports like a file that is not there: the module names it in the draft. When only such files are used the bundle is
  version 1. Content that cannot be read now (`files.blob.elsewhere`, `files.blob.missing`) is `config.export.file_unavailable` before the first
  byte is sent (args `document`, `file`). The ZIP is written while it is sent; nothing is kept on the node.
- With several nodes the import may reach another node than the upload: it gets the file first (FIL §8) and answers `files.blob.elsewhere` only when that takes
  longer than 10 s.
- **Sending it.** The ZIP is uploaded like any file (category `config.import`, FIL §4: 1 day; whoever may edit a type may send one, only
  the sender sees it), then `POST /config/import { file, mode, dryRun, mapping, draftName }` with its id, first as a dry run. The body with
  `bundle` stays for version 1; a version 2 there is `invalid_bundle` (`files`).
- **Limits.** ZIP and unpacked content 2 GB, 1,000 files, `bundle.json` 32 MB: `config.bundle.too_large` (`maxFiles`, `maxMegabytes`),
  for an export as well. Each file also has the limit of its category.
- **A bundle is not trusted.** The end record of the ZIP is checked before its directory is read (no 64-bit form, no comment, nothing between
  or after, `reason` = `zip`). The entries are exactly those of the list (`entries`); no name in it is used as a path. The size and the
  SHA-256 of a file must be those of the list; what is unpacked is counted while it is read.
- **Import.** Every document must have its files: else `config.import.file_missing`; a file that is not as listed is
  `config.import.file_changed`; one the file store refuses is `config.import.file_refused` (`reason`: `type`, `size`, `name`, `infected`,
  `category`, `content`). All three name the `document` and the `file`. A full disk, a full quota or an absent scanner is told as it is.
  Needs the edit permission of the types and the category's rule for files that come this way (FIL §6.1 `CanImport`).
- Every file is checked first as if it were stored (`IFileTransfer.CheckAsync`), so a refused bundle stores nothing. A file the site has
  already (same category, same content **as it is kept**, so after an SVG was cleaned; one the user may read; the same id first) is used
  again; the others go through `IFileStore.PutAsync` with every check of an upload, each content once. The new ids replace the old ones in every document. On the
  same site a file that was lost comes back, and the documents that use it are updates. `files` in the report counts what is stored.
- A dry run checks the same and keeps nothing. The files are stored before the draft and without a reference; the draft references them in
  the transaction of its entries (§4), which is undone when one of them is gone by then: `config.import.file_gone` (`file`), and no draft. So an import that is refused, stopped or discarded leaves files that the file store collects (FIL §7).

### 10.2 Tabular (CSV/XLSX)

For `Tabular` types (devices, locations, users, tags): export with columns defined by the type's
`TabularMapping` (localised headers + a hidden header row with field keys), import back with
validation per row (problems refer to row numbers). XLSX via ClosedXML; CSV UTF-8 with BOM, `;`
or `,` delimiter auto-detected.

T3.03 details: `TabularMapping(Columns)`, `TabularColumn(Field /* JSON pointer, e.g. /name/default */, LocalizedName Header,
Kind: Text | Boolean | Number | List)`; the first column is always the object id (key `id`). Row 1 = headers in the requested
language, row 2 = keys (`id`, then the pointers; hidden in XLSX), then one row per object (the user's view permission per
object). Values: strings as they are, booleans `true`/`false`, numbers invariant, lists joined with `, `; secrets as
`$secretRequired` JSON. Import finds the key row (first cell `id`, other cells pointers), so headers may be translated or edited;
an unknown key is `config.import.invalid_table` (`unknown_column`, `allowed`); other reasons `no_key_row`, `unreadable`,
`not_tabular`. Per data row: empty `id` → create with a new id; an id that is live → update starting from the live document
(fields without a column are kept); an unknown id → create with that id. A non-empty cell sets the field (booleans also
`1/0`, `yes/no`, `oui/non`; lists split on `,` `;` `|`); an empty cell removes it unless it was empty already. Unchanged rows
make no entry. Unreadable cells (`common.value.invalid_format`, `expected`), bad or repeated ids (`common.value.duplicate`,
`row`) are row problems; the entries are then validated as the draft will see them and their problems are given back by row.
With a cell or id problem, or for a dry run, no draft is created; otherwise a draft gets the entries and the validation
problems. CSV is written with `,`; XLSX cells are text.

## 11. Data (`wp_config`)

| Table | Columns |
|---|---|
| `drafts` | id, name jsonb, owner, collaborators uuid[], status, publish_at, approval jsonb, hidden (quick edits), rollback_version and rollback_restore (what a rollback draft undoes), created_at, updated_at, version (the draft's compare-and-swap version) |
| `draft_entries` | id, draft_id, position, type, object_id, operation, base_version, content jsonb, updated_at — unique (draft_id, type, object_id) |
| `draft_problems` | draft_id, position, severity, code, args jsonb, object_type, object_id, path, fixes jsonb — PK (draft_id, position) (rewritten on each validation) |
| `draft_secrets` | draft_id, entry_id, field_path, secret_id — the vault references a draft holds (§6.3) |
| `versions` | version bigint PK (next number under the publish lock), published_at, author, comment, draft_id, change_set_id, summary jsonb (counts per `type:operation`), inverse jsonb, diff jsonb |
| `version_entries` | version, position, type, object_id, operation, new_version, before jsonb, after jsonb — PK (version, type, object_id) |
| `locks` | id, type, object_id (unique pair), user_id, acquired_at, expires_at (T3.03 migration `ConfigLocks`) |
| `settings` | approval rules (types requiring approval), version retention |

## 12. Settings, errors, observability

Settings: `Configuration:ApprovalRequiredFor` (list of object types; default empty), `Configuration:PublishCommentRequired`
(publishing needs a comment; default false, T3.10),
`Configuration:VersionRetention`, `Configuration:MaxDraftEntries` (10,000, not more), `Configuration:SoftLockDuration` (30 min, T3.03).

Errors: `config.draft.not_found`, `config.draft.not_open`, `config.draft.too_large`,
`config.entry.invalid`, `config.entry.outdated` (warning), `config.reference.missing`,
`config.reference.in_use`, `config.publish.invalid`, `config.publish.conflict`,
`config.publish.in_progress`, `config.approval.required`, `config.approval.self_forbidden`,
`config.lock.held_by`, `config.lock.not_supported`, `config.import.invalid_bundle`,
`config.import.unmapped_reference`, `config.import.file_missing`, `config.import.file_changed`, `config.import.file_refused`, `config.import.file_gone`,
`config.export.file_unavailable`, `config.bundle.too_large` (T6.01c), `config.version.not_found`, `config.licence.quota_exceeded`, `config.secret.invalid`,
`config.publish.not_supported`, `config.publish.failed`, `config.publish.interrupted` (T3.02g), `config.publish.database_lost`, `config.publish.unconfirmed` (#899), `config.approval.rejected` (T3.02), `config.lock.not_found`,
`config.import.invalid_table`, `config.secret.required` (T3.03), the fix codes
`config.fix.remove_field`, `config.fix.set_default`, `config.fix.set_nearest`, and `api.client_kind.not_allowed` (§6.1, API §5.3:
`ConfigurationClientRule`). Problems also use the `common.value.*` codes of the schema checks. Every code has a text `errors.<code>`
in en, fr and ar (CFG-U-018).

| EventId | Level | Message |
|---|---|---|
| 1301 | Information | Draft {DraftId} published as version {Version} by {UserId}: {Summary} |
| 1302 | Warning | Publish of draft {DraftId} rejected: {Code} |
| 1303 | Error | Publish of draft {DraftId} failed and was rolled back: {Error} |
| 1304 | Error | CompleteApply failed in module {Module} for version {Version} (in-memory state will be reloaded) |
| 1305 | Error | Reload of module {Module} failed for version {Version} |
| 1306 | Error | Version {Version} committed but its config.published record or audit failed |
| 1307 | Warning | Scheduled publish of draft {DraftId} failed: {Code} |
| 1308 | Warning | The secrets of draft {DraftId}, published as version {Version}, could not be deleted from the vault |
| 1309 | Error | Could not audit {Action} of {Id} |
| 1310 | Information | Rollback draft {DraftId} created from version {Version} |
| 1320 | Warning | Soft lock of {Type} {ObjectId} held by {Holder} broken by {UserId}: {Reason} |
| 1321 | Information | Import into draft {DraftId} by {UserId}: {Creates} creates, {Updates} updates |
| 1331 | Warning | The publish of draft {DraftId} as version {Version} was interrupted by the stop of its node, and is finished now |
| 1332 | Warning | The publish of draft {DraftId} was interrupted by the stop of its node before anything was applied; the draft is {Status} again |
| 1333 | Error | Could not settle interrupted publishes; tried again in a minute |
| 1334 | Warning | Publish of draft {DraftId} not started: the configuration of {Module} changed on another node and could not be read |
| 1335 | Information | Publish of draft {DraftId}, attempt {Attempt}: the same modules were written elsewhere since the check |
| 1336 | Warning | Could not find out whether another node caused the refusal of a publish |
| 1337 | Error | Could not settle the interrupted publish of draft {DraftId}; tried again in a minute |
| 1338 | Warning | The answer to the commit of draft {DraftId} was lost; asking the database whether it is published |
| 1339 | Error | Whether draft {DraftId} is published could not be found out; tried again every minute |
| 1340 | Error | Draft {DraftId} was not published and could not be opened again; tried again every minute |
| 1341 | Error | Draft {DraftId} is published as version {Version}, but its status could not be stored; tried again every minute |
| 1342 | Information | Draft {DraftId}, whose publish failed before the update, is {Status} again |
| 1343 | Error | User {UserId} could not be told that the scheduled publish of draft {DraftId} failed |
| 1344 | Warning | Draft {DraftId} was approved and not published: {Code}. That could not be stored; the draft waits for its approval as before |

On `CompleteApply` failure the module is asked to reload the affected objects from the database
(self-healing), and a system event is raised.

Metrics: `watchpoint.config.publish.duration`, `watchpoint.config.publishes` (counter by outcome),
`watchpoint.config.drafts.open` (gauge).

## 13. Tests

| Id | Layer | Test |
|---|---|---|
| CFG-U-001 | U | Object type registration and lookup |
| CFG-U-002 | U | Create draft, add/replace/remove entries keeping BaseVersion; two editors with the same version: one wins, the other gets `common.version.conflict` (also under concurrency) |
| CFG-U-003 | U | Draft size limit |
| CFG-U-004 | U | Schema validation errors as problems with JSON pointer paths |
| CFG-U-005 | U | Module validator problems aggregated with object refs |
| CFG-U-006 | U | Permission per object type and object scope (RGT fake) |
| CFG-U-007 | U | Reference to object deleted in the same draft → missing |
| CFG-U-008 | U | Deleting live object still referenced → in_use with referrers |
| CFG-U-009 | U | Re-validation of dependent entries on change |
| CFG-U-010 | U | Large draft validation runs as job with progress |
| CFG-U-011 | U | Fix suggestions carry JSON patches; applying patch fixes the problem |
| CFG-U-012 | U | Draft overlay reads (draft content vs live) |
| CFG-U-013 | U | Secrets in drafts stored in vault and replaced by refs |
| CFG-U-014 | U | Draft secrets deleted on discard |
| CFG-U-015 | U | Quick edit: draft + publish in one step (publish through the `IPublishService` seam; fake) |
| CFG-U-016 | U | Quick edit with approval-required type → 202 awaiting approval |
| CFG-U-017 | U | Collaborators need same permissions |
| CFG-U-018 | U | Plain-language problem keys exist in en/fr/ar for every CFG and module code (scan) |
| CFG-U-019 | U | Licence hook projected quota error (fake) |
| CFG-U-020 | U | Draft endpoints refuse non-desktop clients |
| CFG-U-021 | U | REG site and location: schema, parent reference, kinds |
| CFG-U-022 | U | REG tag family and tag |
| CFG-U-023 | U | REG server: connection, location and tag references |
| CFG-U-024 | U | REG device: server, parent (in the draft), location, tags |
| CFG-U-025 | U | REG link and custom field |
| CFG-U-026 | U | SCH holiday set and calendar (holiday set references) |
| CFG-U-027 | U | IRT connection and IDN user |
| CFG-U-028 | U | HIS policy override |
| CFG-U-029 | U | Catalogue of module types: unique, ordered, permissions, references name registered types, live load and list through the source |
| CFG-U-030 | U | Change set order (catalogue order, deletes reversed), live configuration untouched, invalid or closed drafts give none |
| (T3.02) | U | `PrepareApply`/`CompleteApply`/`Reload` of the module adapters (validate/prepare/complete with fakes; ALM and RGT types with their modules) are covered by CFG-U-031, 034, 036 |
| CFG-U-031 | U | Publish runs modules in catalogue order inside one transaction |
| CFG-U-032 | U | Revalidation at publish catches live changes since last validation |
| CFG-U-033 | U | BaseVersion mismatch → conflict listing objects |
| CFG-U-034 | U | Failure in PrepareApply rolls back all modules |
| CFG-U-035 | U | Version row with inverse and diff |
| CFG-U-036 | U | CompleteApply after commit; failure triggers reload and system event |
| CFG-U-037 | U | `config.published` record contents |
| CFG-U-038 | U | Publish lock serialises concurrent publishes |
| CFG-U-039 | U | Scheduled publish fires at time (SCH trigger) |
| CFG-U-040 | U | Approval: request, approve (≠ author), reject with reason |
| CFG-U-041 | U | Rollback draft = inverse of version; validates against current state |
| CFG-U-042 | U | Restore to version v (inverse of all later versions) |
| CFG-U-043 | U | Object at version v |
| CFG-U-044 | U | Diff format arrays by id |
| CFG-U-045 | U | Three-way merge: non-conflicting auto-merge |
| CFG-U-046 | U | Three-way merge: conflicting paths reported |
| CFG-U-047 | U | Rebase endpoint updates BaseVersion; a conflict answer carries the base, live and mine documents |
| CFG-U-048 | U | Outdated entry warning |
| CFG-U-049 | U | Audit record per publish, none for a refused one |
| CFG-U-050 | U | Withdrawn (T9.02m): other nodes compare revisions, CFG-I-022 |
| CFG-U-051 | U | Soft lock acquire, renew, expire, release |
| CFG-U-052 | U | Edit without lock refused; held-by error args |
| CFG-U-053 | U | Break lock with permission and reason, audited |
| CFG-U-054 | U | Locks broadcast on live topic |
| CFG-U-055 | U | Bundle export with dependencies under a location |
| CFG-U-056 | U | Secrets never exported |
| CFG-U-057 | U | Import same site → updates with ids kept |
| CFG-U-058 | U | Import other site → new ids, references remapped |
| CFG-U-059 | U | Name-based mapping for types/calendars/tags; unmapped reported |
| CFG-U-060 | U | Dry-run report counts |
| CFG-U-061 | U | Tabular export localised headers + key row |
| CFG-U-062 | U | Tabular import per-row problems with row numbers |
| CFG-U-063 | U | CSV delimiter detection and BOM |
| CFG-U-064 | U | XLSX round-trip |
| CFG-U-065 | U | Import creates a draft, nothing live until publish |
| CFG-U-066…070 | U | Large import (10,000 devices) performance: draft creation < 30 s, validation job < 60 s (066 bundle import draft, 067 its validation job, 068 CSV import, 069 XLSX import, 070 bundle + XLSX export, each < 30 s except 067) |
| CFG-U-071 | U | Draft API round trip over HTTP: create, set entry with `If-Match` (428 without, 412 stale), get with `ETag`, entry, object overlay, diff with `changedMeanwhile`, revert, list, discard |
| CFG-U-072 | U | Every configuration endpoint is authenticated, desktop only (`api.client_kind.not_allowed` for web and mobile) and marked `x-wp-config` in the committed OpenAPI document |
| CFG-U-073 | U | Permission per object type over HTTP (`403 common.forbidden` with the permission); version detail limited to viewable objects |
| CFG-U-074 | U | Publish, approval (self-approval refused), rejection with reason, re-request and approval over HTTP; publish settings endpoint; comment required by setting |
| CFG-U-075 | U | Versions list, detail, object at version, rollback and restore drafts over HTTP |
| CFG-U-076 | U | Soft locks over HTTP: acquire, held by, refused draft edit, holder-only renew/release, break with permission and reason |
| CFG-U-077 | U | Bundle export, dry run and import into a draft, invalid bundle, CSV export and table dry run over HTTP |
| CFG-U-078 | U | Validation of a large draft as an API job with its result; small drafts validate inline |
| CFG-U-079 | U | `drafts` topic: snapshot, deltas on entries/validation/collaborators/approval, approvers only with `config.approve`, last delta on discard, ids filter, refused filters and client kinds |
| CFG-U-080 | U | SCH documents hold the whole calendar and holiday set (round trip) |
| CFG-U-081 | U | SCH rules as problems at the value; key unique across the draft; a calendar in use is neither deleted nor renamed |
| CFG-U-082 | U | SCH applier: written in the transaction, in force after the commit, calendars of a changed holiday set announced, keys exchanged; rollback, misfits and row version conflict |
| CFG-U-083 | U | SCH reload announces only what differs |
| CFG-U-084 | U | HIS settings document shows the retention in force; limits; update only |
| CFG-U-085 | U | HIS policy override rules; one policy per target |
| CFG-U-086 | U | HIS applier: written in the transaction with versions, targets exchanged; rollback, misfits and version conflict |
| CFG-U-087 | U | HIS publish in force without waiting for the next refresh (policies and retention) |
| CFG-U-088 | U | RGT user group document, references to users, permissions |
| CFG-U-089 | U | RGT applier: groups and grants after the commit, direct writes wait; a refused escalation and an abort leave nothing |
| CFG-U-090 | U | RGT grants version changes with every edit, whatever the number and order of grants; documents listed; delete allowed |
| CFG-U-091 | U | RGT: a publisher cannot name someone else as the creator of a grant; a rollback keeps the original one |
| CFG-U-092 | U | IDN user document: the whole account (round trip), nothing about its password; unreadable instants |
| CFG-U-093 | U | IDN provider document: `hasSecret`, never the secret; mappings as references; a secret in clear is refused |
| CFG-U-094 | U | An approved or scheduled draft is checked and published for who asked, not for its owner |
| CFG-U-095 | U | A collaborator may publish what the owner may not; the version names the collaborator |
| CFG-U-096 | U | A rule on the whole draft: checked at every change, reported once, gone with its cause |
| CFG-U-097 | U | The secrets of a draft are deleted with its publish, and kept when it fails |
| CFG-U-098 | U | The requester needs the publish permission when the approval is given and when the scheduled time comes |
| CFG-U-100 | U | Objects in use: each reader of a draft sees those they may see and how many more; 409 at publish with the same list; one nobody checked shows none (T3.02f) |
| CFG-U-101 | U | A conflict while applying rolls back and opens the draft again; the appliers see the whole change set (T3.02f) |
| CFG-U-103 | U | The audit says who asked for a publish and who approved or rejected it, also when it is published later or comes from a quick edit |
| CFG-U-104 | U | A committed publish is audited although the caller left and WP_CFG is down |
| CFG-U-105 | U | Audit records: actor, objects (at most 1,000 in a record, all of them in several) and their number, version, requester, approver; never a document |
| CFG-I-001 | I | Publish across REG + ALM + IRT in one transaction with real PostgreSQL |
| CFG-I-002 | I | Crash between commit and CompleteApply → restart loads committed state |
| CFG-I-003 | I | Concurrent publishes serialised |
| CFG-I-004 | I | Conflict and merge with two configurators |
| CFG-I-005 | I | Rollback end-to-end restores previous rule and device |
| CFG-I-006 | I | Scheduled publish end-to-end |
| CFG-I-007 | I | Quick edit via `PATCH /devices/{id}` creates version |
| CFG-I-008 | I | Approval end-to-end |
| CFG-I-009 | I | Draft edited, published and rolled back over HTTP on a composed node (REST API, T3.02d) |
| CFG-I-010 | I | SCH: apply, reload after a restart, conflict, version rollback, nothing left when a later applier refuses |
| CFG-I-011 | I | HIS: the same, also with the history store in its own database |
| CFG-I-012 | I | RGT: the same for user groups and grants |
| CFG-I-013 | I | Upgrade: a database from before T3.02b2 keeps its history, and its retention and policy overrides become documents |
| CFG-I-014 | I | IDN users with their group and grants in one publish: no password, reload, sign-in is no conflict, rollback, privileges and last administrators, sessions end, delete and restore, nothing left when a later applier refuses |
| CFG-I-015 | I | IDN providers: secret moved to the vault and in no draft or version, kept, exchanged and removed; conflict, rollback, refused publish |
| CFG-I-016 | I | A calendar used by an alarm rule and a grant goes only with both, which keep working until then; the rollback brings all three back (T3.02f) |
| CFG-I-017 | I | The audit trail in the database: asked for, approved, a restart, published at the scheduled time; undone after another restart (T3.02g) |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T3.01 | §4–§6 | CFG-U-001…CFG-U-030 |
| T3.02 | §7–§8 | CFG-U-031…CFG-U-050, CFG-I-001 (REG), CFG-I-002…CFG-I-006, CFG-I-008 |
| T3.02b | §4, §6.4 (IRT applier; quick edit through `PATCH /devices/{id}`) | CFG-I-007, CFG-I-001 (IRT part) |
| T3.02b2 | §4 (SCH, HIS and RGT documents and appliers) | CFG-U-080…CFG-U-091, CFG-I-010…CFG-I-013 |
| T3.02e | §4 (IDN documents and applier), §6.3, §8 (who publishes) | CFG-U-092…CFG-U-098, CFG-I-014, CFG-I-015, IDN-U-149…IDN-U-154, RGT-I-009 |
| T3.02f | §5, §7.1 (objects in use, conflicts while applying) | CFG-U-081, CFG-U-100, CFG-U-101, CFG-I-016 |
| T3.02g (audit) | §7.1, §8 | CFG-U-103…CFG-U-105, CFG-I-017 |
| T3.02c | §4 (ALM types) | CFG-I-001 (ALM part), CFG-I-005 (rule part) |
| T3.03 | §9–§10 | CFG-U-051…CFG-U-070 |
| T3.02d | §6.1, §7.3, §8–§10 (REST API, `drafts` topic) | CFG-U-071…CFG-U-079, CFG-I-009 |
