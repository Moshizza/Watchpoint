# NOT — Notifications

| | |
|---|---|
| Spec id | NOT |
| Projects | `src/service/Watchpoint.Notifications` |
| Milestone | M5 (push channel in M10 via PSH) |
| Tasks | T5.04 (§4–§8), T5.05 (§9–§11) |
| Event id range | 3100–3199 |
| Design docs | [Notifications](../../docs/modules/notifications.md) |

## 1. Purpose and scope

Deliver messages to people **outside the clients**: e-mail, SMS (HTTP providers or a GSM
modem), webhooks, and (M10) mobile push. Inputs: alarm actions and escalation steps (ALM),
maintenance mode (MNT), system events, scheduled reports (RPT), automations and scripts (M8),
and user **subscriptions**.

- Recipients (users, groups, external contacts, on-call rosters), routing, quiet hours,
  language and time zone per recipient.
- Templates per kind × channel × language with placeholders, preview.
- Durable outbox with retries, back-off, dead letters, delivery status (into the alarm
  timeline), quotas and flood summaries.

Not in scope: in-client notices (API live `Notice`), desktop OS notifications (DSK), mobile push
transport (PSH, M10 — NOT has the channel slot).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, STO (`wp_notifications`), SEC (SMTP/OAuth/provider secrets, webhook HMAC keys), IDN (users: e-mail, phone, language, time zone), RGT (user groups, subscription scope filter), SCH (calendars for quiet hours and rosters), PIP (`IPartitionDispatcher` for alarm timeline records, WP_SYS), FIL (attachments), CFG (object types), AUD, MailKit (MIT), System.IO.Ports (MIT), Polly (BSD-3) | ALM (`IAlarmNotificationHook`), MNT, RPT, AUT/SCR (M8), HLT (system notifications), PSH/MOB (M10), UIF (editors) |

## 3. Layout

Log event ids: 3100–3199 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Notifications/
├── Contracts/
│   ├── NotificationRequest.cs, Recipient.cs, NotificationKind.cs, INotificationService.cs
│   ├── Channels/INotificationChannel.cs, ChannelMessage.cs, DeliveryResult.cs
│   ├── Templates/NotificationTemplate.cs, ITemplateRenderer.cs
│   ├── Contacts/ExternalContact.cs, Rosters/OnCallRoster.cs, Subscriptions/Subscription.cs
│   └── NotificationErrors.cs
├── Internal/
│   ├── Routing/NotificationRouter.cs, RecipientResolver.cs, QuietHours.cs, SubscriptionMatcher.cs
│   ├── Templates/TemplateRenderer.cs (placeholder engine), TemplateValidator.cs, DefaultTemplates/ (en, fr, ar)
│   ├── Outbox/OutboxStore.cs, DeliveryWorker.cs (per channel), RetryPolicy.cs, DeadLetters.cs
│   ├── Flood/FloodSummariser.cs, Quotas/QuotaLimiter.cs
│   ├── Channels/Email/SmtpChannel.cs (MailKit), OAuthTokenProvider.cs
│   ├── Channels/Webhook/WebhookChannel.cs
│   ├── Channels/Sms/SmsChannel.cs, SmsText.cs, SmsProviders.cs, GenericSmsProvider.cs, TwilioSmsProvider.cs, VonageSmsProvider.cs, Modem/GsmModemChannel.cs, Modem/ModemDesk.cs (whose turn it is), Modem/ModemLine.cs, Modem/AtCommandSession.cs, Modem/PduEncoder.cs
│   ├── Channels/Push/RelayClient.cs, PushSite.cs, PushPhones.cs, PushKeeper.cs, PushChannel.cs, PushSender.cs, PushMessage.cs (PSH §4)
│   ├── Adapters/AlarmNotificationHook.cs, MaintenanceNotifier.cs, SystemEventNotifier.cs
│   └── Storage/NotificationsDbContext.cs
├── NotificationsModule.cs
└── NotificationsLog.cs
```

## 4. Requests and routing (T5.04)

```csharp
public sealed record NotificationRequest(
    NotificationKind Kind,                         // alarm.raised, alarm.escalated, alarm.acknowledged, alarm.resolved, alarm.closed, alarm.reminder, maintenance.started|reminder|ended, report.ready|failed|stopped, licence.answered|due|warning|test, config.publish_failed, system.event, custom, contact.verification
    IReadOnlyList<RecipientRef> Recipients,        // may be empty when only subscriptions apply
    IReadOnlyList<ChannelKind>? Channels,          // null = each recipient's preferred channels for this kind
    string? TemplateKey,                           // null = default template for the kind
    JsonElement Model,                             // placeholder data (§6.2)
    NotificationPriority Priority,                 // Low | Normal | High | Critical (alarm priority bands map here)
    NotificationContext Context,                   // AlarmId?, DeviceId?, LocationId?, CorrelationId, Issuer (module/user/automation), Page? (what the link opens in the web client)
    IReadOnlyList<FileId>? Attachments = null,     // e-mail only
    string? DeduplicationKey = null,               // same key within 10 min → ignored
    Guid? Id = null,                               // from the cause (ALM §14.1): a second request with it is ignored, however late
    MaintenanceAtCause? Maintenance = null);       // the mode when the cause happened; null = the one of now

public abstract record RecipientRef
{
    public sealed record User(UserId Id) : RecipientRef;
    public sealed record Group(UserGroupId Id) : RecipientRef;
    public sealed record Contact(ContactId Id) : RecipientRef;
    public sealed record Roster(RosterId Id, TimeSpan? Step = null) : RecipientRef;   // Step: one after the other (§10)
    public sealed record Address(ChannelKind Channel, string Value) : RecipientRef;   // ad-hoc (webhook URL id, e-mail) — permission-limited
}
public enum ChannelKind { Email, Sms, Webhook, Push /* M10 */ }

public interface INotificationService
{
    Task<Result<NotificationTicket>> SendAsync(NotificationRequest request, CancellationToken ct);   // returns after durable enqueue
    Task<Page<NotificationMessageDto>> QueryAsync(NotificationQuery query, PageRequest page, CancellationToken ct);
}
```

Router algorithm:

1. Deduplicate (`Id`, for ever; `DeduplicationKey`, 10 min window).
2. **Maintenance policy** (MNT; the mode recorded with the alarm when the request has one): `Suppress` → only kinds `maintenance.*`, `system.*`, `licence.*` and
   `contact.verification` pass;
   `CriticalOnly` → alarm kinds pass only if priority Critical.
3. Expand recipients: groups → members; rosters → who is on duty now, or the fallback (§10); users →
   only enabled, non-template users; add **subscriptions** matching the request (§4.1), except for
   `report.*`, `licence.*`, `config.*` and `contact.verification`, which are for their recipients alone.
4. **Visibility check** for alarm kinds: a user receives an alarm notification only if RGT
   `alarms.view` allows the alarm source and priority (same rule as the console — notifications
   never leak alarms a user could not see). External contacts and rosters' contacts have no
   rights check: they are explicitly configured by a configurator with `config.notifications.edit`.
5. Per recipient × channel: address available (e-mail/phone verified flags for users), quiet hours
   (§4.2), language and time zone; render template (§6) → `ChannelMessage`.
6. Flood/quota (§11) → enqueue in the outbox (one row per message) in a transaction; worker
   wakes. Suppressed messages (quiet hours) are stored with status `suppressed` for the history.

Ad-hoc `Address` recipients are accepted when the issuer's recipients come from configuration
(`NotificationIssuer.Configured`: alarm rules, maintenance, reports) or the calling user holds
`config.notifications.edit`; otherwise `notifications.address.forbidden`. A webhook address is the
instance id of a configured endpoint (§12 security). Malformed requests →
`notifications.request.invalid`. Request kinds outside the built-in list use the `custom` templates.

ALM `Notify` action parameters (ALM §14): `{ "channels": ["email"], "template": "key",
"recipients": [{ "user": id } | { "group": id } | { "contact": id } | { "roster": id, "step": "00:05:00" } |
{ "address": { "channel": "email", "value": "…" } }] }`. Escalation steps notify their groups
(kind `alarm.escalated`, model `escalation.level`).
An action is a request of the kind of the transition that ran it (`alarm.raised`, `acknowledged`, `resolved`, `closed`, `escalated`; model
`alarm.changedAt`, and `alarm.since` in a message sent late) with the id that ALM gives it (ALM §14.1). The same action on two transitions is two
messages (T5.05). MNT and other system events reach NOT through a
decorator of EVT's `ISystemEventPublisher`: `maintenance.started/reminder/ended` go to the period's
`NotifyGroup` (reminders also to the initiator); other kinds follow the rules of setting
`Notifications:SystemEvents:Rules` (`kinds` with `*` suffix, `minSeverity`, `groups`, `contacts`,
`channels`), deduplicated per kind, related entity and subject: the values of the payload fields that the event
declares as its subject (EVT §6 `SubjectFields`, e.g. item and metric of `health.error`; stored as a hash). Two disks
in error are two notifications, the same disk twice in the window is one (T5.04c).
The text has the payload without the personal fields of the kind (EVT §6), and nothing of a kind nobody declared: no right of a recipient is asked
here, and one can be a contact outside (MOD §4.6). The journal has the whole event for those with the right.

### 4.1 Subscriptions

```csharp
public sealed record Subscription(SubscriptionId Id, UserId User, IReadOnlyList<NotificationKind> Kinds,
    SubscriptionFilter Filter /* min priority, locations subtree, categories, device types */,
    IReadOnlyList<ChannelKind> Channels, string? QuietCalendar /* SCH key; null = user default */, bool Enabled);
```

Users manage their own subscriptions (`operate.notifications.subscribe` — added to RGT
catalogue, family operation.alarms); configurators can manage others' with
`config.notifications.edit`. Filters are intersected with the user's rights at send time (§4
step 4).

### 4.2 Quiet hours

Per user: calendar key (SCH) during which only `Critical` priority is delivered (others are
**dropped**, or **delayed** to the end of the quiet period if the user chose "deliver later";
default drop for alarm kinds, delay for report, licence and config kinds).

The calendar must exist (`400`, field `/quietCalendar`, `notifications.calendar.unknown`). Only the user can change these settings, so they do
not keep a calendar from being deleted: who deletes it is warned with the number of users (SCH §7.1). The quiet hours then count as **none**, everything is
delivered, and the user is told: `quietCalendarMissing` is true in `GET /me/notification-settings` and `/me/subscriptions` (T3.02f).

## 5. Contacts, user addresses

- `ExternalContact`: name, e-mail, phone (E.164), language, time zone, preferred channels, notes;
  CFG object type `notifications.contact`. Personal data (privacy, HIS §12 erasure applies).
- Users: e-mail and mobile phone in IDN profile with **verification** (code sent; unverified
  addresses not used except for verification itself); preferred channels per kind in user
  settings (`GET/PUT /api/v1/me/notification-settings`: quiet calendar, deliver later, channels per
  kind, `*` for all; default e-mail).
- Verification (table `verifications`): a 6-digit code (stored hashed) sent with kind
  `contact.verification`, valid 15 min, 5 wrong attempts at most
  (`notifications.verification.invalid_code` with `attemptsLeft`, then `…too_many_attempts`);
  expired or superseded → `notifications.verification.expired`. Verification is bound to the address:
  changing it in the profile makes it unverified again.
- Contacts: audit records name the contact and list its personal fields as redacted (never their
  values); privacy erasure deletes the contact and blanks address, label and bodies of its messages.
- A contact needs an e-mail address or a phone number (`notifications.contact.invalid`, reason `no_address`). One that rosters name cannot be deleted:
  `notifications.contact.in_use`, whose `reason` has the names of these rosters (T5.05b).

### 5.1 Who can be reached (#963)

`INotificationReach` answers a module that shows its own recipients (LIC §10), by the rules of §4: `PeopleAsync` opens groups and says of each person whether there is an address for
e-mail and SMS and whether it is verified, or that a recipient does not exist, is disabled, or is a group without members; `NamesAsync` gives the names; `ChannelsAsync` the
channels that are set up and on; `MessagesAsync` what became of some requests. No address and no text leaves with it.

## 6. Templates (T5.04)

### 6.1 Model

```csharp
public sealed record NotificationTemplate(string Key, NotificationKind Kind, ChannelKind Channel, string Culture,
    string? Subject /* e-mail */, string Body, TemplateFormat Format /* Text | Html (e-mail) | Json (webhook) */, long Version);
```

Default templates for every kind × channel in en/fr/ar (shipped, overridable per site: CFG object
type `notifications.template`). Arabic templates RTL in HTML e-mail (`dir="rtl"`).

### 6.2 Placeholders

Mustache-like syntax implemented by `TemplateRenderer` (no code execution): `{{alarm.priorityLabel}}`,
`{{alarm.title}}`, `{{source.name}}`, `{{source.locationPath}}`, `{{alarm.raisedAt | time}}`
(recipient's time zone and culture, NodaTime patterns), `{{link.web}}` (deep link to the web
client alarm page), `{{link.mobile}}` (app link), `{{site.name}}`, sections `{{#alarm.procedure}}…{{/…}}`,
filters `upper`, `truncate:n`, `time`, `date`, `duration`. HTML bodies escape values by default;
JSON bodies JSON-escape. Unknown placeholders → validation error at template save; missing values
at render → empty string + warning counter. SMS bodies: GSM-7 vs UCS-2 length computed in the
editor (preview shows segment count).

**Outside the site** (#963): `licence.warning` and `licence.test` go to people who may have no account. Their schemas have the name of the site and the licence, and `link.*` is empty in
them: an address of the site is not for somebody who cannot sign in. The shipped texts have no button.

**Personal fields** (T5.05). The schemas mark what names a person or is free text about one (`"personal": true`): `alarm.owner`, `alarm.report`,
`maintenance.startedBy`, `maintenance.reason`, `recipient.name`, `event.text`. An SMS leaves the site for a provider abroad, and it stands on locked screens, as a push message does; so a template for SMS or push that uses one, or a
whole object that has one, is refused (`notifications.template.invalid`, reason `personal`), also in a draft and in the preview. A template stored before this rule
is checked again when it is used: the shipped text is sent instead (3124). The title of an alarm is written by the site and may hold a name: for that there is
the short text (§9.1).

**Names, not ids** (T5.04e). A request carries the ids of users, groups and locations; `RecipientNames` puts names in their place when the message
is written, for each recipient, and removes the ids, so neither a default nor a custom template nor a webhook can show one:
`maintenance.startedBy` and `alarm.owner` (a user or a group) are names; `maintenance.scope` is the name of the site, or the locations that the
recipient may see (`operate.devices.view`, each after the ancestors they may see), then "other locations" for the rest, or "part of the site" when they
may see none. Contacts and ad-hoc addresses were chosen by a configurator and read every name (§4 step 4). An unknown or deleted user or group
shows a neutral text. All texts are in the culture of the message.

Models per kind are documented JSON schemas (`schemas/notification-models/*.json`) used by
validation and the editor's completion.

### 6.3 Preview

`POST /api/v1/notification-templates/preview { template, kind, sample: "latest" | alarmId }` →
rendered subject/body per culture with real data.

## 7. Outbox and delivery (T5.04)

- `wp_notifications.messages` rows: id, request id, recipient (kind, id, address — personal data
  subject to retention and privacy erasure, §13), channel, rendered subject/body (≤ 64 KB), priority, status
  (`queued | sending | sent | delivered | failed | deadLetter | suppressed`), attempts,
  next_attempt_at, provider_message_id, error, created_at, updated_at, context (alarm id…).
- One `DeliveryWorker` per channel instance; priority order (Critical first), batch fetch with
  `FOR UPDATE SKIP LOCKED` (cluster-safe in M9).
- Retry policy: transient failures retried at 10 s, 30 s, 2 min, 10 min, 30 min, then dead letter
  (Critical: also after 3 failures fall back to the next channel of the recipient if any —
  e-mail → SMS → push); permanent failures (invalid address, 4xx from provider except 429) → failed
  immediately.
- **Delivery reports** come to `/api/v1/notifications/callbacks/{provider}?instance=<channel>` (anonymous, 64 KB at most; the signature decides, a wrong one is
  `notifications.callback.invalid_signature` and 3117 without saying what was wrong). They count until the message is finished:
  - `delivered` → status `delivered` and a line on the timeline. The same report again changes nothing, and nothing undoes a delivery.
  - not delivered (SMS, T5.05) → `failed`, also after `sent`, and everything that follows a failure follows: the timeline, another channel of the person for
    Critical unless that was done already, the next call of a roster (§10), "nobody reached". A report that is faster than the answer of the provider counts too.
  - Provider `webhook`: body `{ "messageId", "status": "delivered" }` signed like our webhooks with the endpoint's secret (5 min tolerance). SMS: §9.1.
- **Mobile push** (PSH §4.5): the messages that are due go in one call. What no phone got has failed at the first attempt; it is repeated in the background and may become `sent` later.
- **Alarm timeline**: for alarm contexts, status transitions `sent`, `delivered`, `failed`, `held` (no room in a quota, §11) are
  (and `nobodyReached`, below) posted as records `alarm.notificationStatus { alarmId, recipientLabel, channel, status, error? }`
  (`HistoryRecordKinds.AlarmNotificationStatus`, body `AlarmNotificationStatusBody`) appended with
  `IEventLogWriter` to the partition of the alarm's device (system alarms: `WP_SYS`). ALM skips them
  (lifecycle and replay), HIS stores them as alarm timeline rows only (the alarm row is untouched),
  the live journal of EVT leaves them out.
- Claims are leases (`claimed_until`, default 2 min): a message claimed by a worker that stopped is
  claimed again after the lease (delivered once after a restart). Webhook requests carry
  `X-Watchpoint-Message-Id` so receivers can deduplicate a retried delivery.
- **A node that stops** (#920, #924) begins no other message. The one that each channel instance is sending has 5 s more, and the note of what became of it 2 s
  after that; all instances at the same time, so 7 s together. This is work outside in the sense of HST §5.3 (`Deliveries`): it runs at the beginning of the stop, with
  the event log still there, also the server that belongs to the node, so the alarm gets its line. One that was sent is noted as sent.
  One that failed is not noted: it is tried again when its claim ends, by a node that has the time for what follows a failure (another channel, the next call).
- **A provider that hangs up** while its report is being taken (§9) stops nothing (#924): from the moment the message is found, noting the report and what follows it (another channel, the
  next call) has 10 s of its own. The same report again would change nothing, so nobody else would do it.
- A worker sends the messages of its batch one after the other and renews the claim of each right before sending it; a message whose claim
  another worker has meanwhile is left to that one (T5.05). The outcome is written only by the worker that holds the claim; a success of the
  former holder still counts while the message is not finished, a late failure does not. What remains: a node that dies, a send that is still
  running when the time of a stop is over, or one that takes longer than the lease, after the provider said yes and before the outcome is written → sent twice. Twice rather than never.
- **Nobody reached** (T5.05): a message about an alarm (kinds `alarm.*`) that nobody gets never disappears silently. It is so when the
  request has no recipient (`noRecipient`: empty group or roster, nobody who may see the alarm), no usable address (`noAddress`), no channel
  that could send it (`noChannel`), or when its last message failed for good and none was sent (`notDelivered`). What the site chose does not
  count: maintenance, and quiet hours of every recipient. Then:
  - `requests.unreached` keeps the reason, in the same transaction as the request; retrying a dead letter clears it;
  - the timeline of the alarm gets `alarm.notificationStatus` with status `nobodyReached` and the reason in `error`;
  - the system event `notifications.nobodyReached { alarmId, reason, count }`, at most one every 10 minutes per node, `count` = messages
    since the last one: a flood of alarms gives no flood of events, and an alarm rule on this event cannot call itself without end;
  - the health item `notifications.unreached` (HLT §5) is a warning for 24 h.
- A wrong ad-hoc address in an alarm rule does not refuse the whole request: its own message fails, the others are sent.
- An instance has one live channel, shared by its worker and the test endpoint. When the instance is changed, the next use creates
  the new channel, and the old one is closed when its last use ends: a send in progress is never cut off (T5.04b).
- Critical fallback candidates are the recipient's other channels with a usable address (preferred
  channels first, then e-mail, SMS, push) not already used by the request.
- **Messages about the licence never stand before one of an alarm** (#963). A worker takes one of `licence.*` only when nothing else is due for its channel instance, and one at a time:
  at worst an alarm waits for the one that is being sent. They have time: after the retries above, and after a permanent failure, they are tried every hour until a day
  is over (not `licence.test`, where somebody waits for the answer). A `licence.warning` older than 15 min is asked about before it is sent (`INotificationStillDue`, the host
  connects it to LIC): when its reason is gone it is `suppressed` with `notifications.message.no_longer_due`.
- Dead letters visible in *System → Notifications* with retry/discard (`config.notifications.edit`).

### 7.1 Channels interface

```csharp
public interface INotificationChannel
{
    ChannelKind Kind { get; }
    string InstanceId { get; }                         // "email-default", "sms-twilio", "sms-modem-1"
    ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct);
    ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct);
}
public sealed record DeliveryResult(DeliveryOutcome Outcome /* Sent | Transient | Permanent */, string? ProviderMessageId, string? Error);
```

`Error` is for technicians: a code of §13, a code of the provider, or a fixed beginning with the words of the system (`no connection: …`, `timeout`, `http 503`,
`smtp 550: …`, `SocketException: …`). A page that shows it says in the language of the person what it means (licence page: `deliveryError.ts`); a new beginning is added there.

Channel instances are configured as CFG object type `notifications.channel`. The document has the ids of secrets, never a value.
`POST/PUT /api/v1/notification-channels` takes new values next to the document (T5.05), by the path of their field:
`{ "document": {…}, "secrets": { "/sms/secret": "…" } }`, for `/email/password`, `/email/oAuth/clientSecret`, `/email/oAuth/refreshToken`,
`/webhook/signingSecret`, `/sms/secret` and `/sms/signingSecret`. They go to the vault (owner = the channel) and are in no answer, document or draft. A new value is
a new secret: the old one is used until the channel is saved, then deleted. A channel that is refused or deleted leaves none.
A stored secret goes only to the address it was entered for: a change of host, port, scheme, provider, address of the token, port of a modem or "without encryption allowed"
(`allowHttp`, `allowInsecure`) of any kind of channel needs the secret again, else it is refused (`enter_again`); a test sends through the stored channel only.

## 8. E-mail and webhook channels (T5.04)

### 8.1 SMTP (MailKit)

Settings: host, port, security (`startTls` default, `sslOnConnect`, `none` only with
explicit flag), authentication (`none`, `password`, `oauth2` with provider `microsoft365` |
`google` | `generic` — client credentials or refresh token stored in SEC), from address and
display name, reply-to, max message size, TLS validation (system/custom CA/pin, K §9.4).
MIME: multipart/alternative (text + HTML) with inline logo; attachments from FIL (≤ 20 MB total; who asks for the message checks that
its recipient may have them);
`Message-ID` with site domain; headers `Auto-Submitted: auto-generated`, `X-Watchpoint-Alarm`.
Connection pooling: one SMTP session reused for up to 50 messages or 60 s.

### 8.2 Webhook

Settings per endpoint: URL (https, or http with explicit flag), method POST, headers, body
template (JSON), HMAC-SHA256 signature header `X-Watchpoint-Signature: t=<unix>,v1=<hex>` over
`t.body` with a per-endpoint secret, timeout 10 s, TLS options. 2xx = sent; 429/5xx/timeouts =
transient; other 4xx = permanent. Presets: Microsoft Teams (Adaptive Card JSON), Slack
(blocks), generic.

## 9. SMS channel (T5.05)

### 9.1 HTTP providers

Settings (`sms`): `provider` (`generic`, `twilio`, `vonage`), `from`, `account`, `username`, `secret`, `signingSecret`, `callbackUrl`, `short`, `timeoutSeconds`, `tls`;
for `generic` also `url`, `allowHttp`, `method`, `format`, `bodyTemplate`, `authentication`, `authHeader`, `authScheme`, `headers`, `successPath`, `successValues`,
`idPath`. Numbers are E.164 (`+`, 7 to 15 digits, no leading 0); whether one exists only the provider knows, so no library for phone numbers.

| | Request | Accepted when | Reports |
|---|---|---|---|
| **generic** | Address and body with `{{to}}`, `{{toDigits}}`, `{{from}}`, `{{text}}`, `{{id}}`, `{{callback}}`, `{{username}}`, `{{secret}}`, escaped for JSON, a form or an address; `basic`, or the secret in a header | 2xx, and `successPath` (`messages.0.status`) has one of `successValues` when set | `{ "messageId", "status": "delivered" or "failed", "error" }`, signed like our webhooks with `signingSecret` |
| **twilio** | Messages API, basic authentication: `account` with the auth token, or `username`, the SID of an API key; `from` is a number, a name or a messaging service (`MG…`) | 2xx | `X-Twilio-Signature` with the auth token (`signingSecret`, else `secret`) over our own `callbackUrl`, which names the message |
| **vonage** | SMS API, `type=unicode` when the text needs it, `client-ref` = our id | Every part has status 0 | Signed with HMAC-SHA256 or -SHA512 and `signingSecret` (not MD5); the message is the signed `client-ref` |

- Reports come only when `callbackUrl` (https) is set, the public address of the site. Without them an SMS stays `sent`: taken by the provider.
- **What it cannot read counts as a passing failure**: tried again, rather an SMS twice than none. Failed for good: 4xx except 429, codes of Vonage other than 1 and 5.
- **The provider's own words are never kept**: they repeat the number and the text. The timeline and the log have the code (`twilio 21211`), or `http 500`.
- `{{secret}}` is refused in the address and `Authorization` in `headers`: addresses and settings are read by others. A placeholder cannot choose the host. A gateway
  that wants its password in the address is therefore not supported. No redirects, answers of 64 KB at most.
- A text has 6 parts at most (GSM-7 or UCS-2), the rest is cut with `...`. The quota (§11) counts messages, not parts.
- **The provider gets** the number, the priority, the title of the alarm, the device and the time (default text, §6.1), no person (§6.2). With `short` every message
  of the channel except a verification code only says "Critical alarm. Open Watchpoint: <link>" (a summary: how many), whatever the templates say.

### 9.2 GSM modem

> **Not tried with a real modem** (none was at hand). Written from 3GPP TS 23.038, 23.040, 27.005 and 27.007, tested against a stand-in over TCP and over a
> pseudo-terminal of Linux. Try it with the modem of the site before you rely on it.

Settings (`sms`): `provider: "modem"`, `secret` = the PIN of the SIM, `short` as in §9.1, and `modem`: either `node` (name or id), `port` (`/dev/…`, `COM3`), `baud`
(115200), `parity`, `flowControl` for a serial port, or `host` and `tcpPort` for a serial gateway (raw TCP). A connection to a gateway is not encrypted: keep
it in the network of the site.

- **One node uses a modem at a time**, in the whole site: a row (`modems`) says who, for 2 min, renewed every 30 s. A serial port belongs to the node that is named. A
  gateway goes to any node, to the next one at once when that node stops, after 2 min when it dies. The named node has its port at once when it starts again.
- **A modem belongs to one channel** (`modem_in_use`), in a direct change and in a draft, also when the other channel is switched off: two would open the same port and
  try the PIN twice. The same port at a node written once by its name and once by its id counts as the same.
- **Linux**: the account of the service must be allowed to use the port, usually by the group `dialout` (`usermod -aG dialout <account>`, then start the service
  again); without it health says `unreachable`. The package of the service does not exist yet; it can do it later.
- **The node is away** (2 min without a sign of life): Critical goes to another channel of the person at once, somebody on duty to the next call; the others are tried
  again as after any failure (`notifications.modem.not_ready`). No quota is used up. Every node watches and says it, so nothing depends on the one that is gone.
  A test from another node than the one with the modem answers `notifications.modem.not_ready`.
- **Start** of a line: `AT` (after an ESC that ends a message left half written), `ATE0`, `AT+CMEE=1`. **Before each message and every 30 s**: `AT+CPIN?`, `AT+CREG?`
  (else `AT+CEREG?`, `AT+CGREG?`), `AT+CSQ`, `AT+CMGF=0`. The line stays open.
- **The PIN is tried once.** Three wrong ones block the SIM, so it is noted in the database before it is sent and forgotten when the SIM opens: a refused PIN is not tried
  again by any node or after a restart, until somebody enters one anew. A modem that loses power in that very moment needs it entered again, too. What is not 4 to 8
  digits is never sent.
- **Messages**: PDU mode, GSM-7 or UCS-2 (Arabic, emoji), up to 6 parts with a header (UDH), never divided within a character; validity one day. One command at a time;
  30 s for an answer, 60 s for the network.
- **Failed for good**: only what the network says of the number (`+CMS ERROR` 1, 28) or of a wrong message (304, 305). Everything else is tried again, also an answer
  that did not come: rather twice than never, and then all parts again. Any error of a line closes it. The timeline has the code (`modem 38`, `modem noNetwork`).
- "Sent" means taken by the network; delivery reports are not asked for.
- **Health** (HLT §5): `ready`, `unreachable`, `silent`, `noSim`, `pinMissing`, `pinRefused`, `blocked` (PUK), `noNetwork`, `nodeAway`, and the signal. A fault that is
  still there at the second look: `notifications.modemFault { channel, status }`, once an hour for a channel.
- Not now: **inbound SMS acknowledgement**: messages `ACK <code>` from a
  phone number belonging to a user with `alarms.acknowledge` on that alarm acknowledge it (code =
  6-character per-message token included in the SMS); audited; replies "Acknowledged" /
  "Not allowed". NOT-U-051 and NOT-U-052 belong to it.

## 10. On-call rosters (T5.05)

A roster says who is told of an alarm at a given time, and who when nobody of them can be reached. Document `notifications.roster` (CFG, and quick edits):

| Field | Meaning |
|---|---|
| `name`, `timeZone` | The zone of ranges and dates; none = the site's |
| `entries[]` | `order`, `recipients` (users and contacts, in the order of calling) and when: `calendar` (SCH key), `ranges` (`days`, `start`, `end`), `from`, `to`. What is given must hold together |
| `fallback` | Recipients as in a `Notify` action, no roster. **Required, and at least one must have an address that can be used** (verified, with a channel for it) when the roster is saved |

- **On duty** are the people of all entries in force, in their order. A range whose end is not after its start ends on the next day and belongs to the day on which
  it **begins**: a night from Friday to Saturday is one of Friday, for `days` and for `from`/`to`. Times are local, also when the clock changes.
- **Swap**: an entry with a date in force replaces the entries of a higher `order`. An entry without dates only adds people.
- **Told**: everybody on duty at once. When none of them can be reached (nobody on duty, no usable address, no channel, no right to see the alarm, disabled), the
  fallback, at once. When that reaches nobody either, it is said (§7, nobody reached). For `alarm.raised` and
  `alarm.escalated` the fallback is told as well when every message to the people on duty **fails for good**, whoever else got one: within 10 s, or about a
  minute when the node that saw the failure died. Quiet hours do not hold for somebody who is told through a roster.
- **One after the other**: with `"step": "00:05:00"` at the roster in the action (`true` = 5 min; 1 min to 4 h), for `alarm.raised` and `alarm.escalated`: the first
  person now, the next one after each step as long as nobody acknowledged the alarm, the fallback last. Who cannot be reached costs no step, and when every
  message of a call fails for good, the next call does not wait for its time. An SMS may be reported as not delivered long after it was sent, so a call without a step stays 4 h after its last SMS. An alarm
  that is acknowledged, shelved or closed when the next call is due ends the calls.
- **The next call is a row** (`roster_calls`), stored in the transaction of the messages of the call before; without a step it has no time and goes when somebody was reached. Every node looks for calls that are due (every 10 s) and
  asks ALM for the alarm; the id of the row is the id of the request, so a call is made once, also when a node dies between two steps. A node that does not know
  the alarm waits 5 min, then the call is made: once too often rather than never. A call that fails is tried for an hour, then it counts as nobody reached.
- The people of the later calls are those on duty when the alarm was raised. Subscribers (§4.1) are told with the first call only. What maintenance does was decided
  then as well.
- **A contact of a roster cannot be deleted** (`notifications.contact.in_use`, 409), but erased for privacy (§5). Health names the rosters whose fallback reaches nobody
  any more (HLT §5 `notifications.rosters`): a user disabled, an address changed, a contact erased.
- **A roster that an alarm rule names cannot be deleted** (`notifications.roster.in_use`, 409, or a problem of the draft; `reason` has the names of the rules, also of
  those switched off). NOT asks ALM for the `Notify` actions, in force or as the draft leaves them (`IAlarmNotifyActions`).
- The calendars of a roster are reported to SCH (§7.1): a calendar in use is not deleted.
- `GET /api/v1/rosters/{id}/on-duty?at=`: `onDuty` and `fallback` with `kind`, `id`, `name`, `reachable`, and `usesFallback`.
- `GET /api/v1/rosters/{id}/plan?from=&to=` (days, both included, at most 62; T5.05b): the same for every day in the time zone of the roster: `timeZone`, `fallback` and
  `days[]` with `date` and `spans[]` (`from`, `to`, `onDuty`, `usesFallback`). The spans of a day have no hole; a new one begins where the people on duty change.
- The audit has the ids of users, groups and contacts, never an ad-hoc address.

## 11. Flood summaries and quotas (T5.05)

Both are decided right before a message is sent, with counters in the database (`quota_counters`), in one transaction with the message: they hold for all nodes
together, and a message is counted once, also when it is tried again or its node dies. The counters are named by a hash of the address, never the address.

**Flood.** The first `Notifications:Flood:Threshold` (5) alarm messages to one address over one channel instance in a window of `Notifications:Flood:Window`
(2 min) go as they are; the others wait (`held`) until the window ends and become **one summary** (kind `alarm.summary`).

- Windows begin at fixed times, the same for every node. A threshold or a window of 0 switches summaries off.
- Critical messages never wait, but count.
- A summary says how many alarms, how many of each priority, the place they have in common, how many of them are over, and names the five most urgent. An alarm that
  sent several messages counts once, with the last. Its link opens `/alarms`. One message that waited alone goes as it is.
- The summary, its place in the quota and the messages it stands for are stored in one transaction. These are `summarised`, then share its fate: the timeline
  of each alarm says that it was sent or that it failed, and what follows a failure follows (nobody reached §7, the next call of a roster §10).
- Not for a generic webhook or one with a body of its own: a program reads it. Teams and Slack get summaries.

**Quotas** of a channel instance (`quota` in its document; what is not set has the default):

| Field | SMS | E-mail | Others |
|---|---|---|---|
| `perHour` | 100 | 2,000 | none |
| `perDay` (UTC) | 500 | none | none |
| `perRecipientPerHour` | 20 | none | none |
| `criticalBeyondQuota` | `false` | `false` | `false` |

- **20 % of the day, at least 20 messages, are kept for Critical**; a quota of 20 a day or less is for Critical alone. The limits by the hour do not hold for Critical,
  but Critical messages count there.
- **No room:** any other message waits for the next full hour (`error` = `quota`). Alarm messages then go as a summary, so a full quota does not grow a queue. Other
  kinds go one by one and fail after 24 h (`notifications.quota.exceeded`). A verification code is refused at once: it would be outdated.
- **Somebody on duty does not wait** (`messages.on_duty`): a message of a roster (§10) about a new or escalated alarm that finds no room goes at once over the
  other channels of that person; when none is left it has failed, and the next call is made right away. So does one that waited in a flood when the window ends without
  room. The two minutes of a flood hold for them too, but the step time of the roster goes on meanwhile.
- **A Critical message without room** (the day is used up, the reserve too) fails at once: the recipient's other channels are tried (§7), then it stops. With
  `criticalBeyondQuota` ("send and warn") it is sent, and health warns.
- **It is said:** the system event `notifications.quotaReached { channel, limit: day | hour | recipient, critical }`, once an hour for a channel in the whole site and
  once more when it stops Critical; the timeline (`held` with `quota`, or `failed`); health (`notifications.quotas`, HLT §5). Nothing of this sends by itself, so
  it cannot start a flood.
- **Messages about the licence** (`licence.*`, #963) count in the quotas, and take at most a tenth of each limit of the instance (at least one message), only while a quarter of it
  stays free; the last also holds for `perRecipientPerHour`. Else they wait for the next full hour (`error` = `licence_room`) and fail after 24 h. Why not beyond the quota, as
  Critical can: a quota may be a limit of the provider or of the costs, and what goes over it could stop the alarm messages of that day; a licence has weeks. That they wait is no
  used-up quota: no event, no health warning. With a limit so small that none ever fits (1 per hour or per recipient, 20 per day, which are all kept for Critical),
  `INotificationReach` says so of the channel, and LIC hands over nothing (LIC §10).

## 12. Data, API

Tables (`wp_notifications`): `messages` (also `channel_instance`, `culture`, `time_zone`,
`text_body`, `claimed_until`, `device_id`, `alarm_partition`, `fallback_channels`, `attachments`, `admitted_at`, `summary_id`, `on_duty`, `quiet_calendar`),
`requests` (id, kind, template_key, model, priority, context, dedup_key, created_at, unreached), `channels`,
`templates`, `contacts`, `subscriptions`, `verifications` (user, channel, address, code hash,
expiry, attempts, verified_at), `user_settings` (T5.04); `rosters`,
`roster_calls` (id, request_id, after_id, alarm_id, due_at, settled, step_seconds, channels, people, turns),
`quota_counters` (scope, window_start, count; kept for two days), `modems` (instance, holder, held_until, status, signal, tried_pin) (T5.05); `push_site`,
`push_phones`, `push_repeats`, `push_removals` (PSH §4, T10.02).

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/notifications/messages?status=&channel=&alarmId=&from=&to=` | `config.notifications.view` | Outbox / history |
| `POST /api/v1/notifications/messages/{id}/retry`, `DELETE …` | `config.notifications.edit` | Dead letters |
| `POST /api/v1/notifications/test` `{ channelInstance, address }` | `config.notifications.edit` | Test message |
| `GET/POST/PATCH/DELETE /api/v1/notification-channels…`, `…/templates…`, `…/contacts…`, `/api/v1/rosters…` | `config.notifications.view/edit` | CFG-backed CRUD (quick edit or drafts) |
| `GET /api/v1/notifications/push` | `config.notifications.view` | How the site stands with the push relay (PSH §4.2) |
| `POST /api/v1/notifications/push/registration` `{ code }` | `config.notifications.edit` | Registers the site at the push relay; audited as `notifications.push.registered` |
| `POST /api/v1/notification-templates/preview` | `config.notifications.edit` | §6.3 |
| `GET /api/v1/rosters/{id}/on-duty?at=` | `config.notifications.view` | Who is on duty (§10) |
| `GET/POST/PUT/DELETE /api/v1/users/{id}/subscriptions…` | `config.notifications.edit` | Subscriptions of a user |
| `GET/POST/PATCH/DELETE /api/v1/me/subscriptions…` | `operate.notifications.subscribe` | Own subscriptions |
| `POST /api/v1/me/contact-verification` `{ channel }` / `…/confirm { code }` | authenticated | Verify own e-mail/phone |
| `POST /api/v1/notifications/callbacks/{provider}` | provider signature | Delivery status callbacks |
| `GET/PUT /api/v1/me/notification-settings` | authenticated | Own quiet hours, deliver later, preferred channels |

T5.04 implements the channel, template and contact CRUD as quick edits (`/notification-channels`,
`PUT/DELETE /notification-templates/{id}`, `/notification-contacts`) next to the CFG object types
`notifications.channel`, `notifications.template`, `notifications.contact` (applier in the publish
transaction). T5.05 adds `/rosters` (`GET/POST/PUT/DELETE`, `If-Match`), `notifications.roster` and the subscriptions of other users.

## 13. Settings, errors, security

| Key | Default |
|---|---|
| `Notifications:Flood:Threshold` / `Window` | 5 / 2 min (0 = no summaries, §11) |
| `Notifications:Retry:Delays` | 10 s, 30 s, 2 min, 10 min, 30 min |
| `Notifications:Retention` | 90 days (messages), then purged. The rows of requests stay at least 31 days, longer than the log keeps the records they came from, but without what the message said |
| `Notifications:Dedup:Window` | 10 min |
| `Notifications:PublicWebUrl` | `<Web:PublicUrl>/app/web`, without it none (deep link `link.web` = `<url>/alarms/<id>`; no web link when unset) |
| `Notifications:MobileLinkScheme` | `watchpoint://` (`link.mobile` = `<scheme>alarms/<id>`) |
| `Notifications:CriticalFallbackAfter` / `ClaimLease` / `BatchSize` | 3 failures / 2 min / 20 |
| `Notifications:VerificationCodeLifetime` / `VerificationMaxAttempts` | 15 min / 5 |
| `Notifications:SystemEvents:Rules` | none |
| `Notifications:Push:RelayUrl` | none (no push; PSH §4.2) |

Errors: `notifications.channel.not_found`, `notifications.channel.unavailable`,
`notifications.template.invalid` (args placeholder, line), `notifications.recipient.no_address`,
`notifications.address.unverified`, `notifications.address.invalid`,
`notifications.quota.exceeded`, `notifications.callback.invalid_signature`,
`notifications.modem.not_ready`, `notifications.request.invalid`, `notifications.address.forbidden`,
`notifications.channel.invalid` (args reason), `notifications.template.not_found`,
`notifications.message.not_found`, `notifications.message.not_dead_letter`, `notifications.message.no_longer_due`,
`notifications.contact.not_found`, `notifications.contact.invalid`, `notifications.contact.in_use`,
`notifications.roster.not_found`, `notifications.roster.invalid`, `notifications.roster.in_use` (args reason),
`notifications.subscription.not_found`, `notifications.subscription.invalid`, `notifications.calendar.unknown` (arg `calendar`),
`notifications.verification.expired`, `notifications.verification.invalid_code`,
`notifications.verification.too_many_attempts`, `notifications.preview.no_sample`, and of the push relay (PSH §4.2, §4.3)
`notifications.push.not_registered`, `notifications.push.no_relay`, `notifications.push.no_key`,
`notifications.push.unreachable`, `notifications.push.code_refused`, `notifications.push.licence_revoked`,
`notifications.push.site_disabled`, `notifications.push.clock`, `notifications.push.refused`,
`notifications.push.too_many_phones`, `notifications.push.phone_invalid`,
`notifications.push.pending`, `notifications.push.not_handed_over`, `notifications.push.throttled`, `notifications.push.phone_gone`.

Security: message bodies never contain secrets or signed file URLs; no field that names a person leaves by SMS (§6.2); personal data (addresses,
bodies) purged after retention and included in privacy erasure (HIS §12 hooks); webhook targets
restricted to configured endpoints (no ad-hoc URLs from scripts in M8 unless allow-listed);
inbound SMS ack off by default and limited to verified phones.

## 14. Observability

| EventId | Level | Message |
|---|---|---|
| 3100 | Debug | Notification request {RequestId} kind {Kind}: {Messages} messages |
| 3101 | Debug | Notification request {RequestId}: recipient {Recipient} skipped on {Channel} ({Reason}) |
| 3102 | Information | Notification request {RequestId} kind {Kind} suppressed by maintenance ({Mode}) |
| 3110 | Information | Message {MessageId} sent via {Channel} |
| 3111 | Warning | Message {MessageId} via {Channel} failed ({Outcome}): {Error}; attempt {Attempt} |
| 3112 | Error | Message {MessageId} dead-lettered |
| 3113 | Information | Message {MessageId} falls back from {From} to {To} |
| 3114 | Warning | Alarm timeline record of alarm {AlarmId} could not be written |
| 3115 | Warning | Delivery worker {Channel} failed; retrying |
| 3116 | Information | Purged {Count} notification messages older than {Before} |
| 3117 | Warning | Delivery callback of {Provider} refused: invalid signature |
| 3118 | Warning | Notification hook of {Source} failed |
| 3119 | Warning | A message about alarm {AlarmId} reached nobody ({Reason}) |
| 3120 | Warning | Quota of {Channel} reached ({Limit}; critical: {Critical}) |
| 3121 | Error | A summary of {Channel} could not be made; it is tried again |
| 3122 | Warning | On-call roster {RosterId} of a message does not exist |
| 3123 | Warning | The next call of a roster for alarm {AlarmId} failed; it is tried again |
| 3124 | Warning | Template {Key} for SMS or push uses personal data; the shipped text is sent instead |
| 3130 | Warning | GSM modem {Instance}: {Status} (signal {Signal}) |
| 3140 | Warning | Push relay: {Problem} |
| 3141 | Information | Push relay: answers the site again |
| 3142 | Error | Push relay: the registration of the site by user {UserId} could not be written in the audit |

Metrics: `watchpoint.notifications.messages` (counter: channel, outcome),
`watchpoint.notifications.queue.depth` (gauge per channel), `watchpoint.notifications.latency`
(histogram request → sent), `watchpoint.notifications.template.missing_values` (counter).

## 15. Tests

| Id | Test |
|---|---|
| NOT-U-001 | Request validation; dedup window |
| NOT-U-002 | Recipient expansion: users, groups, contacts, ad-hoc addresses (permission) |
| NOT-U-003 | Disabled/template users excluded |
| NOT-U-004 | Alarm visibility check per user (scope and priority range) |
| NOT-U-005 | Subscriptions matching (kinds, priority, locations, categories, types) intersected with rights |
| NOT-U-006 | Quiet hours: drop vs delay; Critical always delivered |
| NOT-U-007 | Maintenance policy Suppress / CriticalOnly |
| NOT-U-008 | Language and time zone per recipient in rendering |
| NOT-U-009 | Unverified addresses skipped (except verification) |
| NOT-U-010 | Template renderer: placeholders, sections, filters, escaping HTML/JSON |
| NOT-U-011 | Template validation: unknown placeholders with line numbers |
| NOT-U-012 | Default templates exist for all kind × channel × culture; Arabic HTML RTL |
| NOT-U-013 | SMS segment computation GSM-7/UCS-2 |
| NOT-U-014 | Preview with latest alarm data |
| NOT-U-015 | Outbox enqueue transactional with request |
| NOT-U-016 | Worker priority order and SKIP LOCKED batching |
| NOT-U-017 | Retry delays; permanent vs transient classification |
| NOT-U-018 | Dead letter after last retry; retry/discard API |
| NOT-U-019 | Critical fallback to next channel |
| NOT-U-020 | Alarm timeline status records posted to the alarm partition |
| NOT-U-076 | Messages queued at the same time wake the worker once, and no sender fails (T5.04d) |
| NOT-U-021 | Provider callbacks update delivered status (signature validated) |
| NOT-U-022 | SMTP: MIME structure, headers, attachments limit, inline logo |
| NOT-U-023 | SMTP security modes and TLS validation options |
| NOT-U-024 | SMTP OAuth2 token acquisition and refresh (fake token endpoint) |
| NOT-U-025 | SMTP session reuse limits |
| NOT-U-026 | Webhook signature format and verification sample |
| NOT-U-027 | Webhook status classification |
| NOT-U-028 | Teams/Slack presets render valid JSON |
| NOT-U-029 | Channel instances as CFG object types (validation, secrets) |
| NOT-U-030 | ALM hook: Notify action → request with alarm model |
| NOT-U-031 | ALM escalation step → notify groups |
| NOT-U-032 | MNT notifier: start/reminders/end messages to notify group |
| NOT-U-033 | System event notifier rules (health, quota, modem) |
| NOT-U-034 | Contacts CRUD and privacy flags |
| NOT-U-035 | Contact verification flow (codes, expiry, attempts) |
| NOT-U-036 | Messages query filters and permission |
| NOT-U-037 | Retention purge |
| NOT-U-038 | Deep links use configured public web URL |
| NOT-U-039 | Translations coverage of templates and errors |
| NOT-U-040 | Test endpoint per channel |
| NOT-U-041 | Generic HTTP SMS provider: templates, auth, success path; the secret and the texts are never read as placeholders |
| NOT-U-042 | Twilio request format and status callback parsing |
| NOT-U-043 | Vonage request format and status callback parsing |
| NOT-U-044 | E.164 validation |
| NOT-U-045 | GSM PDU encoding GSM-7 (spec examples) |
| NOT-U-046 | GSM PDU encoding UCS-2 (Arabic) and concatenated UDH |
| NOT-U-047 | AT session: init sequence, PIN, registration, errors (+CMS/+CME) |
| NOT-U-048 | AT session timeouts and serialisation |
| NOT-U-049 | Modem health reporting |
| NOT-U-050 | Modem over TCP transport |
| NOT-U-051 | Inbound SMS ack: valid code and authorised phone → acknowledge; others refused; audited |
| NOT-U-052 | Inbound SMS ack disabled by default |
| NOT-U-053 | Roster on-duty: calendars, ranges, dates, overrides by order, fallback |
| NOT-U-054 | Roster escalation sequence; cancelled on acknowledgement |
| NOT-U-055 | Roster on-duty API |
| NOT-U-056 | Flood threshold and summary content |
| NOT-U-057 | Critical alarms bypass summarising |
| NOT-U-058 | Quotas per channel per hour/day |
| NOT-U-059 | Per-recipient quota; Critical exceeds recipient quota only |
| NOT-U-060 | Quota reached system event once per hour |
| NOT-U-061…070 | Subscriptions API for self and for others, permission checks (061…063), filters UI contract (JSON) (064), time-zone edge cases for quiet hours (DST) (065), delayed delivery at end of quiet period (066), quiet hours of one subscription (067). 068…070 are free |
| NOT-U-071 | Quiet hours need a calendar that exists and report it, for subscriptions and user settings, without deleted accounts; the user is told when it is gone (T3.02f) |
| NOT-U-072 | Concurrent uses of an instance share one channel; nothing is closed (T5.04b) |
| NOT-U-073 | Instance changed during a send: the send ends on the old channel, which is closed after its last use; the next use has the new settings (T5.04b) |
| NOT-U-074 | An instance deleted and created again under the same name, or read before a change, never uses the older settings (T5.04b) |
| NOT-U-075 | System events: once per kind and subject in the window; another item is notified; without a declared subject once per kind and entity (T5.04c) |
| NOT-I-001 | SMTP to a MailHog-compatible test server (Mailpit container, MIT): alarm e-mail content, attachments, RTL |
| NOT-I-002 | Webhook to a test receiver: signature verified, retries on 503 |
| NOT-I-003 | Node restart with queued messages: delivered once after restart |
| NOT-I-004 | Simulator alarm → e-mail + timeline status records in alarm history |
| NOT-I-005 | Two concurrent workers on the same channel (single node, simulating M9) never send a message twice |
| NOT-I-006 | Load: 1,000 alarms in 1 min to 20 recipients → flood summaries, quotas respected, no crash |

## 16. Tasks

| Task | Sections | Tests |
|---|---|---|
| T5.04 | §4–§8, §12–§14 | NOT-U-001…NOT-U-040, NOT-I-001…NOT-I-006 |
| T5.04b | §7 (channels in use) | NOT-U-072…NOT-U-074, NOT-I-005 |
| T5.05 | §9–§11 | NOT-U-041…NOT-U-070 |
| T3.02f | §4.2 (calendars of quiet hours) | NOT-U-071 |
| T5.04c | §4 (deduplication of system events) | NOT-U-075, EVT-U-032 |
| T5.04d | §4 step 6 (waking the worker) | NOT-U-076, NOT-I-006 |
