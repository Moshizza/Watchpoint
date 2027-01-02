# RGT — Rights, User Groups and Rights Copy

| | |
|---|---|
| Spec id | RGT |
| Projects | `src/service/Watchpoint.Rights` |
| Milestone | M3 |
| Tasks | T3.04 (§4–§7), T3.05 (§8–§10) |
| Design docs | [Users and rights](../../docs/modules/users-and-rights.md) |

## 1. Purpose and scope

- The **permission catalogue** and **right grants** held by each user (no profiles).
- The **rights evaluator** used by every API call, live subscription, command and alarm view:
  permission × scope × schedule × constraints.
- **User groups** (organise users; no rights), **template users**, the **rights-copy tool**
  (copy / compare / preview / apply / undo / re-apply), **drift indicator**, and protection
  against privilege escalation.

Not in scope: accounts and authentication (IDN), applying changes atomically (CFG publishes
`rights.grants` documents), audit storage (AUD).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, IDN (users, kinds, administrator flag), REG (scopes resolution), MOD (command permissions), SCH (grant schedules), CFG (object types `rights.grants`, `rights.userGroup`), PIP (`rights.changed` on WP_SYS), STO | API (`ICurrentUser`), CMD (`ICommandAuthorizer`), ALM (visibility, priority ranges), EVT/HIS (scope filters), IDN (directory mappings), UIF, every module checking permissions |

## 3. Layout

```
Watchpoint.Rights/
├── Contracts/
│   ├── PermissionDefinition.cs, IPermissionCatalogue.cs
│   ├── RightGrant.cs, GrantScope.cs, GrantConstraints.cs, GrantSource.cs
│   ├── IRightsEvaluator.cs, AuthorizationDecision.cs, IVisibleScope.cs
│   ├── UserGroup.cs, IUserGroupService.cs
│   ├── RightsCopy/CopyRequest.cs, CopyPreview.cs (+ CopyOperation), IRightsCopyService.cs
│   ├── IDriftService.cs, IDirectoryRightsMapping.cs
│   └── RightsErrors.cs
├── Internal/
│   ├── Catalogue/PermissionCatalogue.cs, CommandPermissionGenerator.cs
│   ├── Evaluation/RightsEvaluator.cs, ScopeIndex.cs (device bitsets), GrantMatcher.cs, ScheduleEpochs.cs
│   ├── Groups/UserGroupService.cs
│   ├── Copy/RightsCopyService.cs, CopyEngine.cs (combine, diff, fields, warnings), ScopeTranslator.cs, CopyJson.cs, ICopyDirectory.cs
│   ├── Configuration/GrantsObjectType.cs, GrantsDocument.cs, RightsConfigApplier.cs (CFG applier of `rights.grants`)
│   ├── Drift/DriftService.cs
│   ├── Escalation/EscalationGuard.cs, BeyondGiver.cs
│   ├── Api/RightsEndpoints.cs, RightsCopyEndpoints.cs
│   ├── Adapters/CommandAuthorizer.cs, CurrentUserPermissions.cs
│   └── Storage/RightsDbContext.cs (+ Postgres subclass), RightsSync.cs, RightsRefresher.cs (§11.1)
├── RightsModule.cs
└── RightsLog.cs                       event ids 2800–2849
```

## 4. Permission catalogue (T3.04)

```csharp
public enum PermissionScopeKind { None /* site-wide only */, Devices, Locations, System }

public sealed record PermissionDefinition(PermissionCode Code, string Family /* "operation.alarms" */, string Module,
    string LabelKey, string DescriptionKey, PermissionScopeKind ScopeKind, IReadOnlySet<ConstraintKind> AllowedConstraints,
    bool Sensitive /* shown with a warning when granted */);

public enum ConstraintKind { RequireReason, RequireFourEyes, RequireStepUp, MaxDuration, PriorityRange, ClientKinds, MaxLookback, PtzPriority }

public interface IPermissionCatalogue
{
    IReadOnlyList<PermissionDefinition> All { get; }
    Result<PermissionDefinition> Get(PermissionCode code);
    bool Matches(PermissionCode grantPattern, PermissionCode requested);   // "commands.openable.*" matches "commands.openable.open"
    void Register(PermissionDefinition definition);                        // modules at phase Catalogue
}
```

Grant patterns: a grant's permission may end with `.*` (all permissions under that prefix) or be
`*` (only for administrators' convenience in templates — it still obeys escalation rules).

### 4.1 Catalogue v1

| Family | Codes (scope kind) |
|---|---|
| operation.devices | `operate.devices.view` (Devices), `operate.personalData.view` (Devices), `operate.history.view` (Devices; property series in reports, RPT §5 — alarms and commands follow `alarms.view` and `commands.viewAll`, HIS §7.1), `operate.events.view` (Devices), `operate.events.export` (Devices), `operate.notes.create` (Locations) |
| operation.alarms | `alarms.view`, `alarms.acknowledge`, `alarms.comment`, `alarms.transfer`, `alarms.shelve` (also MaxDuration), `alarms.close`, `alarms.closeWithoutReport` (all Devices; constraint PriorityRange), `alarms.mute` (None), `admin.systemEvents.view` (System), `operate.notifications.subscribe` (None, M5) |
| operation.commands | Generated: `commands.<capability>.<command>` for every capability command in MOD (Devices; constraints RequireReason, RequireFourEyes, RequireStepUp, ClientKinds), plus `commands.approve` (Devices), `commands.viewAll` (Devices), `commands.cancelAny` (Devices), `commands.priority.critical` (None) |
| operation.video (M6) | `video.live`, `video.playback` (MaxLookback), `video.export` (Sensitive; RequireReason, RequireFourEyes, RequireStepUp), `video.ptz` (PtzPriority), all Devices. `video.unmask` comes with the first connector that can show what a mask hides |
| operation.workspace | `operate.workspaces.save` (None), `operate.workspaces.publish` (None), `operate.duringMaintenance` (None; Sensitive — operation side stays available during maintenance mode, MNT) |
| configuration | M3 codes, explicit: `config.registry.view`, `config.registry.edit`, `config.integrations.view`, `config.integrations.edit`, `config.integrations.install`, `config.integrations.operate`, `config.alarms.view`, `config.alarms.edit`, `config.calendars.view`, `config.calendars.edit`, `config.history.view`, `config.history.edit` (Sensitive: a shorter retention deletes history), `config.users.view`, `config.users.edit`, `config.rights.view`, `config.rights.edit`, `config.synoptics.view`, `config.synoptics.edit`; `config.automations.view`, `config.automations.edit`, `config.scripts.view`, `config.scripts.edit` (Sensitive: a script does what its identity may); later families: `config.notifications.*` (M5), `config.system.*`, `config.publish` (publish drafts), `config.approve`, `config.locks.break`, `config.maintenance` (start/stop maintenance mode), `config.licence` (licence panel, requests, import — M7; Sensitive), `config.system.cluster` (join tokens, roles, drain, moves — M9; Sensitive: a node that joins gets every secret of the site), `config.system.health` (thresholds — M9), `config.federation.view`, `config.federation.edit` (links to other sites — M9; Sensitive: pairs and ends them) — scope Locations for registry/alarms/automations/synoptics, None otherwise |
| automations (M8) | `automations.view`, `automations.run`, `automations.control` (Locations), `automations.answer` (None), `automations.showOnScreens` (None; in no role but the administrator's); scripts: `scripts.testReal` (None), `alarms.raise.script` (Devices; constraint PriorityRange; in no role but the administrator's) |
| reports (M5) | `reports.run`, `reports.operators` (Sensitive: the work of named people), `reports.schedule`, `reports.schedule.manage`, `config.reports.view`, `config.reports.edit` (all None) |
| administration | `admin.audit.view`, `admin.sessions.view`, `admin.sessions.manage`, `admin.workstations.view`, `admin.workstations.manage` (T3.16b, DSK §11.1), `admin.health.view`, `admin.diagnostics.export`, `admin.privacy`, `admin.bi.manage` (Sensitive: who has the password sees the whole site, RPT §7.1) (None) |

A family written with `.*` (M5+) is not a code: the module that brings it registers its exact codes
at phase `Catalogue` through `IPermissionCatalogue.Register`, and its spec's API table is the source of
truth for them. Architecture test ARCH-11 (TST §6, T0.17) checks that every `Permission("…")` literal
in the code is a code of this table or is registered by its module, so an unknown code fails CI instead
of being rejected at run time by the permission filter (API §4) (2026-11 review, D6).

`CommandPermissionGenerator` regenerates command permissions when MOD's catalogue changes
(new package types) — labels come from capability command translations.

## 5. Grants (T3.04)

```csharp
public sealed record RightGrant(RightGrantId Id, UserId User, PermissionCode Permission, GrantScope Scope,
    string? ScheduleCalendar /* SCH key; null = always */, GrantConstraints Constraints, GrantSource Source,
    DateTimeOffset CreatedAt, UserId CreatedBy);

public sealed record GrantScope(bool Everything,
    IReadOnlyList<LocationId>? LocationsSubtree, IReadOnlyList<ServerId>? Servers, IReadOnlyList<Category>? Categories,
    IReadOnlyList<TypeId>? Types, IReadOnlyList<TagId>? TagsAny, IReadOnlyList<TagId>? TagsExclude,
    IReadOnlyList<DeviceId>? Devices, IReadOnlyList<SiteId>? Sites /* M9 */);
// Everything=true ⇒ all lists null. Otherwise non-null lists ANDed (Devices ORs with the rest: explicit devices always included).

public sealed record GrantConstraints(bool RequireReason = false, bool RequireFourEyes = false, bool RequireStepUp = false,
    TimeSpan? MaxDuration = null, PriorityRange? Priorities = null, IReadOnlySet<ClientKind>? ClientKinds = null,
    TimeSpan? MaxLookback = null, int? PtzPriority = null /* 1..10; 5 when absent (VID §7) */);
public sealed record PriorityRange(int Min, int Max);

public abstract record GrantSource
{
    public sealed record Manual : GrantSource;
    public sealed record CopiedFrom(UserId SourceUser, Guid CopyOperationId, DateTimeOffset At, bool SourceWasTemplate) : GrantSource;
    public sealed record DirectoryMapping(Guid ProviderId, string GroupDn, UserId TemplateUser) : GrantSource;
}
```

- Grants of a user are edited as one configuration document `rights.grants` (CFG object type, id =
  user id): `{ "grants": [ … ] }`. Validation: permission exists (or valid pattern), constraints
  allowed by the definition, scope kind compatible (a `None` permission must have
  `Everything=true`), calendar exists once the draft is published (`rights.grant.calendar_unknown`), referenced locations/devices exist; escalation
  guard (§10). `PUT /users/{id}/grants` checks the calendars too (T3.02f). The grants report their calendars by user (SCH §7.1): a calendar that
  schedules a grant is not deleted, and a grant whose calendar is missing does not apply and is reported as faulty (HLT `configuration.calendars`).
- `GrantIdentity`: canonical form `(permission, normalised scope, schedule, normalised constraints)`
  — two grants with the same identity are duplicates (validation error).

## 6. Evaluation (T3.04)

```csharp
public interface IRightsEvaluator
{
    bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now);   // any matching active grant anywhere
    AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now);
    IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now);
    IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now); // the priorities per place (§6.1)
    IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now); // "why"
}

public abstract record AuthorizationTarget
{
    public sealed record Device(DeviceId Id) : AuthorizationTarget;
    public sealed record Location(LocationId Id) : AuthorizationTarget;        // covered by a grant for any device in it: enough to see it
    public sealed record WholeLocation(LocationId Id) : AuthorizationTarget;   // only by a grant for the location without another limit (or the site)
    public sealed record System : AuthorizationTarget;
}

public sealed record AuthorizationDecision(bool Allowed, GrantConstraints EffectiveConstraints, string? DenialCode /* common.forbidden | rights.outside_schedule | rights.client_kind */);

public interface IVisibleScope
{
    bool Everything { get; }
    bool ContainsDevice(DeviceId id);
    bool ContainsLocation(LocationId id);           // location visible if any grant scope covers it or a device inside it
    IReadOnlySet<DeviceId>? Devices { get; }        // null when Everything
    IReadOnlySet<LocationId>? Locations { get; }
    DateTimeOffset ValidUntil { get; }              // next schedule transition affecting this scope
}
```

Algorithm:

1. **Administrators** (IDN flag): allowed for everything; `EffectiveConstraints` = none (site
   policies such as step-up for critical commands are enforced by CMD independently).
2. Template, disabled, expired users: nothing allowed.
3. Matching grants = grants whose permission pattern matches, whose schedule calendar is active
   at `now` (or none), and whose scope contains the target (System target: `Everything` grants
   only, or permission scope kind System).
4. None → denied (`rights.outside_schedule` if some grant would match outside its schedule,
   else `common.forbidden`).
5. Effective constraints = **least restrictive** combination over matching grants
   (`RequireX` = AND of all, `MaxDuration` = max, `PriorityRange` = union hull, `ClientKinds` =
   union, `MaxLookback` = max, `PtzPriority` = max). `PtzPriority` is the only one whose absence is a value, 5, and not "no limit": a grant without it does
   not weaken one with less, and nobody can give more than they have (§10). An administrator has 5 too. Client kind constraint then checked against the request's client
   kind → `rights.client_kind` if not allowed.

Performance:

- `ScopeIndex` assigns each device an integer index (rebuilt incrementally on registry changes)
  and caches, per (user, permission family or code, schedule epoch), a **bitset** of visible devices
  plus visible locations. 50,000 devices → 6.25 KB per bitset.
- `Authorize` on a device is O(number of grants of the user matching the code) with O(1) scope
  checks after the first computation; target p99 < 5 µs warm.
- Caches invalidated on: grants change (user), registry change affecting scope membership
  (location moves, tags, server, type), calendar change, schedule edge (`ValidUntil`).
  An entry is worked out without a lock and kept only if nothing changed meanwhile; otherwise it is worked out again.
- **Scope post-filters** (`IVisibleScopePostFilter`, registered by other modules — MNT location
  maintenance in M3): applied after grant evaluation for non-administrators; a filter may remove
  devices/locations and declares its own invalidation (`Changed` event).
- Each invalidation that changes a user's effective rights publishes `rights.changed { userIds }`
  on `WP_SYS` (API re-filters live subscriptions, API §8.6).
- **Time**: the end or beginning of a grant schedule, and of a user's validity, changes no data. Each node computes the next
  such moment (`IRightsCalendars.NextTransition`, asked once per calendar) and sleeps until then, at most a minute at a time
  so that a clock set forward or back is noticed. At that moment the users whose grants in force differ are published the
  same way, 50 users every 100 ms. A change of grants, users or calendars sets the moment again. In a cluster each node
  publishes for itself, so `rights.changed` appears once per node.

### 6.1 Adapters

- `ICurrentUser` (API §5.2) implemented with this evaluator (replaces the M1–M2 fallback).
- Registry reads (REG §11): the visible devices and locations of `operate.devices.view`; the locations on the way to
  a visible one are added by REG, so that alarm and notification visibility of a location is unchanged.
- `ICommandAuthorizer` (CMD §5 step 6): `Authorize(user, "commands.<cap>.<cmd>", Device)` →
  allowed + constraints (reason, four-eyes, step-up, client kinds). Script/automation identities are
  evaluated like users.
- ALM visibility: the `alarms.view` decision for the place of the alarm, with its `PriorityRange` (ALM §13). For a query over many alarms `GetPriorityScopes` gives the same answer
  as parts: devices (or all), whether what has no device belongs to it, and the priorities. A device that moves to a place with another range changes the rights of the user. An automation
  may raise an alarm its identity could see: there is no right of its own for that (AUT §7.7).
- `IAlarmAuthorizer` (ALM §7.3), in the host: the right of each action on an alarm, for its device or the system, with `PriorityRange` and `MaxDuration`; the
  members of a group. **Upgrade note** (T3.18b): whoever works on alarms needs the grants of the table in ALM §7.3, for example `alarms.*`. There are no built-in roles:
  look at the grants of the operators, and at the template users they are copied from, before the upgrade.
- **No stand-in decides in the product.** A module may have one for when the module that decides is not there; the host replaces each of them. RGT-U-135 composes the host and
  fails when a decision about rights or admission is left to a stand-in, or when a new deciding service is not in its list.
- `IConfigurationAuthorizer` (CFG §5): §6.2.

### 6.2 Configuration (T3.02g)

The grants decide who views, edits, approves and publishes configuration (`ConfigurationAuthorizer`); before T3.02g only administrators
could, whatever their grants said. **Upgrade note**: whoever holds `config.publish` (also through `config.*` or `*`) together with edit permissions
can publish from then on; the node logs how many users besides the administrators can, at every start (2804).

- `config.publish`, `config.approve` and the other codes of scope kind None are held or not held, whatever the scope of the grant.
- `config.registry.*` and `config.alarms.*` can be limited to a part of the site. A change needs a grant for the place the object has now **and** for
  the one it gets; a new object needs the second, a deleted one the first. So nothing is moved into or out of somebody's part without a grant for both sides.

| Object | Place |
|---|---|
| Location | Itself now; its parent when it is new or moves |
| Server | Its location |
| Device | Itself while it keeps its location and tags; else its (new) location |
| Link | Both devices |
| Everything else (site, tags, custom fields, alarm rules, procedures, …) | None: a site-wide grant |

- The place is the **whole** location (`AuthorizationTarget.WholeLocation`). A grant limited by devices, tags, types, categories or servers changes the
  devices it covers, but does not change their location, add to it, move them or change their tags.
- A location created in the same draft is where its first existing ancestor is. An unknown one (or one that does not exist any more) needs a
  site-wide grant; so undoing a version that deleted a location together with what was in it takes one.
- **Direct writes to the registry** (REG §11: batch, patch, import of discovered devices) follow the same rule (`RegistryWriteAuthorizer`, the implementation of REG's
  `IRegistryWriteAuthorizer`). What a deletion takes with it needs a grant too: the devices of a server, the children of a device. A device keeps its cover while its location,
  server, type and tags stay. A discovered device is ignored where its server is. Refused: `403 common.forbidden`, the same for an object elsewhere and for one that does not exist.

## 7. User groups (T3.04)

```csharp
public sealed record UserGroup(UserGroupId Id, LocalizedName Name, string? Description,
    IReadOnlyList<UserId> Members, IReadOnlyList<UserId> Managers /* may edit membership */, long Version);
```

- Groups hold **no rights**. Used for: organisation and filtering of users, bulk actions (disable,
  extend validity, force password change, sign out, MFA reset), rights-copy targets, alarm
  audiences, notification recipients, escalation targets, handover.
- Members can be added by `config.users.edit` holders or the group's managers.
- Who joins or leaves a group may see other alarms (ALM §13): `rights.changed` names them as for a change of grants, on every node that reads the change (§11.1).
- CFG object type `rights.userGroup`. API: `GET/POST/PATCH/DELETE /api/v1/user-groups…`,
  `POST /api/v1/user-groups/{id}/bulk { action, parameters }` (job).

## 8. Rights copy (T3.05)

```csharp
public sealed record CopyRequest(UserId Source, IReadOnlyList<UserId> TargetUsers, IReadOnlyList<UserGroupId> TargetGroups,
    CopyWhat What, CopyMode Mode, IReadOnlyList<ScopeMapping> ScopeTranslation, CopyExclusions Exclusions, string? Reason);

[Flags] public enum CopyWhat { Grants = 1, ClientAccess = 2, Workstations = 4, SessionPolicy = 8, GroupMemberships = 16,
                               NotificationSubscriptions = 32 /* M5 */, Language = 64, MfaPolicy = 128 }
public enum CopyMode { Replace, Merge, Remove }
public sealed record ScopeMapping(ScopeEntityKind Kind /* Location | Server | Device | Tag */, Guid From, Guid To);
public sealed record CopyExclusions(bool SkipAdministrators = true, bool SkipDisabled = true,
    IReadOnlyList<PermissionCode>? KeepManualGrantsFor = null /* in Replace mode, manual grants matching these patterns are kept */);

public interface IRightsCopyService
{
    Task<Result<CopyPreview>> PreviewAsync(CopyRequest request, UserId actor, CancellationToken ct);
    Task<Result<CopyOperation>> ApplyAsync(Guid previewId, UserId actor, string? reason, CancellationToken ct);  // via CFG
    Task<Result<CopyOperation>> UndoAsync(Guid operationId, UserId actor, CancellationToken ct);
    Task<Result<CopyPreview>> PreviewReapplyAsync(Guid operationId, UserId actor, CancellationToken ct);
    Task<Page<CopyOperation>> HistoryAsync(CopyHistoryQuery query, PageRequest page, CancellationToken ct);
    Task<Result<UserComparison>> CompareAsync(UserId a, UserId b, CancellationToken ct);
}

public sealed record CopyPreview(Guid PreviewId /* valid 15 min */, CopyRequest Request, IReadOnlyList<TargetPreview> Targets,
    int TotalAdded, int TotalRemoved, int TotalChanged, IReadOnlyList<Problem> Warnings);
public sealed record TargetPreview(UserId User, string DisplayName, TargetStatus Status /* Included | Skipped */, string? SkipReason,
    IReadOnlyList<GrantDiff> Grants, IReadOnlyList<FieldDiff> Fields, IReadOnlyList<SkippedGrant> SkippedGrants);
public sealed record GrantDiff(DiffKind Kind /* Added | Removed | Changed */, RightGrant? Before, RightGrant? After);
public sealed record SkippedGrant(RightGrant Grant, string ReasonCode /* rights.copy.actor_lacks_permission, rights.copy.scope_not_translatable */);
public sealed record CopyOperation(Guid Id, CopyRequest Request, UserId Actor, DateTimeOffset At, long ConfigVersion /* 0 while awaiting approval */,
    IReadOnlyList<TargetPreview> Applied, Guid? UndoneBy, Guid? UndoOf, DraftId? AwaitingDraft = null /* CFG draft waiting for approval */,
    IReadOnlyList<FieldWriteFailure>? FieldFailures = null /* §8.1 step 7 */);
public sealed record FieldWriteFailure(string Kind /* user | group */, Guid Id, string Code);

// Used by IDN directory sync (group → template mapping): the user has the template's grants, source DirectoryMapping, and no
// longer those of that source that the template does not give (all of them without a template; none while !groupsComplete).
// A template user that was deleted gives nothing: the same, and rights.copy.source_unknown (IDN logs it, 2762, and the sign-in goes on).
// Written to the grant store directly (system change, no CFG version). Returns the number of grants added and taken away.
public interface IDirectoryRightsMapping
{
    Task<Result<int>> ApplyTemplateAsync(UserId user, UserId? templateUser, Guid providerId, string groupDn, bool groupsComplete, CancellationToken ct);
}
```

IDN calls it through its hook `IDirectoryMappingTarget` (IDN §8 step 4), implemented by RGT's `DirectoryMappingTarget`:
the template of the first matching mapping through `ApplyTemplateAsync`, then the mapped user groups (members added and
removed as a system change, no actor check; a group to add that was deleted since is skipped and reported as
`rights.group.not_found`).

Skip reasons of a target: `rights.copy.target_unknown`, `rights.copy.target_is_source`,
`rights.self_change_forbidden` (the actor), `rights.copy.target_administrator` (with `skipAdministrators`, and always when the
actor is not an administrator: only an administrator changes one, IDN §3 U8),
`rights.copy.target_disabled`. Warnings (`Problem` codes, severity Warning):
`rights.copy.warning.sensitive_gained` (args `permission`, `count` of users), `….configuration_gained`
(`count`), `….constraints_relaxed` (`permission`, `constraint`, `count`), `….no_change` (`count`),
`….untranslated` (`kind`, `id`: a scope id with no mapping while mappings were given),
`….location_kind_changed` (`from`, `to`).

### 8.1 Algorithm

1. Resolve targets: users + current members of target groups (deduplicated), minus the source,
   minus exclusions (administrators, disabled), minus the actor (users cannot change their own
   rights — `rights.self_change_forbidden` as a skip reason).
2. Source grants → **translate scopes** with `ScopeTranslation` (replace ids; a scope referencing
   an id without mapping is kept as is, with an `untranslated` warning when mappings were given;
   mapping a location to a location of a different kind is allowed with a warning; a grant
   referencing a mapping whose target does not exist is skipped with
   `rights.copy.scope_not_translatable`). Translated grants get source `CopiedFrom(source, operationId, now,
   sourceIsTemplate)`.
3. Escalation guard (§10) on each translated grant for the **actor**: grants the actor could not
   create are **skipped** with reason (never silently granted).
4. Per target, compute the new grant list:
   - **Replace**: translated grants + manual grants kept per `KeepManualGrantsFor`.
   - **Merge**: existing ∪ translated (by `GrantIdentity`; existing identical grants untouched).
   - **Remove**: existing minus grants whose identity equals a translated grant.
5. Other `What` fields (client access, workstations, session policy, group memberships, language,
   MFA policy): Replace/Merge/Remove semantics per field type (sets: union/difference; scalars:
   copy on Replace and Merge; untouched on Remove).
6. Diff per target → preview; warnings: sensitive permissions gained (by target), users gaining
   configuration permissions, constraints relaxed (e.g. four-eyes removed), targets with no change.
7. **Apply**: `IQuickEdit` with one `rights.grants` entry per target whose grants change → one
   configuration version, published through `RightsConfigApplier` (§8.2) → store `CopyOperation`
   with the applied diff and config version (audit `rights.copyApplied`, sensitive). When approval
   is required the operation is stored with `AwaitingDraft` and `ConfigVersion` 0, and the API
   answers 202. Previews are held in memory for 15 minutes, for the actor who made them
   (`rights.copy.preview_expired` otherwise); if any target's grants, fields or groups changed
   since the preview → `rights.copy.stale_preview` (args `users`).
   **Other `What` fields** are entries of the same version (T3.02e): client access, workstations, session policy, language
   and MFA policy as an `identity.user` entry per target (`config.users.edit`), group memberships as a `rights.userGroup`
   entry per group. Documents are changed field by field. The copy is published as a whole or not at all, and waits for approval
   as a whole. Only what cannot be published is written directly after the version, retried once on a version conflict: the
   fields of a break-glass account, and everything on a node without these object types; a write that still fails logs 2812 and
   is returned in `CopyOperation.FieldFailures` (`FieldWriteFailure(Kind user|group, Id, Code)`, stored with the operation,
   `fieldFailures` in the API and the audit details).
8. **Undo**: reads the operation's configuration version; for each target, if its current grants differ (by `GrantIdentity`)
   or a copied field differs from what the version applied → `rights.copy.undo_conflict` (args `users`); otherwise a reverse quick
   edit restores the grants and the copied fields from the version's `Before` content and takes the targets out of the groups they
   joined (and back into those they left): a new configuration version. What changed otherwise since stays. Copies made before T3.02e
   have only grants in their version. Stores an operation
   with `UndoOf`, marks the original `UndoneBy` (audit `rights.copyUndone`). An operation still
   awaiting approval cannot be undone (`undo_conflict`); `rights.copy.not_found`,
   `rights.copy.already_undone`.
9. **Re-apply**: new preview from the stored request (same source, current source rights).

Limits: 2,000 targets per operation (`rights.copy.too_many_targets`).

### 8.2 Configuration applier

`RightsConfigApplier` (module `Rights`) applies `rights.grants` entries of a CFG publish: it
stamps new grants (a grant identical to an existing one keeps its id, creation time and author;
new grants get the publish time and actor), runs the escalation guard (§10) for the publishing
actor, writes the user's grants in the publish transaction, and swaps the in-memory store on
complete (reload on abort). `AppliedEntry.Before`/`After` hold the full grant documents (used by
undo). The entry version of `rights.grants` is the user's grant count (T3.04 scheme).

### 8.3 Compare

`CompareAsync(a, b)`: grants grouped by permission family: only in A, only in B, in both with
different scopes/constraints/schedules, identical; plus field differences.

## 9. Drift indicator (T3.05)

```csharp
public enum DriftStatus { NotFromTemplate, InSync, TemplateChanged, ModifiedManually, TemplateChangedAndModified }
public interface IDriftService
{
    DriftInfo Get(UserId user);                         // cached; recomputed on rights changes of the user or the template
    IReadOnlyDictionary<UserId, DriftInfo> GetMany(IReadOnlyCollection<UserId> users);
}
public sealed record DriftInfo(DriftStatus Status, UserId? Template, Guid? LastOperation, int ManualAdditions, int MissingFromTemplate, int ChangedFromTemplate);
```

For a user whose grants include `CopiedFrom` with `SourceWasTemplate` (latest operation per
template): **TemplateChanged** if the template's current grants (translated with that operation's
mapping) differ from what the operation applied; **ModifiedManually** if grants from that operation
were removed/changed or manual grants were added afterwards. Shown in user lists with a "re-apply"
action.

## 10. Escalation protection (T3.05)

`EscalationGuard.CanGrant(actor, grant)`:

- Administrators: yes.
- Actor needs `config.rights.edit` with a scope containing the **target user's** management scope
  (v1: `config.rights.edit` is site-wide (None) — scoped user management is a later extension).
- Actor must hold the permission (pattern ⊇ granted pattern) with a scope that **contains** the
  granted scope (containment check: each component of the granted scope is within the union of
  the actor's matching grant scopes; `Everything` only if the actor has `Everything`), a schedule
  that is the same or always, and constraints **not weaker** than the actor's own effective
  constraints (cannot grant without four-eyes if the actor needs four-eyes). The effective constraints are those **for the
  places of the granted scope** (T6.05): for each limit, the actor's grants that allow it must cover the whole granted scope. Several grants
  for one place are joined as in §6 step 5.
- Nobody can edit their own grants (`rights.self_change_forbidden`), except the bootstrap path:
  when no administrator exists, `wpctl reset-admin` (IDN) creates one.
- Removing grants from others is allowed with `config.rights.edit` (no containment needed).

Denial reasons (`rights.escalation.denied` arg `reason`): `actor_unknown`, `giver_disabled` (disabled or outside the time the account is valid:
nobody like that can give anything, administrators neither, T3.02k), `rights_edit_required`,
`permission_not_held`, `schedule_not_held`, `scope_wider`, `constraints_weaker`. The guard runs in
the rights copy (per grant, skip), in `PUT /users/{id}/grants` and in `RightsConfigApplier` (every
CFG publish of `rights.grants`) on the grants **added** by the
change.

**Choosing an identity that acts for you** (`IRightsDelegation`, T8.01): an automation runs under a Script user, later, when nobody checks
who chose it. So who chooses it must be able to give it every grant it has, by the rules above (permission, scope, schedule, constraints);
`config.rights.edit` is not needed, because nothing is granted. Only an administrator may choose an administrator. The first grant that
fails is named with its reason.

### 10.1 Grants beyond what their giver has now (T3.02k)

The guard looks at the moment of giving. `GET /users/beyond-giver` shows which grants their giver could not give **now**: they lost rights since, or
the grant is from before a change of the rules. Such a grant is not wrong (people change jobs), nothing is taken away by itself, and the list only reads.

- `BeyondGiver` asks the `EscalationGuard` about every grant as if its giver gave it today (`EscalationGuard.For(giver)`). There is no second set of rules:
  the list and a change of rights always say the same (RGT-U-151). `reason` is the denial reason above, or `self_change` when the giver is who has the grant.
- What a giver has is read once, however many grants they gave (RGT-U-152).
- A giver whose right to edit rights is limited by a calendar is judged at the moment of reading: outside those hours their grants are listed
  (`rights_edit_required`). The interface says "at this moment" for that reason.
- `kind`: `beyondGiver` (default); `giverGone`, the giver no longer exists; `service`, given by a directory mapping or by no person at all, so there is nobody to
  compare with. The last two are all grants of their sort, without a reason.
- Order: user, then grant. `user` limits the list to one user. `totals` counts the grants of every kind **after** the `user` filter and whatever `kind` and page
  are asked for. Who may see the list (`config.rights.view`, for the whole site) may see every grant, so items and totals leave nothing out.
- Users are named by id: their names need `config.users.view`, as everywhere.

### 10.2 In the audit (#1033)

`RightsAudit` writes these, sensitive, with ids and without names (AUD §4.1):

- `rights.escalationDenied` (refused): who tried to change rights and may not, in `PUT /users/{id}/grants`, a publication, the applying and the undoing of a rights copy. `reason` is the denial
  reason above, or `self_change`; `permission` and the user it was for. A preview, the list of §10.1 and a check while somebody edits are no attempt.
- `rights.grantsChanged`: grants replaced directly or by a directory mapping (then by the system): `added` and `removed`, each with its permission and scope. A grant whose calendar or limits
  changed is in both. A list and a scope are cut when they are long, and the counts are always there, so that the entry stays under the 64 KB of AUD §5.
- `rights.groupChanged`: a group made, changed or deleted directly, or joined and left by a directory mapping: `change`, the `fields`, and who was added and removed.
- What changes nothing has no entry. What a publication or a rights copy changes is in the entry of that.

## 11. Data (`wp_rights`)

| Table | Columns |
|---|---|
| `grants` | id, user_id, permission, scope jsonb, schedule_calendar, constraints jsonb, source jsonb, identity_hash char(64), created_at, created_by — unique (user_id, identity_hash); index user_id |
| `user_groups` | id, name jsonb, description, managers uuid[], row_version, timestamps |
| `user_group_members` | group_id, user_id — PK both |
| `revision` | id (always 1), value: raised by every write of this schema (§11.1) |
| `copy_operations` | id, request jsonb, actor, at, config_version, applied jsonb (targets + grant identities given, for drift), undone_by, undo_of, awaiting_draft — index at |

Previews are not persisted (in memory, 15 minutes): a restart only expires open previews.

### 11.1 More than one node (T9.02q)

Every node decides with the rights it holds in memory, so it has to learn what another node wrote, whichever way it was
written: published, directly, by a rights copy or by a directory mapping at a sign-in.

- **Every transaction that writes grants, groups or copy operations first raises `revision`.** The row lock keeps the writes of
  all nodes one after the other, a publish included, until its transaction ends.
- **Every 2 s** a node of a cluster compares the revision (`RightsRefresher`). When it moved, the node reads grants, groups and
  copy operations again, and `GrantStore.Changed` is raised for the users whose grants differ. That goes the usual way of §6:
  `rights.changed`, live lists closed or filtered again (API §8.6).
- **Unread for 60 s:** the node cannot know which right was taken away (log 2806, error `rights.unconfirmed`, 503). As with unread
  sessions (IDN §6.2), signed-in users can then only read the operation side. The first read opens everything again (2807).
- **A write on top of something not read yet** undoes nothing. A group is saved only as the version after the stored one;
  otherwise the caller gets `common.version.conflict`, and a directory mapping is made once more on top of the new group.
  A publish raises the revision, reads what it does not know, and is refused with `config.publish.conflict` unless each of its
  objects still has the version the change was made on; a rights copy and its undo are publishes, so they cannot put back what
  another node took away. The template of a directory mapping (`TryReplaceAsync`) compares, in the transaction, the stored grants of
  the user and of the template with those it started from, and is calculated again when they differ.
  `PUT /users/{id}/grants` replaces only the grants the caller saw (`If-Match`, §12), compared in the same way in the transaction:
  otherwise `412 common.version.conflict`.
- A node on its own reads once, at the start.

## 12. API

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/permissions` | authenticated | Catalogue with labels (for editors) |
| `GET /api/v1/users/{id}/grants` | `config.rights.view` (or self) | Grants with their `version` (a hash of the set, 0 for none; also the `ETag`) |
| `PUT /api/v1/users/{id}/grants` | `config.rights.edit` (quick edit via CFG) | Full replacement; versioned: needs `If-Match` (T9.02m) |
| `GET /api/v1/users/{id}/effective?permission=&device=` | `config.rights.view` (or self) | Decision + explanation (matching grants, constraints) |
| `GET /api/v1/me/permissions` | authenticated | Permission codes held (with "anywhere" semantics) for UI gating; also in `/auth/me` |
| `GET/POST/PATCH/DELETE /api/v1/user-groups…`, `POST …/bulk` | `config.users.view/edit` or group manager | |
| `POST /api/v1/rights-copy/preview` | `config.rights.edit` | `CopyRequest` → preview |
| `POST /api/v1/rights-copy/apply` | `config.rights.edit` | `{ previewId, reason }` → operation (200), or 202 with `awaitingDraft` when approval is required |
| `GET /api/v1/rights-copy/operations` | `config.rights.view` | History |
| `POST /api/v1/rights-copy/operations/{id}/undo` / `reapply-preview` | `config.rights.edit` | |
| `GET /api/v1/rights-copy/compare?a=&b=` | `config.rights.view` | |
| `GET /api/v1/users/drift?ids=` | `config.rights.view` | Drift per user |
| `GET /api/v1/users/beyond-giver?kind=&user=` | `config.rights.view`, desktop | Grants beyond what their giver has now (§10.1): `{ items: [{ user, giver, reason, grant }], nextCursor, totals }` |

## 13. Errors

`rights.permission.unknown`, `rights.grant.invalid_scope`, `rights.grant.constraint_not_allowed`, `rights.grant.constraint_value` (args `min`, `max`),
`rights.grant.duplicate`, `rights.grant.calendar_unknown` (arg `calendar`), `rights.grant.invalid_document` (arg `reason`: `missing` or `unreadable`),
`rights.outside_schedule`, `rights.client_kind`, `rights.unconfirmed` (Unavailable, §11.1),
`rights.self_change_forbidden`, `rights.escalation.denied` (args `permission`, `reason`),
`rights.copy.too_many_targets` (args `count`, `max`), `rights.copy.stale_preview` (`users`),
`rights.copy.preview_expired`, `rights.copy.undo_conflict` (`users`), `rights.copy.not_found`,
`rights.copy.source_unknown`, `rights.copy.already_undone`, `rights.group.not_found`,
`rights.grant.group_target` (a grants PUT targeted a group id, not a user id),
`rights.group.bulk_not_supported` (arg `action`: that bulk action is not supported on user
groups). Skip reasons and warnings: §8.

## 14. Observability

| EventId | Level | Message |
|---|---|---|
| 2801 | Information | Rights changed for {Count} users (version {Version}) |
| 2802 | Warning | Could not publish rights.changed |
| 2803 | Warning | Could not apply the grant schedules; tried again |
| 2804 | Warning | {Count} users who are not administrators can publish configuration (config.publish) |
| 2805 | Warning | Could not read the rights that other nodes changed; tried again |
| 2806 | Error | Rights not read for {Seconds} s: only the operation side stays open |
| 2807 | Information | Rights read again: everything is open again |
| 2810 | Information | Rights copy {OperationId} by {Actor}: {Targets} targets, +{Added} −{Removed} ~{Changed} |
| 2811 | Information | Rights copy {OperationId} undone by {Actor} |
| 2812 | Warning | Rights copy {OperationId}: fields of {Target} not written ({Code}) |
| 2820 | Warning | Escalation denied for {Actor}: {Permission} ({Reason}) |
| 2821 | Warning | The audit did not take a record about rights or a group; it is tried again |
| 2822 | Error | The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start |

Metrics: `watchpoint.rights.authorize.duration` (histogram µs), `watchpoint.rights.cache.hits`
(counter), `watchpoint.rights.scope.recompute` (counter).

## 15. Tests

| Id | Test |
|---|---|
| RGT-U-001 | Catalogue registration; command permissions generated from MOD and regenerated on package types |
| RGT-U-002 | Pattern matching: `commands.openable.*`, `*`, exact |
| RGT-U-003 | Grant validation: unknown permission, constraint not allowed, scope kind mismatch, duplicate identity |
| RGT-U-004 | Scope: Everything |
| RGT-U-005 | Scope: location subtree incl. devices moved in later |
| RGT-U-006 | Scope: servers, categories, types (IsA), tags any/exclude combination |
| RGT-U-007 | Scope: explicit devices OR'ed with the rest |
| RGT-U-008 | Schedule active/inactive (calendar) → outside_schedule code |
| RGT-U-009 | Administrators allowed everything |
| RGT-U-010 | Template/disabled/expired users denied |
| RGT-U-011 | Least restrictive constraints across matching grants |
| RGT-U-012 | Client kind constraint |
| RGT-U-013 | PriorityRange hull for alarms.view |
| RGT-U-014 | System target only for Everything/System grants |
| RGT-U-015 | HasPermission "anywhere" semantics |
| RGT-U-016 | Visible scope bitsets for devices and locations |
| RGT-U-017 | Visible location includes locations containing visible devices |
| RGT-U-018 | ValidUntil = next schedule transition |
| RGT-U-019 | Cache invalidation on grants change |
| RGT-U-020 | Cache invalidation on registry change (location move, tag change) |
| RGT-U-021 | Cache invalidation on calendar change and schedule edge |
| RGT-U-022 | `rights.changed` published only when effective rights changed |
| RGT-U-023 | Explain returns matching grants and why others did not match |
| RGT-U-024 | Authorize performance warm p99 < 5 µs (benchmark) |
| RGT-U-025 | Bitset memory for 50,000 devices × 200 users within budget |
| RGT-U-026 | ICurrentUser adapter: permission filter and visible scope |
| RGT-U-027 | Command authorizer constraints mapping (reason, four-eyes, step-up, client kinds) |
| RGT-U-028 | Script identity evaluated like users |
| RGT-U-029 | ALM visibility with priority range |
| RGT-U-030 | User group CRUD, managers can edit membership only |
| RGT-U-031 | Group bulk actions call IDN (disable, extend validity, sign out, force password change, MFA reset) |
| RGT-U-032 | Groups hold no rights (grants API rejects group targets) |
| RGT-U-033 | `rights.grants` CFG object type validate/prepare/complete |
| RGT-U-034 | Me permissions endpoint content |
| RGT-U-035…050 | Scope containment checks (each scope component, unions of actor grants, Everything) used by escalation guard and copy |
| RGT-U-051 | Copy: target resolution from users and groups, deduplicated, exclusions applied |
| RGT-U-052 | Copy: actor and source excluded with skip reasons |
| RGT-U-053 | Copy: scope translation of locations/servers/devices/tags |
| RGT-U-054 | Copy: untranslatable references kept with warning |
| RGT-U-055 | Copy Replace mode |
| RGT-U-056 | Copy Replace keeps manual grants matching KeepManualGrantsFor |
| RGT-U-057 | Copy Merge mode deduplicates by identity |
| RGT-U-058 | Copy Remove mode removes identical grants only |
| RGT-U-059 | Copy other fields per What flags and mode |
| RGT-U-060 | Copy source tagging CopiedFrom with template flag |
| RGT-U-061 | Copy escalation: grants actor cannot give are skipped with reasons |
| RGT-U-062 | Copy warnings: sensitive permissions gained, configuration rights gained, constraints relaxed |
| RGT-U-063 | Preview counts and per-target diffs |
| RGT-U-064 | Preview expiry 15 min |
| RGT-U-065 | Stale preview detection |
| RGT-U-066 | Apply creates one CFG version with all entries |
| RGT-U-067 | Apply with approval-required types returns awaiting approval |
| RGT-U-068 | Copy operation stored with applied diff |
| RGT-U-069 | Undo restricted to operation entries |
| RGT-U-070 | Undo conflict when targets changed meanwhile |
| RGT-U-071 | Re-apply preview uses current source rights |
| RGT-U-072 | 2,000 target limit |
| RGT-U-073 | Compare two users grouped by family |
| RGT-U-074 | Drift InSync |
| RGT-U-075 | Drift TemplateChanged |
| RGT-U-076 | Drift ModifiedManually (removed, changed, manual additions) |
| RGT-U-077 | Drift both |
| RGT-U-078 | Drift NotFromTemplate |
| RGT-U-079 | Drift recomputed on template change |
| RGT-U-080 | Escalation: administrators unrestricted |
| RGT-U-081 | Escalation: permission not held → denied |
| RGT-U-082 | Escalation: wider scope → denied |
| RGT-U-083 | Escalation: weaker constraints → denied |
| RGT-U-084 | Escalation: schedule must be same or always |
| RGT-U-085 | Self change forbidden |
| RGT-U-086 | Removing others' grants allowed |
| RGT-U-087 | Directory mapping uses copy engine in Merge mode with DirectoryMapping source (IDN integration) |
| RGT-U-088 | Copy audit records (AUD sink) |
| RGT-U-089 | Copy preview performance: 500 targets × 50 grants < 2 s |
| RGT-U-090 | Translations for all permission labels in en/fr/ar |
| RGT-U-091 | `PUT /users/{id}/grants` by a non-administrator: a permission the actor does not hold → `403 rights.escalation.denied`, nothing stored; one the actor holds is given |
| RGT-U-092 | A CFG publish of `rights.grants` (`RightsConfigApplier`) by a non-administrator: a permission the actor does not hold → `rights.escalation.denied` (`permission_not_held`), nothing applied; one the actor holds is applied |
| RGT-U-093 | Rights copy by a non-administrator skips administrators (`rights.copy.target_administrator`) even with `skipAdministrators: false`; an administrator's copy includes them |
| RGT-U-094 | `PUT /users/{id}/grants` with a calendar that does not exist → `400 rights.grant.calendar_unknown`, nothing stored (T3.02f) |
| RGT-U-095 | Grants report their calendars by user, without those of deleted accounts, and hold them while they are published; refused when one went meanwhile (T3.02f) |
| RGT-U-120 | The end and the beginning of a grant schedule publish `rights.changed` at that moment, not before |
| RGT-U-121 | A calendar edited meanwhile, or a grant given afterwards, moves the moment |
| RGT-U-122 | Nothing is published when the grants in force stay the same (overlapping grant, administrator) |
| RGT-U-123 | The validity of a user begins and ends their rights the same way |
| RGT-U-124 | Many users of the same moment are published in batches |
| RGT-U-125 | The moment follows the calendar's time zone across the change to summer time (integration project) |
| RGT-I-001 | Operator with Building A grants: device lists, states, alarms, events filtered end-to-end |
| RGT-I-002 | Rights reduced while connected → live resync and 403 on next REST call |
| RGT-I-003 | Command denied outside schedule end-to-end |
| RGT-I-004 | Four-eyes command via grant constraint end-to-end |
| RGT-I-005 | Copy template → group of 50 users, apply, verify grants, undo |
| RGT-I-006 | Copy with scope translation Building A → Building B |
| RGT-I-007 | Drift statuses after template change end-to-end |
| RGT-I-008 | Persistence of grants, groups, operations |
| RGT-I-009 | A copy publishes user fields and groups in its version and undoes them; a changed field is a conflict |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T3.04 | §4–§7, §11–§14 | RGT-U-001…RGT-U-050, RGT-I-001…RGT-I-004, RGT-I-008 |
| T3.05 | §8–§10 | RGT-U-051…RGT-U-090, RGT-I-005…RGT-I-007 |
| T3.02e | §8.1 (steps 7, 8) | RGT-I-009 |
| T3.14 | §8 copy targets of a non-administrator, §10 call sites (review of the configuration UI) | RGT-U-091…RGT-U-093 |
| T3.02f | §5 (calendars of grants) | RGT-U-094, RGT-U-095 |
