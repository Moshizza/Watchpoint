# C-MQTT — MQTT Connector

| | |
|---|---|
| Spec id | C-MQTT |
| Projects | `src/integrations/Watchpoint.Integration.Mqtt` (package), tests `tests/integrations/Watchpoint.Integration.Mqtt.Tests` |
| Package id | `watchpoint.integration.mqtt` (builtin, licence class `standard`) |
| Milestone | M4 |
| Tasks | T4.06 |
| Event id range | 5300–5399 |
| Reference | OASIS MQTT 3.1.1 and MQTT 5.0 standards (public) |

## 1. Purpose and scope

Subscribe to an MQTT broker and turn messages into devices, properties and events using
**topic mappings**; publish messages for commands. Typical uses: IoT sensors (temperature,
leak, air quality, occupancy), building gateways, edge devices, custom systems publishing their
status.

Supported: MQTT 3.1.1 and 5.0 client, TCP and TLS (system trust, custom CA, pin), username/
password and client certificate authentication, QoS 0/1/2 subscriptions, retained messages,
persistent sessions, last-will based availability, JSON / plain / number / boolean payloads,
automatic device creation from topic wildcards.

Not in scope v1: Sparkplug B (planned as a separate mapping kind later), WebSockets transport,
acting as a broker.

## 2. Dependencies

Abstractions, SDK, **MQTTnet 4.x** (MIT) client. `System.Text.Json` with JSON Pointer /
restricted JSONPath evaluator implemented in the package (`$.a.b[0]` subset). Tests: MQTTnet
in-process server and an Eclipse Mosquitto container (EPL-2.0/EDL-1.0, test-only, not
distributed).

## 3. Layout

Log event ids: 5300–5399 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Integration.Mqtt/
├── manifest.json, settings/mqtt.settings.json
├── types/mqtt.broker.json (server), mqtt.device.json (generic device for "custom" mappings)
├── i18n/, docs/
└── src/
    ├── MqttConnector.cs, MqttSession.cs (MQTTnet client wrapper, reconnect, subscriptions)
    ├── Mapping/TopicPattern.cs (+ captures), MappingRule.cs, PayloadDecoder.cs, JsonPathLite.cs, ValueMapper.cs
    ├── Inventory/DynamicInventory.cs (devices from captures)
    ├── Commands/PublishMapper.cs
    ├── MqttDiagnostics.cs, MqttCounters.cs, MqttMessages.cs, SecretMask.cs, MqttLog.cs
```

## 4. Settings (`settings/mqtt.settings.json`)

| Field | Type | Default | Rules |
|---|---|---|---|
| `host`, `port` | string, integer | required; port empty | without a port: 8883 with TLS, 1883 without |
| `protocolVersion` | enum `3.1.1`, `5.0` | `5.0` | |
| `tls.enabled` | boolean | true | TLS is on unless it is `false`; plain TCP also needs `allowPlain: true`, else `mqtt.settings.plain_not_allowed` |
| `allowPlain` | boolean | false | permits plain TCP, does not choose it; its help text warns |
| `tls.mode` | `system`, `customCa`, `pin` | system | `customCa` also checks the host name; no mode switches validation off |
| `tls.customCaCertificate` | string (PEM) | null | required with `customCa` |
| `tls.pinSha256` | string | null | SHA-256 of the SubjectPublicKeyInfo of the broker's certificate (K §9.4), hex or base64, required with `pin`; the name is then not checked |
| `clientId` | string ≤ 64 | `watchpoint-<connectionId short>` | unique per broker; cluster failover reuses it (M9) |
| `cleanSession` | boolean | false | persistent session so QoS 1/2 messages queued at the broker during reconnects are not lost; MQTT 5 session expiry 24 h (warning 5312 when the broker grants less) |
| `keepAlive` | duration | PT30S | |
| `auth.username` | string | null | password in secret `password` |
| `auth.clientCertificate` | boolean | false | certificate + key in secrets `clientCertificate`, `clientKey` |
| `availability` | `{ topic, onlinePayload, offlinePayload }` | null | for the server health (e.g. a gateway's LWT) |
| `mappings` | array (≤ 2,000) of mapping rules (§5) | required ≥ 1 | |
| `maxMessagesPerSecond` | integer | 5,000 | above → messages coalesced per topic (latest) and warning |
| `maxDevices` | integer ≤ 50,000 | 10,000 | dynamic device creation cap |
| `maxPacketBytes` | integer 1024…268,435,455 | 1,048,576 | largest message taken. MQTT 5: told to the broker, which does not send larger ones. A larger message that still arrives (3.1, 3.1.1) is acknowledged, dropped and counted (`oversized`, warning 5314) |
| `maxQueuedMessages` | integer 1…1,000,000 | 20,000 | QoS 0 messages waiting to be processed, together at most 64 MiB of payload; beyond either the oldest is dropped and counted (`queueDropped`, warning 5313) |
| `staleAfter`, `deviceOfflineAfter` | duration | null | for every rule (§5) |

Saving a connection checks the types of every field, inside `tls`, `auth` and `availability` too, and refuses unknown
members there with their path (SCM §4.4). Rules that join several fields (a certificate for `customCa`, `allowPlain` for
plain TCP) are checked by the connector when it starts. Settings saved before a check existed keep running; saving them
again asks for valid ones.

Secrets: `password` (password), `clientCertificate` (certificate), `clientKey` (privateKey).

## 5. Mapping rules

```json
{
  "id": "sensors-temperature",
  "topic": "site/{building}/{deviceId}/temperature",
  "qos": 1,
  "device": {
    "nativeId": "{deviceId}",
    "type": "generic.analog-input",
    "name": "{deviceId} temperature",
    "parent": null,
    "attributes": { "unit": "°C", "warningAbove": 30, "alarmAbove": 40 },
    "locationHint": "{building}"
  },
  "payload": { "format": "json", "path": "$.value", "timestampPath": "$.ts", "timestampFormat": "unixMs" },
  "property": "measurement.value",
  "scale": 1, "offset": 0
}
```

| Field | Rules |
|---|---|
| `topic` | MQTT filter with **named captures** `{name}` matching one level (`+`) and optional final `{name*}` matching `#`. Converted to a subscription filter (`site/+/+/temperature`); captures extracted on receive |
| `device.nativeId` | template over captures (required); devices are created dynamically on first message (§6.1) |
| `device.type` | standard or package type id; `mqtt.device` for custom mappings |
| `property` / `event` / `health` | exactly one target: a property path; an event path (each message = one event, `payload.eventFields` maps JSON paths → event payload fields); or `health` (`payload.map` value → connectivity) |
| `payload.format` | `json`, `text`, `number`, `boolean` (`true/false/1/0/on/off/open/closed` configurable by `payload.trueValues`/`falseValues`) |
| `payload.path` | JSON path subset: `$`, `.name`, `['name']`, `[index]` |
| `payload.map` | object raw → value (enum mapping, booleans to enums…) |
| `timestampPath` / `timestampFormat` | `iso8601`, `unixS`, `unixMs`; absent → receive time |
| `retainedAsInitial` | boolean, default true — retained messages give initial values on connect |
| `staleAfter` | duration — if no message for this long, the property quality becomes `Uncertain` (devices that publish periodically). Default: the connection's `staleAfter`. Reported once, with the last value; the next message restores `Good` |
| `deviceOfflineAfter` | duration — no message on any rule for the device → device offline |

Rules are validated (topic syntax, captures used in templates exist, target exclusivity,
JSON path syntax, type/property compatibility against `knownTypes.json` as in C-MODBUS §5.2).
Several rules may target the same device (different properties).

### 5.1 Commands

```json
{ "id": "relay-commands", "device": { "nativeId": "{deviceId}" , "match": "relays/{deviceId}/state" },
  "commands": {
    "switchable.switchOn":  { "topic": "relays/{deviceId}/set", "payload": "{\"on\":true}", "qos": 1, "retain": false },
    "switchable.switchOff": { "topic": "relays/{deviceId}/set", "payload": "{\"on\":false}", "qos": 1 },
    "pulse.pulse":          { "topic": "relays/{deviceId}/pulse", "payload": "{\"ms\":{args.duration.ms}}" }
  } }
```

Command mapping placeholders: captures of the device (stored as device attributes `mqtt.captures`
at creation), `{args.<name>}` with formatters (`.ms`, `.s`, JSON-escaped strings). The command
completes `Succeeded` when the broker acknowledges the publish (QoS 1/2) or immediately (QoS 0);
effect verification is CMD's job through the state property (expectedEffect). MQTT 5:
optional request/response (`responseTopic` + correlation data) — `"awaitResponse": { "path":
"$.ok", "timeout": "PT5S" }` maps the reply to success/failure.

## 6. Behaviour

### 6.1 Dynamic inventory

- Static part: server `mqtt.broker` (native id `broker`).
- Devices appear when a message matches a rule and its `nativeId` is new: the connector adds it
  to its in-memory inventory (persisted in `IConnectionStore` key `inventory`, ≤ 1 MB → beyond
  that, compressed list of native ids + rule ids; attributes rebuilt from rules) and calls
  `ReportInventoryChanged` (debounced 2 s, batched). Import follows the connection's auto-import
  setting (REG/IRT): with auto-import off, new devices show as *discovered* in the UI.
- Messages for not-yet-imported devices are held by the sink for at most 30 s (S3, IRT §7.4): with auto-import, a
  new device's first messages are delivered once it is imported. Messages of a device not imported in that time are
  dropped — after import, retained messages provide initial values on the next reconnect or the "refresh" command
  (re-subscribe to the rule's topic to receive retained values again).
- `device.attributes` (one string, number or boolean each; strings may have captures) are the attributes of the devices of the rule, checked by their type at the
  import. The rule is where they are kept: what it says replaces what was changed at the device, with the next inventory report.
- `locationHint` is passed as `suggestedLocation` (REG §8): the review of the found devices (UIF §7.2) shows it, and the person decides. Nothing is put there without.
- After a restart both are made from the rules as they are then; the store keeps the rule and the captures of a device.
- `maxDevices` reached → new devices ignored, warning 5330 and connection degraded.

### 6.2 Receiving

- MQTTnet `ApplicationMessageReceivedAsync` → match rule(s) (topic patterns compiled into a
  trie by level for O(levels) matching with 2,000 rules) → decode → report. Decoding errors →
  counted per rule, `lastError` diagnostic, warning 5306 once a minute for each rule.
- Rate limit: above `maxMessagesPerSecond`, messages coalesced per topic in a 1 s window
  (latest wins) for property rules and reported when the window ends, with or without a new message; the limit never
  discards an event (beyond 3× the limit the connection is degraded with reason `flooding`). QoS 1/2 messages are bounded by
  the broker's in-flight window and never dropped here. The connector takes each message from the client library at once
  (the library's queue has no bound) and processes them one at a time, in the order received, from its own queue; QoS 0
  messages arriving faster than they are processed fill it up to `maxQueuedMessages` / 64 MiB, then the oldest goes: an
  event that must not be lost needs QoS 1 or 2. Both warnings are logged at most once a minute.
- QoS 1/2: the connector acknowledges a message (PUBACK, or PUBREC for QoS 2) **after** its reports are durable,
  rejected or dropped as unknown for good (MQTTnet manual acknowledgement, INT S4), so a node crash before the event log
  write leads to redelivery by the broker (persistent session). At-least-once: a crash between the write and the
  acknowledgement still duplicates an event.
- While the sink holds a message's reports (its device is not imported yet, IRT §7.4, up to 30 s), only its acknowledgement
  waits; the receive loop goes on. Acknowledgements can therefore leave **out of order**. MQTT asks for the order of
  receipt (MQTT-4.6.0-2), but in order one unknown device would stall every known one; brokers match them by packet id.
- **Limit:** at most 10 messages wait, 4 per topic, because a broker stops sending beyond its in-flight window
  (mosquitto: 20 by default). Beyond that a message is acknowledged at once although it is held, and a crash or stop within
  the hold loses it (5311, at most once a minute). A broker with a window of 10 or less can still stall for the hold.
- When the link drops, waiting acknowledgements are void and the broker sends the messages again. If it kept the session,
  a redelivery (DUP, same packet id, topic and payload) of a message the sink still has is only acknowledged, not reported
  again. If it did not (`session present` = 0), packet ids start anew and everything remembered is forgotten. After a stop
  the sink has dropped the message, so the redelivery is reported.
- When the flush fails or the connection stops first, the message is not acknowledged.
- A stop pings the broker after the last acknowledgement and waits up to 1 s for the answer (#900). A broker reads each link in
  order but links apart, so without the answer the next instance could be connected before the acknowledgement was read, and
  would report the message again. A broker that does not answer in time can still send it again. What comes while the connector
  stops is neither reported nor acknowledged: the broker keeps it for the next instance (QoS 1/2).

### 6.3 Health

- Connection status from MQTTnet connect/disconnect; reconnect with `ConnectorBase` backoff.
- A quiet broker (#918): once a minute the connector says that it lives (`ReportAlive`, INT §9). The proof is the keep-alive, which ends the link when the broker does
  not answer; with `keepAlive` 0 the connector pings, and waits up to 10 s; after 3 pings in a row without an answer, and no
  message meanwhile, the link counts as lost (`connection.timeout`) and is made anew (#928). It says nothing while one message has been in process since the last look: then it hangs.
- The connector reports the server `broker` itself: `Online` once the link is there and **before** it subscribes, `Unknown` (`connectionLost`) when
  the link is lost. So what `availability` says, which the broker sends with the subscription, comes after it and stays (#934).
- `availability` topic maps to server health; when offline, all devices `unknown` with reason
  `gatewayOffline`.
- `staleAfter` / `deviceOfflineAfter` timers evaluated every 5 s.

## 7. Connection test

Connect with the given settings (separate client id suffix `-test`, clean session), subscribe
to every rule filter and listen for 5 s. The answer says how many messages came on how many topics, retained ones
included. None is no failure, and is said so: devices may send rarely. A subscription the broker refuses is one, with the
topics. Authorisation failures (MQTT 5 reason codes / 3.1.1 return codes) translated.

## 8. Diagnostics

Declared in the manifest (`diagnosticActions`) and run through IRT §10: `config.integrations.operate`, every run that reaches
the connector is audited, and `publish` (`writesToDevice`) needs a confirmation.

| Action | Arguments | Result |
|---|---|---|
| `sniff` | `{ filter = "#", duration = PT10S, max = 200 }`; duration ≤ PT60S, max ≤ 1,000 | One line per message: topic (≤ 256 characters), size, `retained`, payload sample (first 1 KB, control characters escaped) — helps writing mappings. The result holds ≤ 256 KB of samples; further messages are only counted (`omitted`) |
| `testMapping` | `{ rule, topic, payload }`, `rule` = the JSON **text** of one property or event rule | Device id, type, name, target, decoded value and timestamp; or "no match"; or the decode error. Nothing is published or reported |
| `publish` | `{ topic, payload = "", qos = 1, retain = false }` | Publishes over the connection's own session; fails when not connected or the broker refuses (MQTT 5 reason code) |
| `stats` | — | Messages matching a rule, decode errors, coalesced, dropped, devices created, messages and decode errors per rule (the 200 busiest), last decode error. Counted since the connector started |

- `sniff` uses a client of its own (client id `<clientId>-sniff-<random>`, clean session, QoS 0): the connection's
  subscriptions and acknowledgements are not touched and the broker keeps nothing for it. Shared subscriptions
  (`$share/…`) are refused, as the sniffer would take messages from the group.
- Coalesced: a rate-limited message whose latest value is kept (§6.2). Dropped: a rate-limited message of which nothing is kept.
- The connection's secrets (password, client certificate and key) are replaced by `***` in every result and diagnostic item,
  also when a device or broker message contains them. Run arguments are audited as given.
- Diagnostic items: connected, the counters above, messages waiting to be acknowledged, last decode error.

## 9. Observability

| EventId | Level | Message |
|---|---|---|
| 5300 | Information | Connected to MQTT broker {Host}:{Port} (MQTT {Version}, session present {SessionPresent}) |
| 5301 | Warning | MQTT disconnected: {Reason} |
| 5304 | Warning | Rate limit exceeded on topic {Topic}; property values are coalesced (once a minute) |
| 5305 | Warning | Message rate far above the limit (topic {Topic}); events are still processed (once a minute) |
| 5306 | Warning | Failed to decode payload on topic {Topic}: {Error} (once a minute for each rule) |
| 5308 | Warning | Device {NativeId} exceeded max devices limit; discarded (once a minute) |
| 5311 | Warning | Too many messages of devices not imported yet: acknowledged {Topic} before it is stored |
| 5312 | Warning | The broker keeps the session {Seconds} s only, not {Asked} s |
| 5313 | Warning | Messages arrive faster than they are processed: the oldest QoS 0 messages are dropped |
| 5314 | Warning | Message on {Topic} over the limit of {Limit} bytes dropped |
| 5315 | Warning | A message could not be processed |
| 5320 | Information | {Count} new devices discovered |
| 5340 | Warning | Message rate {Rate}/s above limit; coalescing |

**Protocol trace** (INT §10): CONNECT/CONNACK, SUBSCRIBE/SUBACK, PUBLISH both ways, publish results and DISCONNECT, with topic, size and up to 256 characters of payload. No user name, password or key; what a peer echoes of them is masked. The connector's own acknowledgements are not traced.

## 10. Tests

| Id | Layer | Test |
|---|---|---|
| MQTT-U-001 | U | Topic pattern parsing, captures, conversion to filters; invalid patterns |
| MQTT-U-002 | U | Trie matching with overlapping rules (multiple rules match one topic) |
| MQTT-U-003 | U | Payload decoders: json/text/number/boolean with true/false values |
| MQTT-U-004 | U | JSON path subset incl. arrays and quoted names; errors |
| MQTT-U-005 | U | Value mapping (map, scale/offset), timestamps formats |
| MQTT-U-006 | U | Event rules with eventFields; health rules |
| MQTT-U-007 | U | Rule validation (captures in templates, exclusivity, type/property compatibility) |
| MQTT-U-008 | U | Dynamic inventory: creation, debounce, persistence in store, rebuild after restart |
| MQTT-U-009 | U | maxDevices cap |
| MQTT-U-010 | U | locationHint → suggestedLocation attribute |
| MQTT-U-011 | U | Retained messages as initial values; refresh re-subscribes |
| MQTT-U-012 | U | staleAfter → Uncertain; deviceOfflineAfter → offline |
| MQTT-U-013 | U | Availability topic → server health and devices unknown |
| MQTT-U-014 | U | Rate limiting: property coalescing, degraded reason beyond 3× |
| MQTT-U-015 | U | Manual acknowledgement after sink acceptance (QoS 1/2) |
| MQTT-U-016 | U | Command mapping: placeholders, formatters, QoS ack completes command |
| MQTT-U-017 | U | MQTT 5 request/response with correlation and timeout |
| MQTT-U-018 | U | TLS modes and client certificate from secrets; plain TCP requires allowPlain |
| MQTT-U-027…031 | U | Settings of §4 through the API checks and schema defaults; TLS on unless switched off; nested errors with paths; the rate limit loses no event (T4.06c) |
| MQTT-U-034…035 | U | The incoming queue drops the oldest QoS 0 messages only, by number and by bytes (T1.16h) |
| MQTT-U-036 | U | A message over `maxPacketBytes` is acknowledged, dropped and counted; the limit is told to an MQTT 5 broker |
| MQTT-U-038 | U | Stopping disconnects from the broker although a message is still being processed (T1.16h) |
| MQTT-I-007…009 | I | Mosquitto with user name, password and TLS under a custom CA; pin and client certificate; refused connections say why (T4.06c) |
| MQTT-U-032, MQTT-U-033 | U | `staleAfter` of the connection and of a rule; a value kept by the rate limit is reported when the window ends (T4.06d) |
| MQTT-U-019 | U | TestAsync steps and translated reason codes (3.1.1 and 5.0) |
| MQTT-U-020 | U | Diagnostics sniff/testMapping/publish/stats; publish audited |
| MQTT-U-021 | U | Settings validation errors with paths |
| MQTT-U-022 | U | Translations coverage; manifest validates |
| MQTT-U-023 | U | A held message is acknowledged when settled and delays no other (QoS 1 and 2) (T1.16f) |
| MQTT-U-024 | U | No acknowledgement when the connection stops within the hold (T1.16f) |
| MQTT-U-025 | U | Waiting acknowledgements are limited, per topic and in all (T1.16f) |
| MQTT-U-026 | U | A redelivery of a held message is acknowledged but not reported again; nothing is remembered without the broker's session (T1.16f) |
| MQTT-I-001 | I | Mosquitto container (TLS + username/password): 500 sensors publishing every 5 s → devices discovered, values live |
| MQTT-I-002 | I | Broker restart: persistent session delivers QoS 1 messages published meanwhile |
| MQTT-I-003 | I | Node crash before sink flush (kill test host) → message redelivered (at-least-once) |
| MQTT-I-004 | I | Commands to a simulated relay (test publisher replying state) with CMD verification (deferred to T1.17b as CMD verification is not yet implemented) |
| MQTT-I-005 | I | MQTT 3.1.1 broker mode compatibility |
| MQTT-I-006 | I | Load: 10,000 messages/s across 2,000 topics — latency to state p99 < 200 ms (benchmark) |
| MQTT-U-037 | U | Protocol trace: messages traced, secrets never shown (T1.16g) |
| MQTT-C | C | Conformance suite with MQTTnet in-process server as `IVendorSimulator` |

## 11. Tasks

| Task | Sections | Tests |
|---|---|---|
| T4.06 | all | MQTT-U-001…MQTT-U-022, MQTT-I-001, MQTT-I-002, MQTT-I-003, MQTT-I-005, MQTT-I-006, conformance |
| T4.06c | §4, §6.2 | MQTT-U-027…031, MQTT-I-007…009 |
| T4.06d | §4, §5, §6.2 | MQTT-U-032, MQTT-U-033, SCM-U-043, SCM-U-044, UIF-U-123, INT-U-046 |
| T1.17b | §5.1, §10 | MQTT-I-004 (alongside SIM-I-001, SIM-I-005, SIM-I-006, MODB-I-002) |
