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
| `POST /v1/push` | site signature | `{ messages: [{ relayToken, kind, priority: critical or high or normal, collapseKey, ttlSeconds, data }] }` (≤ 500 per call) → per message result: `sent`, `throttled`, `error`, `invalidToken` (the phone is gone: the node removes it) or `unknownToken` (the relay does not have it, for example after its database was put back from a backup, or cannot read it any more: the node registers the phone again at once and sends again) |
| `GET /v1/health` | none | 200 when the database answers |

A relay token is never in an address: proxies write addresses down.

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

A file in `/run/secrets` is a setting too.

### 3.5 Refusals

Problem details with `code`: `relay.invalid` (400), `relay.signature.refused`, `relay.signature.clock` (401), `relay.token.too_many` (409),
`relay.too_long` (413, more than 2 MB), `relay.code.refused` (422), `relay.too_many_requests` (429).

### 3.6 Sending

- **APNs**: HTTP/2 provider API with token-based auth (.p8 key in the relay's secret store),
  `apns-push-type: alert`, `apns-priority` 10 for critical/high, `interruption-level`
  `critical` only when the payload says critical and the app build has the entitlement
  (`critical-alert` sound); `apns-collapse-id`.
- **FCM**: HTTP v1 API with service-account OAuth (Google auth library), Android priority high,
  channel id per priority (`critical`, `alarms`, `info`), collapse key, TTL.
- Invalid tokens (APNs 410 / FCM UNREGISTERED) → mapping deleted, result `invalidToken` so the
  site removes the device registration.
- Quotas per site (default 10,000 pushes/day, 100/min burst) to contain abuse: a critical message is never the one refused because of less
  important ones, and `throttled` is an outcome like any other for the node (escalation and the next channel go on, health says it); per-site
  disable switch for staff; metrics per site.
- Localisation: the app localises `titleKey` itself (data-only + alert fallback in English for
  iOS alert body when the app is not running: the relay renders the alert text from a small
  embedded catalogue en/fr/ar using the token's registered language).

## 4. Node push channel

- `PushChannel : INotificationChannel` (`ChannelKind.Push`), enabled when the site registered
  with the relay (*System → Notifications → Mobile push*: registration code from the licensing
  portal, test push to own phone).
- Recipient addresses = the user's registered mobile devices (MOB §5) with relay tokens; device
  registration at the node calls `POST /v1/tokens` (retries; offline relay → device marked
  "push pending").
- Payload built from the notification request (NOT §4): alarm kinds → `titleKey`
  `push.alarm.<band>` with args `{ site: siteName? }`; detailed mode adds `{ title, source }`.
- Delivery results mapped to NOT outcomes; `invalidToken` → device push token cleared and user
  notified in-app at next sign-in.
- Sites without internet: channel shows "unavailable" in health; NOT falls back per recipient
  channel preferences (SMS/e-mail).

## 5. Security and privacy

- Relay secrets (APNs key, FCM service account) in a cloud secret manager; rotated yearly.
- Logs never contain tokens (hash prefixes only) or payload args.
- Deleting a person or switching a user off removes the phones, at the node and at the relay.
- Data retention: token mappings deleted after 90 days without a renewal; site registrations removed
  when the licence is revoked (portal webhook).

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

PSH-I-002 and PSH-I-003 send through Google and Apple for real and need the app: they are done with T10.01. The owner must get for them:

- a Firebase project for tests, with a service account that may send messages;
- a membership in the Apple Developer Program, a key for push notifications (`.p8`, with its key id and team id) and the bundle id of the app;
- these as secrets in CI, a runner with an Android emulator and one with macOS; for a real iPhone a device or a device farm.
