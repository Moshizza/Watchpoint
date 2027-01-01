# UIC — UI Core Packages

|             |                                                                                                                     |
| ----------- | ------------------------------------------------------------------------------------------------------------------- |
| Spec id     | UIC                                                                                                                 |
| Packages    | `src/ui/packages/api-client`, `live`, `model`, `i18n`, `ui`, `testing` (all `@watchpoint/*`)                        |
| Milestone   | M0 (workspace skeleton), M1                                                                                         |
| Tasks       | T0.08 (§3), T1.21 (§4–§6), T1.22 (§7–§9)                                                                            |
| Design docs | [Technology stack](../../docs/architecture/technology-stack.md), [Localisation](../../docs/modules/localisation.md) |

## 1. Purpose and scope

Shared TypeScript foundations for the desktop app, the web app and (partly) the mobile app:
typed REST client, live hub client, data stores and hooks, models, translations and right-to-left
support, design system components, test utilities.

Not in scope: feature screens (UIO, UIF), Electron main process (DSK), mobile screens (MOB).

## 2. Dependencies (all MIT unless noted)

| Package         | Key dependencies                                                                                                                                                                                                                  |
| --------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `api-client`    | `openapi-fetch`, generated types from `openapi-typescript`                                                                                                                                                                        |
| `live`          | `@microsoft/signalr`, `@microsoft/signalr-protocol-msgpack`, `zustand`                                                                                                                                                            |
| `model`         | none (types + pure functions); generated document types from `wptypes gen-ts`                                                                                                                                                     |
| `i18n`          | `i18next`, `react-i18next`, `i18next-icu`, `intl-messageformat` (BSD-3)                                                                                                                                                           |
| `ui`            | `react`, `react-dom`, Radix primitives, `tailwindcss` (v4), `class-variance-authority` (Apache-2), `lucide-react` (ISC), `@tanstack/react-table`, `@tanstack/react-virtual`, `@tanstack/react-query`, `react-hook-form`, `sonner` |
| `configuration` | `@xyflow/react`, `@dagrejs/dagre` (both only with the drawing of an automation, AUT §9)                                                                                                                                           |
| `testing`       | `vitest`, `@testing-library/react`, `@testing-library/user-event`, `msw`, `happy-dom`                                                                                                                                             |

## 3. Workspace (T0.08)

```
/package.json, /pnpm-workspace.yaml   workspace root (repository root, T0.01): src/ui, src/ui/packages/*, src/ui/apps/*, src/mobile/*
src/ui/
├── package.json            @watchpoint/ui-workspace (private): shared dev tooling; scripts lint (ESLint + Prettier check),
│                           format, typecheck, test, build; gen:api (T1.21) and gen:types (T0.07/T1.21) are added with their generators
├── tsconfig.base.json      strict, noUncheckedIndexedAccess, exactOptionalPropertyTypes, moduleResolution bundler
├── tsconfig.json           type-checks every package's src/, the tooling files and tests/
├── eslint.config.ts        typescript-eslint strict, react-hooks, jsx-a11y strict, custom rules (§3.1); ESLint 9 (jsx-a11y does not support 10 yet)
├── prettier.config.js
├── vitest.config.ts        `test.projects`: one project per package (packages/*) + the workspace tests (tests/)
├── tailwind/preset.ts      semantic colour names mapped to the design-token CSS variables (§9.1), used with `@config`;
│                           logical properties are enforced by `wp/no-physical-direction-classes` (Tailwind 4 cannot disable core utilities)
├── tests/                  workspace tests (UIC-U-001…003)
└── packages/<name>/        package.json (exports map, "type": "module"), tsconfig.json extending the base, src/, tests next to sources (*.test.ts(x))
    └── eslint-plugin-watchpoint/   the custom rules (§3.1), with lint fixtures in fixtures/
```

Packages are consumed from source (`"exports": { ".": "./src/index.ts" }`); apps bundle them. Packages
have no lint/test scripts of their own: the workspace runs ESLint, Prettier and Vitest once for all.

### 3.1 Custom lint rules (`eslint-plugin-watchpoint`, local package)

| Rule                               | Purpose                                                                                                                                              |
| ---------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| `wp/no-literal-strings`            | JSX text and string props `title`, `aria-label`, `placeholder`, `alt` must come from `t()` (allow-list for symbols like `—`)                         |
| `wp/no-physical-direction-classes` | Forbid Tailwind `ml-`, `mr-`, `pl-`, `pr-`, `left-`, `right-`, `text-left`, `text-right`, `rounded-l-`… (use logical utilities)                      |
| `wp/no-direct-fetch`               | Forbid `fetch(` outside `api-client`                                                                                                                 |
| `wp/shared-parts`                  | Forbid hand-made controls (`<button>`, `<input>`, `<select>`, `<textarea>`, `<table>`, `<dialog>`) outside `ui`: they do not follow the skins (§9.2) |
| `wp/test-id-name`                  | Test names must start with a test id (`UIC-U-012 …`)                                                                                                 |

## 4. REST client (`@watchpoint/api-client`, T1.21)

- Types generated from `openapi/v1.json` (API §5.7) with `openapi-typescript` into
  `src/generated/schema.d.ts` (`pnpm gen:api`); committed; CI checks they are up to date.
- `createApiClient(options)` wraps `openapi-fetch`:

```ts
export interface ApiClientOptions {
  baseUrl: string; // e.g. "https://wp.site.local:8443"
  auth: AuthProvider; // §6
  language: () => string; // sent as Accept-Language for display names
  onUnauthorized?: () => void; // after refresh failed
}
export interface ApiClient {
  GET: Client["GET"];
  POST: Client["POST"];
  PATCH: Client["PATCH"];
  DELETE: Client["DELETE"]; // typed by path
  upload(
    path: string,
    file: Blob,
    onProgress?: (p: number) => void,
  ): Promise<unknown>; // multipart with progress (XHR)
}
```

- Middleware: adds `Authorization`, `Accept-Language`; on 401 `identity.token.expired` → one
  refresh attempt then retry once; generates `Idempotency-Key` (UUID) for operations marked
  idempotent in the OpenAPI document (`x-wp-idempotent`). After `NetworkError` or `pipeline.operation.not_confirmed` the
  same request again within 10 min has the same key, so an action the user repeats is done once.
- Errors: non-2xx with problem details → thrown `ApiError` (`status`, `code`, `messageKey`,
  `args`, `fieldErrors`, `traceId`); network errors → `NetworkError`. A 5xx without a code does not come from a node but
  from something between, e.g. a proxy: its code is `common.no_answer`, and its text does not claim that nothing was done.
- Lists (issue #869): what a choice or a check needs as a whole is read with `readWhole(api, path, query)`, page after page
  (1,000 each) to the end; nobody asks for one page and takes it for all. What can be too long for that is searched on the
  server, and a list of matches that stops before the last one says so (`MoreFound` of the operation package). A journal or
  the versions are read on as somebody asks for more.
- Query hooks: `@watchpoint/api-client/react` exports `useApiQuery(path, params, options)` and
  `useApiMutation(...)` on TanStack Query with query keys `[path, params]`.

## 5. Live client (`@watchpoint/live`, T1.21)

```ts
export interface LiveClientOptions {
  url: string; // `${baseUrl}/hub/v1?v=1`
  auth: AuthProvider;
  onStatus?: (s: LiveStatus) => void; // "connecting" | "connected" | "reconnecting" | "disconnected"
}
export interface LiveClient {
  start(): Promise<void>;
  stop(): Promise<void>;
  subscribe<TItem, TDelta>(
    topic: string,
    filter: unknown,
    handlers: SubscriptionHandlers<TItem, TDelta>,
  ): LiveSubscription;
  pause(topics: readonly string[]): void;
  resume(): void;
  status: LiveStatus;
  serverTimeOffsetMs: number; // from Ping
  outOfOrderResyncs: number; // diagnostics: fresh snapshots asked for after an out-of-order delta
}
export interface SubscriptionHandlers<TItem, TDelta> {
  onSnapshot(items: TItem[], sequence: number, complete: boolean): void;
  onDelta(delta: TDelta, sequence: number): void;
  onResync(reason: string): void;
  onError?(error: ApiError): void;
}
export interface LiveSubscription {
  update(filter: unknown): Promise<void>;
  close(): Promise<void>;
  lastSequence: number;
}
```

Behaviour:

- Uses `HubConnectionBuilder` with MessagePack protocol, automatic reconnect policy (0, 2, 5,
  10, 30 s then every 30 s), `accessTokenFactory` from `AuthProvider`.
- Renews the token on the hub (`RenewToken`) at 80 % of its lifetime; a refresh that did not work is tried again after 2, 5, 10, 30 s, then
  every 30 s, while the session lasts (T1.20f).
- One connection for a session (T1.20e): `start()` for the same session gives a refreshed token to the connection there is
  (`RenewToken`), so an app may call it on every change of the session. Another session replaces the connection and closes
  the one before. After a first connect that failed, `start()` makes a new one.
- `createSessionLive` runs the live client for an app: started with the session, stopped with it, and a first connection that
  failed is tried again every 5 s; until then the status is `disconnected`. `onTooMany` says that the session has the most live
  connections it may have (409, API §8.7).
- `onSlow` says that the node dropped updates of a topic because the connection is too slow (`Resync` with `overflow`).
- `pause(topics)` ends the subscriptions of these topics on the server until `resume()`, also those opened in the meantime:
  `onResync('paused')`, then a fresh snapshot afterwards (WEB §6: a hidden tab).
- On reconnect, re-subscribes every active subscription with `ResumeFrom = lastSequence`.
- Ignores deltas with sequence ≤ the last snapshot; one ≤ the last applied delta was overtaken, so the client subscribes
  again for a fresh snapshot, with a back-off (API §8.4, T1.25d). Applies snapshot chunks in order; on `Resync`,
  clears local state and waits for the new snapshot.
- `Closing` reasons: `sessionRevoked`/`signedInElsewhere`/`networkNotAllowed`/`maintenance` → stop reconnecting and notify the app
  (sign-out or maintenance screen); `tokenExpired` → refresh then reconnect; `overloaded`/
  `shutdown` → reconnect with back-off.

### 5.1 Device state store

```ts
// Ref-counted, viewport-friendly subscription manager on top of LiveClient.
export function useDeviceStates(
  ids: readonly string[],
): ReadonlyMap<string, DeviceStateView>;
export function useDeviceState(
  id: string | undefined,
): DeviceStateView | undefined;
export function useAggregates(
  scopes: readonly AggregateScope[],
): ReadonlyMap<string, AggregateCounts>;
```

- A Zustand store holds `Map<deviceId, DeviceStateView>`; components register interest; the
  manager **debounces** interest changes (100 ms) and maintains `devices` subscriptions in chunks
  of ≤ 2,000 ids (updates via `UpdateSubscription`), unsubscribing ids no longer needed after 5 s
  (so quick navigation back does not resubscribe).
- Deltas applied immutably per device; updates batched per animation frame
  (`requestAnimationFrame`) to avoid re-rendering on every message.
- `DeviceStateView` adds client-side helpers: `effectiveQuality(path)`, `overall`, `isStale`.

## 6. Authentication provider

```ts
export interface AuthProvider {
  getAccessToken(): Promise<string | undefined>; // refreshes if expiring within 60 s
  refresh(): Promise<boolean>;
  resume(): Promise<boolean>; // the start of the app: goes on with the session of before
  signIn(login: string, password: string): Promise<SignInResult>;
  signOut(): Promise<void>;
  session: SessionInfo | undefined; // user, session id, client kind, expiry
  subscribe(listener: (s: SessionInfo | undefined) => void): () => void;
}
export interface PlatformTokenStore {
  // provided by the app
  csrfToken?(): string | undefined; // web: value of the readable cookie (IDN §6.3); undefined: no session
  loadRefreshToken(): Promise<string | undefined>; // desktop: OS keychain via IPC; web: undefined (cookie)
  saveRefreshToken(token: string | undefined): Promise<void>;
}
export function createAuthProvider(
  api: ApiClient,
  store: PlatformTokenStore,
  client: ClientDescriptor,
): AuthProvider;
```

- Access tokens live **only in memory**. Refreshes are single-flight (concurrent callers share one
  request). Refresh failure → session cleared, `onUnauthorized`.
- `ClientDescriptor`: `{ kind: "desktop" | "web" | "mobile", clientInstanceId, appVersion, workstationId?, workstationName? }`;
  `clientInstanceId` generated once and persisted by the platform.

## 7. Models (`@watchpoint/model`)

- Generated document types (`wptypes gen-ts`) for capabilities and device types.
- API DTO aliases (re-exported from `api-client` generated schema) with friendly names:
  `Device`, `Server`, `Location`, `Tag`, `DeviceState`, `PropertyState`, `WpValue`…
- Pure helpers (unit-tested): `parseWpValue`, `formatWpValue(value, property, locale)` (units,
  decimals, enums via translations), `overallStateOrder`, `worstState(states)`,
  `locationPathNames(location, tree, culture)`, `displayName(entity, culture)`,
  `isConfigurationPermission(code)`.

### 7.1 Implementation notes (T1.21)

- **Auth** (§6) lives in `@watchpoint/api-client` (`createAuthProvider`, `createApiWithAuth` builds the client and the provider together, since each needs the other). It adds `verifyMfa`, `beginMfaEnrolment` with `completeMfaEnrolment`, and `changePassword` to finish the `mfa`, `mfaEnrolment` and `changePassword` sign-in outcomes. The refresh token is persisted through `PlatformTokenStore` for `desktop` and `mobile` clients only; the web client never has it: it refreshes with its cookie and the value of `csrfToken` in `X-Watchpoint-Csrf`, and once more after 250 ms when another tab was first (`identity.refresh.superseded`), or up to four times more when the value did not fit the cookie any more (`identity.csrf.invalid`, IDN §6.3). Only an answer that says no signs out. No answer (also none within 30 s), 408, 429, 5xx (e.g. the node cannot reach the database, IDN §6.2) and `superseded` keep the session: the access token still opens the operation side until it ends, and the refresh is tried again. `resume()` is for the start of the app: after `superseded` it asks again every 2 s for 12 s (IDN §6.3).
- **Generated API types** come from `scripts/gen-api.mjs` (`pnpm gen:api`): `src/generated/schema.d.ts` (openapi-typescript) and `src/generated/idempotent.ts` (operations marked `x-wp-idempotent`). The server marks the endpoints with `.Idempotent()` or `.Repeatable()` (API §5.5).
- The OpenAPI document describes request bodies only (responses are "OK" without a schema), so the entity DTOs of `@watchpoint/model` (`Location`, `Device`, `Server`, `Tag`, `DeviceState`…) are written by hand after the registry and state contracts; the type documents come from `pnpm gen:types` (`wptypes gen-ts`) into `packages/model/src/generated/`.
- **Live wire format**: hub messages are MessagePack maps with PascalCase names (`SubscriptionId`, `Chunk`, `ItemsMsgPack`…); the items inside `ItemsMsgPack` are positional arrays (`[Key(n)]` records) decoded by `@watchpoint/live` (`decode.ts`). `onClosing` in `LiveClientOptions` receives the terminal reasons (`sessionRevoked`, `maintenance`).
- `useDeviceStates` / `useAggregates` need a `DeviceStateProvider` (a manager created with `createDeviceStateManager`); `useApiQuery` needs an `ApiClientProvider`.

## 8. Internationalisation (`@watchpoint/i18n`, T1.22)

### 8.1 Bundles and namespaces

| Source                        | Namespace                 | Location                                                                                                                                                                                                                                                                                                                      |
| ----------------------------- | ------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Application strings           | `app`, `errors`, `common` | `packages/i18n/locales/<culture>/<ns>.json` (bundled)                                                                                                                                                                                                                                                                         |
| Types, capabilities, packages | `types`                   | fetched from `GET /api/v1/i18n/types/<culture>` (ETag-cached in memory and IndexedDB); a fetch that fails is tried again after 2 s, then at doubling intervals up to 60 s, and the screen redraws when it arrives. A package text that is missing reads the bundle again (at most every 30 s): a node may get a package later |

Keys: lowercase dotted (`app.devices.list.title`); ICU MessageFormat via `i18next-icu`.

### 8.2 API

```ts
export function initI18n(options: {
  culture: string;
  fetchTypesBundle: (culture: string) => Promise<object>;
}): Promise<i18n>;
export function useT(
  ns?: string,
): (key: string, args?: Record<string, unknown>) => string;
export function textArguments(key: string, ns?: string): readonly string[]; // the arguments that the text of a key names
export function setReaderTimeZone(
  timeZone: string | undefined,
  own?: string,
): void; // undefined → the zone of the browser
export function useCulture(): {
  culture: string;
  dir: "ltr" | "rtl";
  setCulture(c: string): Promise<void>;
};
export function translateError(
  e: ApiError | NetworkError,
  t: TFunction,
): { title: string; fields: Record<string, string> };
export function formatDateTime(
  d: Date | string,
  opts: {
    culture: string;
    timeZone: string;
    style?: "short" | "medium" | "long";
  },
): string;
export function formatNumber(
  n: number,
  opts: { culture: string; unit?: string; decimals?: number },
): string;
export function formatDuration(iso: string, culture: string): string; // "PT1H30M" → "1 h 30 min" / localised
```

- Supported cultures from `/system/info`; default from user profile, else browser/OS.
- `setCulture` loads bundles, sets `document.documentElement.lang` and `dir`; components never
  read `dir` themselves except through `useCulture` (e.g. icon mirroring).
- Digits: Western digits by default for `ar` (`numberingSystem: "latn"`), user option `arab`.
- Missing key → in development shows `⟦key⟧` and logs once; in production falls back to `en`.
- Bidi: `bidiIsolate(text)` wraps interpolated user content in Unicode FSI/PDI; the ICU formatter is
  configured to isolate all arguments by default. An argument that only chooses the wording (`{reason, select, …}`) arrives as it is.
- A time among the arguments (ISO 8601 with its offset, K §5.4) is shown in the language of the reader and in the zone of
  `setReaderTimeZone`, by `useT` and by `translateError`; no screen formats the times of an error itself. Only a text that is
  such a time as a whole counts. The shell sets the zone in which the side on screen shows its other times: the site's on the
  operation side (UIO §7), the person's on a side with `timesOf: 'person'` (configuration). Without the shell it is the browser's.
  When that zone is not the reader's own (the profile's, else the browser's), its short name stands beside the time: `6:30 PM (EDT)`.
- **Pseudo-locales** (development and tests): `en-XA` (accented, +40 % length), `ar-XB` (RTL
  mirrored pseudo).

## 9. Design system (`@watchpoint/ui`, T1.22)

### 9.1 Tokens

The look of the product is a **skin** in a **theme**. The skin (Stone, Ocean, Beacon, Dawn; Dawn is the standard) is one for the site; the
theme (dark — default for control rooms —, light, high contrast) is each user's choice. Both are CSS variables on the page, so they change
without a reload.

- A skin is **data only**, in `packages/ui/src/skins.json`: colours for dark and light, ground, shadow, blur, corners, font, density and how
  a state is written in a list (`plain`, `tinted`, `filled`). There is no layout, no component and no condition per skin, and nothing asks
  which skin is active.
- The colours of states and priorities (`signals`) are the same in every skin. High contrast has its own colours, the same for all skins,
  without shadow, blur or see-through areas; it keeps the font, corners and density of the skin.
- `applyTheme(theme, element?, skin?)` sets the variables, `data-theme` and `data-skin`; without a skin the element keeps the one it has.
  `themeOf(theme, skin)` gives the variables, for a drawing that needs other ones than its page (SYN §7: a white sheet takes the light theme
  of the same skin).
- The site names its skin in its configuration (`registry.site`, CFG §5); the clients read it from `GET /system/info` (`appearance`, API §6),
  also before the sign-in. No message says that it changed: `SiteLook` (`operation`) reads it every 60 s and when the window gets the focus
  (the browser of whoever publishes reads it at once, UIF §5.1), but not on a reconnect, when every client comes back at the same moment
  (UIO §6.1). `applySkin(skin)` changes the page without a reload; an unknown name gives the standard. Each client keeps the last name
  (`wp.skin` in the platform's storage) and starts with it, so that the page does not change its look at every start.
- **Colours of the site** (#937, `colours.ts`): 19 names, for dark and for light, chosen for the site on top of its skin (REG §4): the areas `ground`,
  `side`, `bar`, `list`, `panel`, and one colour per state and priority. Text, accent, buttons and borders stay those of the skin, signs and words
  too. From one colour come its variants: `-fill` is the colour with black or white on it, `-bg` a tint, `-fg` the colour moved towards the text
  until it reads everywhere. `themeOf` and `applyTheme` take them; high contrast ignores them. `poorColours` says what could not be read,
  `nearestColour` what can be used instead, `alikeColours` which states look nearly alike, also to people who see no red, green or blue.
  A colour that cannot be used under the skin is never shown: the one of the skin stands in (`usableColours`). Each client keeps them with the
  name of the skin (`wp.colours`).
- An app imports `@watchpoint/ui/skins.css`: the fonts, digits of one width, and opaque areas for `prefers-reduced-transparency`.

| Token group    | Variables                                                                                                                                                                                                                                                                                                                                        |
| -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Surfaces       | `--wp-bg`, `--wp-surface`, `--wp-surface-raised`, `--wp-selected`; `--wp-ground` (behind everything, may be a gradient); `--wp-frame` and `--wp-menu` (may be see-through), `--wp-frame-border`; `--wp-side`, `--wp-bar`, `--wp-list`, `--wp-panel`, the areas of the screen, a frame unless the site has a colour for them; `--wp-blur` (menus and popups only, never over or beside live video)                                                                            |
| Lines          | `--wp-border` (decoration), `--wp-control` (border of a control)                                                                                                                                                                                                                                                                                 |
| Text           | `--wp-text`, `--wp-text-muted`, `--wp-text-inverse`                                                                                                                                                                                                                                                                                              |
| Accent         | `--wp-accent`, `--wp-accent-fg`: links, focus rings and outlines; `--wp-primary`, `--wp-primary-fg`: the main button                                                                                                                                                                                                                             |
| States         | `--wp-state-alarm`, `-fault`, `-warning`, `-normal-active`, `-normal`, `-maintenance`, `-disabled`, `-offline`, `-unknown`: the colour of signs; with `-bg` and `-fg` a tinted area and its text; with `-fill` and `-on` an area in the full colour and what is on it; with `-chip-bg` and `-chip-fg` the state in a list, as the skin writes it |
| Priority bands | `--wp-prio-critical`, `-high`, `-medium`, `-low`, `-info`, with the same variants                                                                                                                                                                                                                                                                |
| Shape          | `--wp-radius-small`, `-control`, `-button`, `-card`, `-chip`; `--wp-shadow`, `--wp-shadow-over`; `--wp-row`, `--wp-gap`; `--wp-font`                                                                                                                                                                                                             |

The Tailwind preset maps the usual class names to them (`rounded`, `rounded-lg`, `shadow-lg`, `font-sans`), so they follow the skin.

Contrast, checked by test for every skin and theme on every ground (`bg`, `surface`, `surface-raised`, `selected`, the ground with its glows,
the see-through frame and menu over the worst of them): text, `-fg` and accent ≥ 4.5:1, signs and borders of controls ≥ 3:1, `-on` on `-fill` ≥ 4.5:1.

Fonts are in the bundle (OFL-1.1): Inter, Noto Sans and Noto Sans Arabic; only those in use are loaded. Beside Inter the Arabic letters are
drawn at 108 %, which fits its height.

### 9.2 Components (M1 set)

| Component                                                                                                                                                                                                                                                                                                              | Behaviour highlights                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `AppShell`                                                                                                                                                                                                                                                                                                             | Start side over the whole height (brand and navigator), top bar, main area, context panel (end side), dockable bottom panel slot; the main content and the bottom panel (2/5 of the height) scroll separately, so a long list never pushes the panel out of view; mirrors in RTL                                                                                                                                                             |
| `DataGrid<T>`                                                                                                                                                                                                                                                                                                          | TanStack Table 9 (callers type columns as `DataGridColumn<T>` from `ui`) + Virtual; server-side paging via cursors (`useInfiniteQuery`), column visibility, sorting (by the server: `onSortingChange`; of a completely loaded list in the user's language: `sortRows`; without either no header is sortable; a sortable header holds a button and `aria-sort`), resizing, keyboard navigation, selection, sticky header; 100,000 rows smooth |
| `VirtualTree<T>`                                                                                                                                                                                                                                                                                                       | Lazy children, virtualised, keyboard (arrows, Home/End, type-ahead), expand state, badges slot, RTL arrows                                                                                                                                                                                                                                                                                                                                   |
| `StateBadge`, `StateDot`                                                                                                                                                                                                                                                                                               | Overall state with colour **and** icon and text (accessibility); each state has a form of its own, the same as on a plan, so it is known without colour; written as the skin says (coloured text, tint, full colour); `normal` is quiet in every skin                                                                                                                                                                                        |
| `PriorityBadge`                                                                                                                                                                                                                                                                                                        | Four rising bars and the word; a fault has a cross, so it is not taken for "high", which has the same colour                                                                                                                                                                                                                                                                                                                                 |
| `Button`, `IconButton`, `Field`, `TextInput`, `PasswordInput`, `TextArea`, `Select`, `ListBox`, `FileInput`, `ColorInput`, `Slider`, `Checkbox`, `Radio`, `PictureRadio`, `RadioGroup`, `Switch`, `Segmented`, `Tabs`, `Table`, `Card`, `Badge`, `Message`, `Empty`, `Loading`, `Dialog`, `Menu`, `Popover`, `Tooltip` | The controls of every page; which one when: `packages/ui/README.md`. Choices, lists and files are the browser's own controls, drawn in the colours of the skin; tabs and popups are Radix. An error is orange, never red: red belongs to alarms                                                                                                                                                                                              |
| `DeviceIcon`                                                                                                                                                                                                                                                                                                           | Type icon (Lucide or `wp-*` custom SVG set)                                                                                                                                                                                                                                                                                                                                                                                                  |
| `PropertyValue`                                                                                                                                                                                                                                                                                                        | Formats a property with unit, enum label, quality marker (stale = grey + clock icon + tooltip with last seen)                                                                                                                                                                                                                                                                                                                                |
| `SchemaForm`                                                                                                                                                                                                                                                                                                           | Renders a parameter schema (SCM §4.4): field types, `x-wp-ui` groups/advanced/visibleWhen, validation messages from field errors, secret fields (write-only "•••• (set)" + replace); `renderWidget` lets the caller draw a field's input (UIF §7.2)                                                                                                                                                                                          |
| `EntityPicker`                                                                                                                                                                                                                                                                                                         | Searchable picker for devices/servers/locations/users with filters from `entityRef`                                                                                                                                                                                                                                                                                                                                                          |
| `DurationInput`, `DateTimeInput` (time-zone aware), `LocalizedNameInput` (default + translations)                                                                                                                                                                                                                      |
| `ErrorView`, `ProblemToast`                                                                                                                                                                                                                                                                                            | Render `ApiError` with `translateError`; trace id copy button                                                                                                                                                                                                                                                                                                                                                                                |
| `CopyText`                                                                                                                                                                                                                                                                                                             | A text with a button that copies it; where the browser has no clipboard (a page without HTTPS) or refuses, it selects the text and says so. `copyText` where the text is not shown                                                                                                                                                                                                                                                           |
| `ConnectionBanner`                                                                                                                                                                                                                                                                                                     | Live status: red banner when disconnected with "last update at …"                                                                                                                                                                                                                                                                                                                                                                            |
| `ConfirmDialog`                                                                                                                                                                                                                                                                                                        | Used by commands (M2) and destructive actions; these have a warning sign, not a red button                                                                                                                                                                                                                                                                                                                                                   |
| `Toaster`                                                                                                                                                                                                                                                                                                              | `sonner`                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `QrCode`                                                                                                                                                                                                                                                                                                               | A code to scan with a phone, drawn on the machine (`qrcode.react`): black on white in every theme, no style of its own, so a strict content policy allows it                                                                                                                                                                                                                                                                                 |

All components: keyboard accessible, `aria-*` labels from translations, visible focus,
`prefers-reduced-motion` respected.

Pages have no controls of their own: the lint rule `wp/shared-parts` (§3.1) refuses `<button>`, `<input>`, `<select>`, `<textarea>`, `<table>`
and `<dialog>` outside `@watchpoint/ui`, without exception.

### 9.3 Showcase

`src/ui/apps/showcase` shows every shared part on one page, in the skin, theme and language of its address. It is for development and never
shipped. Its tests (`pnpm --filter @watchpoint/showcase pictures`, in the UI job of CI) compare pictures of every skin and theme, left to right
and right to left, and check once for all pages: names and contrast (axe), the keyboard, the focus ring, dialogs, 200 % zoom.

## 10. Test utilities (`@watchpoint/testing`)

- `FakeLiveHub`: in-memory implementation of the hub protocol (snapshot/delta/resync/closing)
  injectable into `LiveClient` via a transport option, to test stores and components without a
  server.
- `expectNoUntranslatedText(container)`: fails on the mark of a missing text.

## 11. Tests

| Id        | Package    | Test                                                                                                                                                                                                                            |
| --------- | ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| UIC-U-001 | workspace  | TypeScript strict build of all packages succeeds                                                                                                                                                                                |
| UIC-U-002 | workspace  | Lint rules: fixture files trigger each custom rule (no-literal-strings, physical direction classes, direct fetch, test id names)                                                                                                |
| UIC-U-003 | workspace  | Vitest workspace runs every package's tests                                                                                                                                                                                     |
| UIC-U-004 | api-client | Generated types up to date (generation produces no diff)                                                                                                                                                                        |
| UIC-U-005 | api-client | Authorization and Accept-Language headers added                                                                                                                                                                                 |
| UIC-U-006 | api-client | 401 expired → single refresh and retry; second 401 → onUnauthorized                                                                                                                                                             |
| UIC-U-007 | api-client | Concurrent 401s share one refresh                                                                                                                                                                                               |
| UIC-U-008 | api-client | Problem details → ApiError with field errors                                                                                                                                                                                    |
| UIC-U-009 | api-client | Network failure → NetworkError                                                                                                                                                                                                  |
| UIC-U-010 | api-client | Idempotency-Key generated for idempotent operations, reused on retry                                                                                                                                                            |
| UIC-U-011 | api-client | Upload reports progress                                                                                                                                                                                                         |
| UIC-U-012 | live       | Subscribe receives chunked snapshot in order, `complete` on last chunk                                                                                                                                                          |
| UIC-U-013 | live       | Deltas with sequence ≤ last ignored (their content is never applied)                                                                                                                                                            |
| UIC-U-014 | live       | Reconnect resubscribes with ResumeFrom                                                                                                                                                                                          |
| UIC-U-015 | live       | Resync clears subscription state                                                                                                                                                                                                |
| UIC-U-016 | live       | Closing sessionRevoked stops reconnecting and notifies                                                                                                                                                                          |
| UIC-U-017 | live       | Closing tokenExpired → refresh then reconnect                                                                                                                                                                                   |
| UIC-U-018 | live       | RenewToken at 80 % lifetime (fake timers)                                                                                                                                                                                       |
| UIC-U-019 | live       | Server time offset computed from Ping                                                                                                                                                                                           |
| UIC-U-020 | live       | `useDeviceStates` debounces interest and chunks subscriptions ≤ 2,000 ids                                                                                                                                                       |
| UIC-U-021 | live       | Ids no longer needed unsubscribed after 5 s grace                                                                                                                                                                               |
| UIC-U-022 | live       | Updates batched per animation frame (100 deltas → 1 render)                                                                                                                                                                     |
| UIC-U-023 | live       | `useAggregates` subscribes and updates counts                                                                                                                                                                                   |
| UIC-U-024 | auth       | Access token kept in memory only (no localStorage/sessionStorage writes)                                                                                                                                                        |
| UIC-U-025 | auth       | Refresh token persisted through PlatformTokenStore (desktop) / not persisted (web)                                                                                                                                              |
| UIC-U-026 | auth       | Sign-in handles `next: mfa` and `next: changePassword` outcomes                                                                                                                                                                 |
| UIC-U-027 | auth       | Sign-out clears session and calls API                                                                                                                                                                                           |
| UIC-U-028 | model      | `formatWpValue` for every value kind incl. units and enum labels                                                                                                                                                                |
| UIC-U-029 | model      | `worstState` ordering                                                                                                                                                                                                           |
| UIC-U-030 | model      | `displayName` resolution with translations fallback                                                                                                                                                                             |
| UIC-U-031 | i18n       | Culture switch sets `lang` and `dir` (ar → rtl)                                                                                                                                                                                 |
| UIC-U-032 | i18n       | ICU plurals in en/fr/ar (ar has 6 plural forms: zero, one, two, few, many, other)                                                                                                                                               |
| UIC-U-033 | i18n       | Missing key: dev marker, prod fallback to en                                                                                                                                                                                    |
| UIC-U-034 | i18n       | Types bundle fetched and cached by ETag                                                                                                                                                                                         |
| UIC-U-035 | i18n       | `translateError` uses `errors.<code>` with args and field messages                                                                                                                                                              |
| UIC-U-036 | i18n       | Arguments bidi-isolated by default                                                                                                                                                                                              |
| UIC-U-037 | i18n       | Date formatting in site vs user time zone                                                                                                                                                                                       |
| UIC-U-038 | i18n       | Number formatting: Western digits default for ar; `arab` option                                                                                                                                                                 |
| UIC-U-039 | i18n       | Duration formatting localised                                                                                                                                                                                                   |
| UIC-U-040 | i18n       | Pseudo-locales render without untranslated text in UIC components                                                                                                                                                               |
| UIC-U-041 | i18n       | Every key used in code exists in en, fr, ar (static extraction check)                                                                                                                                                           |
| UIC-U-042 | ui         | State tokens contrast ≥ 4.5:1 in all themes (computed)                                                                                                                                                                          |
| UIC-U-043 | ui         | AppShell mirrors navigator/context panel sides in RTL                                                                                                                                                                           |
| UIC-U-044 | ui         | DataGrid renders 100,000 rows virtualised (< 200 DOM rows)                                                                                                                                                                      |
| UIC-U-045 | ui         | DataGrid infinite loading with cursors                                                                                                                                                                                          |
| UIC-U-046 | ui         | DataGrid keyboard navigation and selection                                                                                                                                                                                      |
| UIC-U-047 | ui         | VirtualTree lazy loading, keyboard, type-ahead                                                                                                                                                                                  |
| UIC-U-048 | ui         | VirtualTree arrow keys swap meaning in RTL                                                                                                                                                                                      |
| UIC-U-049 | ui         | StateBadge shows icon and text, not colour only                                                                                                                                                                                 |
| UIC-U-050 | ui         | PropertyValue stale marker and tooltip                                                                                                                                                                                          |
| UIC-U-051 | ui         | SchemaForm renders each field type and default values                                                                                                                                                                           |
| UIC-U-052 | ui         | SchemaForm visibleWhen, groups, advanced section                                                                                                                                                                                |
| UIC-U-053 | ui         | SchemaForm maps field errors by JSON pointer                                                                                                                                                                                    |
| UIC-U-054 | ui         | SchemaForm secret field write-only behaviour                                                                                                                                                                                    |
| UIC-U-055 | ui         | EntityPicker filters by entityRef constraints                                                                                                                                                                                   |
| UIC-U-056 | ui         | LocalizedNameInput edits default and translations                                                                                                                                                                               |
| UIC-U-057 | ui         | DateTimeInput time zone aware around DST                                                                                                                                                                                        |
| UIC-U-058 | ui         | ErrorView shows translated title and trace id                                                                                                                                                                                   |
| UIC-U-059 | ui         | ConnectionBanner states                                                                                                                                                                                                         |
| UIC-U-060 | ui         | Accessibility: axe-core checks on component stories (no serious violations)                                                                                                                                                     |
| UIC-U-061 | i18n       | Server `types` bundle loaded at start (and `en` as fallback) and on culture change, once per culture (T1.25)                                                                                                                    |
| UIC-U-062 | model      | `unitSymbol`: UCUM codes of MOD §5.3 as symbols (`Cel` → °C), free text kept (T1.25)                                                                                                                                            |
| UIC-U-063 | live       | Deltas out of order: a burst gives one Subscribe without ResumeFrom, the shown state stays until the snapshot; growing intervals per subscription; repeated when it fails; a delta the snapshot holds asks for nothing (T1.25d) |
| UIC-U-064 | live       | `Resync("common.forbidden")` is reported as `common.forbidden` and the topic is not asked for again (API §8.6)                                                                                                                  |
| UIC-U-065 | ui         | DataGrid header sort cycle, column widths and reported selection (T0.32)                                                                                                                                                        |
| UIC-U-066 | ui         | DataGrid headers sort only where the sorting is handled, also by keyboard (T3.11c)                                                                                                                                              |

## 12. Tasks

| Task   | Sections                                   | Tests                |
| ------ | ------------------------------------------ | -------------------- |
| T0.08  | §3                                         | UIC-U-001…UIC-U-003  |
| T1.21  | §4, §5, §6, §7                             | UIC-U-004…UIC-U-030  |
| T1.22  | §8, §9, §10                                | UIC-U-031…UIC-U-060  |
| T1.25  | §8 (types bundle on culture change), units | UIC-U-061, UIC-U-062 |
| T1.25d | §5 (out-of-order deltas, API §8.4)         | UIC-U-063            |
| T0.32  | §9 (`DataGrid` on TanStack Table 9)        | UIC-U-065            |
| T3.11c | §9 (`DataGrid` sorting)                    | UIC-U-066            |
