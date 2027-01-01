# UIO — UI Operation Side

| | |
|---|---|
| Spec id | UIO |
| Package | `src/ui/packages/operation` (`@watchpoint/operation`) |
| Milestone | M1 (part 1: §4–§6), M2 (part 2: §7–§11) |
| Tasks | T1.23 (§4–§6), T2.14 (§7–§9), T2.15 (§10–§11) |
| Design docs | [Desktop client §3](../../docs/clients/desktop-client.md#3-operation-side--layout-and-features), [Events and alarms §5–§6](../../docs/modules/events-and-alarms.md) |

## 1. Purpose and scope

All operator screens shared by the desktop and web apps: sign-in, application shell, device
explorer, device page, connection status (M1); alarm console, alarm details and procedures,
sounds and pop-ups, event journal, command buttons and command journal (M2).

Synoptics (SYN) and video (VID) add their own packages later and plug into the shell's panels.

API names in part 2 refer to the ALM, CMD and EVT specs (M2); field names must follow those specs
when they differ from the examples here.

## 2. Dependencies

`@watchpoint/api-client`, `live`, `model`, `i18n`, `ui`; React Router 8 (MIT) for routing (8.5.3 at T1.23; the 7 → 8 differences do not touch the APIs used).

## 3. Package layout

```
packages/operation/src/
├── app/OperationApp.tsx          route tree, providers slot (apps provide platform adapter)
├── shell/                        top bar, navigator, context panel, bottom panel, user menu, search
├── auth/                         SignInPage, SignInStep (ChangePasswordStep, SecondFactorStep, SecondFactorSetup), SessionGuard
├── explorer/                     LocationTreePanel, ServerTreePanel, FavoritesPanel, DeviceListView
├── device/                       DevicePage, OverviewTab, ChildrenTab, LinksTab, AttributesTab, DeviceSummaryCard
├── alarms/          (M2)         AlarmConsole, AlarmRow, AlarmFilters, AlarmDetails, ProcedureRunner, AlarmTimeline, SoundManager, PopupManager
├── events/          (M2)         EventJournal, EventRow, EventFilters, EventDetails
├── commands/        (M2)         CommandButton, CommandForm, CommandStatus, CommandJournal, FourEyesPanel
└── shared/                       hooks (useDevice, useLocationTree…), formatters
```

### 3.1 Platform adapter (provided by the app: DSK or WEB)

```ts
export interface OperationPlatform {
  kind: "desktop" | "web";
  tokenStore: PlatformTokenStore;
  serverProfile(): { baseUrl: string; siteName?: string };
  openInNewWindow?(route: string, options?: { monitor?: number }): void;   // desktop only
  bringToFront?(): void;                                                    // desktop only
  showOsNotification?(title: string, body: string, route?: string): void;
  playSound(soundId: string, loop: boolean): SoundHandle;                  // default Web Audio implementation
  windowChannel?(name: string): WindowChannel;  // BroadcastChannel-like; omitted → BroadcastChannel (§9)
  soundLeadership?: { isLeader(): boolean; subscribe(listener: () => void): () => void }; // desktop: main process (DSK §9)
  storage: { get(key: string): string | null; set(key: string, v: string): void }; // per-user UI preferences
}
```

### 3.2 Implementation notes (T1.23)

- `OperationApp` takes the services (`platform`, `api`, `auth`, `live`, `liveStatus`, `sessionEvents`, `extensions`);
  the host passes `liveStatus.set` as the live client's `onStatus` and forwards terminal live reasons to `sessionEvents`.
- Tabs: the outer router holds `/sign-in` and `/*` (the shell). Each tab has its own history (50 entries) and renders through
  `useRoutes(tabRoutes, tabLocation)`; React Router forbids nested routers. Pages navigate through `useTabs()` / `TabLink`.
  Extensions add routes (`routes`), device tabs (`deviceTabs`) and the bottom panel (`bottomPanel`).
- The location tree is a small own component (`NavTree`), not `VirtualTree`, because aggregates are requested for the visible
  nodes only and `VirtualTree` does not expose them. Only expanded nodes are rendered.
- Device list: live state is read by the cell components, so only rows the grid renders are subscribed. The state filter is
  client-side (there is no state parameter on `GET /devices`) and subscribes the loaded rows only while it is active.
- Primary value: the type's `display.primaryProperty` is not available to the client yet; the list shows the first property
  (by path). Open item for the types endpoint.
- Server tree: servers are grouped by `connectionId`; connection names come from `GET /connections`, which needs a
  configuration permission, so operators without it see a generic "Connection" label. Open item: a read endpoint for operators.
- Fault and enum labels come from the `types` bundle (`capabilities.health.properties.faults.values.<code>`,
  `capabilities.<id>.properties.<prop>.values.<code>`); missing texts fall back to the code.
- i18n placeholders use single braces (`{name}`).

## 4. Sign-in and shell (part 1, T1.23)

### 4.1 Sign-in page (`/sign-in`)

| Element | Behaviour |
|---|---|
| Page | One card in the middle of the ground; the language is its last field. The steps, the maintenance message, "not in this network" and connecting stand on the same card (#937) |
| Site header | Site name from `/system/info`; desktop shows the selected connection profile (DSK) |
| Language selector | en / fr / ar, switches immediately (RTL for ar), remembered per workstation |
| Login, password | Required; password field with show/hide; Enter submits |
| Providers | Web client only (WEB §4): a button for each; without password sign-in (`webSsoOnly`) no login and password |
| Errors | `translateError` (e.g. "Login or password incorrect.", "Account locked until 10:42.") |
| Steps | `next: changePassword` → change password form with policy hints from field errors; `next: mfa`, `next: mfaEnrolment` → §4.1.1. |
| Maintenance | Error `maintenance.active` → full-page message with initiator, reason, expected end (time zone of the workstation); the same when a maintenance closes the session. It asks `GET /system/status` every 30 s and gives the form back, without the password, at the end; *Sign in with another account* gives it back at once, for who keeps access (MNT §5.4) |
| After success | Navigate to the last route or `/explore` |

#### 4.1.1 Second factor (IDN §10)

| Step | Behaviour |
|---|---|
| Code (`mfa`) | One field for the six digits of the authenticator app (`one-time-code`, blanks ignored, Enter); *Use a recovery code* changes it. The server does not say whether a code is wrong or the step is over, so the page counts: a wrong code is asked again; after five, or 5 minutes, the form comes back without the password and says why |
| Set-up (`mfaEnrolment`) | QR code (`QrCode` of `ui`, drawn on the machine) and the key as text, then a code of the app. One secret for each sign-in: the page asks for it once |
| Recovery codes | After the first right code, shown once, with *Save as a text file*; *Continue* only when "I have kept these codes" is ticked. The session exists already |
| Lost device | The page names the two ways: a recovery code, or an administrator (*Reset MFA*, UIF §10); the set-up comes at the next sign-in. For the last administrator: break-glass (IDN §11) |

No copy button for the key and the codes: the shell gives pages no clipboard (DSK §6); both can be selected. Passkeys at the
desktop and new codes for one's own account: not yet.

### 4.2 Shell

Layout per [desktop client §3.1](../../docs/clients/desktop-client.md#31-main-window): on the start side, over the
whole height, the site name, the global search and the navigator; beside it the top bar (live status, licence, what the
extensions add, user menu) over the main area with tabs, the bottom panel (alarm console from M2) and, on the end side,
the context panel. Only the operation side has the context panel: no other side selects a device, and their pages need the
room. The tabs, and the footer of a side, stay in sight; only the page between them scrolls, and one that fills its height
(video wall, plan) is as high as that room. On a narrow window the site name and the search are a bar over the top bar, and the two side panels
open over the page from the buttons in it. How the areas stand to each other (gaps, corners, ground) comes from the
skin (UIC §9.2).

| Feature | Behaviour |
|---|---|
| Tabs | Each route opens in the active tab; middle-click / Ctrl+click opens a new tab; back/forward per tab (history 50) |
| Global search (Ctrl+K) | Searches devices (REG text), locations; results grouped; Enter opens |
| User menu | A small window (role `dialog`, since it holds fields): language, theme (dark/light/high contrast), time display (user vs site time zone), about (versions), sign out |
| Connection banner | From `LiveClient` status and REST failures: banner in the colours of a fault (red is for alarms) "Connection to the server lost — reconnecting… Last update 10:41:05"; all live values show a stale marker while disconnected |
| Session events | `Closing(sessionRevoked)`, `Closing(signedInElsewhere)` → sign-in page with message; `Closing(networkNotAllowed)` → WEB §4; idle lock → §4.2.1 |
| Start | Goes on with the session of before, if there is one; the page says that it is connecting while the node is asked, on the desktop and in the browser from the first request on (texts of the packages: 10 s at most, #906), up to 12 s when another request renewed the session a moment ago (IDN §6.3), and only then the sign-in form comes (T1.20g) |
| Next person | When the session ends or its person changes, what was read is dropped: answers of the node, device states, lists; the page of the one before is not opened. The same person goes on with the page, and the unlock keeps everything (T6.08) |
| Preferences | Panel sizes, last route, favourites stored through `platform.storage` per user id |

#### 4.2.1 The idle lock (T1.23b)

**What it is.** It protects a screen that was left alone. It is the client's and no border of the node: whoever has the computer and its tools
does not need the screen. The end of a session is the node's (IDN §6.3), and the two do not know each other: an open client renews its
session by itself, also a locked one, so `Identity:RefreshIdleLifetime` ends the session of a client that is closed, not of a person who is away.
A locked session ends with `MaxSessionLength`, a sign-out or a revocation, and the screen shows the sign-in page.

- **Time**: `SessionPolicy.IdleLock` of the person, from the node with every new token (`idleLock.seconds`, IDN §7); a change counts from the next refresh on,
  so within the life of an access token.
- **Never**: an administrator can say so for an account, on purpose (`idleLockMinutes: 0`, `idleLock.seconds: null`), for a display nobody touches. Such a client
  has no lock at all, also none from before. The kiosk mode of the shell (DSK §12) changes nothing: the account decides.
- **Input** is a key, a button of the mouse, a touch, the wheel, or a pointer that moves (its place on the screen is another one) in any window of Watchpoint;
  it is written at most once a second. An alarm, or a window that comes to the front, is none.
- **One for all**: the windows of a person on a desktop, and the tabs of a browser, count one time, lock together and open together
  (`OperationPlatform.idle`: the shell, DSK §9; without it `platform.storage` with the `storage` event).
- **It survives**: `{ last, locked }`, nothing secret, is kept outside the page and read before anything is shown. A page that is loaded again, a new
  window or tab and a new start are locked when the state says so, when the last input is longer ago than the idle time, or when there
  is no state although the session goes on from before. After a sign-in with the password they are open.
- **The clock decides**, never a timer: it is looked at every second, when the window is seen or focused again, and before every input. The first
  input after the idle time does nothing but lock. A last input in the future (more than 5 s: the clock was set back) locks too.
- **Sleep**: the desktop shows an empty screen from the moment the system says that it goes to sleep until the clock was looked at after it. A browser
  is not told: there the last picture can be seen for the moment until the page runs again, up to a second.
- **While locked nothing of the page is on the screen**: everything else in the document is taken off it (also dialogs, menus and what is added
  meanwhile), full screen ends, video players end (VID §8), no key reaches the page, and an OS notification and the flashing title of a tab (§9) say
  that there is an alarm, not which. The page goes on underneath: alarms sound, and afterwards everything is as it was.
- **Unlock**: the password, and the code of the authenticator application when the person needs a second factor; `POST /auth/unlock` (IDN §10). The session
  goes on, none is added. A node that does not answer, or whose database is down (IDN §6.2), leaves the screen locked, and it says why. *Sign out* is always
  there, for another person and for who has only a recovery code; the same person gets the page back after the sign-in.
- **External provider**: who has no password here (`idleLock.password: false`) can only sign out and sign in again, until T1.23c.

## 5. Device explorer (part 1)

### 5.1 Navigator

- A choice (radio group) of **Locations**, **Servers** and the **Favourites** list.
- Location tree: from `GET /locations` (whole tree), only the rows on screen are drawn; each node
  shows the aggregated state of its subtree: worst state dot (order for a group: MOD §4.1) + counters of alarm/fault/warning
  (from `useAggregates` for visible nodes only).
- Server tree: servers by connection, then device hierarchy (roots first, children lazy via
  `GET /devices?parent=`), all of them). Both trees draw only the rows on screen: with 20,000 devices under one server
  it is open in less than a second and a key stroke takes a frame.
- Selecting a node shows the device list of that node in the main area (`/explore/locations/:id`,
  `/explore/servers/:id`).
- Below the trees, the section **Journals**: *Events* and *Commands*, each with its permission (§11, shell integration).

### 5.2 Device list

| Column | Source |
|---|---|
| State | `StateBadge` from live state (`useDeviceStates` for visible rows only) |
| Name | `displayName` |
| Type | type name translation + icon |
| Location | location path (last 2 levels, full on hover) |
| Server | server display name |
| Primary value | `display.primaryProperty` formatted |
| Last change | `updatedAt` of the live state: when a value, the health or the state last changed, not when the same was reported again (STA §7.1) (relative, absolute on hover, in the site time zone) |

Filters: the text stands beside the button *Filter*, which opens the others and says how many are set: category, type,
state (multi), tags, maintenance/disabled toggles; server-side
paging (`GET /devices` with cursor); sort by name/type/location. A click on a row, or the
space bar, shows the device in the context panel; the arrows only move. Double-click → device page.
Multi-select prepared for bulk commands (M2).

## 6. Device page (part 1)

Route `/devices/:id`. Header: icon, display name, overall state (with cause property), location
breadcrumb (clickable), server, flags (maintenance, disabled, orphaned, server unavailable).

| Tab | Content |
|---|---|
| Overview | Properties grouped by capability (capability name as section), each `PropertyValue` with quality and times (site time zone, as every time of this side); Health section (connectivity, faults with translated labels, last contact); Last events (from state `lastEvents`) |
| Children | Child devices list (same list component) |
| Links | Linked devices by link kind |
| Attributes | Read-only attributes and custom fields (formatted; custom fields by their name, `GET /custom-fields`) |
| Commands (M2) | Command buttons (§10) |
| Events (M2) | Event journal filtered on this device |
| Alarms (M2) | Open alarms of this device; below, those closed in the last 30 days (`GET /history/alarms`, HIS §7.1), paged. One that closes while the page is open appears there: the history is read again until it has it (as §8). *Open* shows the details: the server forgets a closed alarm after 24 hours, then they come from the history, without procedure, with the name of the rule as title |

The context panel shows `DeviceSummaryCard` of the selection anywhere in the app (explorer,
alarms, synoptics later).

### 6.1 Data on screen when a refetch fails (T1.25d)

- Data already loaded stays when a refetch fails for a reason that says nothing about the object: 5xx, 408, no answer. It is
  marked stale: the values of the device page with the stale marker, and a "Stale data" note (device flags, alarm details,
  commands). Every other failure (not found, 401, 403) takes the data off the screen, in every view of that object.
- `keptQuery` (`shared/keptQuery.ts`) decides this; every query of `shared/queries.ts` (locations, servers, connections,
  search, the paged device list, the open nodes of the server tree, device, last events, links), `useAlarmDetail`,
  `useAvailableCommands`, the bulk commands with their results, and the event history apply it (`keptQueries` for
  `useQueries`). A
  page never tests `isError` before `data`: a node that restarts answers 503 for a moment, and the page would be lost for
  good. A lint rule refuses `isError`, `isRefetchError`, `isLoadingError` and `status === 'error'` in the operation package.
- The name stored with a favourite is shown only while the server cannot answer, marked stale. Otherwise the entry has the
  device's current name, or says that it was not found or why it was refused.
- A part that may no longer be shown says why, in its own place (device list, links, last events); the rest of the page
  stays. A refusal is never shown as an empty result ("No linked devices").
- When the live connection returns, the failed queries that are on screen are repeated once each (`RefetchOnReconnect`), and
  only those: after a node restart every client reconnects at the same moment. No polling.
- While the live connection is lost (`useLiveStale`), the device page, the device list, the context panel, the alarm
  details, the location tree with its counters, the alarm console, the alarms of a device, the live event journal, the
  command journal and the progress of a bulk command are marked stale (§5, connection banner).

## 7. Alarm console (part 2, T2.14)

Bottom panel (dockable, can be undocked to its own window on desktop).

| Area | Behaviour |
|---|---|
| Head | How many alarms wait for somebody: all the person may see, and how many of them the filters or counters hide, acknowledge next and selected, *Filter* (opens the filters and the saved ones, says how many are set), open in a window |
| Counters bar | Active, unacknowledged, mine, by priority band — click filters |
| List | Virtualised; default sort: unacknowledged first, then priority (1 = highest), then raised time desc; row = title (translated rule name / event title) over source display name and location path, bars of the priority, its name over the time (site time zone with marker if different from user's), state over owner, counter (×n), *Acknowledge* and open. An alarm nobody has acknowledged has the ground and border of its priority on the whole row and a button in full; an acknowledged one is a quiet row with a tick. On a narrow list the counter goes first, then state and owner (they stay in the details), then the word on the button |
| Live data | Live topic `alarms` (ALM) with filter = console filters; snapshot + deltas |
| Filters | Priority range, state, location subtree, type/category, mine/unassigned, site (federation later); saved filter presets per user |
| Actions | Acknowledge (row button, selection, "acknowledge next most urgent" — keyboard `A`), open details (`Enter`); a key that is held down is one press, here and for `Enter` on every button and form, show on plan (M6), show video (M6), comment, transfer, shelve (duration ≤ permission max, reason required), close (report if required) |
| Rights | What the person may not do is disabled and says why (ALM §7.3, `mayAcknowledge` and `rights`): the row button, the selection when none of it can be acknowledged, and in the details each action, the comment and the steps of the procedure. "Next most urgent" is the most urgent one they may acknowledge. Shelving offers no longer time than allowed |
| Concurrency | Server results like "already acknowledged by Sara" shown as toast; list reflects the server state |
| Performance | 10,000 active alarms render smoothly; deltas batched per frame |

## 8. Alarm details and procedures (part 2)

Opened in the context panel or as a dialog/window (pop-up rules §9).

| Section | Content |
|---|---|
| Summary | Priority band, title, source with live state, location breadcrumb, times (raised, acknowledged, resolved), owner, counter with first/last occurrence, rule name |
| Procedure | `ProcedureRunner`: steps in order — instruction (text), checklist (checkboxes), question (choices; branching), input (text/number/choice/photo upload), call (contact with phone/intercom action), action button (command/automation with rights), wait (timer). Answers saved immediately (API) and shown in the timeline; mandatory steps block closing; progress indicator. Exported for the configuration side's procedure editor, with a read-only **test mode** (answers stay local, action steps send nothing; UIF §9) |
| Timeline | Transitions, comments, procedure answers, escalations, actions results, notifications sent — chronological |
| Comment box | Text (≤ 2,000 chars), files (ALM §7.5) |
| Linked devices | Linked cameras (M6 video tiles), linked devices states |
| Actions | Acknowledge, take ownership, transfer (user or group picker), shelve, close (report text required if the rule says so), link to incident (later) |

## 9. Sounds and pop-ups (part 2)

| Feature | Rule |
|---|---|
| Sound per priority band | Default sound files bundled (`critical.ogg` looping, `high.ogg`, `medium.ogg`, `low.ogg`; none for info); site configurable later |
| Critical | Loops until every critical alarm visible to the user is acknowledged; the loop restarts if a new critical arrives |
| Mute | "Mute 5 min" button for users with permission `alarms.mute`; always shows a muted indicator |
| Pop-up | When a new alarm with priority band ≥ user setting (default High) arrives: desktop → `platform.bringToFront()` + details opened; background tab/web → OS/browser notification (`platform.showOsNotification`) |
| Browser autoplay | Web: sounds enabled after the first user interaction; banner "Click to enable alarm sounds" until then. It goes away when the click is complete, not when the button goes down: the page moves up with it, and the click would miss its target |
| Multiple windows | Only one window per client instance plays sounds (leader election through `BroadcastChannel` on web, IPC on desktop) |

### 9.1 As built (T2.14)

Code in `packages/operation/src/alarms/`; registered as `alarmsExtension` (`OperationExtension`, exported by the
package): the hosting app adds it to `OperationApp`'s extensions.

- **One subscription.** `alarmsExtension.provider` (new optional `OperationExtension.provider`, mounted by the shell
  inside the session guard) holds the unfiltered `alarms` subscription shared by the bottom panel, the device page
  *Alarms* tab, sounds and pop-ups, plus the open alarm id, the site time zone (`GET /site`) and the shared `Toaster`.
  The console opens its own filtered subscription only while console filters are set (`AlarmFilter` JSON:
  `minPriority`, `maxPriority`, `states`, `locationsSubtree`, `categories`, `mine`, `unassigned`). Deltas are batched
  per animation frame; `removed` or `closed` items leave the list.
- **Console.** Counters (active, unacknowledged, mine, per band) toggle quick filters; filter presets are stored per
  user (`alarms.presets` preference). Rows are virtualised (`@tanstack/react-virtual`, `role="grid"`,
  `aria-rowcount`); keys: ↑/↓/Home/End move, `Enter` opens, `A` acknowledges the next most urgent unacknowledged
  alarm; on a button of a row Enter is for the button. Times use the site time zone with a marker when it differs from the user's. The site column appears only with
  more than one site (federation). The title is the server's `titleKey`/`titleArgs` (rule alarms: `alarms.title`
  with `{ name }`), looked up in the `types` bundle first, then `app`; the rule key otherwise.
- **Acknowledge.** Single → `POST /alarms/{id}/acknowledge`; selection → `POST /alarms/acknowledge { ids }` (one
  result per id). `alarms.already_acknowledged` → toast "Already acknowledged by {name}" (the alarm is re-read for
  `acknowledgedBy`, then `GET /users/{id}`).
- **Details.** Summary (band, state, title, source with live state, location path, raised/acknowledged/resolved from
  the timeline, owner, count, last occurrence, escalation level); live item overrides the fetched one and a change
  re-reads `GET /alarms/{id}` (timeline). The history is written after the live state (ALM §11), so the panel reads
  again, after 0.25, 0.5, 1, 2 and 4 s at most, while the timeline does not hold what the panel shows: the newest
  transition's state, priority and count, the escalation level (`alarm.escalated`), the owner (`alarm.transferred`)
  and the user's own comment or procedure answer. Still behind after that: "The history may be incomplete." with
  *Reload* (which starts over), and no further read until the alarm changes. A message about the alarm changes nothing in the live
  item (NOT §7) and can go out much later: while the timeline is complete, open details are read again every 15 s, closed ones never. Toolbar: acknowledge, take (hidden when already the owner), transfer (user or
  group: `GET /users`, `GET /user-groups`), shelve (15 min…24 h + required reason → `durationSeconds`; the maximum
  is server-enforced, `alarms.shelve.too_long`), unshelve, close (report; `alarms.close.report_required` reopens the
  dialog with the report mandatory; unanswered mandatory reachable steps block the button). Comment ≤ 2,000
  characters; plan/video actions are hidden until M6.
- **Files of a comment** (ALM §7.5). *Attach files* takes up to 10 photos (PNG, JPEG) and PDF files of at most 20 MB; what the server would refuse is
  said before anything is sent. The files go with the comment, which needs a text: first each file, for this alarm, then the comment that names
  them. When one of these fails, the text and the files stay, and what was sent is not sent again. The timeline names the files of a comment; a picture is
  shown in place and every file can be saved, both read only when asked for, because each reading is recorded (FIL §6.1).
- **Procedure runner.** Driven by the optional `procedure` and `procedureAnswers` of `GET /alarms/{id}` (ALM §8). Each
  answer is posted at once (`POST /alarms/{id}/procedure/{stepId} { value, falseAlarm? }`) and shown optimistically
  (reverted on error). Answer values: instruction/call `done`/`called`, checklist the ticked indexes (`0,1`),
  question/choice the choice value, text/number as typed, photo the id of the file,
  which is sent first (ALM §7.5; in the preview of the editor the name stands for it), action the accepted
  command id (`POST /commands`, offered only if `GET /devices/{id}/commands` lists it), wait `waited` after the timer (sent once; if it is not saved, a *Done* button sends it again).
  Branches jump to `gotoStepId` when the answer matches; skipped steps are not mandatory. Progress = answered /
  reachable steps.
- **Timeline.** Entries by `kind` (`alarm.raised`, `occurred`, `resolved`, `acknowledged`, `commented`,
  `transferred`, `shelved`, `unshelved`, `procedureAnswered`, `closed`, `escalated { level }`, `actionExecuted`,
  `priorityChanged`, `notificationStatus { recipientLabel, channel, status, error }` in words: sent, received, not delivered, or
  "reached nobody" with its reason), oldest first, with the actor's name (it comes with the entry; an unknown or deleted user shows a neutral
  text, never the id) and the workstation's name when the entry has one, with "(not verified)" unless its certificate proved it; personal-data fields of the raised payload are masked without
  `operate.personalData.view`.
- **Sounds.** Only alarms arriving after the first snapshot sound or pop up. One sound per batch, for the most urgent
  new band (`platform.playSound(band, false)`; none for info). The critical loop (`playSound("critical", true)`) runs
  while any critical alarm is unacknowledged (also those already in the snapshot) and restarts on each new critical.
  "Mute 5 min" (permission `alarms.mute`) stores the end time as the per-user preference `alarms.mutedUntil`, so every
  window shows the muted indicator, permission or not. Each press is told to the service for the audit (ALM §7.6); the sound does not wait for that, and a failure is not shown.
- **Pop-ups.** Threshold = preference `alarms.popupBand` (default `high`); one pop-up per batch, for the most urgent
  new alarm. Desktop: `bringToFront()` + details opened. Web: a hidden tab gets `showOsNotification("{band} alarm:
  {title}", state, "/alarms/{id}")` when the person wants notifications (WEB §4), otherwise the details wait in the tab;
  its title flashes with the same text until it is seen. A visible tab opens the details. Alarms are drawn at the latest
  250 ms after they arrive: a hidden tab has no animation frames.
- **Autoplay.** On web, nothing plays until the first `pointerdown`/`keydown`; the banner button also unlocks.
- **Controls (T2.13b).** While the sounds play, "Mute 5 min" is in the top bar (icon only on a narrow window). While
  they are muted or blocked, a warning strip across the window, under the top bar, holds the state and its buttons: it
  is in the layout, so it covers nothing, and outside the scrolling content, so it cannot leave the screen (also on the
  configuration side). A panel window has no top bar: the strip holds all of them. Extension slot:
  `OperationExtension.banner`.
- **Sound leader.** When the platform provides `soundLeadership` (desktop: the shell's main process, most recently
  focused visible window, DSK §9.1), it decides. Otherwise windows elect over
  `platform.windowChannel("watchpoint.alarm-sound")` (default `BroadcastChannel`). The best rank leads, of those the
  oldest window: first a window that gets the alarms (live and with a snapshot), then one that may play sounds, then one
  that is visible. Each window sends `ping` every 2 s and the others answer `alive`; one that left three without an answer
  is dropped. A browser slows down the timers of a hidden tab, not its answers, so a hidden tab is not lost. `bye` when the
  page goes. Only the leader plays sounds and pops up. A mute counts in all windows at once.
- **Tones.** `createWebAudioSounds()` (exported): synthesised square-wave patterns per band (critical two-tone loop,
  high three beeps, medium two, low one, info silent) until site sound files exist.
- **Host hooks (T2.17).** `OperationApp` props `layout: 'panel'` (a secondary window: its route only, without top
  bar, navigator, context and bottom panels) and `navigation` (host navigation requests, opened in the active tab).
- **Routes.** `/alarms` (the console alone: target of the desktop *Open in a new window* button,
  `openInNewWindow("/alarms")`) and `/alarms/:id` (one alarm's details: OS notification target).

### 9.2 What comes up on the screen (T7.06)

One place in the shell for everything that comes up without being asked for (`shell/PopupArea.tsx`): at the top, on the side where a line ends, beside the work, above the panels and
below every dialog. It takes no focus and lets clicks through where it has no card. A window with a panel alone (§4) and a locked screen show nothing.

- **One order** (`OperationExtension.popups`): a **question** to the operator (AUT §7.4), then **alarms**, then what an **automation** shows. A module gives its part, the shell the place.
- **One subscription** to `popups` (`shell/popups.tsx`, API §8.5); `usePopups(kind)` gives a module its open entries and `close`. What was open before the page was loaded stays
  closed. After a cut of the connection, what came meanwhile comes up; what was closed here does not, nor what is `restored` and was not on this screen. The same alarm comes again
  for another occasion only (an escalation).
- **Alarms** (`alarms/AlarmPopups.tsx`; which ones: ALM §14). A card has the text, the priority band, the device and the time, *Open the alarm* and *Close*. At most three, the most
  urgent; the others are one line with their number by priority band, a link to the console and *Close all*. A card goes when anybody acknowledges the alarm, when it is closed, and
  when its details are open here: a band that opens the details by itself (§9) needs no card. The sound is that of the alarm (§9), a card has none.
- **Several windows of one person.** What is closed or opened in one goes in the others (channel `watchpoint.popups`, `shared/windowChannel.ts`), also when it is not there yet. That is
  for the tabs of a browser: on the desktop only the main window has the shell, its other windows show no card.
- **In a small window** (1024 × 700) the cards lie over the side panel with the summary of a device; page, console and details of an alarm stay free.
- **Read aloud** once for each alarm: the highest band at once (`role="alert"`), the others politely (`role="status"`); several together as the first and the number of the others.
- **Questions.** The oldest question that waits, with the number of the others, as a link to the page where they are answered. It cannot be closed; it goes when they are answered or
  over, and on that page.
- **What automations show** (`automations/ScreenPanels.tsx`): AUT §7.9.
- **Kiosk mode** (DSK §12): an alarm card goes by itself after one minute, because nobody may be there to close it; what an automation shows goes when its time is over. The shell says so with `getInfo().kiosk` → `OperationPlatform.kiosk`.

## 10. Commands in the UI (part 2, T2.15)

### 10.1 Command buttons

- Generated from the device type's commands (MOD definitions) the user may execute
  (permission `commands.<capability>.<command>` and scope — server-confirmed list from
  `GET /devices/{id}/commands` (CMD) returning available commands with effective risk and
  constraints).
- Parameters → `SchemaForm` in a popover (defaults pre-filled).
- Risk handling:

| Effective risk | UI |
|---|---|
| normal | Click → send |
| sensitive | `ConfirmDialog` naming the device and the effect (translation `….confirm`), optional reason |
| critical | Confirm + mandatory reason; step-up authentication if required (password/TOTP/passkey, IDN §10); four-eyes: shows "waiting for approval" with approver hint; cancel possible |

A value that raises the risk (`riskByArgument`) counts as that risk: `commands/available` says per such value what it requires
(`byArgument`), and the prompt asks for it after the parameters, before sending. The server checks the request again.

- Inline status after sending (from live topic `commands` filtered on own commands):
  `Sending… → Queued → Sent → Succeeded ✓ → Verified ✓✓` or `Failed ✗ <translated reason>` /
  `Timed out` / `Rejected (<reason>)` / `Not verified ⚠`. Status stays visible 10 s after the end,
  then collapses into the command journal.
- Bulk commands: from a multi-selection in the device list, only commands common to all selected
  devices and batchable; progress panel with per-device results and "retry failed".
- **Unsure outcome** (T9.02b): after a network failure or `pipeline.operation.not_confirmed` the same command (target, command, arguments, reason) within 10 min has the
  same `clientCommandId`, so a second click does not do it twice. The step-up proof is not part of the comparison. Once accepted, the next click is a new command.

### 10.2 Command journal

Panel listing the user's commands (live), with filters; supervisors with `commands.viewAll` see all
commands. Columns: time, device, command, arguments summary, issuer, status, reason, duration. The issuer's name comes
with the command; an unknown device or user shows a neutral text, never the id.

## 11. Event journal (part 2, T2.15)

Route `/events`, also embedded in the device page.

| Feature | Behaviour |
|---|---|
| Live mode | Live topic `events` with filters; newest on top; pause button (buffer while paused, counter of new events) |
| History mode | Time range picker → `GET /events` (EVT) with cursor paging; same filters |
| Filters | Time, type (event path), severity, location subtree, server, device, tag, person reference (with personal-data permission), operator |
| Columns | Time (source time with received time on hover), severity icon, device, event title (translated with payload arguments; a name that is masked or erased is the reference of the person), location, details |
| Personal data | Holder names shown only with permission; otherwise "Cardholder #ref" (server already masks; UI never un-masks) |
| Export | CSV/XLSX/PDF of the current query (job, M5 for PDF) |
| Operator notes | "Add note" with optional device and location; appears as an operator event |

### 11.1 As built (T2.15)

- **Live data**: `@watchpoint/live` exposes `LiveClientProvider` / `useLiveClient`, `useLiveSubscription` (re-subscribes
  when the filter's JSON changes) and `useLiveCollection` (keyed snapshot + upsert deltas). `MyCommandsProvider`
  (`commands/MyCommands.tsx`) holds the one `commands` `{ mine: true }` subscription shared by every command button and the
  journal's "my commands" view; the shell mounts both once.
- **Commands** (`commands/`): `DeviceCommands` (device page tab) lists `GET /devices/{id}/commands`; `useCommandPrompt`
  runs parameters → confirmation by risk → step-up for single and bulk commands. A critical risk or `requiresReason`
  makes the reason mandatory. Step-up offers password or authenticator code (`POST /auth/step-up`); passkeys come with
  the M3 MFA UI. Command names, confirmations and parameter names use the device type keys of SCM §3.2 (`types`
  namespace) with the command path as fallback; failure texts use the failure's `messageKey` (`errors.<code>` or a
  package key), else the text of the runtime for the last part of a package key (IRT §7, `config.integrations.reasons`), else the
  failure category. `BulkCommands` takes the selection as `{ id, name }[]`; the progress panel
  follows the `commandGroups` topic and re-reads `GET /command-groups/{id}` when the counters move; a device without a command id is "Not confirmed yet" (CMD §10); "retry failed" goes
  through the same prompt (a fresh step-up proof when required). `CommandJournal` has no paging: it shows what the
  `commands` topic holds (newest 1,000).
- **Event journal** (`events/`): live items carry the REST event DTO (EVT §11 as built), so one `JournalEventDto` type
  serves both modes. Live mode keeps the newest 500 rows. The topic matches only `category`, `kind`, `minSeverity`,
  `location`, `server`, `entity`, so `text`, `tag`, `person` and `operator` are disabled in live mode. Ids and event
  paths are typed comma-separated until the explorer pickers can be embedded. The history range defaults to the last
  24 h (the server limits a query to 31 days). Export covers the fields the export endpoint takes (time, category, kind,
  minimum severity, text) and is offered in history mode. A masked person shows "Cardholder #<ref>" when the payload
  carries a non-personal reference (`personRef`, `cardholderRef`, `holderRef`, `ref`), otherwise "Personal data
  hidden"; the masked value is never shown.
- **Shell integration**: T2.15 plugs in through T1.23's `OperationExtension` as `journalsExtension`
  (`journals/extension.tsx`, exported by the package; the host passes it in `extensions`): routes `/events` (event
  journal) and `/commands` (command journal), device page tabs *Commands* and *Events* (the journal fixed to the
  device). The *Alarms* tab is T2.14's. `OperationApp` mounts `LiveClientProvider`; the shell mounts
  `MyCommandsProvider` inside the session guard, so the `commands` subscription starts after sign-in. The navigator
  ends with the section *Journals* (`OperationExtension.journals`): *Events* (`/events`, with `operate.events.view`) and
  *Commands* (`/commands`, with any `commands.*` permission: a command right or `commands.viewAll`); the section is absent
  when the caller has neither. The command journal reads device names in
  blocks with `GET /devices?id=` (100 per call), only for ids not known yet, and keeps them in the query cache; a device
  that cannot be read, and the issuer, show their id.
- **Permissions**: `usePermissions()` (`permissions/permissions.ts`) reads `GET /me/permissions` (cached 5 min) for UI
  gating only: `commands.viewAll` (all commands), `operate.events.export`, `operate.notes.create`,
  `operate.personalData.view` (person filter). The server re-checks every call.
- **Bulk commands**: `BulkCommands` is built and tested, but the device list (T1.23) has single selection only, so it is
  not placed in the explorer yet; it needs a multi-selection there.

## 12. Tests

Component and hook tests with Vitest + Testing Library + MSW + `FakeLiveHub`; end-to-end
coverage in [tests/e2e-scenarios.md](../tests/e2e-scenarios.md).

| Id | Test |
|---|---|
| UIO-U-001 | Sign-in success navigates to last route |
| UIO-U-002 | Sign-in errors translated (invalid credentials, locked with time, disabled) |
| UIO-U-003 | Change-password step shows policy field errors |
| UIO-U-004 | Language switch on sign-in page applies RTL for Arabic |
| UIO-U-005 | Session revoked closing → back to sign-in with message |
| UIO-U-006 | Idle lock overlay appears after IdleLock and unlocks with password |
| UIO-U-007 | Shell renders navigator at start side, context panel at end side (LTR and RTL) |
| UIO-U-008 | Tabs: open, switch, close, back/forward history per tab |
| UIO-U-009 | Ctrl/middle click opens new tab |
| UIO-U-010 | Global search finds devices and locations; keyboard navigation |
| UIO-U-011 | Connection banner on live disconnect; values marked stale |
| UIO-U-012 | Preferences persisted per user via platform storage |
| UIO-U-013 | Location tree renders whole tree lazily |
| UIO-U-014 | Tree node aggregated state from aggregates topic for visible nodes only |
| UIO-U-015 | Server tree: connection → servers → device roots → lazy children |
| UIO-U-016 | Selecting node shows device list for that scope |
| UIO-U-017 | Device list columns and live state only for visible rows |
| UIO-U-018 | Device list filters map to API query parameters |
| UIO-U-019 | Device list infinite scroll with cursors |
| UIO-U-020 | Device list sort |
| UIO-U-021 | Favourites add/remove persisted |
| UIO-U-022 | Device page header shows state, cause, breadcrumb, flags |
| UIO-U-023 | Overview groups properties by capability with translated names |
| UIO-U-024 | Property quality stale/uncertain rendering |
| UIO-U-025 | Health section with translated faults |
| UIO-U-026 | Last events section |
| UIO-U-027 | Children and links tabs |
| UIO-U-028 | Attributes tab formatting (durations, units, localized names) |
| UIO-U-029 | Unknown device id → not found view |
| UIO-U-030 | Pseudo-locale render of explorer and device page has no untranslated text |
| UIO-U-031 | Alarm console snapshot and deltas from alarms topic |
| UIO-U-032 | Default sort: unacknowledged, priority, time |
| UIO-U-033 | Counters bar values and click-to-filter |
| UIO-U-034 | Filters update the subscription |
| UIO-U-035 | Saved filter presets |
| UIO-U-036 | Acknowledge row action calls API and reflects server state |
| UIO-U-037 | Acknowledge selection |
| UIO-U-038 | "Acknowledge next most urgent" keyboard shortcut |
| UIO-U-039 | Already acknowledged by other → toast, row updated |
| UIO-U-040 | Transfer dialog with user/group picker |
| UIO-U-041 | Shelve requires reason and duration ≤ permission max |
| UIO-U-042 | Close requires report when the rule demands |
| UIO-U-043 | Console renders 10,000 alarms virtualised |
| UIO-U-044 | Site time zone marker when different from user time zone |
| UIO-U-045 | Details summary with live source state |
| UIO-U-046 | Procedure: instruction and checklist steps saved |
| UIO-U-047 | Procedure: question branching |
| UIO-U-048 | Procedure: input types (photo: UIO-U-146) |
| UIO-U-049 | Procedure: action button executes command with rights |
| UIO-U-050 | Procedure: wait step timer |
| UIO-U-051 | Mandatory steps block closing |
| UIO-U-052 | Timeline shows transitions, comments, answers chronologically |
| UIO-U-053 | Comment length limit |
| UIO-U-054 | Take ownership |
| UIO-U-055 | Sound per priority band played on new alarm |
| UIO-U-056 | Critical sound loops until acknowledged; restarts on new critical |
| UIO-U-057 | Mute 5 min requires permission; indicator shown |
| UIO-U-058 | Pop-up: desktop bringToFront and details opened for ≥ threshold |
| UIO-U-059 | Pop-up: OS notification when in background |
| UIO-U-060 | Web autoplay banner until first interaction |
| UIO-U-061 | Single sound leader among windows |
| UIO-U-062 | Alarm console RTL layout |
| UIO-U-063 | Alarm title translated with arguments |
| UIO-U-064 | Personal data masked in alarm details without permission |
| UIO-U-065 | Console keyboard navigation (up/down, Enter, A) |
| UIO-U-066 | Undocked console window (desktop adapter) |
| UIO-U-067 | Federation site column hidden when single site |
| UIO-U-068 | Alarm resolved while open → details update live |
| UIO-U-069 | Escalation entries appear in timeline |
| UIO-U-070 | Accessibility checks (axe) on console and details |
| UIO-U-071 | Command buttons only for available commands from API |
| UIO-U-072 | Parameters form with defaults |
| UIO-U-073 | Normal risk sends immediately |
| UIO-U-074 | Sensitive risk shows confirm with device and effect |
| UIO-U-075 | Critical risk requires reason |
| UIO-U-076 | Step-up authentication dialog when required |
| UIO-U-077 | Four-eyes waiting state and cancel |
| UIO-U-078 | Inline status progression to verified |
| UIO-U-079 | Failed status shows translated reason |
| UIO-U-080 | Timed out / rejected / not verified states |
| UIO-U-081 | Status collapses after 10 s into journal |
| UIO-U-082 | Bulk command availability = intersection of batchable commands |
| UIO-U-083 | Bulk progress panel and retry failed |
| UIO-U-084 | Command journal own commands live |
| UIO-U-085 | Command journal all commands with permission |
| UIO-U-086 | Event journal live mode newest first |
| UIO-U-087 | Live pause buffers and counts new events |
| UIO-U-088 | History mode with time range and cursor paging |
| UIO-U-089 | Event filters map to API |
| UIO-U-090 | Event title translation with payload arguments |
| UIO-U-091 | Source time vs received time display |
| UIO-U-092 | Personal data masked without permission |
| UIO-U-093 | Export starts job and offers download |
| UIO-U-094 | Operator note creation |
| UIO-U-095 | Device page events and alarms tabs filtered by device |
| UIO-U-096 | Overview: `measurement.value` shown with the unit of the device attribute `unit` (UCUM symbol), T1.25 |
| UIO-U-097 | Refetch fails with 5xx, 408 or no answer → the device stays on screen, marked stale (T1.25d) |
| UIO-U-098 | Refetch answered 401, 403 or 404 → the device leaves the screen, the context panel too (T1.25d) |
| UIO-U-099 | Live connection returns → each failed query on screen is repeated once, also one still running then; no other query (T1.25d) |
| UIO-U-100 | Live connection lost → device list, context panel and alarm details marked stale (T1.25f) |
| UIO-U-101 | Refetch refused → locations, servers, links, device list and last events leave the screen; the rest stays |
| UIO-U-102 | Server fault on the paged device list → rows stay, marked stale |
| UIO-U-103 | Alarm details are not re-read by a mere re-render |
| UIO-U-104 | History behind a live change → details read again until the entry is there, then stop (T1.25h) |
| UIO-U-105 | History still behind at the bound → said so, *Reload* reads again; nothing asked once closed (T1.25h) |
| UIO-U-106 | Own comment missing from the history → read again until it is there, also when a colleague comments meanwhile (T1.25h) |
| UIO-U-107 | "Mute 5 min" in the top bar; muted or blocked sounds → a strip outside the scrolling content (T2.13b) |
| UIO-U-108 | Sound controls in a panel window; axe on the top bar and the strip (T2.13b) |
| UIO-U-109 | The navigator's Journals section opens the journals, each entry with its permission (T1.25i) |
| UIO-U-110 | The command journal shows devices by name; one the caller cannot read shows a neutral text (T1.25i, T2.16c) |
| UIO-U-111 | The names of 250 devices are read in 3 requests; a new row asks only for its own device (T1.25i) |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T1.23 | §3–§6 | UIO-U-001…UIO-U-030 |
| T2.14 | §7–§9 | UIO-U-031…UIO-U-070 |
| T2.15 | §10, §11 | UIO-U-071…UIO-U-095 |
| T1.25 | §6 (measurement unit) | UIO-U-096 |
| T1.25d | §6.1 (data kept when a refetch fails, repeat on reconnect) | UIO-U-097…UIO-U-099 |
| T1.25h | §8 (timeline follows the history) | UIO-U-104…UIO-U-106 |
| T2.13b | §9.1 (sound controls in the shell) | UIO-U-107, UIO-U-108 |
| T1.25i | §5.1 (journals), §10.2 (device names) | UIO-U-109…UIO-U-111 |
