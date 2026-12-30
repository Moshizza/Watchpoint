# WEB — Web Client (operation only)

| | |
|---|---|
| Spec id | WEB |
| Projects | `src/ui/apps/web` (Vite app), node hosting in `Watchpoint.Api` (DSK §5 table, `/app/web/`) |
| Milestone | M6 |
| Tasks | T6.08 |
| Design docs | [Web client](../../docs/clients/web-client.md) |

## 1. Purpose and scope

The browser application for **operation only**: the operation packages (UIO, SYN viewer, VID,
reports viewer) built into a separate bundle that does **not contain** configuration code, with
browser-specific authentication, notifications and protections. Served by every node at
`https://<site>/app/web/` (and `/` redirects there).

## 2. Dependencies

`@watchpoint/operation`, `synoptics` (viewer entry only), `video`, `api-client`, `live`, `i18n`,
`ui`, `model`. Must **not** import `@watchpoint/configuration` or `synoptics/editor` (lint rule +
bundle analysis test WEB-U-001).

## 3. Layout

```
src/ui/apps/web/
├── index.html, vite.config.ts (one chunk), operationOnly.ts (no config packages in the bundle), public/ (icon, manifest.webmanifest)
└── src/
    ├── main.tsx, bootstrap.tsx  OperationApp with WebPlatform, browser history under /app/web
    ├── extensions.ts            operation screens of this client
    ├── askWhileDown.ts          asks the node why the live stream is down
    ├── platform/WebPlatform.ts  OperationPlatform implementation (§4)
    ├── auth/CookieTokenStore.ts refresh via HttpOnly cookie, access token in memory
    ├── platform/notifications.ts the browser's notifications (§4)
    └── pauseWhileHidden.ts      what a hidden tab does without (§6)
```

## 4. Platform adapter

| `OperationPlatform` member | Web implementation |
|---|---|
| `kind` | `"web"` |
| `tokenStore` | Access token in memory only; refresh token in an **HttpOnly, Secure, SameSite=Strict cookie** `__Host-wp_rt` set when `clientKind=web` (`refreshToken` is `null` in every answer for web); refresh by `POST /api/v1/auth/refresh` with the cookie + header `X-Watchpoint-Csrf`, whose value the page reads from the cookie `__Host-wp_csrf` (IDN §6.3) |
| `serverProfile()` | Same origin (`location.origin`) |
| `openInNewWindow` | Not provided → UI shows "open in new tab" (`window.open` with `noopener`) for routes |
| `bringToFront` | Not provided; an alarm that would pop up (UIO §9) → browser notification + title flashing while the tab is hidden |
| `showOsNotification` | Notifications API after explicit user opt-in (button beside the alarm sound in the top bar, kept per person as `alarms.browserNotifications`; the browser never asks by itself, and one that blocks them is said); click focuses the tab and navigates to the route. One notification for an alarm; all are taken back at the end of the session and of the page |
| `notifications` | The browser's permission and its question; absent on the desktop, which needs none |
| `playSound` | Web Audio; sounds are **unlocked** by the first user gesture after sign-in (banner "Click to enable alarm sounds" until unlocked); visibility-hidden tabs keep playing |
| `storage` | `localStorage` namespaced per user id (preferences only, never tokens) |

**Tabs.** The tabs of a browser share the cookie, so they are one client: the same `clientInstanceId` (`localStorage`), and one
refresh at a time (`navigator.locks`). The browser gives the lock back when a tab dies; without the API, or after 5 s, a tab
refreshes all the same and the node sorts it out (IDN §6.3). A tab that starts renews the session once, and says that it is connecting
when that takes longer than 300 ms, also while it waits for another tab (#906). The texts of
the packages are waited for 10 s at most: the page starts without them, and they come with a later try. When another person signed in in another tab, the page loads again.
They also have one idle lock (UIO §4.2.1), in `localStorage`.

**External providers** (IDN §9): a button for each on the sign-in page; the sign-in comes back to `/app/web/auth/callback`.

**When the node ends it**: `signedInElsewhere` → sign-in page with one sentence. `networkNotAllowed`, or the same code on any
request → one sentence and *Try again*, which goes on with the session. It stays while the network is refused, and says so when the node
does not answer; when there is no session any more, also after a reload, the sign-in form is there. A lost live stream does not say why, so the page asks
the node every 10 s while it is down. A tab beyond the four live connections of a session (API §8.7) says that
another one must be closed first, and tries every 5 s.

The service side of the session is IDN §6.3 (cookies, rotation, CSRF check, tabs, sign-out). The
cookies need `https`; browsers make an exception for `localhost` (development).

## 5. Features and restrictions

- All operation features of UIO (alarm console, alarm details/procedures, event journal, device
  explorer and pages, commands within rights and client-kind constraints), synoptic viewer
  (plans, maps, dashboards), video live/playback and on-screen PTZ (Gamepad joystick in Chromium
  browsers), reports run/view/download, automation manual start (M8).
- Workspaces: single window — tabs and split views (2 or 4 panels); multi-monitor/undock/kiosk
  are desktop-only (menu items absent). Each panel shows a tab and moves only that one; the panel used last is the active
  tab. Another tab takes the place of the active panel; the place of a closed one goes to a tab that was not on screen, and
  without one there are fewer panels. Only for `kind = web` (`shell/Panels.tsx` of the operation package).
- Address: that of the active tab, so it can be copied, and the browser's back and forward move the tab. Tabs and panels
  are kept beside the address in the browser's history: a reload has them again for the same person; the next one gets
  neither them nor the page.
- No configuration: no side switch; links to configuration pages are not rendered; any direct
  attempt returns 403 `api.client_kind.not_allowed` from the API.
- Responsive layout ≥ 768 px wide (tablets): under 1024 px the navigator and the selection details lie over the content,
  one at a time, and open with their buttons in the top bar (`AppShell`, also in a narrow desktop window). Under 768 px a
  notice says that a larger screen shows more (it names the mobile app when there is one, M10); the console remains usable.
- `manifest.webmanifest` for "install as app" (standalone display) without a service worker (no
  offline caching of an operational UI — avoids stale bundles after upgrades).

## 6. Performance protections (client side)

- Lists virtualised and server-paged (UIC `DataGrid`); live subscriptions only for visible rows
  and viewports (UIC/SYN rules).
- When the tab is hidden for > 60 s: non-alarm subscriptions paused (devices, aggregates,
  events) and resumed with resync on visibility; the alarm subscription stays active (`pause`/`resume`, UIC §5).
- Live client's slow-consumer handling: the hub coalesces for slow connections (API §8); the
  client shows "The connection is slow. Some updates are grouped." for a minute after the node dropped updates
  (`Resync` with the reason `overflow`). Coalescing alone is not reported by the hub.
- A history query of a web session has 15 s instead of 30 s (`History:WebQueryTimeout`, HIS §13). The
  kind is that of the session's token; nothing the request says about itself counts.

## 7. Node-side settings (T6.08)

| Key | Default | Effect |
|---|---|---|
| `Web:Enabled` | true | `/app/web/` served; false → 404, and web sign-in, refresh and every request refused (`identity.client_kind.disabled`) |
| `Web:AllowedNetworks` | [] (all) | CIDRs allowed for web sessions, checked at sign-in, at refresh and on every request with `ck=web` (`identity.web.network_not_allowed`) |
| `Web:SsoOnly` | false | Web sign-in only through OIDC providers; a password is refused before it is looked at (`identity.web.sso_only`), `/system/info` says `webSsoOnly` |
| `Web:MaxSessionsPerUser` | 3 (1–100) | One web session more ends the oldest one of that person |
| `Web:PublicUrl` | null | The address people open, `https://host[:port]` without a path (`http` for the own machine only). The links of notifications lead to `<url>/app/web` unless `Notifications:PublicWebUrl` names another address (NOT §13) |
| `Web:Hsts` | false | HSTS for `Web:PublicUrl`, which must be `https` |

The kind of a client is what the client says it is. So `Web:AllowedNetworks` rules the web client and does not replace the site's firewall: who must
not reach a node at all is kept away by the network.

A wrong value or an unknown key stops the start, as in IDN §7.1.

- **One address** in front of the nodes is the rule for the web client: the cookie of a session belongs to
  one host name. A site that gives each node its own address works too, but whoever changes to another
  node signs in again. The nodes need not know the address in front, except by `Web:PublicUrl`.
- **Networks**: a refused request changes nothing about the session, which goes on when the person is back and
  ends when it would have ended; its live connections are closed with `networkNotAllowed`. The address is that of
  the connection; one that a proxy or load balancer forwards counts only when the request comes from a
  proxy named in `Http:TrustedProxies` (API §4 row 1, the one place for every client). The files under `/app/web/`
  are the same for everybody and are not covered.
- **Sessions per person**: the oldest web session is revoked (`signedInElsewhere`), with an audit entry
  `identity.sessionRevoked` that names both sessions, and the page is told `signedInElsewhere`. Of two sign-ins at the same moment on two
  nodes one session too many may stay, until the next sign-in.
- `/` leads to `/app/web/` when the web client is there (Development: `/app/desktop/`). A path under
  `/app/web/` without a file extension, outside `assets/`, is a page of the app and is answered with `index.html`.

Seats: concurrent web sessions limited by licence (LIC, M7) through `ISessionAdmission`.

CSP for `/app/web/` as DSK §5 plus `connect-src 'self' wss://<host>` and the video signalling
paths (same origin), `media-src 'self' blob:`; no inline scripts. No answer carries
`Access-Control-Allow-Origin`: no other origin may read one.

**HSTS** (`Strict-Transport-Security: max-age=31536000`) only when `Web:Hsts` is on, and only for a request to the host of
`Web:PublicUrl`: a browser that has seen it no longer lets anybody pass a certificate warning, for a year. On a
site with a certificate of its own that not every browser knows, it would lock people out. Switch it
on when every browser trusts the certificate of the public address; the proxy in front must hand on the `Host`.

## 8. Tests

| Id | Test |
|---|---|
| WEB-U-001 | Bundle analysis: no module from `@watchpoint/configuration` or synoptics editor in the build output (rollup stats) |
| WEB-U-002 | Lint rule forbids importing configuration packages in apps/web |
| WEB-U-003 | Cookie token store: access token only in memory; refresh via cookie with CSRF header |
| WEB-U-004 | IDN web cookie mode: `__Host-` cookie attributes, rotation, revocation clears |
| WEB-U-005 | CSRF validation failure → 403 |
| WEB-U-006 | Browser notifications only after opt-in; click navigates |
| WEB-U-007 | Sound unlock banner until a user gesture |
| WEB-U-008 | Critical alarm in hidden tab: notification + title flashing + sound |
| WEB-U-009 | Hidden tab pauses non-alarm subscriptions and resyncs on return |
| WEB-U-010 | Single-window workspaces: tabs and split views; no multi-window actions |
| WEB-U-011 | No side switch or configuration links rendered for configurators |
| WEB-U-012 | Responsive layout at 768 px (tablet) and mobile notice |
| WEB-U-013 | `Web:Enabled=false` → 404 and sign-in refused |
| WEB-U-014 | `Web:AllowedNetworks` enforced at sign-in and per request |
| WEB-U-015 | `Web:SsoOnly` hides local sign-in and refuses password sign-in for web |
| WEB-U-016 | Max sessions per user |
| WEB-U-017 | CSP on `/app/web/`; HSTS only when switched on, and only for the host of `Web:PublicUrl` |
| WEB-U-018 | Web history queries use lower budget (statement timeout 15 s), decided by the kind of the session |
| WEB-U-019 | Deep links with `Web:PublicUrl` |
| WEB-U-020 | Cross-browser smoke (Playwright: Chromium, Firefox, WebKit): sign-in, alarm ack, synoptic open, video tile (Chromium/Firefox) |

**Browsers.** Chrome runs the web scenarios with every pull request, Firefox and WebKit every night (`web-nightly.yml`), all over HTTPS: WebKit takes
the session cookie (`Secure`) only there, also on `localhost`. So Safari can use the web client only when the address people open is `https`.
The WebKit of the runner never lets a page notify; the scenario gives the page that answer itself there, and what follows is tested. That a real Safari
shows the notification is not tested. The Firefox of the runner has no H.264 for WebRTC (a real one loads that part after its start): it shows the video by MSE, which is
tested; WebRTC in a real Firefox is on the list of the [real machines](../tests/real-machines.md).

## 9. Tasks

| Task | Sections | Tests |
|---|---|---|
| T6.08 | all (plus IDN cookie mode and API web query budget) | WEB-U-001…WEB-U-020 |
