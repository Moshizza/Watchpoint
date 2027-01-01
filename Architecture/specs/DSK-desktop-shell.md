# DSK — Desktop Shell (Electron)

| | |
|---|---|
| Spec id | DSK |
| Projects | `src/ui/apps/desktop` (Electron shell), `src/ui/apps/desktop-ui` (UI bundle served by the node), node-side hosting in `Watchpoint.Api` (§5) |
| Milestone | M1 (part 1), M2 (part 2), M3 (part 3); installers and shell updates in DEP (M11) |
| Tasks | T1.24 (§4–§8), T2.17 (§9–§10), T3.16 (§11–§12) |
| Design docs | [Desktop client](../../docs/clients/desktop-client.md), [Technology stack §2.4](../../docs/architecture/technology-stack.md#24-why-electron-for-the-desktop-client-and-not-tauri-or-a-native-ui-toolkit) |

## 1. Purpose and scope

The desktop client for Windows, Linux and macOS: a **thin, hardened Electron shell** that
connects to a Watchpoint site and displays the **desktop UI bundle served by the node**
(operation + configuration side), adding what a browser cannot do: secure token storage,
certificate pinning per site, several windows across monitors, bringing alarms to the front, OS
notifications, workstation identity, kiosk mode.

### 1.1 Key decision: the UI comes from the node

The shell does **not** embed the application UI. It loads `https://<node>/app/desktop/`. Reasons:

- the UI always has exactly the node's version (no client/server compatibility matrix; clients
  "update" when the node is upgraded);
- one build of the UI per release, served to every workstation;
- the API needs no CORS (same origin).

The shell itself changes rarely (security fixes, Electron upgrades) and is updated separately
(DEP). It embeds only **local pages** (`app://local/…`): site profiles, certificate trust prompt,
connection error page, about.

Security consequences handled in §6: the remote origin is pinned per profile, the preload bridge
is minimal and checks the sender origin, navigation outside the site origin is blocked.

## 2. Dependencies (all MIT)

Electron (latest stable, pinned), `electron-vite` (build), `electron-builder` (packaging, DEP),
`electron-log`, `bonjour-service` (part 2, site discovery browser), `zod` (IPC argument validation). Node
side of discovery (part 2): `Makaretu.Dns.New` (MIT, no dependencies; DNS message format only). The desktop UI bundle
uses `@watchpoint/operation` and (M3) `@watchpoint/configuration`.

## 3. Project layout

```
src/ui/apps/desktop/                       Electron shell
├── electron.vite.config.ts
├── src/main/
│   ├── main.ts                            app lifecycle, single-instance lock
│   ├── profiles/ProfileStore.ts           site profiles (userData/profiles.json)
│   ├── trust/TrustManager.ts              certificate pinning per profile, trust prompt
│   ├── tokens/TokenVault.ts               safeStorage-encrypted refresh tokens
│   ├── windows/WindowManager.ts           main window (M1); additional windows, monitors, bounds (M2)
│   ├── security/Hardening.ts              session permissions, navigation guards, CSP for local pages
│   ├── ipc/Bridge.ts                      IPC handlers with origin checks and zod validation
│   ├── notify/Notifications.ts            (M2)
│   ├── sound/SoundLeader.ts               (M2)
│   ├── discovery/MdnsBrowser.ts           (M2)
│   ├── workstation/                       (M3) csr.ts + der.ts (key, PKCS#10), Workstation.ts (store, enrolment), DesktopSignIn.ts (mTLS sign-in)
│   └── kiosk/Kiosk.ts                     (M3)
├── src/preload/preload.ts                 contextBridge.exposeInMainWorld("watchpointDesktop", …)
└── src/local/                             local pages: profiles.html, trust.html, offline.html, about.html, kiosk-exit.html (small React app from the shared parts of
                                           `@watchpoint/ui`, in the standard skin, dark: no site is open, so none has chosen a look)

src/ui/apps/desktop-ui/                    the UI bundle served by the node at /app/desktop/
├── index.html, src/main.tsx               mounts OperationApp (+ configuration side from M3) with the desktop platform adapter
└── src/platform/DesktopPlatform.ts        implements OperationPlatform through window.watchpointDesktop
```

## 4. Site profiles and start-up (part 1)

### 4.1 Profiles

```ts
interface SiteProfile {
  id: string;                    // uuid
  name: string;                  // user label, default = site name from /system/info
  urls: string[];                // node base URLs in priority order, e.g. ["https://wp1.site.local:8443", "https://wp2.site.local:8443"]
  caFingerprintSha256?: string;  // pinned site CA (SEC §7) or undefined when the site uses a publicly trusted / enterprise certificate
  caCertificatePem?: string;     // the accepted site CA itself (public), to complete chains whose server omits the root; used only if its own fingerprint equals the pin
  trustMode: "pinnedCa" | "system";
  lastUsedAt?: string;
  lastLogin?: string;            // convenience only
}
```

Stored in `userData/profiles.json` (no secrets; written atomically, mode 0600). Command-line / policy file can pre-provision
profiles: `--profile-file=<path>` or `C:\ProgramData\Watchpoint\desktop-profiles.json`
(Windows) / `/etc/watchpoint/desktop-profiles.json` (Linux) / `/Library/Application
Support/Watchpoint/desktop-profiles.json` (macOS), merged read-only (mass deployment).

### 4.2 Start-up flow

1. Single-instance lock (a second launch focuses the existing window; `--new-instance` allowed
   for kiosk multi-screen setups).
2. If no profile → local page `profiles.html` (add site: URL; the shell fetches
   `GET /api/v1/system/info` and `GET /api/v1/system/ca` and starts the trust flow §4.3).
3. With a profile: try `urls` in order (`GET /api/v1/system/info`, timeout 5 s each); first
   success → load `https://<url>/app/desktop/?profile=<id>` in the main window.
4. All unreachable → `offline.html` with retry (automatic every 10 s) and profile switch.
5. When the loaded UI loses the node (live status disconnected for > 30 s and REST failing),
   the UI asks the shell (`bridge.failover()`) to try the next URL; the shell reloads the UI on
   the reachable node, keeping the session (refresh token) — CLU makes sessions valid on all
   nodes.

### 4.3 Certificate trust

- `session.defaultSession.setCertificateVerifyProc` is installed **once** and applies per
  hostname of the active profile:
  - `trustMode = system`: Chromium's default verification result is used unchanged;
  - `trustMode = pinnedCa`: the chain presented must end in a CA whose SHA-256 fingerprint equals
    `caFingerprintSha256` and the leaf must be valid for the host and time; otherwise rejected.
- First connection to a site with an untrusted certificate: the shell fetches the CA via
  `/system/ca` **over that same untrusted connection**, and shows `trust.html` with the
  fingerprint (formatted in groups of 4 hex), site name and instructions to compare it with the
  fingerprint shown on the server (`wpctl status` / setup wizard). Only explicit acceptance stores
  the pin. A changed fingerprint later → blocking warning page, no "continue anyway" button
  (an administrator must remove and re-add the profile).
- Certificate errors are never ignored globally (`app.on('certificate-error')` always rejects).
- Implementation notes (T1.24): pinned chains are verified in the main process with `node:crypto`
  (leaf non-CA and valid for the host by SAN, every link `checkIssued` + signature, every issuer
  CA:TRUE and within its validity, accepted only when an **issuer** fingerprint equals the pin;
  Chromium's own result never bypasses a pin). Not checked for pinned hosts: revocation and
  Chromium's weak-algorithm policy (M1 limit). The first connection runs in an isolated in-memory
  session; "trusted by Chromium" means the verify request's `errorCode` is 0; the fingerprint is
  computed locally (never taken from the server) and the CA is offered only if the presented chain
  ends in it. Prompts are single-use and expire after 10 min.
- **Open item**: `GET /api/v1/system/ca` (SEC §7) is not implemented on the node yet; the shell
  expects `{ "pem": "-----BEGIN CERTIFICATE-----…" }` (`certificate` accepted as an alias). The
  trust-prompt half of DSK-U-020 stays `fixme` until it exists.

## 5. UI hosting on the node (part 1, node side)

`Watchpoint.Api` serves static bundles:

| Path | Folder | Notes |
|---|---|---|
| `/app/desktop/` | `<install>/ui/desktop/` | Desktop UI bundle (operation + configuration). `index.html` `Cache-Control: no-cache`; hashed assets `Cache-Control: public, max-age=31536000, immutable` |
| `/app/web/` | `<install>/ui/web/` | Web client bundle (WEB, M6) |
| `/` | redirect to `/app/web/` (M6); M1: redirect to `/app/desktop/` in Development only |

Response headers for `/app/*`: `Content-Security-Policy: default-src 'self'; script-src 'self';
style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' blob:; connect-src
'self' wss://<host>; frame-ancestors 'none'; base-uri 'self'; form-action 'self'`,
`X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `Permissions-Policy` restricted.

The desktop bundle is reachable by any authenticated or anonymous browser (it is just code);
**all authorisation is server-side** (API §5.3 — configuration endpoints require `ck=desktop`).

Implementation notes (T1.24): the bundle folder is `Api:UiRoot` (default `<install>/ui`); a missing
`desktop/` or `web/` folder gives 404. Files under `assets/` are the hashed ones; everything else is
`no-cache`. `connect-src` lists `wss://<host>` (`ws://` over plain HTTP in Development) only when the
`Host` header is a well-formed host[:port], so a forged header never reaches the CSP; `X-Frame-Options:
DENY` is added. The desktop UI uses memory history (the page URL stays `/app/desktop/?profile=…`), so
the node needs no client-route fallback. Development alternative: Vite serves the bundle on port 5173
and proxies `/api` and `/hub` to the node (§8).

## 6. Hardening (part 1)

| Setting | Value |
|---|---|
| `BrowserWindow.webPreferences` | `contextIsolation: true`, `sandbox: true`, `nodeIntegration: false`, `webSecurity: true`, `allowRunningInsecureContent: false`, `spellcheck: false`, `devTools: false` in production builds (enabled with `--devtools` only if a local policy file allows it) |
| Navigation | `will-navigate` / `will-redirect`: allowed only within the active profile origin and `app://local`; external links (`https://` other origins) opened in the system browser after confirmation; `window.open` → handled by `setWindowOpenHandler`: internal routes become shell windows (M2), others denied |
| Permissions | `session.setPermissionRequestHandler` (and the matching check handler): allow `notifications`, `media` without capture types (playback), `fullscreen`, from the active profile origin only; deny everything else (geolocation, camera/microphone capture unless intercom feature enabled in M6+, clipboard-read, etc.); `clipboard-sanitized-write` ("copy link") for the main frame of the active origin only, never a frame inside it; device permissions (HID, serial, USB, Bluetooth) always denied |
| Webviews | Disabled (`will-attach-webview` → prevent) |
| Protocols | `app://local` registered as privileged standard scheme serving packaged local pages only |
| IPC | Every handler checks that the sender is a shell window, the message comes from its top frame, and `event.senderFrame.url`'s origin is the one the window shows **and** the channel's audience: the §7 bridge (`watchpointDesktop`) answers the active profile origin only; profile, trust and offline channels (`watchpointShell`, exposed on `app://local` pages only) answer `app://local` only. Arguments are validated with strict zod tuples; the profile id always comes from the sender window, never from an argument; unknown channels are not registered |
| Navigation (detail) | A page can navigate only within its own origin: switching between a node and `app://local` is done by the main process only; `will-frame-navigate` is guarded too |
| Frames | A frame inside the node's page (a plan's web page widget, SYN §4) may go to `https` addresses of other origins, never the node's own; which ones is the node's `frame-src`, and a redirect elsewhere shows nothing. Nothing a frame asks for is offered to the system browser or another program; it has no preload or bridge (IPC is taken from the main frame only), gets no permission, opens no window; an untrusted certificate stays refused. The main frame is guarded as above |
| Background traffic | Chromium's component updater is disabled (`--disable-component-update`): the shell talks to its nodes only |
| Downloads | `will-download`: save dialog, only from the profile origin. A file that comes from the node goes on after a cut (1, 2, 4 … 30 s, until 10 min without a byte: FIL §6.6), and a notification says when it is saved or failed |
| Updates of Electron | Quarterly or on security advisories (DEP) |

## 7. Preload bridge and token storage (part 1)

```ts
// window.watchpointDesktop (exposed by preload; all methods async)
interface WatchpointDesktopBridge {
  getInfo(): Promise<{ shellVersion: string; platform: "win32" | "linux" | "darwin"; profileId: string; clientInstanceId: string; workstationId?: string; workstationName?: string }>;
  tokens: { load(userKey: string): Promise<string | undefined>; save(userKey: string, token: string | undefined): Promise<void> };
  failover(): Promise<void>;                               // try next node URL
  openExternal(url: string): Promise<void>;                // asks confirmation
  // part 2:
  openWindow(route: string, options?: { monitor?: number; bounds?: Rect; kind?: "panel" | "workspace" }): Promise<string>;
  bringToFront(): Promise<void>;
  notify(title: string, body: string, route?: string): Promise<void>;
  sound: { requestLeadership(): Promise<boolean>; onLeadershipChanged(cb: (leader: boolean) => void): () => void };
  monitors(): Promise<Array<{ id: number; bounds: Rect; primary: boolean }>>;
  idle?: {                                                 // the idle lock of all windows (§9.1, UIO §4.2.1); absent in older shells
    load(userKey: string): Promise<IdleState | undefined>; // { last: epoch ms, locked }
    input(userKey: string, at: number): Promise<void>; lock(userKey: string, last: number): Promise<IdleState>; open(userKey: string, at: number): Promise<void>;
    onChange(cb: (userKey: string, state: IdleState) => void): () => void; onPower(cb: (awake: boolean) => void): () => void;
  };
  // part 3:
  workstation: {
    status(): Promise<WorkstationStatus>;
    enroll(code: string): Promise<WorkstationStatus>;
    signIn(body: SignInBody): Promise<{ status: number; body?: unknown }>;   // mTLS sign-in made by main (§11.1)
  };
}
```

- `clientInstanceId`: UUID generated at first launch, stored in `userData/instance.json`.
- `getInfo()` also returns `tokensPersistent: boolean` (false when the vault keeps tokens in memory
  only), so the UI can show the notice below. Tokens are stored per (profileId, userKey); the
  operation UI uses the single key `session`.
- `TokenVault`: refresh tokens per (profileId, userKey) encrypted with
  `safeStorage.encryptString` (DPAPI on Windows, Keychain on macOS, libsecret/kwallet on
  Linux) in `userData/tokens.bin`. If `safeStorage.isEncryptionAvailable()` is false (headless
  Linux without a keyring, or Linux's `basic_text` backend, which is a fixed key), tokens are **not persisted** (user signs in at each start) and the
  UI shows an informational notice.
- Logs: `electron-log` to `userData/logs/shell.log` (rotation 5 × 5 MB), never tokens or URLs with
  query strings.

## 8. Development and packaging (part 1)

- `pnpm --filter desktop dev`: starts Electron pointing to a node URL from `.env`
  (`WATCHPOINT_DEV_URL=http://localhost:5080`) — in Development, `http://localhost` profiles are
  allowed without TLS (flag shown in the title bar).
- The desktop UI bundle in development is served by Vite with a proxy to the node (`/api`,
  `/hub`) so the same-origin model holds.
- The Electron binary is not downloaded by `pnpm install` (workspace `onlyBuiltDependencies`);
  run `node node_modules/electron/install.js` once in `apps/desktop` before `dev` (unit tests and
  builds do not need it). `--user-data-dir=<path>` gives a separate profile store, vault and logs
  (end-to-end tests, kiosk screens). See `apps/desktop/README.md`.
- Dev packaging (`pnpm --filter desktop package:dir`) produces unpacked apps for manual testing;
  signed installers are DEP's job.

## 9. Windows and monitors (part 2, T2.17)

- `openWindow(route, options)`: creates a shell window loading `/app/desktop/#<route>` on the
  same profile origin (same session/cookies; tokens shared via the vault and the UI's auth
  provider). Kinds: `panel` (undocked panel such as the alarm console), `workspace` (full window
  belonging to a workspace).
- Bounds and monitor per window persisted per profile and user (`userData/windows.json`);
  restored at next start; windows whose monitor disappeared are moved to the primary monitor.
- Main window close → asks whether to close all windows; closing the last window quits.
- `bringToFront`: restore if minimised, `show`, `focus`, flash taskbar (Windows) / bounce dock
  (macOS); on Linux, `focus` plus urgency hint.
- OS notifications via Electron `Notification`; click → focus main window and navigate to
  `route`.
- Sound leadership: main process elects one window (the most recently focused visible window
  of the profile) as sound leader; changes broadcast to windows (UIO §9).

### 9.1 As built (T2.17)

- **Core.** `main/windows/WindowSet.ts` (Electron-free, unit-tested) owns the main window and the secondary windows;
  `windows/electronWindow.ts` adapts `BrowserWindow`; `WindowManager.createSecondary` creates them with the main
  window's hardening (`secureWebPreferences`, navigation guard) and logs failed loads (no failover from them).
- **URL.** A secondary window loads the main window's node UI URL with `&window=<panel|workspace>#<route>`; the
  desktop UI reads the route from the fragment (`initialRoute`, `/explore` when absent or unsafe) and renders it with
  `OperationApp layout="panel"` (no top bar, navigator or panels). Routes are validated in main and in the page:
  `^/(?:[^/\s#\\][^\s#\\]{0,510})?$`.
- **IPC** (node UI only, sender = any shell window; the profile origin rules of §6 apply to all of them):
  `wp:windows.open(route, { kind?, monitor? })`, `wp:windows.restore(userKey)`, `wp:windows.front()`,
  `wp:notify(title ≤ 200, body ≤ 1000, route?)`, `wp:sound.leader()`; events main → page `wp:event.soundLeader
  (boolean)` and `wp:event.navigate(route)`, exposed by the preload as `sound.onLeaderChange` / `onNavigate` with the
  value checked (the page never sees the IPC event).
- **Idle lock** (T1.23b, UIO §4.2.1). `IdleKeeper` has `{ last, locked }` per profile and user, in memory and in `userData/idle.json` (an input at most every
  10 s, a lock at once), so it outlives a window, a failover to a node with another address and a restart. It is not secret. `wp:idle.load`,
  `wp:idle.input`, `wp:idle.lock`, `wp:idle.open`; every change goes to all windows (`wp:event.idle`). A lock names the last input it is based on and does nothing
  when another window had a later one; an input while locked does nothing. `powerMonitor` *suspend* and *resume* go to all windows as `wp:event.power`. Removing a
  profile forgets its entries.
- **Lifecycle.** Secondary windows exist only while the main window shows a node UI; when it leaves that node
  (failover, another profile, a local page) they close. A new window opens 1200 × 800 centred on the requested
  monitor (index in `screen.getAllDisplays()`), else on the main window's monitor.
- **Layout.** `userData/windows.json` `{ version: 1, layouts: { "<profile id>|<user id>": { main?, windows: [{ route,
  kind, bounds, displayId }] } } }`, saved on open, move, resize and close. The main process learns the user when the
  main window calls `windows.restore(user id)` after sign-in; that call restores the main window's bounds and reopens
  the saved windows. A window the user closes is forgotten; "Close all" keeps them for next time. A saved window
  whose monitor is gone opens centred on the primary monitor.
- **Close all.** Closing the main window while others are open asks "Close all Watchpoint windows?" (Close all /
  Cancel); Cancel keeps everything open. Closing the last window quits (part 1).
- **Bring to front.** Restore if minimised, `show`, `focus`; when the OS refuses focus (Windows foreground rules),
  `flashFrame(true)` (taskbar flash / Linux urgency hint) until the window is focused; macOS `dock.bounce('critical')`.
- **Notifications.** Electron `Notification`, `silent` (the operation UI plays the alarm sounds), kept referenced
  until clicked or closed; click → main window brought to front and `navigate(route)` opens it in the active tab.
- **Sound leader.** The most recently focused window that is visible and not minimised; when none is, the most
  recently focused one (sounds keep playing with every window minimised). Each change is sent to every window; the
  desktop adapter exposes it as `OperationPlatform.soundLeadership`, which replaces the UI's own window-channel
  election (UIO §9.1).
- **Desktop UI.** The adapter implements `openInNewWindow` (kind `panel`), `bringToFront`, `showOsNotification`,
  `soundLeadership` and `playSound` (built-in Web Audio band tones until sound files exist); the alarms and journals
  extensions are registered.

## 10. Site discovery (part 2)

- Node side: `Watchpoint.Discovery` (small module in `Watchpoint.Api`) advertises DNS-SD service
  `_watchpoint._tcp` on the main port with TXT records `site=<name>`, `node=<nodeName>`,
  `v=<apiVersion>` using `Makaretu.Dns.Multicast` (MIT). Setting `Discovery:Enabled` (default true;
  disabled automatically in containers).
- Shell side: `MdnsBrowser` lists services for 3 s when the profiles page opens; results offered
  as "Sites found on this network"; adding one still requires the trust flow.

### 10.1 As built (T2.17)

- **Node.** `Watchpoint.Api/Internal/Discovery`: `DnsSdResponder` (pure messages) and `DnsSdAdvertiser` (hosted
  service) on an own IPv4 multicast socket (`224.0.0.251:5353`, `ReuseAddress`, joined on every up interface);
  `Makaretu.Dns.New` for the message format (the original `Makaretu.Dns.Multicast` stopped at 0.27 and its fork
  depends on `Common.Logging`, Apache-2.0, and old netstandard1.x packages). Records: PTR `_watchpoint._tcp.local` →
  `<node>._watchpoint._tcp.local` (dots in the node name become `-`), SRV → `<host>.local` on the main port, TXT
  `site=<name>` (omitted before the site exists), `node=<nodeName>`, `v=1`, and `tls=0` on a plain HTTP node, A/AAAA
  of the up, non-loopback interfaces; service-type enumeration answered; legacy unicast queries (source port ≠ 5353)
  answered to the querier. Two announcements one second apart once the server listens, goodbye (TTL 0) on stop. Main
  port: the first HTTPS server address, else HTTP; a node listening on loopback only is not advertised (log 2032).
  `Discovery:Enabled` default true, false when `DOTNET_RUNNING_IN_CONTAINER=true`; a socket that cannot open logs
  2031 and the node runs on. After a receive failure (log 2034) the socket is closed and opened again, after 1 s and then
  twice as long each time up to 5 min (Windows `ConnectionReset` after a unicast answer and `MessageSize` keep the
  socket). Anyone on the network can send: only the question section of a query is decoded, after a check (at most 128
  questions, names at most 255 bytes, compression only backwards), and a datagram that cannot be handled costs only
  itself. An exception must never leave the background service, which would stop the host.
- **Shell.** `main/discovery/MdnsBrowser.ts` (`browseSites`) over `bonjour-service`, local-only channel
  `wp:profiles.discover`; one entry per URL `https://<host>[:port]` (host name, else first IPv4 address; `http` when
  TXT `tls=0`), sorted by site name; sites already in a profile are not offered. "Add this site" fills the address
  and starts the normal probe and trust flow.

## 11. Workstation identity (part 3, T3.16)

- Enrolment: an administrator generates a one-time **workstation enrolment code** in the
  configuration side (*System → Workstations*); on the workstation, the user (or installer)
  enters it in the shell (`workstation.enroll`).
- The shell generates a key pair (ECDSA P-256), keeps the PKCS#8 key encrypted with `safeStorage` (not in an OS
  certificate store: §11.1), and sends a CSR with the code to `POST /api/v1/workstations/enroll`; the node (SEC)
  issues a client certificate (2 years) with the workstation id in the subject.
- Sign-in through `POST /api/v1/auth/desktop/sign-in` with the client certificate, sent by the **main process**
  to the profile's node on its mTLS port (Chromium never presents a client certificate) →
  `wksVerified=true` (IDN §12).
- Workstation list: name, OS, shell version, last seen, enrolled by; revoke → certificate
  revoked (node keeps a revocation list).

### 11.1 Contract (T3.16 shell side; node side T3.16b)

The shell codes against this contract with its HTTP calls mocked; T3.16b implements it on the node (SEC issues the
certificate, IDN signs in, API hosts the endpoints, UIF adds *System → Workstations*). Codes and texts follow the
usual problem-details rules (API §5.4).

**Key storage (decision taken in T3.16).** The key never goes to an OS certificate store. Chromium can present
a client certificate only from such a store (CAPI, Keychain, NSS), and filling those takes three platform helpers
plus a PKCS#12 encoder. So the **main process** makes the one mTLS call itself, and pages never present a client
certificate:
- key: PKCS#8 DER, encrypted with `safeStorage` (the same protection as refresh tokens, §7), in
  `userData/workstation.json` `{ version: 1, entries: { "<profile id>": { workstationId, certificatePem, key
  (base64 of the encrypted PKCS#8), notAfter, enrolledAt } } }`, one enrolment per profile (site). Without real
  secure storage (`tokensPersistent` false) enrolment is refused (`unavailable`);
- Chromium's `select-client-certificate` is always answered with no certificate (no OS certificate ever reaches
  a page, the node's or any other);
- the workstation certificate is sent only to the active profile's node, on its mTLS port, and only for
  `/api/v1/auth/desktop/sign-in`.

**Endpoints.**

| Endpoint | Auth | Contract |
|---|---|---|
| `POST /api/v1/workstations/enrolment-codes` | `admin.workstations.manage` | Body `{ name?: string ≤ 100, validMinutes?: 5…1440 (default 60) }` → `201 { code, expiresAt }`. `code`: 12 characters from the Crockford base32 alphabet shown as `XXXX-XXXX-XXXX`, single use, stored hashed (IDN token rules), audited. |
| `POST /api/v1/workstations/enroll` | anonymous, rate-limited like sign-in (API §4.2) | Body `{ code (canonical: the 12 characters, upper case, no separator), csr (PEM, PKCS#10), name ≤ 100 (machine name), os: "win32"\|"linux"\|"darwin", osVersion? ≤ 100, shellVersion ≤ 50, clientInstanceId (uuid) }` → `201 { workstationId, certificatePem, notAfter }`. The node checks the CSR's self-signature and that the key is ECDSA P-256 (else `400 workstation.enrol.invalid_csr`). The code must exist, be unused and unexpired, otherwise the same `400 workstation.enrol.invalid_code` for all three cases. The certificate: site CA issuer, subject `CN=<workstationId>`, 2 years, KeyUsage digitalSignature, EKU clientAuth, random serial; the CSR's subject is only a hint for `name`. The code is consumed and the event audited (`enrolled by` = the code's creator). |
| `GET /api/v1/system/info` (existing) | anonymous | Adds `desktopSignInPort?: number`: the node's mTLS listener (same host as the API). Absent → the node offers no certificate sign-in; the shell signs in without it (`wkv` absent, IDN §12). |
| `POST https://<node host>:<desktopSignInPort>/api/v1/auth/desktop/sign-in` | client certificate (mTLS, **required** on that listener: a dedicated port, so browsers on the main port are never asked for a certificate) | Same body and responses as `POST /api/v1/auth/sign-in` with `clientKind=desktop`. The certificate must chain to the site CA, be within its validity, and not be revoked; its workstation must exist and be enabled. Otherwise `401 identity.signin.workstation_certificate_invalid`. `workstationId` comes from the certificate (the body's value is ignored) and `ClientContext.WorkstationVerified = true` (IDN §12). When MFA follows (`next: "mfa"`), the pending token keeps the verified flag, and `/auth/mfa/verify` on the main port completes the sign-in with it. The workstation's `lastSeenAt` is updated (its `shellVersion` is the one reported at enrolment: the sign-in body carries none). |
| `POST /api/v1/workstations/kiosk-exit-check` | anonymous, rate-limited and subject to the sign-in lockout (IDN §8) | Body `{ login, password }` → `204` when they are the valid credentials of an enabled **administrator** (password only; MFA is not asked). Otherwise `403`, the same for a wrong password, an unknown login or a non-administrator. Audited (success and failure). No session is created. |
| `GET /api/v1/workstations` | `admin.workstations.view` | `200 [{ id, name, os, osVersion, shellVersion, enrolledAt, enrolledBy, lastSeenAt, certificateNotAfter, revokedAt }]` |
| `POST /api/v1/workstations/{id}/revoke` | `admin.workstations.manage` | `204`; the certificate goes on the node's revocation list (checked at every desktop sign-in), the workstation's open sessions are revoked, audited. |

**Shell flow.** `workstation.status()` → `{ state: "notEnrolled" | "enrolled" | "unavailable", workstationId?,
notAfter?, expired? }` for the window's profile. `workstation.enroll(code)` (code normalised: upper case,
`-`/spaces removed, Crockford `O→0`, `I/L→1`) generates the key and CSR (§11, DSK-U-030) and posts them through
the UI session (pins apply). The answer is accepted only when the certificate's public key is the generated one and
(pinned profiles) it chains to the pinned CA; then it is stored. A new enrolment replaces the previous one.
`getInfo().workstationId` is set while enrolled and not expired. `getInfo().workstationName` is the computer's name without the
characters the node refuses (IDN §12), or missing: the UI sends it with every sign-in, nobody edits it, and the node uses it only when no
certificate proves the workstation (T3.16d). The desktop UI signs in through
`workstation.signIn(body)` when enrolled and the node advertises `desktopSignInPort`. The main process posts the
body there over `node:https` with the key and certificate, checking the server against the profile's pinned CA (or
the system CAs for `trustMode=system`) and the host name. It returns `{ status, body }` unchanged; any other
failure is `{ status: 0 }`, and the UI then falls back to the ordinary sign-in.

**Node side (T3.16b).** IDN §12.1 (store, certificate check, kiosk exit check), API §7 (endpoints, mTLS listener),
HST §4.1 `Http:DesktopSignIn:Port` (default 8444), UIF §11 *WorkstationsPage* (T3.14). `enrolledBy` in the list is the
code creator's login.

**As built (T3.16).**
- Code entry: the shell's **About** page has a *Workstation identity* section for the active profile: its state,
  and a one-time-code form. Shell-page channels `wp:workstation.view()` and `wp:workstation.enrollLocal(code ≤ 40)`
  serve it. It enrols against the node shown, or else the profile's first reachable URL. The node UI channels
  `wp:workstation.status()`, `wp:workstation.enroll(code ≤ 40)` and `wp:workstation.signIn(body)` answer the
  active profile origin only. `body` is a strict object: login, password, `clientKind: "desktop"`,
  `clientInstanceId`, `workstationId?`, `side?`, `workstationName?`. An installer option to pass the code is left to DEP.
- Desktop UI: when `getInfo().workstationId` is set, the auth provider gets `signInWithCertificate` (api-client
  `AuthProviderOptions`). Its answer is used when 2xx and thrown as an `ApiError` when refused. `status: 0` and
  `401 identity.signin.workstation_certificate_invalid` fall back to `POST /api/v1/auth/sign-in`. The node then
  decides whether an unverified desktop may sign in (IDN §12).
- `main/workstation/DesktopSignIn.ts`: the URL is the profile origin with only the port replaced. A pinned profile
  without its stored CA, a non-HTTPS origin, a missing port or an expired enrolment send nothing. The client
  rejects an untrusted server before writing the request (DSK-U-032 checks it against a real TLS server).
  `desktopSignInPort` is read from `system/info` through the UI session at each sign-in.
- Certificates are checked locally at enrolment: not a CA, public key = the generated one, subject
  `CN=<workstationId>`, and for pinned profiles issued and signed by the pinned CA.

## 12. Kiosk mode (part 3)

- Local policy file (§4.1 locations) `kiosk: { enabled: true, profileId, route?, windows?: [...] }`:
  full-screen, no menu, `Alt+F4`/`Cmd+Q` disabled (exit only with a configured key sequence plus an
  administrator password check through the node), auto-restart of crashed renderer, auto sign-in
  is **not** supported (an operator must sign in), screen saver inhibited.
- Multi-screen walls: several kiosk windows with routes per monitor (`windows` array).

### 12.1 As built (T3.16)

- **Policy.** `kiosk: { enabled, profileId, route?, windows?: [{ monitor, route }], exitSequence?: string[] }`
  (`main/kiosk/Kiosk.ts`, `readKioskPolicy`). The machine-wide file is read first and wins when it enables kiosk
  mode; a `--profile-file` can turn kiosk mode on (it only restricts) but never off. An invalid section is ignored
  with a log warning. Routes follow the §9.1 rule; `monitor` is the index in `screen.getAllDisplays()`.
- **Windows.** Every shell window is created with `kiosk`, `fullscreen`, no frame, hidden menu bar, not
  minimisable or closable; the application menu is removed. `before-input-event` swallows Alt+F4, F11 and
  Ctrl+Q/W/N/T (Cmd on macOS, plus Cmd+H/M); `close` and `before-quit` are refused; leaving full screen puts the
  window back in kiosk mode. OS-level shortcuts (Ctrl+Alt+Del, Alt+Tab, Win key, Cmd+Tab) cannot be blocked by
  an application: lock them with the OS (Windows Assigned Access / shell launcher, a dedicated Linux session).
  Display sleep is inhibited (`powerSaveBlocker` `prevent-display-sleep`).
- **Profile.** `Shell` connects to `profileId` only (not the last used one), loads `/app/desktop/?profile=<id>#<route>`
  and refuses, from any shell page, connecting another profile, removing one or probing a new site. A kiosk profile
  that is not provisioned shows the offline page, never the site list. Saved window layouts are not restored
  (`windows.restore` is a no-op): the policy fixes the windows. The `windows` entries open as `workspace` windows
  each time the main window reaches a node.
- **Pages** know it from `getInfo().kiosk`: what comes up on the screen goes by itself (UIO §9.2).
- **Exit.** The exit sequence (default `Ctrl+Alt+Shift+K` three times, each step within 3 s; modifier-only key
  presses neither advance nor reset it) opens a small modal shell page `kiosk-exit.html` (administrator login and
  password). Its IPC channels `wp:kiosk.exit(login ≤ 200, password ≤ 1024)` and `wp:kiosk.cancel()` answer that
  prompt window only. The shell posts the credentials to the node shown in the kiosk window, through the UI
  session (pins apply): `POST /api/v1/workstations/kiosk-exit-check { login, password }` → `204` valid
  administrator, `401`/`403` refused, anything else (or no node) "unreachable". The node side is T3.16b (IDN §12.1).
  Five refusals in a row lock the prompt for 60 s.
  Only then does the shell quit. With the node unreachable, kiosk mode cannot be left from the shell (stop it from
  the OS).
- **Crash recovery** (all windows, `windows/CrashRecovery.ts`): `render-process-gone` other than `clean-exit` →
  reload (main window: plus a notice dialog). More than 3 crashes within 60 s stops reloading: the main window goes
  through failover (next node, else the offline page and its 10 s retry); a secondary window stays as it is.
- **Auto sign-in** is not offered: the operator signs in on the kiosk screen like on any workstation.

## 13. Errors and observability

Shell errors are local (no error codes from the node); messages translated in the local pages
(en/fr/ar bundles embedded). Shell logs (electron-log) at info level: start, profile used, node
reached, trust decisions (fingerprints), windows opened, crashes (`render-process-gone` →
reload with notice).

## 14. Tests

Unit tests with Vitest for main-process modules (Electron APIs mocked); end-to-end with
**Playwright for Electron** (`_electron.launch`) against a test node (e2e harness, T1.25).

| Id | Layer | Test |
|---|---|---|
| DSK-U-001 | U | ProfileStore CRUD and policy-file merge (read-only entries) |
| DSK-U-002 | U | URL order and failover selection |
| DSK-U-003 | U | TrustManager: pinned CA accepts matching chain, rejects other CA |
| DSK-U-004 | U | TrustManager: system mode passes Chromium result through |
| DSK-U-005 | U | Fingerprint change → blocked without continue option |
| DSK-U-006 | U | `certificate-error` always rejected |
| DSK-U-007 | U | Navigation guard allows profile origin and app://local only |
| DSK-U-008 | U | External links open in system browser after confirmation |
| DSK-U-009 | U | Permission handler allows notifications/media/fullscreen only |
| DSK-U-010 | U | Webview attach prevented |
| DSK-U-011 | U | IPC handler rejects other origins |
| DSK-U-012 | U | IPC argument validation rejects malformed input |
| DSK-U-013 | U | TokenVault encrypts with safeStorage; not persisted when unavailable |
| DSK-U-014 | U | clientInstanceId generated once and persisted |
| DSK-U-015 | U | Logs never contain tokens or query strings |
| DSK-U-016 | U | Single-instance lock focuses existing window |
| DSK-U-017 | U | Offline page retry every 10 s |
| DSK-U-018 | U | Node static hosting headers (CSP, cache) — node-side test in `Watchpoint.Api.Tests` |
| DSK-U-019 | U | Development mode allows http://localhost with title flag; production refuses http |
| DSK-U-020 | E | Playwright-Electron: add profile, trust prompt, sign in, explorer visible (part of E-001). Scenario `tests/e2e/scenarios/M1/E-001-desktop.spec.ts` written in T1.24, run by the T1.25 harness; the trust-prompt half is `fixme` until `/system/ca` exists (§4.3) |
| DSK-U-021 | U | openWindow creates window on requested monitor with same origin |
| DSK-U-022 | U | Window bounds persisted and restored; missing monitor → primary |
| DSK-U-023 | U | Closing main window asks to close all |
| DSK-U-024 | U | bringToFront restores and focuses |
| DSK-U-025 | U | Notifications click navigates |
| DSK-U-026 | U | Sound leadership single leader, transfer on focus |
| DSK-U-027 | U | mDNS browse lists services with TXT data |
| DSK-U-028 | U | Node advertiser publishes service (node-side test) |
| DSK-U-029 | E | Undock alarm console into a second window (Playwright-Electron, `tests/e2e/scenarios/M2/DSK-U-029-undock-desktop.spec.ts`) |
| DSK-U-030 | U | Workstation key generation and CSR content (P-256, subject, signature over the request info) |
| DSK-U-031 | U | Enrolment with code; certificate stored (key encrypted at rest; wrong key, CA or id refused; code errors; About page) |
| DSK-U-032 | U | Client certificate presented only to the profile origin's mTLS port, never by Chromium (`select-client-certificate` → none); impostor server gets nothing |
| DSK-U-033 | U | Kiosk policy: full screen, exit sequence requires admin check (policy files, guard, Shell profile lock, exit channels, prompt page) |
| DSK-U-034 | U | Renderer crash → reload with notice; crash loop stops reloading |
| DSK-U-035 | E | Failover between two nodes keeps session: a cluster of three, the desktop knows two; the first one stops → the desktop is on the second one within 90 s without a sign-in, and what the first one did goes on there. Scenario `tests/e2e/scenarios/M9/DSK-U-035-failover-desktop.spec.ts` |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.24 | §4–§8 (incl. node hosting §5) | DSK-U-001…DSK-U-020 |
| T2.17 | §9, §10 | DSK-U-021…DSK-U-029 |
| T3.16 | §11, §12 | DSK-U-030…DSK-U-034 (DSK-U-035 enabled in M9) |
