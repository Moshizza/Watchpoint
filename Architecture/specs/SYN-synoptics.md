# SYN — Synoptics

| | |
|---|---|
| Spec id | SYN |
| Projects | `src/service/Watchpoint.Synoptics` (service), `src/ui/packages/operation/src/synoptics` (viewer), `src/ui/packages/configuration/src/synoptics` (editor), `schemas/synoptic.schema.json` |
| Milestone | M6 |
| Tasks | T6.01 (§4–§6), T6.02 (§7–§8), T6.03 (§9–§11), T6.04 (§12) |
| Event id range | 3360–3399 (shared block with Video 3300–3399; VID uses 3300–3359) |
| Design docs | [Synoptics](../../docs/modules/synoptics.md) |

## 1. Purpose and scope

No-code interactive screens: **plans**, **maps**, **diagrams** and **dashboards**, stored as
validated JSON documents and rendered by one tested engine (React + Konva; MapLibre for maps)
in the desktop and web clients.

- Service: document type, storage through CFG, file references (FIL), binding validation,
  schema migrations, background processing (tiling), symbol library, PMTiles serving.
- Viewer: viewport-driven live subscriptions, level of detail, alarm focus, navigation.
- Editor (desktop configuration side): canvas, layers, background import, drag-and-drop
  devices, smart symbols, properties forms, validation, simulation mode.

Rule from the design: a document can never crash a client, run code, or show compiler errors.

## 2. Dependencies

| Uses | Used by |
|---|---|
| Service: K, CFG (object type `synoptics.document`, publish/rollback), FIL (backgrounds, images, symbols), REG (devices, locations, geometry), MOD (types, default symbols), RGT (`config.synoptics.*`, visibility), EXP (expression check), SkiaSharp (MIT, tiling), netDxf (DXF → SVG, task T6.01b) | UIO (synoptic panels, alarm "show on plan"), WEB, VID (camera cones open video), DSK (multi-monitor) |
| UI: `@watchpoint/api-client`, `live`, `model`, `i18n`, `ui`, `cel` (TS evaluator), Konva 10 (MIT), MapLibre GL JS 4 (BSD-3), pmtiles (BSD-3), pdf.js (Apache-2.0, editor import) | |

## 3. Layout

Log event ids: 3360–3399 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Synoptics/
├── Contracts/SynopticErrors.cs, SynopticsSettings.cs
├── Internal/
│   ├── SynopticObjectType.cs, SmartSymbolObjectType.cs, SynopticConfigApplier.cs, DocumentValidator.cs, SynopticSchema.cs,
│   │   Bindings.cs, DocumentMigrator.cs (v1→vN), UrlAllowList.cs
│   ├── Backgrounds/BackgroundService.cs (the job), Pictures.cs (SkiaSharp), TileArchive.cs, TileReader.cs, ThumbnailBuilder.cs
│   ├── Reading/SynopticReader.cs, PlanView.cs (what a user sees), PlanFileAccess.cs, SymbolLibrary.cs
│   ├── Maps/PmTilesEndpoint.cs (range requests), MapStyles.cs
│   └── Storage/ (SynopticStore: wp_synoptics.documents, written by the applier)
├── SynopticsModule.cs, SynopticsLog.cs
packages/operation/src/synoptics/      the viewer: document.ts (reading), migrations.ts, drawList.ts (what is drawn, without Konva), itemNodes.ts,
│                                       stage.ts, stageLooks.ts (states), tileLayer.ts, live and page parts; kit.ts is what the editor draws with
packages/configuration/src/synoptics/  the editor, desktop only: document.ts, history.ts (undo), commands.ts, picking.ts (no React, no Konva),
│                                       saver.ts, planStore.ts, session.ts (saving), editorStage.ts, EditorCanvas, PlanEditor, PlansConfigPage
```

## 4. Document model (T6.01)

`schemas/synoptic.schema.json` (JSON Schema 2020-12), `schemaVersion` integer (v1 at M6).

```jsonc
{
  "schemaVersion": 1,
  "id": "0192…", "kind": "plan",                       // plan | map | diagram | dashboard
  "name": { "en": "Building A – Level 1", "fr": "…", "ar": "…" },
  "location": "loc-…",                                 // optional: the location this screen represents (navigation, "show on plan")
  "canvas": { "width": 8000, "height": 5000, "unit": "px", "background": { "file": "file-…", "kind": "tiles" | "svg" | "image", "opacity": 1, "ground": "light" }, "scaleMetersPerUnit": 0.01 },
  "map": null,                                         // kind=map: { "center": [lon, lat], "zoom": 16, "style": "offline-default", "bounds": … }
  "grid": null,                                        // kind=dashboard: { "columns": 12, "rowHeight": 80 }
  "layers": [ { "id": "zones", "name": {…}, "visible": true, "locked": false, "minZoom": 0, "maxZoom": null } ],
  "elements": [ /* §4.1 */ ],
  "smartSymbols": [ /* local definitions (§10) */ ],
  "settings": { "defaultZoom": "fit", "lod": { "symbolsFrom": 0.25, "labelsFrom": 0.6 } }
}
```

### 4.1 Elements

Common fields: `id` (string, unique), `type`, `layer`, `x`, `y`, `rotation`, `scale`, `w`, `h`
(where relevant), `visibleWhen` (appearance rule, §4.2), `label`, `locked`, `minZoom/maxZoom`.

| `type` | Specific fields |
|---|---|
| `device` | `device` (DeviceId), `symbol` (symbol id or null = type default), `size`, `showLabel`, `badges` (`alarms`, `maintenance`, `quality`), `appearance` overrides, `onClick` (`panel` default / `page` / `video`) |
| `zone` | `points` (polygon), `location` (LocationId) or `devices` (list) for the aggregated state; fill opacity; `onClick` (`navigate` to the location's synoptic, `panel`) |
| `cameraCone` | `device` (camera), `azimuth` (degrees, 0 is up on the plan, clockwise; without one it points to the right), `fov` (90), `range` (100, in units of the plan), turned with the element. The viewer draws what is written: the geometry of the registry is put in by the editor (T6.03d3). A click for live video comes with the video tiles |
| `link` | `target`: `{ synoptic }`, `{ location }`, `{ workspace }`, `{ url }` (allow-listed); shape/icon/text |
| `commandButton` | `device` or `group` (device selector), `command`, `arguments` (fixed), `confirm` text override; rights and confirmations follow CMD |
| `automationButton` | `automation` (M8), `parameters` |
| `value` | `device`, `property`, `format` (decimals, unit display), `prefix/suffix` |
| `gauge` / `bar` / `sparkline` | `device`, `property`, `min` (0), `max` (100), `thresholds` (`value`, `colour`); sparkline window (≤ 24 h, HIS series). A gauge and a bar are filled as far as the reading is between the two, in the colour of the highest limit it has reached; beyond them full or empty, with the true number. Without a current reading, or for one that is no number, nothing is filled |
| `widget` | `widget`: `alarmList` (filter), `eventList` (filter), `videoTile` (camera), `stateCounters` (scope), `chart` (series), `clock`, `text` (Markdown), `image`, `webPage` (allow-listed URL, sandboxed iframe) |
| `shape` | `shape`: `line`, `polyline`, `rect`, `ellipse`, `polygon`, `arrow`; stroke, fill |
| `text` | localized text, font size, weight, alignment (logical start/end) |
| `image` | `file`, fit |
| `icon` | Lucide icon name, colour. The viewer has those of `icons.ts`, about sixty a site needs; another one is drawn as a mark |
| `group` | `children` (element ids) — transforms apply to children |
| `smartSymbolInstance` | `definition` (id), `parameters` (values: devices, texts) |

`points` are relative to the element's `x`/`y` (0 when it has none). A parameter of a smart symbol definition is written
`$name` where its value goes.

### 4.2 Appearance rules

```jsonc
"appearance": [
  { "when": { "state": ["alarm"] }, "fill": "state", "blink": true },
  { "when": { "property": "doorPosition.position", "in": ["open"] }, "icon": "door-open" },
  { "when": { "expression": "device.measurement.value > 30" }, "badge": "hot" }
]
```

- Conditions: `state` (overall states), `property` + `in`/`equals`/`gt`/`lt`, or `expression`
  (CEL subset via EXP, checked at save: syntax, types, cost ≤ 1,000 steps). First matching rule
  per visual channel (fill, stroke, icon, blink, badge, visibility) wins; type defaults last.
- An element is visible only when every group and smart symbol instance around it is. These have no device, so their `visibleWhen` does not follow
  live data: a `state` is `unknown`, and what cannot be said is shown. What is hidden is nowhere in the viewer: not in the list, the search or as a
  widget. A widget over the drawing also keeps to the zoom range of its layer, of itself and of the groups around it. The editor shows everything.
- A stored expression whose attributes do not fit (T2.08d, EXP §4.5) goes on as before in the client. While the published plan holds it for the same device, or when a rollback
  brings it back, saving the plan gives a warning (`synoptics.expression.invalid`); a new one is an error. The same holds for what a plan does not know (tags, location, attributes,
  maintenance, enabled, `inSchedule`, `event`, and `device` where the element shows none) and for `has(...)` of something the type does not have (T2.08g; table in EXP §4.5). The problem carries the `diagnostic` and the `name`.
- Expressions evaluated in the client with the TS evaluator over live values; errors at runtime
  → rule ignored and element flagged in diagnostics (never thrown).

## 5. Service (T6.01)

### 5.1 The configuration object

- CFG object type `synoptics.document` (soft-lockable, not tabular) and `synoptics.smartSymbol` (§10); applier module
  `Synoptics`. There is no other way to write a plan: drafts, validation, publish, approval, rollback, import and export are
  CFG's. Permissions `config.synoptics.view` / `edit` (grants limited to locations) and `config.publish`.
- **Place.** The type names `location` as its `LocationProperty` (CFG §4): viewing and changing a plan needs a grant over
  the whole of that location, before and after the change; a plan without one needs a site-wide grant, as do smart symbols.
- **Validation** (`DocumentValidator`), in order: size (≤ `Synoptics:MaxDocumentBytes`, 8 MB, below the API body limit) and
  element count (≤ 20,000); migration to the current version (§6); `schemas/synoptic.schema.json`, element by element (unknown
  fields and types refused; every id of a document, element and layer is a UUID, so that no id carries a name); the document id
  is the object's; ids unique, groups acyclic with existing children, element layers exist, device elements have `x`/`y`
  (`lon`/`lat` on a map), smart-symbol slots are declared parameters; bindings; addresses; commands, arguments and properties
  on the device type; expressions.
- **Bindings** (`Bindings`, the one reading of what a document points at): devices, locations, files, linked plans, smart
  symbols, automations. A missing target is an **error** when the reference is new and a **warning** when
  the published version holds it already or the draft is a rollback or restore. Plans, symbols and automations are looked up in the draft
  and then in the site; a location or a device also exists when the draft itself creates it (an import into a site without them), and a plan may
  use the properties and commands of its type. Whether a device
  is outside of the plan's location is asked of the site as the draft leaves it. Files are of category `synoptic.plan`.
  Plans and symbols are **soft references** (CFG §4): deleting a device, a location or a linked plan is never blocked by a
  plan, which then says what is missing; an import maps them and warns.
- **Addresses.** A `url` of a link or web page widget is `http(s)`, without user information, and at or below an entry of
  `Synoptics:AllowedUrls`. A web page widget takes https only; the viewer asks for the listed addresses
  (`GET /synoptics/web-addresses`) and checks again, so one taken off the list shows a notice, as does our own origin. The
  UI's content security policy names exactly the https origins of the list in `frame-src` (none: no entry). The frame has
  `sandbox="allow-scripts allow-forms"` (never `allow-same-origin`, popups or top navigation) and no referrer. The Markdown `text` widget takes no links, images, HTML or addresses. No document holds markup:
  drawings and images are files of the file store.
- **Expressions** compile with the engine of EXP and its limits, at most 500 characters, on the element's own device only
  (no `refs`), and yield a boolean.
- **Warnings**: a device outside the document's location; device symbols covering one another by more than 80 %; a text
  lacking a language the document's name has; a symbol under 16 px at the default zoom. At most 100 of each.
- **Apply.** The documents go to `wp_synoptics.documents` (at the current schema version; the version of the object is the
  configuration version) and their files are referenced in the publish transaction (FIL §7): by `synoptics/document/<id>`
  what the plan shows now, and by `synoptics/publish/<changeSetId>`, never removed, so that every version a rollback can
  return to keeps its files. While a draft can be published it references the files its documents use (CFG §4).
- Every node reads the published documents from the database: there is no cache to keep in step.
- An export of "everything under a location" holds the plans placed there; the smart symbols a plan uses go with it as dependencies (CFG §10.1). A
  linked plan of another place does not: where the site has none, the link must be taken out before the draft can be published (`synoptic_missing`).
- Export bundles carry the files of the plans (CFG §10.1), background tiles included; an import stores them and puts their new
  ids into the documents. Bringing them needs `config.synoptics.edit`, also for `synoptic.tiles`, which nobody uploads.

### 5.2 Reading (T6.01)

| Method and path | Answer |
|---|---|
| `GET /api/v1/synoptics?location=&kind=&text=&limit=&cursor=` | `{ items: [{ id, kind, name, location, version, thumbnail }], nextCursor }`: the plans the caller may open |
| `GET /api/v1/synoptics/{id}` | `{ version, document }`, the document **migrated** and reduced to what the caller may see; no `ETag`, since the answer depends on rights |
| `GET /api/v1/synoptics/for-location/{id}` | The plan placed at the location, else at the nearest one above |
| `GET /api/v1/synoptics/for-device/{id}` | The plans that show the device, deepest location first (for "show on plan") |

These need `operate.devices.view` (tiles and symbols of §6 need a signed-in user and answer by the file's own rule) and are operation reads (they go on while sessions cannot be confirmed, as the device reads
do). Lists and resolution use a summary kept beside each published document. A node keeps the summaries it has read and asks
the database at every list which publish of each plan is stored, so no node has to be told of a publish. `location` is in an
answer only for a caller who sees that location.

**What a user sees.** The whole document is given only through the draft and configuration APIs (`config.synoptics.view`
over its place). On the read API a user opens a plan when they see at least one device bound on it, or hold
`operate.devices.view` over the whole location of the document (the whole site for none); else it is
`synoptics.document.not_found`, also in lists. The server removes every element that binds anything the user may not see,
whole, with no placeholder, count or id. Lists (zone devices, group children, chart series, widget filters) are filtered,
and an element with an emptied list goes. A command button also goes without the command right on everything it reaches;
an automation button without `automations.run` and the whole location; a link to a plan the user may not open. Smart
symbol definitions that no remaining element uses go. What is deleted (device, location, file, linked plan) leaves
`{ "type": "missing", id, layer, geometry }` for a user who covers the whole location of the document, else nothing; a
missing background sets `canvas.backgroundMissing` for them. Background, pictures (`image` elements), free text and shapes are
seen by everybody who may open the plan, who may read their files. The plan decides no right: commands are checked by CMD as everywhere.

**Editors.** A draft's problems give the same answer for a device or location that is not there and one that no editor of the
draft (its owner and whoever saved one of its entries, CFG §4 `Editors`; an invitation alone adds nothing) knows of: seen with `operate.devices.view`, or covered by
`config.synoptics.edit`. A plan file the published version does not use yet must be readable by one of them, else it is
`synoptics.binding.file_missing`.

**Files** (`synoptic.plan`, `synoptic.symbol`, `synoptic.tiles` which only the background job writes or a bundle brings, FIL §6.1): upload with `config.synoptics.edit`; read by the sender, by
`config.synoptics.view` over the site, and by whoever may open or configure a published plan that shows the file; delete by
the sender or an editor of the whole site. A `synoptic.symbol` is also read by whoever looks at plans: it is part of the library (§6).
An image of a plan is a `synoptic.plan` or a `synoptic.symbol`, its background a `synoptic.plan` (tiles: `synoptic.tiles`); a file of any other category is `synoptics.binding.file_missing`.

## 6. Migrations and backgrounds (T6.01)

- `DocumentMigrator` (C#) and `migrations.ts` (TS) implement the same steps vN → vN+1, tested
  with shared fixtures `tests/vectors/synoptics/v*/` (`{ "input", "expected" }`). A step is pure. Stored documents and drafts
  stay as written: they are migrated when read and when validated, and publishing writes the current version. A document of
  a newer version is refused.
- **Backgrounds.** `POST /api/v1/synoptics/backgrounds { fileId }` (`config.synoptics.edit`, configuration clients; the file
  of category `synoptic.plan` readable by the caller) answers `202` with a job (`synoptics.background`) whose result is
  `{ file, kind, width, height }`, to put in `canvas.background`. One file at a time per node; a node that stops cancels the
  job and removes what was half done; asked again it starts over. What the header of a file already says is refused at the
  request, with the size and the limit (the error of a job carries no arguments, API §5.6).
  - **image** (PNG, JPEG): refused above 100 megapixels (`limit: pixels`) or above 30,000 pixels a side (`limit: side`;
    a tile archive takes no longer side), both `synoptics.background.too_large`, before anything is decoded (400 MB
    decoded); a picture that does not decode to its end is `synoptics.background.unsupported` (`broken`). The orientation
    the file states (a photograph) is applied first: width and height are those a browser shows. Tiles of 512 px,
    level 0 the whole picture in one tile, halved per level (SkiaSharp), in one generated `*.wptiles` file of category
    `synoptic.tiles` (header, fixed-width index, PNG tiles). An archive that comes in a bundle is read before it is kept
    (`TileArchiveValidator`): the header, an index without gaps, for each tile a PNG header of exactly the size it must have, and
    nothing after the last tile; else `files.content.invalid` (`check` = `tiles`).
  - **SVG** (already sanitised by FIL): kept as vector (`kind: svg`) up to 5 MB and 50,000 elements, else refused; the same
    holds when a document is validated. It is never rendered on the server, and a client shows it as a picture only, never
    as part of its page.
  - **DXF**: task T6.01b. **PDF**: converted in the editor with pdf.js to PNG and uploaded as a picture.
- **Tiles.** `GET /api/v1/synoptics/tiles/{fileId}` → `{ width, height, tileSize, levels }`; `GET …/{fileId}/{z}/{x}/{y}.png`
  with `Cache-Control: private, max-age=31536000, immutable`. Every request is checked against the file's rule (§5.2). Like
  any file the archive lives on the node that stored it until T9.03 (`files.blob.elsewhere`). A node keeps the sizes of the
  last 100 archives in memory (an archive never changes); the right is asked for every tile.
- **Thumbnail.** Written with the document at publish: the raster background alone at most 320 px, nothing drawn on it; a
  plan without one has none (`thumbnail: false` in lists). A background of `kind: image` above 16 megapixels gets none
  either, and one that cannot be made is logged: a publish never fails for its small picture. `GET /api/v1/synoptics/{id}/thumbnail` under the rule that opens
  the plan.
- **Symbols.** `GET /api/v1/synoptics/symbols` → `{ types, site, smart }`: the symbol ids of the standard library and the
  packages (MOD `ITypeResources.ListSymbols`), the site's `synoptic.symbol` files the caller may read (FIL
  `IFileStore.ListAsync`), and the smart symbols. Readable by whoever views devices or plan configuration.

## 7. Viewer (T6.02)

### 7.1 Rendering

- Konva `Stage` with layers: background (tiles loaded for the viewport and zoom; `listening:
  false`, cached), zones, symbols, annotations, overlay (selection, focus pulse).
- Each element renderer is wrapped by `ElementBoundary`: an exception renders a grey
  placeholder with a warning icon and logs once (diagnostics), never breaking the stage.
- **Level of detail**: below `lod.symbolsFrom` zoom only zones, links and aggregated counters
  (per zone: alarm/fault counts) are drawn; symbols appear above it; labels above
  `labelsFrom`. Layer `minZoom/maxZoom` respected.
- State updates are applied in an animation frame, at most every 100 ms: the first change after a quiet moment at once, so
  that a new alarm is seen immediately, the following ones gathered. Only changed symbols are changed (Konva node attribute
  updates + `batchDraw`), and the frames between stay free, since redrawing thousands of symbols costs tens of
  milliseconds.
- Blink via a single shared animation (opacity 1 ↔ 0.3 at 1 Hz, disabled with
  `prefers-reduced-motion`: replaced by a thick outline).
- **State without colour**: the symbol of a device, and the icon a rule puts in its place, has a sign on its ring: alarm
  (exclamation in a circle, the only one that is filled), fault (a cross in an octagon), warning (a triangle), maintenance (wrench), disabled (barred), offline (power
  off); nothing when it is normal, a dashed ring when it is not known. Seen from afar a sign stays 16 pixels large on the
  screen, but never larger than its symbol. The list beside the plan says the state in words.
- Unavailable devices (deleted, out of scope): out of scope → hidden; deleted → grey dashed
  symbol + tooltip "Device no longer exists".

### 7.2 Viewport subscriptions

- A plan with at most 2,000 bound devices (and 500 zones) is followed as a whole, so that the list beside the drawing is
  right about every device and nothing is asked again while moving. Above that, the visible set is followed: elements
  intersecting the viewport ⊕ 10 % margin, filtered by LOD (a scan of the elements' boxes); a device that is not
  followed is listed as "not in view", without a state.
- Devices → live `devices` topic `{ ids }`; when more than 2,000 are in view, only zones are shown with the hint "zoom in
  to see devices". Zones → `aggregates` topic (≤ 500 scopes). The subscription changes on pan/zoom, debounced 200 ms,
  diffed (subscribe new, unsubscribe gone).
- Each count of a zone is written with its word (alarms, faults).
- A sparkline asks for its history (`POST /history/series`, its window, about 100 buckets, up to 100 lines a request) when it
  is first on the screen; current values of the live states are appended afterwards. It is asked again after a lost
  connection. The history says for every bucket which value held (HIS §7.1, carried values), so points of buckets that follow each
  other are joined as steps and a bucket without a point is a gap, however short, never a zero. Between two live readings the device was
  followed and the value held; the line ends where a live reading stops being current. A later answer takes the place of the readings
  from before it. A line whose device was not followed for longer than a bucket is asked
  for again; a line the server does not give has no trend. Charts (widget) follow the same rule.

### 7.3 Interaction

| Action | Behaviour |
|---|---|
| Click device | Device popover (UIO `DeviceSummaryCard` with commands); `onClick=page` opens device tab; `video` opens VID tile |
| Double-click device | Device page |
| Right-click / long-press / menu key | Context menu of a device, kept inside the drawing: acknowledge those of its alarms the caller may (else disabled with the reason), open in a new window (desktop), copy the link (§8); show video comes with the video pages |
| Click zone / link | Navigate (push history). A zone or link of a location opens its plan, else that of the nearest place above (`for-location`); it says that there is none when no place has one or the plan found is the one that is open. A link to a web address opens outside (new window, no way back), only if listed |
| Command button | A click opens a card with the same button as elsewhere (CMD confirmations, reason, four-eyes), only when the caller may run the command; `arguments` are said in the words of the form and not asked for, a parameter without one is asked for; `confirm` is added to the confirmation, which still names the command and device, and is then asked before a command of normal risk too. A `group` button lists its devices (types, place and below, one tag; at most 200) and commands the devices this person sees, and sends through the same panel as a selection, whose number is that number; several tags are refused until they have one meaning |
| Automation button | A click opens a card that asks "Start <name>?"; `parameters` are not asked for. The node decides by the rights of who presses it, with a fresh proof where the automation needs one (AUT §6). One that is off, gone, not started by hand, not fit to run or not for this person cannot be started, and the card says which. One card is one start (one `clientKey`), however often it is pressed. The card then reads the run until it is decided, and says that it runs, waits, or was not started and why (AUT §7.2) |
| Wheel / pinch | Zoom around pointer; keyboard `+`/`-`/`0` (fit), arrows pan |
| Tab | The drawing takes the keys that zoom and move it; the list beside it holds one control per interactive element, row by row from the side the language starts at; Enter does what a click does |
| Search (Ctrl+F while the plan has the focus, or its button) | Device/label search within the document → centre and pulse for 5 s (a still ring with reduced motion) |

### 7.4 Plans that change while open

A live topic `synoptics` (server and client, T6.02; API §8.5) carries the plans the caller may open and no others. Filter
`{ "ids": [...] }` (≤ 20), or `{}` for every plan. Item `{ id, version, view, removed }`:

- `view` (plans named in the filter only) is a stamp of the document the caller would read now (§5.2): it changes with a publish
  and also when the same version is reduced differently (a deleted device, a moved one).
- `removed: true`: the plan is deleted or the caller may no longer open it.

The server evaluates a subscription again after a publish on its node, after a publish on another node (part `Synoptics` of the
revisions of the configuration, STO §7.4: within 2 s), and after a change of the registry (500 ms after the first of a burst; while changes go on the wait doubles up to 30 s).
Changes that wait are one evaluation. A read that fails closes nothing: what was sent stays and it is read again (after 1, 2, 4 … 60 s).
After a change of rights the hub resyncs it (API §8.6), and the client drops the plan before anything is read.

The viewer reads the plan again when `version` or `view` changes and closes it on a removal. On a resync and after a reconnect
it shows nothing of the plan until it has read it again. Device states come from the `devices` topic, which the server filters.

Open in the viewer: "show video" and video tiles come with the video pages (T6.06); links to a workspace wait until there
are workspaces. Until then a tile says that video is not available and such a link does nothing.

## 8. Alarm focus and navigation (T6.02)

- "Show on plan" (from alarm console, device page): `for-device` → choose the document whose
  `location` is deepest containing the device (or the only one) → open, centre on the element,
  zoom to at least `labelsFrom`, pulse for 5 s.
- "Follow new critical alarms", on the plan itself, per user and window, off by default. It never takes the plan away from
  somebody working in it (a dialog, menu or command form open, or a key, the pointer, the wheel or touch used in the last 10 s): it then only
  offers "Show on plan". Only the tab in front is drawn, so no other one follows.
- Navigation history (back/forward per panel), breadcrumbs from the document's location path,
  "go to parent location's synoptic".
- Deep links: `/synoptics/{id}?focus=<deviceId>&zoom=`.

## 9. Editor (T6.03)

### 9.1 Canvas and tools

- Desktop configuration side: the list `/config/synoptics` (published plans the caller may open, §5.2, so it needs
  `operate.devices.view` beside `config.synoptics.view`, and the plans of the active draft; new, copy, delete, export with files) and the
  editor `/config/synoptics/{id}`; edits go to the active CFG draft (soft lock while open, UIF §5.8). Without an active draft the plan is
  shown as the caller may see it and cannot be changed: the whole document is given only through a draft, and there is no quick edit.
- Tools: select (marquee, shift-add), pan, rectangle/ellipse/polygon/polyline/line/arrow, zone
  polygon, text, image, link, widget placement.
- Rulers, grid, snapping to grid and to other elements' edges/centres with
  alignment guides; align/distribute commands; z-order; group/ungroup; lock; copy/paste across
  documents (bindings kept), duplicate with offset.
- The document in the editor is the JSON as read (migrated), never changed in place: a command is a function from one document to the
  next, and fields the editor does not know stay. Undo/redo keeps the difference of each step (unlimited in session).
- Elements in a group are selected and moved as the group. A frame selects what lies wholly in it. What is moved is on a layer of its
  own and the document changes once, when the pointer is let go. The editor shows every element at every zoom, also one a rule hides.
- Saving into the draft 10 s after the first unsaved change, one write at a time; a write that fails is said and tried again (after 5, 15,
  then every 30 s). Leaving the editor, publishing, validating and changing the draft save first; leaving asks when that fails.
- A write carries the draft version the plan was **read** with. When the draft moved on, the plan is read again: with content of this
  editor the write is repeated on the new version, with any other nothing is written and the person chooses between the other version and
  keeping their own as a copy. Without a confirmed lock, or without a draft, nothing is changed or
  written, and unsaved work stays in the editor.
- **Drawing** (`drawing.ts`). Rectangle, ellipse and text from corner to corner, line and arrow from end to end; polyline, polygon and zone corner by corner,
  ended by the last corner again (the same press, wherever that corner was led to), the first one of an area, or Enter. Until then undo takes the last corner
  back, and nothing is done again. A click, or Enter with nothing begun, puts one of the usual size there or into the
  middle of what is seen: so every tool works by key. Lines and letters are as thick and large as they are seen at that zoom. Points go to the grid and the
  other elements as below; Shift makes sides equal or steps of 45 degrees. A new element is on the uppermost free layer and is selected; the tool is used once.
  **Device data** (T6.03d3, `DataDialog.tsx`): one tool for a device and one of its properties, shown as value, gauge, bar or trend. A gauge, a bar and a trend take numbers only, a trend
  only one that is recorded; a new value gets the unit of its property as the text after it. Changed into another form, an element loses what the new one has not. The panel holds the ends
  (the lower one below the upper one), up to 10 limits with their colours, decimals and the text around a value.
  **Camera view** (`DeviceDialog.tsx`): drawn from the camera to where it looks. The angle of view the registry has goes into the plan by itself, its direction and range only when that is asked for:
  up on a plan need not be north, and the range, in metres, needs a plan with a scale. What the registry has later does not reach the plan.
  **Buttons** (T6.03d5, `CommandDialog.tsx`, `AutomationDialog.tsx`). A command button offers the commands the type of its device has, with their parameters, its text and the question before it; an
  automation button those that are started by hand, with theirs. Both say that what the button may do is decided when it is pressed, by the rights of whoever presses it. A button for a group keeps its
  group until a device is chosen, one for an automation that is not offered keeps that.
  **Chart and video tile** are kinds of the widget: a chart has up to 20 recorded numbers, each with a name, at first that of its device. A video tile and a camera view offer cameras only
  (devices whose type has `video`); a device that is written there stays.
  A text asks for its words first, a link for its plan, location or address, a widget for its kind and what that one cannot be without, an image for its
  picture (sent as `synoptic.plan`, put into the drawn box with its own proportions). While the plan cannot be changed the dialog keeps what was entered or sent. Addresses are checked against the list of the server before the draft is;
  when the list cannot be read only their form is. Links to a workspace come with the workspaces. Zones do not snap to lines of the background.
- **Corners** (`corners.ts`). Each corner of a line, polygon or zone has a handle, up to 60 of them; pulled, it goes to the grid and the other elements. By number
  every corner can be moved, one added in the middle of what follows, and one removed as long as enough are left (three of an area, two of a line).
- **Placing.** What is moved goes to the sides and middles of the elements that stay, within 6 pixels of the screen, with a guide that joins the
  two; else its upper left corner goes to the grid, when it is on. A side that is pulled does the same. Ctrl held during the movement places freely.
  Grid, its size (1 or more) and snapping belong to the person and are kept on the workstation
  (`config.synoptics.aids.<userId>`): the format has no place for them in a plan. The arrow keys do not follow the grid, and
  nothing snaps when a turned element, one that grows as a whole, or several are resized.
- **Arranging.** Aligning and distributing go by what is seen (turned elements by the box around them); what is locked counts for the line and
  stays. The order changes within a layer. A group looks as its elements did, lies where the uppermost was and has all of them on its
  layer; taken apart they keep place, turn and size. A name or `visibleWhen` of the group itself
  goes with it, which the editor says until the next change. What is locked, or on a locked layer, does not react on the drawing: it is selected in the
  list, where it can be unlocked.
- **Keys** (`keys.ts`, one place for all with Ctrl): a Latin letter as typed; on a layout of another script the letter at the place of the key.
  The order goes by Ctrl+↑/↓, with Shift to the front or back: brackets need AltGr on many keyboards. Cutting takes and copies what is free.
- **Copying** stays in the window: from one plan to another with new ids and all bindings, an element on its layer where the plan has it, else on
  the uppermost free one, a smart symbol with its definition. It does not go through the clipboard of the system, whose content could be
  anything, and is not given to another person who signs in.
- A problem of the draft (`/elements/{n}/…`) selects its element, by the document as it was last saved.

### 9.2 Panels

- **Layers**: add, rename, reorder, visibility, lock, LOD range (said in per cent); the uppermost first. A layer is removed only when it is empty. What is
  selected is put on another layer by a choice beside it, a group with what is in it. A layer that is hidden is hidden in the editor too.
- **Form**: one part at a time beside the drawing (elements with what is selected, devices, layers), the last one kept for the person on the workstation
  (`config.synoptics.side.<userId>`). What is selected and the problems are said above and below them, whichever part is open.
- **Devices**: a list with name, location (with what is below it) and server as filters, at most 1,000 at a time (of those not on the plan, 1,000 that are not); a device that is on the plan is ticked and leads
  to its symbol, "only those not on the plan" shows the others. No trees: several devices are chosen at once, which the tree of the explorer cannot. Dragged onto
  the plan, or put into the middle by a button, a device becomes a `device` element with the symbol of its type, as large as the last symbol on the plan; several
  stand in a row or a grid. Positions from a CSV file (`deviceId` or `nativeId`, x, y; a first line of names may be there; with a semicolon in its first line the file is parted by
  semicolons alone and decimals may have a comma): every line that cannot be used is named,
  a native id that several devices have is not guessed, a device that is on the plan is moved, one that is locked or in a group stays. A file of more than 20,000 lines, or one for more
  than 20,000 devices, is not read in part.
  For maps, "place from geo-coordinates" (T6.04).
- **Properties** (`properties.ts`): what the selected elements have in common, one value set for all of them as one step; a value that differs is said and stays until
  another is given. What is refused stays in its field with the reason, and the plan as it was. What is usual is not written. Text, target, picture and kind of widget are changed in the dialog that made the element. The list of elements
  names each by what is written on it, else by its device or the kind of widget.
- **Rules** (`rules.ts`), of one element: the rules in their order, the first one that holds first, and when the element is shown at all. A condition asks the state, a
  property the type of the device has (compared as its values allow), or an expression in the CEL editor, checked for what a plan does not know (EXP §4.5). Beside
  it stands whether it holds for the device now, by the judgement of the viewer (`holds`): "cannot be said" is not "no". A zone has a state only; an element
  with neither device nor state is offered no condition, for its answer would never change. The icon of a rule stands in place of the symbol of a device, in the colour of its state, and is offered for devices only; one that is written elsewhere, or that the viewer does not have, stays and is not drawn.
- **Symbols**: a device has the symbol of its type or another one of the library (types and packages), chosen in its dialog. The symbols of the site are files (`synoptic.symbol`, PNG or
  SVG up to 1 MB, checked and cleaned by the server): they are put on a plan as pictures, for only an element that names the file keeps it from being cleared away, and they have no states.
  The dialog of a picture offers those there are, shows the chosen one, numbers those of one name, and keeps a new one for every plan when asked to. **Icons** (`IconField.tsx`): one tool, and the icon of a rule, offer those the viewer has.
- **Validation**: problems from the draft (server) and immediate client checks, click to select
  element.

### 9.3 Import wizard

Background import: drop file → kind detection → PDF: page picker + DPI (pdf.js preview) → DXF:
layer picker → scale (two points + known distance, or `scaleMetersPerUnit`) → processing job
progress → background set.

**A picture or an SVG** (T6.03e, `BackgroundDialog.tsx`). PNG, JPEG or SVG up to 50 MB, chosen or dropped; another type or a larger file is refused before it is sent. It is sent as
`synoptic.plan`, then prepared by the job of §6, both with their progress. A second try does not send it again; closing the dialog cancels the upload or the job. What was sent or made
and is on no plan has no reference, so the GC of FIL §7 removes it (`Files:UnreferencedGrace`, 24 h). When the plan cannot be changed meanwhile, the result waits in the dialog.
- **Size.** The plan becomes as large as the picture, first choice for a plan without elements, or keeps its size, first choice for one with elements; a picture of other proportions
  is then stretched, which is said. Elements stay where they are; how many would not lie wholly on the plan is said, none is removed. Background, size and scale are one step for undo.
- **Scale.** With the same proportions (to a pixel) it is calculated for the new size, or stays, and the dialog names it: it is right when the picture shows the same area. With other
  proportions none is right, and it is taken out of the plan, which the dialog says before. A new strength of the picture, or taking it away, leaves the scale.
- A picture is only drawn as an image; an SVG is never markup of the page.
- **Ground** (T6.03e3). `background.ground: "light"` is a white sheet as large as the plan under the picture, in the editor and the viewer, in every theme, fully white also under a faint picture; absent, there is none.
  On it all colours of the plan that come from the theme, those of states and of standard symbols too, are those of the **light theme** of the skin, with the colours of the site for it (`createPalette`), since a theme's colours are checked for contrast on its own ground
  only. Chosen colours stay, and what is around the plan keeps the theme of the user. The colour of a state can so differ between the plan and what stands beside it; its sign (§7.1) and its name are the same.
  The dialog ticks it first for an SVG, whose black lines the dark theme would swallow, and for a page of a PDF, so that the names on it have the colours for white, not for a PNG or JPEG. No other colour can be chosen.

**A page of a PDF** (T6.03e2, `PdfPage.tsx`, `pdfReader.ts`; pdf.js, loaded when the first PDF is chosen and never in the web client). A PDF up to 50 MB is read in the dialog, which shows a page, turned and
cut as the PDF says, and asks for the resolution: first about 8,000 pixels on the long side, at most the 100 megapixels and 30,000 a side of §6. "Send" draws the page on white as a PNG, closes the document, and
the PNG goes the way of any picture; one above 50 MB is refused before it is sent. A password, a damaged file, a page that cannot be drawn and memory that is refused have a text each.
- **A PDF is not trusted.** It is read in a worker, nothing in it runs (no engine for its scripts is shipped, no XFA), and its links do nothing. Remarks, stamps and form fields are not drawn; the dialog says how many the page has.
- **The content policy stays** (DSK §5). The decoders of scanned pages (JBIG2, fax, JPEG 2000) are the reader's JavaScript, not its WebAssembly. They, the Asian encodings (`.bcmap`) and the Foxit fonts (`.pfb`) are in
  `assets/pdfjs-<version>/` of the desktop bundle and fetched when a page needs them. The Liberation fonts of the package are under the GPL and not shipped: a font that a PDF names and does not bring is taken from the system.
- A page of 100 megapixels takes some 400 MB while it is drawn; the canvas is given back at once afterwards.

**The scale by two points** (`ScaleDialog.tsx`) is a tool of the drawing that makes no element and needs no free layer: a line from point to point, or Enter for one in the middle, then the distance in
metres. Both points can be written, so it works by key, and so can the metres of one unit. One point twice, and a distance that is not above 0, are refused.

## 10. Smart symbols and templates (T6.03)

- **Definition**: shapes, texts, icons, devices and values with **parameters** (`device` slots, which may name the types that fit, and
  `text` slots), stored in the document (`smartSymbols`) or in the site library (CFG object type `synoptics.smartSymbol`, shared). It
  holds no group and no other smart symbol, so there is no circle.
- **Made** from what is selected, whose groups are laid flat: each device is a slot, once however often it is used, and a text when it is
  ticked. What a definition cannot hold (another kind of element, a rule, a click…) is named before. The instance takes the place, size,
  order and layer of what it replaces, as one step; a value keeps its frame, not the size of its letters. Made again in place of
  another one, its slots keep their names by kind and type; where another one could be meant by a name, the slot says to look; and the dialog says how many plans change with it. Only who may change the plans of the site changes its library: the list of symbols says so (`changesSmart`), and others are not offered it. One of the site is written into the draft
  before the plan; undo on the plan does not take it back.
- **Put** on the plan from the list of symbols, or by a device that is dragged or put "as" a smart symbol: the slots are filled from the device, what
  stands under and above it and its links, where exactly one thing fits a slot that names a type, and are marked as filled by themselves. All are
  asked in one form; an empty one is refused. An instance is changed in the same form and can be taken apart into elements.
- **Read**: the answer for a reader has the published definitions of the site that what they see of the plan uses, as `librarySymbols`, which no
  document may have; those of the plan go before them. A definition that changes is part of what is read, so an open plan is
  told of it (§7.4). A part whose slot is empty is not drawn; an instance without a definition says that it cannot be shown. The editor draws the
  definition of the draft when there is one. `GET /api/v1/synoptics/symbols/{id}` → `{ version, document }`, for the editor: signed in and able to open some plan; no operation read (IDN §6.2).
- **Said by the validation**, as warnings: a slot that an instance does not fill, on the plan (`slot_empty`) and with the number of plans on the symbol
  (`slot_empty_in_plans`), and deleting one that plans use (`symbol_in_use`). The list of symbols has the number of published plans
  that use each (`plans`): all of them for who has the right over the plans of the site, else those they may open.
- **Templates** of a new plan, chosen when it is made: an **empty** one; a **dashboard** (`kind: dashboard`, 12 columns, rows of 80) with a clock,
  alarms and events, and the counters of its location when it has one; an **overview of a building** with a zone and its name for each
  place directly under the chosen location that the person may see, whose click opens the plan of that place. They are made once: a place that is added
  later gets no zone by itself. The columns and rows of a dashboard are the grid of the editor (§9.1). The overview map comes with T6.04.

## 11. Simulation mode (T6.03)

A switch in the editor, and nowhere on the operation side, replaces the states of the drawing by invented ones.

- **Nobody takes them for real.** While it is on, a band in words stands over the drawing at every zoom and the drawing has a frame of its own. The plan
  cannot be changed. Rules, blinking and hidden elements are shown as an operator would see them.
- **Scenarios**: all normal, all in alarm, all offline, and fire (the devices of the category `fire` in alarm, the others normal), which is offered only
  when the plan has such a device. For what is selected: the state of a device or of a zone with a location, and the values of those
  properties of a device that the plan uses (readings, rules, expressions), in the form of their type; dates, durations, places and lists have no field. A
  scenario ends the states set by hand, not the values. A zone with devices follows them; a zone with a location counts as one, since the plan does not
  know all that stands there, and stays normal in "fire". A device whose type cannot be read has its state only.
- The states have the form of the live ones (`LiveData`), so the viewer's code draws them. Of what is live only the devices that the person
  sees now and their types are taken; one they do not see stays unknown. Nothing is sent or kept: it ends with the switch, another plan, or leaving the
  page. Alarms, sounds, badges and the top bar never hear of it. Widgets, video, trends and commands are not simulated.

## 12. Map synoptics (T6.04)

- `kind: map` renders with MapLibre GL JS; element positions in WGS84 (`lon`, `lat` instead of
  x/y); device markers as a symbol layer generated from device elements (icons from the same
  symbol set, rasterised SVG sprites at 1×/2×), zones as GeoJSON polygons with state fill,
  camera cones as GeoJSON sectors from geometry, clustering at low zoom (MapLibre clustering with
  aggregated state per cluster).
- Basemap: **offline PMTiles** archive served by the node (`GET /api/v1/maps/tiles.pmtiles`,
  HTTP range requests, `Synoptics:Maps:PmTilesPath`, default `<Data>/maps/basemap.pmtiles`),
  vector style bundled (`offline-default` light and dark, labels in the user's language when the
  tiles carry `name:<lang>`, fallback `name`); optional online raster/vector source configured by
  the site (allow-listed URL).
- The installer (DEP) offers regional extracts (Protomaps builds of OpenStreetMap data, ODbL —
  attribution shown on the map); no internet access needed at runtime.
- Viewport subscriptions as §7.2 using map bounds; `maxZoom` 20 (indoor detail via linked plan
  documents: clicking a building zone opens its plan).

## 13. Settings, errors, observability

| Key | Default |
|---|---|
| `Synoptics:AllowedUrls` | [] (web widgets and URL links) |
| `Synoptics:MaxElements` / `MaxDocumentBytes` | 20,000 / 8 MB |
| `Synoptics:Maps:PmTilesPath` | `<Data>/maps/basemap.pmtiles` |

Errors: `synoptics.document.not_found` (reading). Problems of a draft: `synoptics.document.invalid` (arg `reason`), `synoptics.document.too_large`,
`synoptics.document.version_unsupported`, `synoptics.binding.device_missing`, `synoptics.binding.location_missing`,
`synoptics.binding.file_missing`, `synoptics.binding.synoptic_missing`, `synoptics.binding.symbol_missing`,
`synoptics.binding.automation_missing`, `synoptics.binding.property_unknown`, `synoptics.binding.command_invalid`,
`synoptics.expression.invalid`, `synoptics.url.not_allowed`. Warnings: `synoptics.warning.outside_location`,
`synoptics.warning.symbols_overlap`, `synoptics.warning.translation_missing`, `synoptics.warning.symbol_too_small`, `synoptics.warning.slot_empty`,
`synoptics.warning.slot_empty_in_plans`, `synoptics.warning.symbol_in_use`, `synoptics.symbol.not_found`. Later
parts: `synoptics.map.tiles_missing`. Backgrounds: `synoptics.background.unsupported`, `synoptics.background.too_large`.

| EventId | Level | Message |
|---|---|---|
| 3360 | Information | Background {FileId} processed ({Kind}, {Tiles} tiles) in {ElapsedMs} ms |
| 3361 | Warning | Background processing failed: {Error} |
| 3362 | Warning | No thumbnail of background {FileId} |
| 3370 | Debug | Synoptic {Id} migrated v{From} → v{To} on read |

## 14. Tests

| Id | Test |
|---|---|
| SYN-U-001 | Schema validates all element types; rejects unknown fields/types |
| SYN-U-002 | Binding validation: missing devices/locations/files/synoptics → errors for new references, warnings for existing |
| SYN-U-003 | Command bindings validated against type commands and argument schemas |
| SYN-U-004 | Expression check through EXP (syntax, types, cost) |
| SYN-U-005 | URL allow-list |
| SYN-U-006 | Limits: elements count, document size, unique ids, acyclic groups, layers exist |
| SYN-U-007 | Warnings: device outside location, overlaps, missing translations, tiny symbols |
| SYN-U-008 | CFG apply stores document and replaces file references transactionally |
| SYN-U-009 | Thumbnail generation at publish |
| SYN-U-010 | for-location and for-device resolution (deepest location) |
| SYN-U-011 | Out-of-scope device elements stripped for non-configurators |
| SYN-U-012 | Migration v1 fixtures C# (and TS parity in SYN-U-026) |
| SYN-U-013 | Image tiling levels and tile addressing |
| SYN-U-014 | Tile endpoint cache headers and permissions |
| SYN-U-015 | SVG kept vector vs rasterised thresholds |
| SYN-U-016 | DXF inspect layers and conversion with units: with T6.01b |
| SYN-U-017 | Symbol library: standard, package, site symbols listing |
| SYN-U-018 | Smart symbol library object type validation |
| SYN-U-019 | API list filters and thumbnails |
| SYN-U-020 | Rollback restores previous document and references |
| SYN-U-021…025 | Error translations, permissions per endpoint, soft lock behaviour, document read migrations logged once, large document (20,000 elements): validation takes < 24 KB for each element, reads a file used many times once and a device at most three times for each element; < 2 s with `WATCHPOINT_STRICT_TIMING=1` only (TST §4.7) |
| SYN-U-026 | TS migrations parity with shared fixtures |
| SYN-U-027 | Renderer: each element type renders from fixture documents (Konva test canvas snapshot) |
| SYN-U-028 | ElementBoundary isolates a throwing element |
| SYN-U-029 | Appearance engine: state/property/expression rules, first match per channel, defaults |
| SYN-U-030 | Runtime expression errors ignored and flagged |
| SYN-U-031 | LOD thresholds and layer zoom ranges |
| SYN-U-032 | Per-frame coalescing of state updates |
| SYN-U-033 | Blink animation and reduced-motion alternative |
| SYN-U-034 | Deleted device rendering; out-of-scope hidden |
| SYN-U-035 | Spatial index visible set with margin |
| SYN-U-036 | Viewport subscription diffing and debounce (the grace and the limit of one subscription: UIC-U-020, UIC-U-021) |
| SYN-U-037 | > 2,000 visible devices forces zone-only mode with hint |
| SYN-U-038 | Aggregates subscription for zones |
| SYN-U-039 | Sparkline/chart series fetching when visible |
| SYN-U-040 | Click/double-click/context menu behaviours |
| SYN-U-041 | Command button uses CMD flow with confirmations |
| SYN-U-042 | Zone/link navigation and history |
| SYN-U-043 | Keyboard: zoom, pan, tab order (RTL-aware), Enter |
| SYN-U-044 | Search on plan centres and pulses |
| SYN-U-045 | Show on plan from alarm: document choice, centring, zoom, pulse |
| SYN-U-046 | Auto-focus on new Critical alarms option |
| SYN-U-047 | Breadcrumbs and parent navigation |
| SYN-U-048 | Deep links with focus |
| SYN-U-049 | Widgets: alarm list, event list, state counters, clock, text, image |
| SYN-U-050 | Web page widget sandboxed iframe only for allow-listed URLs |
| SYN-U-051 | Video tile widget placeholder when VID unavailable |
| SYN-U-052 | Touch: pinch zoom and long-press |
| SYN-U-053 | Performance: 1,000 symbols open < 1 s (benchmark in Playwright); measured on the schedule and by hand (`tests/e2e/bench/plan`) |
| SYN-U-054 | Performance: 200 updates/s smooth (frame time budget); measured on the schedule and by hand (`tests/e2e/bench/plan`) |
| SYN-U-055 | Memory: 5,000 symbols < 200 MB (desktop benchmark); measured on the schedule and by hand (`tests/e2e/bench/plan`) |
| SYN-U-056…065 | Editor tools: select/marquee, shapes, zone polygon, text, image, link, widget placement; transforms; snapping and guides; align/distribute; z-order; group/lock |
| SYN-U-066…070 | Copy/paste across documents keeps bindings; duplicate; undo/redo; autosave to draft; soft lock read-only mode |
| SYN-U-071…078 | Layers panel; devices panel placed ticks and unplaced filter; drag-and-drop creates bound device elements; multi-drag row; auto-place grid; CSV positions import; place from geo (077, 078: with T6.04) |
| SYN-U-079…085 | Properties forms single/multi selection; appearance rules builder; CEL editor live result; symbols panel; site symbol upload sanitised |
| SYN-U-086…090 | Import wizard: PDF page/DPI via pdf.js, DXF layers (087: with T6.01b), scale by two points, job progress, errors |
| SYN-U-091…095 | Smart symbols: create from selection, parameters, auto-fill from device links, form for remaining slots, library sharing |
| SYN-U-096…098 | Templates: blank, dashboard, building overview generated from REG children |
| SYN-U-099…100 | Simulation mode: overrides and scenarios; nothing sent to server |
| SYN-U-101…105 | Map: element coordinates, markers symbol layer and sprites, zones GeoJSON, camera cone sectors, clustering with aggregated states |
| SYN-U-106…110 | PMTiles endpoint range requests and caching; offline style light/dark; language labels with fallback; attribution |
| SYN-U-111…115 | Map viewport subscriptions; building zone opens linked plan; online source allow-list; map editor placement by drag and geo import; RTL controls |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T6.01 | §4–§6, §13 | SYN-U-001…SYN-U-025 (DXF, SYN-U-016: follow-up T6.01b) |
| T6.02 | §7–§8 | SYN-U-026…SYN-U-055 |
| T6.03 | §9–§11 | SYN-U-056…SYN-U-100 |
| T6.04 | §12 | SYN-U-101…SYN-U-115 |
