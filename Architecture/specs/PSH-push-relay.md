# PSH — Push Relay and Node Push Channel

| | |
|---|---|
| Spec id | PSH |
| Projects | `src/pushrelay/Watchpoint.PushRelay` (company-operated service), node channel in `Watchpoint.Notifications/Internal/Channels/Push/` |
| Milestone | M10 |
| Tasks | T10.02 |
| Event id range | 6100–6199 (relay, separate product); node channel logs in NOT range (3140–3149) |
| Design docs | [Notifications §1](../../docs/modules/notifications.md#1-channels), [Mobile app §3](../../docs/clients/mobile-app.md#3-behaviour) |

## 1. Purpose and scope

Apple (APNs) and Google (FCM) only accept pushes signed with the **app publisher's**
credentials, so the company runs a small **push relay**. Sites with outbound internet register
with it; their nodes send minimal, non-sensitive push requests through it to users' phones.
This spec covers the relay service and the node's `Push` notification channel (NOT
`INotificationChannel`).

## 2. Design principles

- **The relay cannot read what a message is about.** The node makes a key for each phone when the phone registers, and gives it to the phone over
  the signed-in connection. Title, source, name of the site and id of the alarm go encrypted (AES-256-GCM, bound to the phone and the message).
  The relay, Apple and Google see: the relay token, the priority, the time to live, a collapse key that says nothing (an HMAC), and a general
  text from the relay's catalogue ("New critical alarm"), which the phone replaces when it can decrypt. Format and test values: §4, with the
  part that builds the channel.
- The relay never sees raw device tokens from sites: apps register their APNs/FCM token with the
  **site**, the site exchanges it with the relay for an opaque **relay token** bound to that site.
- Relay is stateless for messages (no storage of payloads beyond the send attempt); stores only
  site registrations and token mappings. It knows no name and no address of a site or person.
- **Accepted is not delivered**: what Apple or Google took is "handed over". A message whose answer got lost is sent again with the same id:
  rather twice than never, and the phone shows it once.

## 3. Relay service

Log event ids: 6100–6199 ([README §8](../README.md#8-observability-conventions)).

ASP.NET Core minimal API and PostgreSQL, in a solution of its own (`src/pushrelay/PushRelay.slnx`) with its own tests, database and job in CI. It
shares one project with the product, `Watchpoint.Licensing.Format`, and nothing of it is shipped to a site (PSH-U-029). Several instances can
work on one database, in one region or two: what one of them must know of the other (requests that were taken, quotas) is in the database. How
the database itself is spread over regions is operation, not code. `Watchpoint.PushRelay migrate` creates and updates the database as its owner;
the relay's own login cannot change the structure.

| Endpoint | Auth | Description |
|---|---|---|
| `POST /v1/sites/register` | registration code, signature | `{ code }` → `{ siteId, endpoints }`. §3.1 |
| `POST /v1/tokens` | site signature | `{ platform: apns or fcm, deviceToken, appBundle, language? }` → `{ relayToken }` (256 random bits, base64url). §3.3 |
| `POST /v1/tokens/renew` | site signature | `{ relayTokens }` (1 to 500) → `{ unknown }`: those the site has to register again |
| `POST /v1/tokens/remove` | site signature | `{ relayTokens }` (1 to 500) → 204, also for those that are gone already |
| `POST /v1/push` | site signature | `{ messages }` (1 to 500) → `{ results: [{ result, reason? }] }`, in the order of the messages. §3.6 |
| `POST /v1/licences/revoked` | signature of the portal | `{ licenceId, revokedAt }` → 204. §3.9 |
| `GET /v1/health` | none | 200 when the database answers |

A relay token is never in an address: proxies write addresses down.

**The relay is always updated before the nodes and the portal**: a field that it does not know refuses the call.

### 3.1 Registration

- The licensing portal makes the **registration code** for one installation and signs it with an Ed25519 key that is used for nothing else, not with
  the key of licences. It names the licence, the installation, the installation's public key, and its time (7 days):
  `WPPUSH1.<fields as canonical JSON in base64url>.<signature in base64url>` (`PushRegistrationCode`). The relay has the public half in its
  settings and asks nobody.
- The request is signed with the key that the code names (§3.2, sender = the installation id). So a code is of use to its own installation only.
- The site signs with the key that it has already for the portal (LIC §8), one for the whole cluster.
- An installation keeps its `siteId` and its phones when it registers again, also with another key. A code older than the last one that was used is
  refused; the same one counts again, because an answer can get lost.

### 3.2 Signature of a request

`X-Wp-Site` (the site, or the installation in §3.1), `X-Wp-Ts` (milliseconds since 1970), `X-Wp-Sig` (base64), Ed25519 over the lines, without a
line break at the end (`PushRelaySignature`):

```
watchpoint-push-relay/1
<method>
<path>
<X-Wp-Site>
<X-Wp-Ts>
<SHA-256 of the body, lower-case hex>
```

- The time may differ by 5 minutes. Within it a request counts **once**, whichever instance gets it. A node that repeats a request signs it anew.
- **A site is counted by its signature** (600 requests a minute), not by its address: one behind a proxy or a shared address does not wait for the others.
  By address are counted registrations (10 a minute) and requests without a right signature (600 a minute; then the address is closed for a while).
  When `X-Forwarded-For` arrives and no proxy is known, the address says nothing: it closes nobody out, and the log has one warning (6111).
- A query is refused. Every refusal says `relay.signature.refused`; only who signed rightly learns that the clock is wrong (`relay.signature.clock`).

### 3.3 Phones

- A phone has one relay token at a site. When it registers again, the one before is good for nothing. The same phone at another site has another token.
- The token of Apple or Google is stored encrypted (AES-256-GCM), the relay token as a hash: who has only the database can send to nobody.
- An id of the key is stored beside the token. What another key encrypted counts as unknown, so a `TokenKey` that was lost or changed means that every
  node registers its phones again by itself, and not that push is silent.
- `appBundle` must be one of our apps. `language` (en, fr, ar; default en) is for the texts that the relay writes.
- The node renews its tokens every week. What its site did not renew for **90 days** is removed. A phone that got no alarm for long keeps its push, and
  a token that the relay does not know any more is registered again by the node by itself.

### 3.4 Settings

| Key | Default |
|---|---|
| `ConnectionStrings:PushRelay` | The relay's own login |
| `ConnectionStrings:PushRelayOwner` | The owner, for `migrate` only |
| `PushRelay:PublicUrls` | Required, `https`: the addresses that sites are told, the best one first |
| `PushRelay:RegistrationKeys:<id>` | Required: the portal's public keys (base64) |
| `PushRelay:TokenKey` | Required: 32 bytes in base64, a secret, the same for all instances. To change it, change it: the nodes register their phones again (§3.3), within a week or with the next message |
| `PushRelay:Apps` | The apps whose phones are taken |
| `PushRelay:TokensPerSite` | 20,000 |
| `PushRelay:KnownProxies` | None. Addresses or networks (`10.0.0.0/8`) of the proxies in front |
| `PushRelay:RequestsPerMinute`, `PushRelay:RegistrationsPerMinute` | 600, 10 (§3.2) |
| `PushRelay:Quota:PerMinute`, `:PerDay`, `:CriticalPerMinute`, `:CriticalPerDay` | 600, 10,000, 3,000, 50,000 (§3.7) |
| `PushRelay:MessageTimeout`, `PushRelay:CallTimeout` | 10 and 20 seconds (§3.6) |
| `PushRelay:Apns:Key`, `:KeyId`, `:TeamId` | None: phones of Apple get nothing, and the node hears `apns.notSetUp`. The key is the text of the `.p8` file, a secret |
| `PushRelay:Apns:CriticalAlertApps` | None: the apps to which Apple gave the right to critical alerts |
| `PushRelay:Apns:Address` | `https://api.push.apple.com`; for apps in development `https://api.sandbox.push.apple.com` |
| `PushRelay:Fcm:ServiceAccount` | None: phones of Google get nothing (`fcm.notSetUp`). The text of the account's JSON file, a secret |
| `PushRelay:TelemetryEndpoint` | None: the OTLP address (gRPC) for the metrics (§3.8) |

A file in `/run/secrets` is a setting too.

### 3.5 Refusals

Problem details with `code`: `relay.invalid` (400), `relay.signature.refused`, `relay.signature.clock` (401), `relay.site.disabled`, `relay.licence.revoked` (403),
`relay.token.too_many` (409),
`relay.too_long` (413, more than 2 MB), `relay.code.refused` (422), `relay.too_many_requests` (429).

### 3.6 Sending

A message: `{ id, relayToken, kind, priority, ttlSeconds, collapseKey?, encrypted? }`.

| Field | Meaning |
|---|---|
| `id` | A UUID that the node makes. The same when it sends the message again: the phone shows it once |
| `kind` | `alarm`, `alarmChanged`, `notice` or `test`: chooses the general text |
| `priority` | `critical`, `high` or `normal` |
| `ttlSeconds` | 0 to 28 days: how long Apple or Google keep it for a phone that is away |
| `collapseKey` | 1 to 64 characters of base64url: a newer message with the same one takes the place of the older one |
| `encrypted` | base64url, at most **3,072** characters. Apple and Google take 4 KB for everything; the node shortens its text, and a longer one has the result `tooLong` |

A field that is not in this table, or a wrong one, refuses the whole call (`relay.invalid`): it is a mistake in the node. Everything else is an
answer for each message, and one that fails does not hold up the others:

| `result` | Meaning | The node |
|---|---|---|
| `sent` | Apple or Google took it. Whether the phone has it, nobody says | "handed over" |
| `throttled` | The quota of the site (`relay.quota`), or Apple or Google for this phone | goes on with the escalation and the next channel; critical ones are sent again after 2 minutes (§4.5); health says it |
| `error` | Not sent, or nobody knows: no answer, or a mistake of the relay's operator | sends it again with the same `id` |
| `invalidToken` | The phone is gone; the relay has removed it | removes it |
| `unknownToken` | The relay does not have it, for example after its database was put back from a backup, or cannot read it any more | registers the phone again at once and sends again |
| `tooLong` | See `encrypted` | shortens it |

`reason` is a code for the person who looks for the cause (`apns.BadDeviceToken`, `fcm.noAnswer`), never a text of somebody else.

- The most urgent messages go first, 50 at a time for each of the two. One message has 10 seconds and a call 20; what is not handed over by then is
  `error`. Apple and Google do not wait for each other.
- **Apple**: HTTP/2, a token of our key (ES256) that is used for 45 minutes and made anew when Apple calls it old. `apns-push-type: alert`,
  `mutable-content: 1`, `apns-id` is the `id`. `apns-priority` is 10 for critical and high, else 5; `interruption-level` is `time-sensitive` for
  critical and high, else `active`. Only for an app in `CriticalAlertApps` a critical message is `critical` and sounds on a silent phone. The phone
  finds under `wp`: `site`, `id`, `kind`, `priority`, `key`, `encrypted`.
- **Google**: HTTP v1, a token for our service account that is used until 5 minutes before its end. **Data only**: the app writes the notification
  itself, decrypted. Fields: those of `wp`, and `text` and `channel` (`critical`, `alarms`, `info`). The collapse key is for the app only: Google
  keeps four different ones for a phone that is away, and would throw alarms away.
- **Only the phone's own end removes it**: 410 of Apple, unless the phone registered after the time that Apple names, and `UNREGISTERED` of Google.
  `BadDeviceToken` is `error`: with the wrong address of Apple in the settings every phone would be one.
- The general text is in the language of the phone. It says no more than the kind, and for an alarm whether it is critical.

### 3.7 Quotas and the switch

- Each phone counts as one message. A site has 600 a minute and 10,000 a day, and **critical messages have their own**: 3,000 a minute and 50,000 a
  day. So none of them is refused because of less important ones, and a key that was stolen still does not send without end.
- The counts are in the database, for all instances together. They are kept for 31 days. What is sent to nobody (`unknownToken`, `tooLong`) does not count.
- `Watchpoint.PushRelay site <id> off` switches a site off and `on` switches it on again; without a word it says what the site sent on each day. A
  site that is off gets `relay.site.disabled` for everything, also when it registers again. Only removing phones goes on: a person who is deleted
  leaves the relay all the same.

### 3.8 What can be seen from outside

- Metrics (`Watchpoint.PushRelay`): `pushrelay.messages` by platform, priority and result; `pushrelay.provider.duration` by platform. No site is in them;
  what a site sends, the switch of §3.7 says.
- The log has for each call how many messages of a site were handed over, and how many were not for which reason. No token, no id and no part of a
  message is in it, and no error text of somebody else, because that can have an address with a token.
- There are no traces: an address of Apple has the token of the phone in it.

### 3.9 A licence that was taken back

- The portal says which one and since when. The request is signed as in §3.2 with the portal's key for registrations; the sender is the id of this key.
- The phones of its sites are removed at once. A site of it gets `relay.licence.revoked` for everything but removing phones, so that its health can say
  why there is no push. After 90 days the site is forgotten, except when the staff switched it off.
- A code that the portal made before that time is refused with the same answer. **A newer one belongs to a licence that came after it** (an installation
  keeps its number, LPT §7) and lets the site in again; the phones register again.
- The portal says it again when it heard no answer. That changes nothing for a site that is in again.

### 3.10 Containers

`src/pushrelay/container`: `Dockerfile`, `build.sh`, `prepare.sh`, `compose.yaml`, examples of the settings and of the proxy. The image has no shell,
runs as a user without rights and writes nothing; the database has no way out. How to run it: `docs/operations/push-relay.md`.

## 4. Node push channel

### 4.1 The channel

- `PushChannel : INotificationChannel` (`ChannelKind.Push`), enabled when the site registered
  with the relay (§4.2).
- The address of a message is the user, and it goes to all their phones (§4.3). A user without a phone has no address on this channel. For a critical
  message push is the last of the channels that are tried (NOT §7), after the ones that the person prefers, e-mail and SMS.
- The node makes a key for each phone and gives it to the app over its signed-in connection; what a message says is encrypted with it (§4.4).
- The registration of the site makes the channel `push-default`. One that is there already stays as it is, also switched off.
- Sites without internet: health says that the relay does not answer, and the other channels go on.

### 4.2 The site at the relay

- `Notifications:Push:RelayUrl` is the address of the relay: `https`, without a name or password in it. Without one there is no push.
- *System → Notifications → Mobile push*: the code of the licensing portal registers the site (§3.1). The key of the installation (LIC) signs; the
  licensing module signs requests to the relay with it and nothing else. The site uses the addresses that the relay names, `https` only, and the next
  one when the best one cannot be reached. After a lost answer it does not try the next one: nobody knows whether the relay has the request.
- The registration is one row in the database, for all nodes. It also says what is wrong with the relay, and since when:

| Code | Meaning | What helps |
|---|---|---|
| `notifications.push.not_registered` | The site is not registered | A code of the licensing portal |
| `notifications.push.no_relay` | The settings name no relay | `Notifications:Push:RelayUrl` |
| `notifications.push.no_key` | The key of the installation or of a phone cannot be had from the vault | The vault |
| `notifications.push.unreachable` | The relay does not answer, or not as a relay | The way to the internet; it goes by itself |
| `notifications.push.code_refused` | The code is for another installation, too old or not complete | A new code |
| `notifications.push.licence_revoked` | The licence was taken back. Also after a new one the site stays out until it has a **new code** | A new code from the licensing portal |
| `notifications.push.site_disabled` | The staff of the relay switched the site off | The supplier |
| `notifications.push.clock` | The clock of this node is wrong | The clock |
| `notifications.push.refused` | The relay refuses the site for another reason | A new code |

- Every signed call says how the site stands. Every 5 minutes, and every 30 s while the relay is unreachable, a node asks `GET /v1/health`: a site that
  sends nothing sees it too. That the relay answers at all ends `unreachable` only, and a
  signed call follows at once: the relay may refuse the site.
  A relay that refuses the site is asked again every 10 minutes, and at once after a new registration: with a renewal, also when none is due and when
  there is no phone. That it lets such a site remove phones (§3.7) ends no refusal. What is wrong with one phone is not a problem of
  the site.
- The same site registered again keeps its phones and asks which of them the relay still has. Another site id makes all phones pending.

### 4.3 The phones

- Port `IPushPhones` (`register`, `remove`, `list`), for the API of the app (MOB §5). NOT has the table; the token of Apple or Google and the key of the
  phone are in the vault, and the table has the SHA-256 of the token.
- A phone belongs to the last one who signed in with it: with the registration of another user the one before loses it. Registered again it keeps its id
  and gets a new key. At most 10 phones for each user (`notifications.push.too_many_phones`). A registration that is not complete:
  `notifications.push.phone_invalid`.
- A phone that the relay does not know yet is **pending**: the node tries again after 1, 2, 4 … minutes, an hour at most, and at once after a
  registration of the site.
- Every week the node renews the tokens (§3.3). What the relay does not know any more is pending again.
- A phone that is removed leaves the site at once and the relay with the next run (30 s), or as soon as the relay can be reached. After 90 days the relay
  has forgotten it by itself.
- When a user is deleted, switched off or expired, their phones go the same way, with the next run at the latest. A phone that was registered in the last
  10 minutes waits for a later one: another node may have created or switched on its user, and this one does not know it yet.

### 4.4 The message

The relay, Apple and Google get of a message: the relay token, the kind (`alarm` for raised, escalated, a reminder and a summary; `alarmChanged` for
acknowledged, resolved and closed; `notice`; `test`), the priority (`low` goes as `normal`), how long it is of use, the collapse key, and `encrypted`.

- `id`: the first 16 bytes of SHA-256 over the id of the message in NOT and the id of the phone (16 bytes each, big-endian). So it is the same at every
  repeat, and the phone shows the message once.
- **Of use** (`ttlSeconds`): 4 hours for an alarm, 24 hours for the others, 5 minutes for a test. A repeat has what is left of it.
- **Collapse key**: a newer message may take the place of an older one of the same alarm, never of another one. Calls (raised, escalated, reminder) and
  changes (acknowledged, resolved, closed) have different keys, and so have the priorities: what somebody did not see yet does not disappear behind
  something less urgent. A summary has none. The key is base64url of HMAC-SHA256 over `<alarm id>\n<alarm or alarmChanged>\n<Priority>`, with a key that
  HKDF-SHA256 makes from the key of the phone (no salt, info `watchpoint-push-collapse/1`): nobody outside can tell which alarm it is, nor that two
  phones were told of the same one.
- **`encrypted`**: base64url without padding of `1 | nonce (12 bytes) | ciphertext | tag (16 bytes)`, AES-256-GCM with the key of the phone and a new
  random nonce. Additional data: `watchpoint-push/1\n<phone id>\n<id>`, both ids in lowercase with hyphens. A phone that cannot read a message shows the
  general text.
- The text is JSON: `kind` (of NOT, `test` for a test), `title`, `body`, `site`, `alarm` (its id, or null), `priority`, `at` (UTC), `language`, `screen`.
- **`screen`**: `general` or `detailed`, the setting `push.detailed` of the channel (default: general). It says what a locked phone shows: only the
  general text, or title and body. An unlocked app shows everything.
- **No personal data**: title and body come from a template for push. It follows the rule of SMS (NOT §6.2): a field that names a person is refused, and a
  template stored before gives way to the shipped one.
- **Length**: at most 3,072 characters (§3.6), so 2,275 bytes of text. A longer one is shortened between two characters as a person sees them, with `…`:
  the body first, then the title. Never is a message dropped for its length.

An example for the app. Key: the bytes `00` to `1f`. Phone `01234567-89ab-cdef-0123-456789abcdef`, message in NOT `fedcba98-7654-3210-fedc-ba9876543210`,
so `id` is `969cb7ab-bf9d-f1c1-4272-91ea7a4efafb`. Nonce: the bytes `a0` to `ab`. Text (UTF-8):

```
{"kind":"alarm.raised","title":"إنذار"}
```

`encrypted`:

```
AaChoqOkpaanqKmqq506F0QrryCFQATrsnUX7qwRxSp19pVuTuhnUuoaiU8jCtOeeXeSi5qHLSa1azGHmKXlie1qL9tYU8xiww
```

### 4.5 What becomes of it

**Push holds up nobody.** All messages that are due go in one call. A message that no phone got has failed at the first attempt: the next channel of the
person, the next call of a roster and "nobody reached" (NOT §7) begin at once. One phone is enough for `sent`.

| The relay says | The message | The phone |
|---|---|---|
| `sent` | `sent`. It was handed over to Apple or Google; whether the phone has it, nobody says | |
| `throttled` | failed: `notifications.push.throttled` | critical: gets it again, the first time after 2 minutes, because somebody may have push only. Others: no repeat. Health says it for a day |
| `invalidToken` | failed: `notifications.push.phone_gone` | is removed; the app registers it again when it is opened |
| `unknownToken` | the phone is told to the relay at once, and the message sent once more | pending, if that fails |
| (not asked) the vault no longer has the key of the phone | failed: `notifications.push.phone_gone` | is removed here and at the relay, like `invalidToken`. A vault that cannot read the key now removes nothing: `notifications.push.no_key`, and again |
| `error`, or anything unknown | failed: `notifications.push.not_handed_over` | gets it again |
| no answer, or it refuses the site | failed with the code of §4.2. **While that lasts the relay is not asked**, so nothing waits for it | gets it again |

- A pending phone is told to the relay when a message is due, also in the middle of its pause; if it stays pending: `notifications.push.pending`.
- **Again**: in the background after 30 s, 2, 10 and 30 minutes and then every 30 minutes, for as long as the message is of use, and as soon as the relay
  can be reached again. Every repeat counts in the quota. When it arrives after all, the message becomes `sent`, the timeline of the alarm gets its line,
  and "nobody reached" is taken back. A phone that belongs to somebody else by then gets nothing.
- **Over**: once the alarm is closed, raised, escalated and reminders are not repeated any more; the message stays failed. Acknowledged ends nothing, the alarm
  is still open. An alarm that cannot be read ends nothing either.
- **Quiet hours** that would hold the message back now (NOT §4.2; the calendar that counted when it was written, none for who is on duty, and never for
  Critical): the repeat waits for their end, or ends when the message is of no use by then.
- Messages about the licence that reached no phone are tried again as a whole, every hour (NOT §7). A test is not repeated.
- A test goes to the phones of the person who asks for it, whatever address the call names.

### 4.6 Health

`notifications.push` (HLT §5), only when a relay or a registration is there. Red: the relay does not answer, or refuses the site, with the reason and
what helps (§4.2). Warning: phones wait for a site that is not registered; the relay refused a message in the last 24 hours because there were too many;
phones are pending for more than an hour.

## 5. Security and privacy

- Relay secrets (APNs key, FCM service account) in a cloud secret manager; rotated yearly.
- Logs contain no token and nothing of a message (§3.8).
- Deleting a person or switching a user off removes the phones, at the node and at the relay (§4.3).
- Data retention: token mappings deleted after 90 days without a renewal, and at once when the licence is taken back; the registration of such a
  site 90 days later (§3.9).

## 6. Tests

| Id | Test |
|---|---|
| PSH-U-001…004 | Site registration with portal code; signature verification; skew and replay protection |
| PSH-U-005…008 | Token exchange and unregister; opaque token format; site binding |
| PSH-U-009…013 | APNs request building (headers, priority, interruption level, collapse id) against a fake HTTP/2 server; JWT provider token caching |
| PSH-U-014…017 | FCM HTTP v1 request building, OAuth token caching, channel ids |
| PSH-U-018 | Invalid token handling → mapping deleted and result propagated |
| PSH-U-019 | Quotas and staff disable switch |
| PSH-U-020 | Alert text localisation catalogue en/fr/ar |
| PSH-U-021 | Node push channel payload minimal vs detailed modes; no personal data (property test over alarm models) |
| PSH-U-022 | Node device registration retries and "push pending" |
| PSH-U-023 | Delivery result mapping into NOT outcomes and timeline |
| PSH-U-024 | Logs redact tokens and payload args |
| PSH-U-025 | Relay unavailable → channel health and NOT fallback |
| PSH-I-001 | Relay + node in compose with fake APNs/FCM servers: end-to-end push request |
| PSH-I-002 | Real FCM sandbox project (weekly, secrets in CI) to an Android emulator |
| PSH-I-003 | Real APNs sandbox (weekly, macOS runner) to an iOS simulator push file / device farm |
| PSH-I-004 | Load: 10,000 pushes/min across 100 sites |

## 7. Tasks

| Task | Sections | Tests |
|---|---|---|
| T10.02 | all | PSH-U-001…PSH-U-025, PSH-I-001…PSH-I-004 |

PSH-I-001 runs the notifications of a node, on a database of its own, beside the whole relay in one process (`tests/pushrelay/Watchpoint.Push.EndToEnd.Tests`),
and the test reads the message like the app, without the code of the node. The container, the compose file and the proxy are PSH-I-005.

PSH-I-002 and PSH-I-003 send through Google and Apple for real and need the app: they are done with T10.01. The owner must get for them:

- a Firebase project for tests, with a service account that may send messages;
- a membership in the Apple Developer Program, a key for push notifications (`.p8`, with its key id and team id) and the bundle id of the app;
- these as secrets in CI, a runner with an Android emulator and one with macOS; for a real iPhone a device or a device farm.

Known, for T10.01 and the user manual: on Android an app that the person stopped by force gets no message until it is opened again. The manual says:
"Do not stop the app by force; otherwise no alarm reaches this phone until you open the app again."
