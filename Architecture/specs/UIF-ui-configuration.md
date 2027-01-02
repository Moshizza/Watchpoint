# UIF — UI Configuration Side

| | |
|---|---|
| Spec id | UIF |
| Package | `src/ui/packages/configuration` (`@watchpoint/configuration`) |
| Milestone | M3 |
| Tasks | T3.10 (§4–§6), T3.11 (§7), T3.12 (§8), T3.13 (§9), T3.14 (§10–§11) |
| Design docs | [Desktop client §4](../../docs/clients/desktop-client.md), [Configuration management](../../docs/modules/configuration-management.md), [Users and rights](../../docs/modules/users-and-rights.md) |

## 1. Purpose and scope

The configuration side of the desktop client: shell and side switch, drafts (draft bar, diff,
publish, approval), schema-generated forms, validation panel, and the M3 editors —
integrations and connections, devices/locations/tags/links with bulk edit, alarm rules and
procedures, users, groups, rights editor, rights-copy wizard, sessions, maintenance mode and the
audit viewer.

Later editors plug in with the same framework: synoptics (SYN, M6), automations (AUT, M8),
scripts (SCR, M8), notifications (NOT, M5), licence (LPT, M7), cluster and federation (M9).

The package is loaded **only by the desktop app** (DSK). The web app never bundles it (build
check UIF-U-004). All calls use `ConfigurationEndpoint()` APIs, which refuse non-desktop
client kinds (API §5).

## 2. Dependencies

`@watchpoint/api-client`, `live`, `model`, `i18n`, `ui`, `operation` (shared shell parts,
`EntityPicker`), React Router 7, TanStack Query 5, TanStack Table/Virtual, react-hook-form 7,
Monaco editor (`monaco-editor`, MIT, lazy-loaded editor core
only; CEL editor via `@watchpoint/expressions`, the TS implementation of EXP for syntax/type
checking, completion and hover), `jsondiffpatch` (MIT) for diff display,
SheetJS CE (`xlsx`, Apache-2.0) for import preview, `react-markdown` + `rehype-sanitize` (MIT, lazy-loaded)
for package documentation (§7.1).

## 3. Package layout

```
packages/configuration/src/
├── app/ConfigurationApp.tsx          route tree under /config, permission gating; createConfigurationExtension({ objectTypes, routes })
├── shell/                            ConfigNavigator (sections by permission), SideSwitch, ConfigBanner (maintenance, licence)
├── drafts/                           DraftProvider, DraftBar (+ ConfigFooter, ConfigNotices), DraftPicker, DraftMark, DiffView, PublishDialog, ApprovalPanel, ConflictResolver, pages (drafts, versions)
├── forms/                            ObjectEditor (+ FieldProblems), useDraftObject + useObjectSave (draft entry or quick edit), useSoftLock (+ lockOrder, LockBanner), useLeaveGuard, validation (JSON Schema)
├── validation/                       ValidationPanel, ProblemItem, FixButton
├── integrations/  (T3.11)            ConnectionsList, PackagesCatalogue, PackageDetails, InstallPackageDialog, ConnectionWizard, ConnectionTest, DiscoveryReview, ConnectionDetails, ConnectionEditor, Diagnostics, StateTimeline, SettingsForm (+ settings.ts: parameter schema → form), live.ts (`connections` and `jobs` topics)
├── registry/      (T3.12)            DevicesGrid, DeviceEditor, LocationsEditor, TagsEditor, LinksEditor, BulkEditDialog, ImportExportDialog
├── alarms/        (T3.13)            AlarmRulesList, AlarmRuleEditor, ScopeBuilder, TriggerEditor, CelEditor, OverridesEditor, ProceduresList, ProcedureEditor
├── notifications/ (T5.05b)           NotificationsPage, ChannelEditor, ChannelForms (one form per kind), channelFields, channels.ts (API, usual limits), MobilePush (T10.02)
├── users/         (T3.14)            UsersGrid, UserEditor, GroupsEditor, RightsEditor, GrantDialog, EffectiveRightsInspector, RightsCopyWizard, CompareUsers, DriftBadge, BeyondGiver
├── system/        (T3.14)            SessionsGrid, MaintenanceDialog, MaintenanceBanner, AuditViewer, WorkstationsPage
├── synoptics/     (T6.03)            the editor of plans (SYN §9)
└── shared/                           ConfigPage, Dialog, usePermission, routes.ts, configApi.ts (REST calls, DTOs), objectTypes.ts (ConfigObjectType), problems.ts (pointers, JSON Patch)
```

## 4. Shell, side switch and gating (T3.10)

- Route root `/config/*`. The **side switch** in the top bar (Operation ⇄ Configuration) is
  visible only if the user holds any `config.*` permission (`/me/permissions`). Shortcut
  `Ctrl+Shift+C`. Switching keeps both sides' state (separate tab sets).
- `ConfigNavigator` sections (each shown only when its view permission is held):

| Section | Route | Permission |
|---|---|---|
| Integrations | `/config/integrations` | `config.integrations.view` |
| Devices | `/config/devices` | `config.registry.view` |
| Custom fields (T3.12d) | `/config/custom-fields` | `config.registry.view` |
| Locations and tags | `/config/locations`, `/config/tags` | `config.registry.view` |
| Alarms | `/config/alarm-rules`, `/config/procedures` | `config.alarms.view` |
| Automations (T8.02) | `/config/automations` (AUT §9) | `config.automations.view` |
| Notifications (T5.05b) | `/config/notifications` | `config.notifications.view` |
| Plans (T6.03) | `/config/synoptics` | `config.synoptics.view` |
| Calendars | `/config/calendars` | `config.calendars.edit` |
| Users and rights | `/config/users`, `/config/groups`, `/config/directories`, `/config/rights-copy` | `config.users.view` / `config.rights.view` |
| Sessions | `/config/sessions` | `admin.sessions.view` |
| Workstations | `/config/workstations` | `admin.workstations.view` |
| Appearance (#937) | `/config/appearance` | `config.registry.view` |
| Maintenance | dialog from top bar | `config.maintenance` |
| Audit | `/config/audit` | `admin.audit.view` |
| Access for BI tools (#943) | `/config/bi-access` | `admin.bi.manage` |
| Drafts and history | `/config/drafts`, `/config/versions` | any `config.*.edit`; Drafts also `config.approve` |

- `usePermission(code, target?)` hook: uses `/me/permissions` for "anywhere" checks; editors
  that depend on scope ask the API (`/users/{myId}/effective`, RGT §12) lazily, and server errors remain the
  authority (403 shows a translated message, never a crash).
- Licence page, part *Warnings* (#963, LIC §11): `RecipientsField` of the alarm actions, and a table of who is reached how.
- `ConfigBanner`: maintenance active (MNT §5.5), approval waiting for me, licence banners (M7; codes, dates and who sees them: LIC §11).

## 5. Drafts and editing (T3.10)

### 5.1 Draft context

- `DraftProvider` holds the **active draft** (or none = quick-edit mode). The user picks/creates
  a draft in `DraftPicker` (above the navigator, for callers holding a `config.*.edit`); the choice persists per user
  (platform storage key `config.activeDraft.<userId>`).
- Editors reach their objects through a `ConfigObjectType` (type, label key, editor route, module `read` and
  `quickEdit` calls, schema, lockable) passed to `createConfigurationExtension({ objectTypes })`; T3.11–T3.14 add theirs.
- Editors read objects through `useDraftObject(type, id)`: with an active draft →
  `GET /drafts/{id}/objects/{type}/{objectId}`; without → module read endpoint.
- Saving in an editor: with a draft → `PUT /drafts/{id}/entries` (returns problems shown inline);
  without a draft → quick edit through the module endpoint (`If-Match` with the row version),
  `202` (approval required) shows "awaiting approval" notice with link. A stale version (`409` per CFG §6.4, or `412`)
  shows a prompt: **reload**, or **reload and keep my changes** (the fields the user changed go back on top of live).
  A quick edit cannot carry a proof (CFG §7.1): refused with `identity.stepup.required`, the editor keeps the change and offers **Save in a new
  draft**, named after the editor's title and made active; its publish asks for the proof (§5.4).
- When the active draft is published or discarded, by whomever, `GET /system/info` is read again: the name and the look of the site (#937) are in it.
- Objects changed in the active draft show a **draft dot** in grids and trees; deleted ones are
  struck through.

### 5.2 Draft bar

Bottom bar while a draft is active: name, entry count, problem counts (errors/warnings), buttons
**Diff**, **Validate**, **Publish…**, **Discard**. Live updates through topic `drafts` (CFG §6.1)
(changes by collaborators, validation finished, publish result); a draft published or discarded elsewhere leaves
quick-edit mode. An editor that saves by itself (SYN §9.1) registers how (`savesBy`): Publish, Validate, Discard and another draft wait for
it (`settle`); all but Discard do not begin when it fails. The bar stays in sight, however long the page is, and is the configuration side's `footer` (a slot of `ShellSideExtension`), under the tab content,
with the notices and the Problems panel above it.

### 5.3 Diff view

`DiffView` lists entries grouped by object type: operation icon, object label, base version vs
live version (if live changed since base → "changed meanwhile" marker linking to
`ConflictResolver`). Per entry: side-by-side field diff (live vs draft value per JSON pointer, from the server's
`GET /drafts/{id}/diff` changes — no client diff library; design tokens, logical properties, values kept LTR), revert
button.

### 5.4 Publish dialog

Comment (required if site setting says so: `GET /api/v1/config/settings` → `publishCommentRequired`, CFG §6.1),
"publish now" / "schedule at" (date-time input in the user's time zone, sent as UTC `publishAt`),
shows approval requirement (types needing approval: `approvalRequiredFor` of the same endpoint), blocking errors list (publish disabled
while errors exist), warnings (acknowledge checkbox). Result: version number with link to
version page, or "awaiting approval", or failure with problems. When somebody else published the same objects first
(`config.publish.conflict`), "Take over the other changes" merges them into the draft, object by object (§5.6); then the form is back,
with what was typed.

**Confirming the identity** (T8.02a). A publish answered `403 identity.stepup.required` (CFG §7.1), now or for later, opens the step-up dialog of
the commands (UIO §10.1) in place of the form, then publishes again with the `stepUpToken`. A wrong password or code keeps asking; cancelled, or
when the proof is refused, the form is back with everything that was typed and the draft is unchanged. Approving asks for nothing: the proof is
given by who asks for the publish.

### 5.5 Approval panel

For `config.approve` holders: drafts awaiting approval, diff (with the number of changes left out because the approver may not
see the object, CFG §8), approve / reject with reason. A
user cannot approve their own draft (button hidden; server enforces).

### 5.6 Conflicts

`ConflictResolver` shows three columns (base, live, mine) per conflicting field from CFG's merge
result (`POST …/rebase` answers `base`, `live` and `mine` with `merged` and `conflicts`); per field choose live/mine
or edit; resolution (`POST …/rebase {resolved}`) updates the entry with the new base version. Without a conflicting field it closes by itself.

### 5.7 Versions page

`/config/versions`: list of published versions (who, when, comment, entries count), version
detail (diff), **Roll back** (creates a draft with inverse entries, CFG §7.3) — opens the draft.

### 5.8 Soft locks

On opening an editor for a lockable type, the UI acquires a soft lock (CFG §9) and renews it
every 60 s; if another user holds it, the editor opens read-only with "being edited by X since
…" (the name, `userName` of the answer), and holders of `config.locks.break` see "take over". A read-only
editor asks every 5 s whether the lock is free; then it takes it, reads the object again and becomes editable. An
editor whose lock is gone at a renewal (expired, taken over) asks for a new one and is read-only until it has it.

- **Only with a confirmed lock** can the object be changed. When the lock cannot be taken for another reason, the editor is read-only, says
  why and asks again after 5 s (60 s without the right). A renewal without an answer is made again after 5 s.
- **Released on close.** A release that fails is tried again for about two minutes, and once more when the window is closed. Closing the
  window releases with a request that outlives the page (`keepalive`), as far as the system lets it out; else the lock expires (CFG §9).
- **One order.** Taking, renewing and releasing the lock of an object go one after the other in a window.
- **Two windows of one person** (CFG §9). The window that took the lock last has it. The other one finds out at its next renewal: it is
  read-only with "open in another window of yours" and *Go on here*, which takes the lock and reads the object again. It never takes it
  back by itself.
Unsaved text stays in the form. When the object read again is another than the one the form started from, the editor says what
changed and asks (*Reload and keep my changes*, *Reload*); until then nothing can be saved, because it would undo the other change.

## 6. Forms and validation (T3.10)

- `ObjectEditor<T>`: page layout (title, toolbar: save, revert, delete, history), sections from
  schema `x-wp-ui.groups`, `SchemaForm` (UIC) for schema-driven parts, custom components for
  typed parts (pickers, CEL editor). Read-only until the document is loaded: what is typed before would be saved as the whole
  object. Unsaved changes guard on navigation: the shell's `TabsApi.setLeaveGuard` holds
  navigate, back/forward, another tab or side and closing the active tab until the user confirms leaving. While a save is under way,
  leaving waits for it and asks only when something is unsaved after it.
  An object deleted in the active draft shows no form: that it goes when the draft is published, what stands in the way, and *Keep it* (the entry leaves the draft).
- Client-side validation against the same JSON Schemas, interpreted by the editor's own validator (the page's
  Content-Security-Policy, DSK §8, allows no generated code, which rules out compiling validators such as Ajv) (from SCM `schemas/` build
  output or package settings schema endpoints) — immediate feedback; server problems are the
  authority and merged by JSON pointer path.
- `FieldProblems` shows problems for a field (translated with `translateError`, args formatted).
- `ValidationPanel` ("Problems", opened from the draft bar's counts, above the bar): all problems of the active draft grouped by
  object, filter errors/warnings, click → navigates to the object editor and focuses the field
  (by JSON pointer → field id mapping in `SchemaForm`), **Fix** buttons apply `FixSuggestion`
  JSON patches to the entry. A problem about an object others use (CFG §5) lists them, kind and name with a link to the
  editor, and says how many more there are; the refused publish (`409`) and approval show the same list (`ObjectUsers`, T3.02f).
- Secret fields: write-only; sending `{ "$secret": value }`; displays "•••• (set)" for
  `$secretRef` / set markers.

## 7. Integrations (T3.11)

`/config/integrations` lists the connections (name with its draft mark, system, live state and reason,
location, package) with **New connection** (`config.integrations.edit`) and leads to the packages.

Texts of packages come with the server's `types` bundle: `packages.<id>.name`, `.description`,
settings (SCM §3.2 `packages.<id>.connectors.<serverType>.settings.<path>.name` / `.help`, else the
form the shipped packages use, `packages.<id>.settings.<field>.label` / `.description`), diagnostic
actions, connector messages (keys relative to `packages.<id>.`) and validation codes
(`packages.<id>.errors.<code>`). An identifier without a text is shown as readable words.

### 7.1 Packages catalogue (`/config/integrations/packages`)

Grid (sorted by its headers in the browser, T3.11c; so is the connections grid) with one row per version of a package: name, version, publisher, state (Active, Disabled, Invalid,
Superseded…), signature status, systems (connector types), connections using it. **Superseded** is worked
out by the UI: an active version while a newer version of the same package is active too (the server
keeps both active, IRT §4.5). Signature status: signed, delivered with Watchpoint, development key
(warning), not signed, not valid, untrusted key; a package refused before its signature was checked shows
"not checked".

Details page (`…/packages/:id/:version`): manifest info, documentation (Markdown rendered with
`react-markdown` + `rehype-sanitize`; no HTML, no images, links only to http(s); `README.<culture>.md`
when the package has one, else `README.md`), versions with enable/disable (disabling a version in use asks
first), connections using it, problems.

**Install** dialog (`config.integrations.install`): drop or choose a `.wpkg`, upload with progress, then the
verification result: publisher, signature, state, problems (also those of the `422` of a refused package). A
valid package is **active as soon as it is uploaded** (IRT §4.5), so the last step asks to **disable** it or
to **keep it enabled**, side by side and alike.

### 7.2 Connection wizard (`/config/integrations/new`)

Steps:

1. **Type**: pick connector type from active packages (search, category filter); the newest active version
   of each package.
2. **Settings**: form from `…/settings-schema` (groups, advanced toggle, conditional fields, nested objects,
   durations with fractions of a second, lists of objects as a table with CSV import, other values as JSON),
   and the secrets, including families (`<field>:<name>`). A default nobody changed is not sent. Required and
   out-of-range values keep the user in the step.
3. **Test**: `POST /connections/test` with unsaved settings; shows result steps (reachability,
   authentication, version) with messages and duration (measured by the UI). The server answers one
   `success` or `failure` category; a step is shown as passed only when that answer implies it, and as
   **not checked** otherwise (version: only when `identity.version` is given; authentication: only when the
   connector has secrets). Success with a message is a warning and does not block. A failed or missing test
   needs "continue anyway" (confirm); changing the settings discards the result.
4. **Placement**: name (LocalizedNameInput), default location (picker), auto-import toggle, host mode:
   automatic (the server chooses, IHO §4), in the service (only if the manifest's isolation allows it), in
   its own process, on a remote host (only when an enabled one is paired).
5. **Discovery**: the connection is created **at once** and started (`POST /connections`, `startNow`), not
   as a draft entry: the following steps need it running. Field errors of the server lead back to the field.
   Once it is connected, `POST …/discover` (job with progress via the `jobs` topic, `GET /jobs/{id}` for the
   result), then `POST …/rediscover`, which fills the registry's list of discovered devices. A connector
   without discovery goes straight to `rediscover`.
6. **Review and import** (`DiscoveryReview`): tree of discovered servers/devices with type, native id,
   proposed location (own choice, else with its parent, else the default location, REG §9); select all/none,
   per subtree; set location/tags for selection; devices of unknown types (`irt.inventory.type_unknown`)
   flagged and devices already imported shown, neither selectable. **Import** creates exactly the selected
   devices **at once** (`POST …/discovered/import`, needs `config.registry.edit` and `config.publish`). The summary is read back
   from the server and names what was not imported. Refused, the page says why and keeps the selection. While it runs, a bar says how many
   of them are in (`GET …/discovered/counts`, every second); then the page says what the registry refused, as in §7.3. When it ends early, it says how many are in and
   that the same button goes on with the others (#885).
   **Add to the draft** (`POST /drafts/{id}/discovered`, at most 500 at once) puts the selection into the active draft, or a new one: next to the
   import when a draft is active, instead of it where devices need approval. The page says how many went in and names the others with the reason.

### 7.3 Connection details (`/config/integrations/connections/:id`)

Status (live `connections` topic; counters and reason arguments from REST): state, reason, since, health,
counters; actions start/stop/restart (`config.integrations.operate`), rediscover
(`config.integrations.edit`) with the review of §7.2; servers of this connection, each linking to the devices
grid filtered by it (`/config/devices?server=`); state timeline (one bar per period of 1 hour, 24 hours or
7 days, with its legend and the changes as a table; the time before the first known change is "not known").

The inventory (IRT §7.4, #872; from REST, every 2 s while one runs and else with the counters): "reading" with a bar without a value,
then how many of the devices are taken over, then of the links; why the last one was not taken over completely, until one is;
what the registry refused (how many, the first 10 with their reasons, how many more are in the log, how many hang on them;
for wrong values, that the log names them). When
one ends, the servers and the discovered devices of the page are read again.

**Delete** (`config.integrations.edit`, not shown without it; IRT §7.1, #894). The confirmation says how many devices go, what in the configuration names
them (as for a single object that is in use, with "and N more that you are not shown") and what stays: history, events, alarms and reports. When devices go,
a box "I understand that N devices are deleted" is ticked before the button works, as in the maintenance dialog (§11). While it runs the page
shows only that, also when it is opened again (from `deleting`, read every 2 s; the list marks the connection), then it leads back to the list. In a panel
beside the one in use it says that the connection is deleted, and leads back when that panel is used. A failure is shown on the page that asked;
a page opened later shows the connection as it was.

Diagnostics (`config.integrations.operate`): items of the connector and the actions its package declares
(IRT §10; parameters as a form; listed but not runnable while the connection is stopped; none → "no actions"),
with the message each answers. An action with `writesToDevice` asks for a confirmation that names the action and
the connection, and is sent with `confirm: true`; the server refuses it otherwise. Protocol trace: duration, then
the download of the recording (IRT §8.1).

Name, location, auto-import, interval, host mode and settings are edited like any object (draft or quick edit,
type `integrations.connection`), with the same settings form and test. A connection on a remote host stays
there: the document does not name the host. **Secrets** are never part of a draft: they are replaced one by one
and saved on their own (`PATCH /connections/{id}`), at once; the form says so before they are saved.

### 7.4 Package upgrades (T4.09, IRT §11)

- The connections list marks `update x.y.z` and `upgrading`; with `config.integrations.edit` and `config.publish`,
  connections of one package are chosen with check boxes (Space) and upgraded together.
- The dialog shows what the server's check answers for each connection (settings before and after for one, refusals for
  each), asks the secrets a single one needs, lets the first of several be chosen among the connected ones, says when a
  second person must approve, and warns, with a box to tick, before a single upgrade while a batch of the same package
  runs or waits.
- Every configuration dialog keeps Tab and Shift+Tab inside it; on closing, focus returns to what opened it, or to the
  page title when that is gone or disabled.
- The connection page shows the upgrade under way or the last one and gives it up.
- `/config/integrations/upgrades` lists bulk and requested upgrades; `…/{id}` shows one. A waiting request is also listed
  on the drafts page for holders of `config.approve`; its page shows who asked, until when, and per connection what would
  change as the server checks it now (saying when that differs from the request); the requester sees no approve button.

## 8. Registry editors (T3.12)

- **DevicesGrid** (`DataGrid` server-side): columns name, type, location, server, tags,
  enabled, maintenance, orphaned, draft marker; filters as REG query parameters (`text`, `location` subtree,
  `server`, `type`, `tag`, `enabled`, `maintenance`, `orphaned`; sort on name/type/location); cursor paging (200 per
  page); selection (checkboxes) for bulk actions and bundle export. Editors are read-only outside the caller's
  `config.registry.edit` scope (`GET /users/{me}/effective?permission=&device=`, UIF §4).
- **DeviceEditor**: name (localized), location, tags, enabled, maintenance, attributes form
  (from the type's attribute schema, `GET /types/{id}/versions/{version}`; one typed input per simple property,
  written as full-form `WpValue`s to the document's `attributes`, CFG §4; when the type cannot be read the form follows
  the existing values' kinds; a value that does not parse keeps save disabled), custom fields (one input per field the site
  defines, by name; yes/no is a choice because "no value" is a third answer; a value no longer offered is still shown; a required
  field without a value says so, the server asks for it when the custom fields change, CFG §4) and geometry (latitude and
  longitude both or neither, azimuth, field of view, range, each in the bounds of REG §4; map picker in M6), links tab (`LinksEditor`), read-only
  native info (server, native id, vendor name, type). Orphaned devices show "removed from source" with delete/keep
  actions.
- **LocationsEditor**: tree with drag-and-drop move (never under itself; confirm when moving subtrees containing
  devices: sub-location and device counts shown), create/rename/delete (delete blocked if not empty → problem with fix
  "move contents to parent": children and the location's own devices move to its parent, then the delete entry), kind,
  time zone (IANA list), address, coordinates (both or empty; a line says which point counts: its own, that of the nearest location around it by name, the
  site's, or none; T1.26), custom fields (as the device's, T3.12e). Moves and deletes are entries of the active draft (locations have no quick edit).
- **SiteEditor** (`/config/locations/site`, T1.26), linked from the top of the locations: name, time zone (never empty), address and coordinates of the site, in the
  active draft; it cannot be deleted. What another time zone moves is the draft's warning at the field and in the publish dialog (CFG §4).
- **Appearance** (`/config/appearance`, #937), linked from SiteEditor too: the skin of the site (UIC §9.1), a member of `registry.site` in the active draft. The
  page says that the look changes for everybody when the draft is published. Each skin is shown before it is chosen: a list with its name and colours, and one
  large example (frame, table, states, buttons, an alarm) in the theme asked for, which changes nothing on the page around it. Without the permission to edit it shows the same, read-only.
  Under the example stand the **colours of the site** for the theme it is shown in (UIC §9.1): areas, states and priorities, each with its sign, its name and a field; one goes back
  to the skin's with its button, all of the theme with another. The example takes every change at once. What could not be read is named with its contrast and the nearest
  colour that can be used, in either theme, and the page cannot be saved; what is published already and cannot be used is a warning, as are states or priorities that come so near to
  each other that some people see them alike. High contrast has no fields, and says why.
- **TagsEditor**: list with colour, key, family, usage count; merge two tags (bulk entries: every device carrying
  the merged tag gets the other one, then the merged tag's deletion; with more devices than one bulk operation may change,
  5,000, nothing is changed and the dialog says so). Tag documents carry no description (CFG §5).
  Counts (tag usage here, devices of a subtree in LocationsEditor) page through `GET /devices?tag=|location=`
  (REG pages carry no total; 1,000 per page, "more than N" past 20 pages).
- **CustomFieldsEditor** (T3.12d): list of the custom fields of devices and locations (name, what it is for, key, kind, required); create, change and delete as
  entries of the active draft (no quick edit), choices one per line in the order they are offered. The page says that the fields are no
  place for personal data. How many devices or locations a change or deletion concerns is the server's problem in the draft (CFG §4).
- **LinksEditor**: links of a device: kind (the REG link kinds: cameraViews, memberOf, controls, powers, partOf),
  target picker (device search), bidirectional display (outgoing →, incoming ←) with the active draft's creations and
  deletions; `registry.link` entries, so editing needs an active draft.
- **BulkEditDialog**: for N selected devices (≤ 5,000 per operation): set location, add/remove
  tags, enable/disable, maintenance on/off, set attribute value (only attributes every selected device has, with the same kind; the
  value keeps that kind); preview count (devices whose document changes); creates N entries in the active draft one by one
  (each `PUT …/entries` carries the draft version the previous answer gave; there is no batch entry endpoint), or,
  without a draft, N quick edits (`PATCH /devices/{id}`, a hidden draft each when approval is required), with progress
  and cancel.
- **ImportExportDialog**: export devices/locations/tags as CSV/XLSX (CFG tabular,
  `GET /config/tables/{type}`) with column chooser (CSV: the chosen columns kept client-side, with the id column and
  the key row so the file re-imports; XLSX holds every column); import: file pick → server-side parse
  (`POST /config/tables/{type}?dryRun=true`) → preview table with per-row problems (an error blocks) → apply: the
  server writes a new draft, which becomes the active one. Bundle export/import of selected objects (CFG §10.1,
  `POST /config/export` / `POST /config/import`, dry run first): JSON, or a ZIP when they use files. A ZIP (known by its first
  bytes) is sent once, in pieces (`uploadFile`, FIL §6.1; its progress is shown), and checked and imported by its id; an upload that
  fails, or whose dialog is closed, is cancelled. The check says how many files are stored. Files come through `ApiClient.download`.

## 9. Alarm rules and procedures (T3.13)

Rules, overrides and procedures are the CFG object types `alarms.rule`, `alarms.override` (one
entry per override) and `alarms.procedure`; the editors save them to the active draft (with the
server's problems on the fields, even when there are errors) or as quick edits.

- **AlarmRulesList** (`/config/alarm-rules`): rules with name, trigger summary (translated
  sentence), scope summary, priority with its band, enabled, procedure, overrides count; filters
  (text, enabled, trigger kind); duplicate rule (a draft `create` entry with key `<key>.copy[N]`,
  name "… (copy)", no template key).
- **AlarmRuleEditor** (`/config/alarm-rules/:id`, `?new=1` creates):
  - General: key, name, description, priority (slider and number with the named bands of
    `GET /alarm-settings`), enabled, active calendar (its key, typed: there is no calendars
    endpoint yet) and inversion, evaluate in maintenance. ALM rules have no category.
  - **ScopeBuilder**: system events / types / categories / devices / locations (subtree) / tags
    any / all / exclude; live **"matches N devices"** counter (`POST /alarm-rules/scope-preview`,
    debounced 300 ms, ALM API), list of the first 50 by name.
  - **TriggerEditor**: the ALM kinds (§4.1) `state`, `event`, `health`, `count`, `sequence`;
    system events are a scope (`scope.system`). For `state` conditions and event payload
    conditions a form-based builder (property, operator, value rows joined by all/any) that
    generates CEL, with an "advanced" switch to raw CEL in `CelEditor`; back to the builder
    only when it can show the expression (comparisons of `device.<cap>.<prop>` with literals
    under one join). End mode (immediate, event, condition, manual) for event-based kinds.
  - **CelEditor**: Monaco with CEL language (tokens, brackets), completion and hover of
    variables from the scope's types (`device.*`, functions from EXP catalogue), live type-check
    with the TS implementation (markers and a translated list under the editor), "test against
    device" panel evaluating with current values (`POST /alarm-rules/test-condition`, ALM API)
    on a device of the scope sample. Code stays left-to-right in RTL locales. The core of Monaco shows no suggestions and
    no hovers: their parts are loaded with it. What is typed faster than the form is drawn stays; only a value from outside
    replaces the text. A quote that opens a string offers its values; the one that closes it opens no list, which would lie over the problems and take Enter.
  - Lifecycle: start/end delays (≤ 24 h), maximum shelve time (optional), auto-close,
    acknowledgement and report required, close while active, repeat policy (counter / new alarm).
  - Escalation steps (ordered list, delays must increase: out-of-order steps flagged with a
    "sort by delay" fix), actions (one form per ALM §14 kind; pop-up picks user groups and workstations, notification picks users, groups, contacts, on-call rosters or addresses by name),
    audience (everyone or user groups).
  - Procedure picker.
  - **OverridesEditor**: overrides per device/tag/location (enabled, priority, delays,
    procedure) — table with level and "most specific wins" explanation.
- **ProcedureEditor** (`/config/procedures/:id`): name and ordered steps of the ALM §12 kinds
  (instruction, checklist, question with choices, input text/number/choice/photo, call, action,
  wait), localized texts, mandatory flag; conditional visibility = **branches** on a question
  (answer → a later step, the steps in between are skipped), reorder by drag-and-drop and
  keyboard (Alt+↑/↓ on the step handle, move buttons; moves announced), preview pane rendering
  the `ProcedureRunner` from UIO in read-only test mode (answers stay local, action steps send
  nothing). **ProceduresList** (`/config/procedures`): name and step count.

### 9.1 Notifications (T5.05b)

One page, `/config/notifications` (`config.notifications.view`; changes need `.edit`).

**Channels** (NOT §7.1, §8, §9, §11): list with name, kind and provider, sending limits (its own, else the usual ones of the kind), on or off, preferred. The editor
`/config/notifications/channels/:id` (`new` for a new one):

- **Saved at once, never in a draft**: others can read a draft, and a draft never holds a password. `If-Match` guards the change of somebody else: it is said and shown, and
  what was typed, passwords too, is kept on top of it or dropped, as its author decides.
- It shows only the fields that count for the kind, the provider and the way to sign in; what is seldom needed is folded, and opens when something in it is wrong.
  Another provider or way to sign in takes the settings of the old one away, its password too.
- **A password is stored or not**: the page never shows more. Typing replaces it, a button takes it away. After a change of address the service asks for it again
  (NOT §7.1 `enter_again`), and the field says why.
- Problems of the service (`reason`) stand at their field in words, and the first wrong field gets the focus.
- Limits: an empty field has the usual limit of the kind, which it shows.
- **Test message** to an address, through the channel as it is saved; the answer of the provider when it fails.
- The form of a GSM modem says that sending through one was never tried with a real modem (NOT §9.2).

**Mobile push** (PSH §4.2, T10.02): how the site stands with the push relay, in words that say what helps, since when, and how many phones there are and wait.

- The code of the licensing portal registers the site. The form is open while the site is not registered; afterwards *Register again* opens it, for a licence that was
  taken back and issued anew. After a success the code is gone from the page, after a refusal it is still there.
- Without a relay in the settings, or without `.edit`, there is no form.
- The registration makes the channel, so the list of channels is read again. Its editor has *what a locked phone shows* (`push.detailed`), with what that means; its test has
  no address, it goes to one's own phones. A code of ours in the answer of a test (`notifications.…`) is shown in words, the answer of a provider as it is.
- `push` can be chosen in the notify action of an alarm rule and in the step of an automation, not for contacts: they have no app.

**On-call rosters** (NOT §10): list with who is on duty now, and the fallback when nobody of them can be reached.

- The editor `/config/notifications/rosters/:id` (`?new=1` in a draft) is an `ObjectEditor` (§6): draft or quick edit. Each entry has its people in the order of calling, hours by
  weekday, a calendar, a first and last day, and its order; what a date does (it replaces the entries of a higher order) is said there.
- **Plan** `/config/notifications/rosters/:id/plan`: a week or a month in the time zone of the roster, today marked, and the hours in which only the fallback is left in words and colour.
- **Swap** on a day of the plan opens the editor with an entry for that day before all others, with the hours that begin on that day; a night belongs to the day on which it begins.
- In a `Notify` action a roster is told all at once or one after the other, every 1 to 240 minutes (`step`).

**External contacts** (NOT §5): a list with name, e-mail and phone; the editor `/config/notifications/contacts/:id` (`?new=1` in a draft) is an `ObjectEditor` with these, language, time
zone, the channels to use and notes. A contact that a roster names is not deleted: the refusal names the rosters.

## 10. Users, groups and rights (T3.14)

- **UsersGrid**: columns name, login, kind (user/template), groups, enabled, validity, last
  sign-in, MFA, **drift badge** (RGT §9: `DriftBadge` with tooltip and "re-apply" action);
  filters by group, kind, drift status; bulk actions through groups API or per selection
  (disable, extend validity, force password change, sign out, MFA reset) with confirmation.
  Below the filters, with `config.rights.view` and closed until asked for: the **rights beyond what their giver has now**
  (RGT §10.1): user (link to their rights), right, giver, time and reason. "The giver no longer exists" and "given by the
  service" are lists of their own, each with its number. The texts never call such a right wrong, and
  `rights_edit_required` says "at this moment": a calendar can be the cause. It only reads.
- **New script user** (with `config.users.edit` and `config.rights.edit`): a name and a login, then the page of the new user with its rights. What automations act as
  (AUT §5): it has no password, no security tab and no sessions.
- **UserEditor** tabs: Identity (name, login, e-mail, language, validity, enabled, directory
  source read-only), Security (password reset, MFA status/reset, client access kinds,
  workstation restrictions, session policy), Groups, **Rights**, Sessions (that user's), Audit
  (entries for that user, link to viewer). Template users show a "template" chip and no security
  tab.
- **RightsEditor**: grants grouped by permission family (accordion), each grant row: permission
  label, scope summary, schedule, constraints chips, source (manual / copied from X / directory
  mapping) with link to the copy operation; add/edit through **GrantDialog**:
  permission tree picker (family → permission, with descriptions and "sensitive" warnings),
  where the permission of a command has the name its device type gives the command, or its code when no type names it,
  scope builder (same component as alarms, kinds allowed by the permission's scope kind),
  schedule calendar picker, constraints allowed by the definition. Escalation errors from the
  server are shown next to the grant (`rights.escalation.denied` with reason).
  Self-editing: the rights tab of the current user is read-only with explanation.
- **EffectiveRightsInspector**: pick permission + device/location → decision, effective
  constraints and explanation (matching grants and why others did not match) from
  `/users/{id}/effective`.
- **GroupsEditor**: name, description, members (picker + list), managers.
- **RightsCopyWizard** (`/config/rights-copy`):
  1. Source user (templates first).
  2. Targets: users and/or groups (members count shown), exclusions toggles.
  3. What to copy (checkbox list of `CopyWhat`) and mode (Replace / Merge / Remove) with plain
     explanations.
  4. Scope translation: table of locations/servers/devices/tags referenced by the source's
     grants; for each, "keep" or map to (picker); unmapped references listed.
  5. **Preview**: totals, warnings (sensitive gains, configuration rights gained, constraints
     relaxed), per-target expandable diff (added, removed, changed: each
     with its own sign and the word, no colour of a state), skipped grants with reasons, skipped targets; preview age
     countdown (15 min).
  6. Apply (reason) → result with copy operation link; **History** tab lists operations with
     undo and re-apply (re-apply opens step 5 with a new preview).
- **CompareUsers**: two user pickers, side-by-side grouped by family: only in A, only in B,
  different, identical (collapsed).

### 10.1 Directories (T3.07)

`/config/directories` (`config.users.view`): the directories (LDAP) and sign-on providers (OpenID Connect) of IDN §8 and §9, with kind, address
and whether they are in use. The editor changes them for administrators with `config.users.edit`; everybody else reads. It saves at once through
`/identity-providers`, like the groups, not through a draft.

- The fields follow the kind, the encryption and the way groups are found; "usual values" fill the filters for Active Directory or OpenLDAP.
  Attributes and claims are folded away with their defaults. What the server refuses is said at its field, and the first
  one gets the focus.
- The secret is only written: the form says that one is stored, sends none when nothing is typed, and an empty one when a client becomes public.
- When somebody else saved meanwhile, the form with unsaved text stays as it is, says so and asks: their version with the changes made here, or
  their version alone. Without unsaved text it shows the new version.
- Mappings: the group, a template from a list, user groups to tick.
- **Test the connection** sends the form as it is (IDN §8.1), saved or not, with a login to look for if one is typed. The answer lists each step on
  each server in plain words, and what a sign-in would read of the person; it goes away as soon as the form changes.

## 11. System pages (T3.14)

- **SessionsGrid** (`admin.sessions.view`): user, client kind, workstation (by name, "(not verified)" unless its certificate proved it), IP, started, last
  activity, side; live updates; **Sign out** (`admin.sessions.manage`) single/bulk with reason.
- **WorkstationsPage** (`admin.workstations.view`, T3.14 on the T3.16b API, DSK §11.1): enrolled desktop workstations — name, OS and
  version, shell version, enrolled (when, by), last seen, certificate expiry, state (active / revoked / certificate
  expired); **New enrolment code** (`admin.workstations.manage`): optional name and validity (default 60 min), then the
  code `XXXX-XXXX-XXXX` and its expiry shown once with a copy button; **Revoke** (`admin.workstations.manage`) with a
  confirmation saying that the workstation's sessions are signed out.
- **BiAccessPage** (`admin.bi.manage`, RPT §7.1): whether the access is on, how to connect (server, port, database, user name) and what whoever has the
  password sees; **Switch on** and **New password** show the password once with a copy button; a new password and **Switch off** ask first. Where the
  node may not make roles, the commands for an administrator of the database stand in the place of the buttons.
- **MaintenanceDialog** (`config.maintenance`): scope (whole site / locations picker), reason,
  expected end (with quick choices +1 h/+4 h/end of day), auto-end, notification mode,
  pause non-safety automations, notify group; **Impact** step calls `/maintenance/impact` and
  shows sessions to close, users locked out (list) vs keeping access, devices/alarms affected,
  what still runs; confirmation checkbox "I understand that N operators will be signed out";
  start. When active: banner with end/extend buttons (`MaintenanceBanner`).
- **AuditViewer** (`admin.audit.view`): the time header sorts on the server (`sort=asc|desc`, export too; no other
  column sorts, T3.11c); filters (time range, actor picker, action prefix tree
  from catalogue, object type + id, outcome, min severity, text, correlation id), virtualised
  grid, detail drawer (actor info, objects with links, reason, details rendered as JSON tree,
  diffs rendered with `DiffView` when details contain a diff), chain verification status chip
  with "verify now" (job), CSV export.

## 12. Tests

Component and hook tests with Vitest + Testing Library + MSW + `FakeLiveHub`
(`@watchpoint/testing`); end-to-end in [tests/e2e-scenarios.md](../tests/e2e-scenarios.md)
(E-020…E-028).

| Id | Test |
|---|---|
| UIF-U-001 | Side switch visible only with a `config.*` permission; shortcut works; both sides keep state |
| UIF-U-002 | Navigator sections gated per permission |
| UIF-U-003 | 403 from API shows translated message inside the page |
| UIF-U-004 | Web app bundle contains no `@watchpoint/configuration` module (build analysis test) |
| UIF-U-005 | DraftPicker create/select persists per user |
| UIF-U-006 | useDraftObject reads through draft endpoint when a draft is active, module endpoint otherwise |
| UIF-U-007 | Save with draft → entry PUT; problems shown inline |
| UIF-U-008 | Save without draft → quick edit with If-Match; 412 or 409 shows what the other person changed, and a reload/merge prompt |
| UIF-U-009 | Quick edit 202 → awaiting approval toast with link |
| UIF-U-010 | Draft dots and strike-through for deleted objects in grids/trees |
| UIF-U-011 | Draft bar counts update from `drafts` live topic |
| UIF-U-012 | Diff view grouping, field diff, revert entry |
| UIF-U-013 | Diff view "changed meanwhile" marker opens conflict resolver |
| UIF-U-014 | Publish dialog: blocked by errors, warnings acknowledgement, comment required setting |
| UIF-U-015 | Publish schedule at date-time (time zone aware) |
| UIF-U-016 | Publish result: version link / awaiting approval / failure problems |
| UIF-U-017 | Approval panel approve/reject; own draft cannot be approved |
| UIF-U-018 | Conflict resolver per field choice updates entry base version |
| UIF-U-019 | Versions list and rollback opens new draft |
| UIF-U-020 | Soft lock acquire/renew/release; read-only when held by other; take over with permission |
| UIF-U-021 | ObjectEditor unsaved changes guard |
| UIF-U-022 | Schema groups and advanced toggle render |
| UIF-U-023 | Client validation messages translated |
| UIF-U-024 | Server problems merged by JSON pointer onto fields |
| UIF-U-025 | Validation panel grouping and filtering |
| UIF-U-026 | Validation panel click navigates and focuses field |
| UIF-U-027 | Fix button applies JSON patch to entry |
| UIF-U-028 | Secret fields: write-only, `$secret` sent, "set" display |
| UIF-U-029 | RTL layout of config shell, diff view and forms |
| UIF-U-030 | Keyboard accessibility (axe checks) of shell, draft bar, publish dialog |
| UIF-U-031 | Packages grid states and signature badges (dev-signed warning) |
| UIF-U-032 | Package details renders sanitised Markdown docs |
| UIF-U-033 | Install dialog upload progress and verification result before enable |
| UIF-U-034 | Install gated by `config.integrations.install` |
| UIF-U-035 | Wizard step 1 type search and filter |
| UIF-U-036 | Wizard step 2 settings form from schema endpoint incl. secrets |
| UIF-U-037 | Wizard step 3 test result steps; failure blocks unless save anyway |
| UIF-U-038 | Wizard step 4 placement and host mode options |
| UIF-U-039 | Wizard step 5 discovery job progress via jobs topic |
| UIF-U-040 | Discovery review selection (all/none/subtree) |
| UIF-U-041 | Discovery review set location/tags for selection |
| UIF-U-042 | Unknown types flagged and not importable |
| UIF-U-043 | Import applies at once to exactly the selection; summary read back from the server |
| UIF-U-044 | Connection details live status updates |
| UIF-U-045 | Start/stop/restart gated by `config.integrations.operate` |
| UIF-U-046 | Diagnostics actions listed and executed with result |
| UIF-U-047 | Protocol trace duration and download |
| UIF-U-048 | State timeline rendering |
| UIF-U-049 | Settings edit with secrets replacement |
| UIF-U-050 | Wizard translations en/fr/ar complete (key coverage) |
| UIF-U-051 | Devices grid filters → REG query params; server paging |
| UIF-U-052 | Devices grid draft markers |
| UIF-U-053 | Device editor fields and attribute form from type schema |
| UIF-U-054 | Custom fields typed inputs |
| UIF-U-055 | Geometry fields validation |
| UIF-U-056 | Orphaned device actions |
| UIF-U-057 | Locations tree drag-and-drop move with confirmation count |
| UIF-U-058 | Location delete blocked with fix "move contents to parent" |
| UIF-U-059 | Location time zone and kind |
| UIF-U-060 | Tags editor colour/usage; merge tags creates bulk entries |
| UIF-U-061 | Links editor add/remove, bidirectional display |
| UIF-U-062 | Bulk edit: location, tags add/remove, enable, maintenance |
| UIF-U-063 | Bulk edit: common attributes only |
| UIF-U-064 | Bulk edit 5,000 limit and progress |
| UIF-U-065 | Export CSV/XLSX with column chooser |
| UIF-U-066 | Import preview with per-row problems |
| UIF-U-067 | Import apply to draft |
| UIF-U-068 | JSON bundle export/import of selection |
| UIF-U-069 | Registry editors respect location-scoped edit permission (read-only outside scope) |
| UIF-U-070 | Devices grid 100,000 rows smooth (virtualisation performance test) |
| UIF-U-071 | Alarm rules list summaries translated |
| UIF-U-072 | Duplicate rule |
| UIF-U-073 | Rule general fields and priority levels |
| UIF-U-074 | Scope builder matches counter and sample list |
| UIF-U-075 | Trigger builder generates CEL |
| UIF-U-076 | Advanced CEL switch preserves expression; back to builder when representable |
| UIF-U-077 | CEL editor tokens and completion from scope types and functions |
| UIF-U-078 | CEL editor type-check markers (TS implementation) |
| UIF-U-079 | CEL test against device with current values |
| UIF-U-080 | Lifecycle fields validation |
| UIF-U-081 | Escalation steps ordering |
| UIF-U-082 | Actions forms per kind schema |
| UIF-U-083 | Overrides editor and most-specific explanation |
| UIF-U-084 | Procedure editor step kinds |
| UIF-U-085 | Procedure reorder by drag-and-drop and keyboard |
| UIF-U-086 | Conditional visibility of steps |
| UIF-U-087 | Procedure preview uses UIO ProcedureRunner in test mode |
| UIF-U-088 | Localized instruction texts |
| UIF-U-089 | Rule editor saves to draft with problems |
| UIF-U-090 | RTL Monaco editor and procedure editor |
| UIF-U-091 | Users grid columns, filters, drift badge with re-apply |
| UIF-U-092 | Bulk user actions with confirmation |
| UIF-U-093 | User editor identity tab; directory users read-only fields |
| UIF-U-094 | Security tab: password reset, MFA reset, client kinds, workstations, session policy |
| UIF-U-095 | Template users: chip, no security tab |
| UIF-U-096 | Rights editor groups grants by family with source links |
| UIF-U-097 | Grant dialog permission tree with sensitive warnings |
| UIF-U-098 | Grant dialog scope kinds restricted by permission |
| UIF-U-099 | Grant dialog constraints allowed by definition |
| UIF-U-100 | Escalation denied shown on grant |
| UIF-U-101 | Own rights read-only |
| UIF-U-102 | Effective rights inspector decision and explanation |
| UIF-U-103 | Groups editor members and managers |
| UIF-U-104 | Rights copy wizard step navigation and validation |
| UIF-U-105 | Targets from users and groups with member counts and exclusions |
| UIF-U-106 | What/mode explanations |
| UIF-U-107 | Scope translation table: keep/map, unmapped listed |
| UIF-U-108 | Preview totals, warnings, per-target diffs (sign + word, no colour of a state) |
| UIF-U-109 | Preview skipped grants and targets with reasons |
| UIF-U-110 | Preview expiry countdown and re-preview |
| UIF-U-111 | Apply with reason → operation link; stale preview error handled |
| UIF-U-112 | History undo and re-apply |
| UIF-U-113 | Compare users grouped |
| UIF-U-114 | Sessions grid live and sign out with permission |
| UIF-U-115 | Maintenance dialog validation and quick end choices |
| UIF-U-116 | Maintenance impact step and confirmation checkbox required |
| UIF-U-117 | Maintenance banner extend/end |
| UIF-U-118 | Audit viewer filters → query params; detail drawer; diff rendering |
| UIF-U-119 | Audit verification chip and verify now job |
| UIF-U-120 | Audit CSV export |
| UIF-U-121 | Workstations page: list and states, new enrolment code shown once, revoke with confirmation, actions hidden without `admin.workstations.manage` |
| UIF-U-122 | What uses an object that cannot go: kind, name with a link to its editor, and how many more; in the refused publish and in the Problems panel (T3.02f) |
| UIF-U-123 | A member a nested settings object no longer declares is not sent back (T4.06d) |
| UIF-U-124 | An open connection page says that access ended when the right to view it is lost (API §8.6) |
| UIF-U-125 | Packages and connections grids sort by their headers, by keyboard too (T3.11c) |
| UIF-U-126 | Audit log sorts by time on the server, export included; its other columns have no sorting (T3.11c) |
| UIF-U-127 | The rules list shows the problem of a stored rule on that rule (ALM §4.2, T1.25i) |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T3.10 | §3–§6 | UIF-U-001…UIF-U-030 |
| T3.11 | §7 | UIF-U-031…UIF-U-050 |
| T3.12 | §8 | UIF-U-051…UIF-U-070 |
| T3.13 | §9 | UIF-U-071…UIF-U-090 |
| T3.14 | §10–§11 (WorkstationsPage on the T3.16b API) | UIF-U-091…UIF-U-121 |
| T3.02f | §5.4, §6 (objects in use) | UIF-U-122 |
| T3.11c | §7, §11 (sort arrows) | UIF-U-125, UIF-U-126 |
