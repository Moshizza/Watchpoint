# C-MODBUS — Modbus TCP Connector

| | |
|---|---|
| Spec id | C-MODBUS |
| Projects | `src/integrations/Watchpoint.Integration.Modbus` (package), tests `tests/integrations/Watchpoint.Integration.Modbus.Tests` |
| Package id | `watchpoint.integration.modbus` (builtin, licence class `standard`) |
| Milestone | M4 |
| Tasks | T4.05 |
| Event id range | 5200–5299 |
| Reference | Modbus Application Protocol Specification v1.1b3 and Modbus Messaging on TCP/IP Implementation Guide v1.0b (modbus.org, public) |

## 1. Purpose and scope

Supervise and control equipment speaking **Modbus TCP** (PLCs, I/O modules, energy meters,
UPS, HVAC controllers, generator panels, gateways to Modbus RTU) with **mapping templates**
that turn registers and coils into standard device types (binary inputs/outputs, analog
inputs) or package-defined types.

Supported: Modbus TCP client (and RTU-over-TCP framing for serial gateways), function codes 1,
2, 3, 4, 5, 6, 15, 16, exception responses, multiple unit ids per connection (gateways),
block-read optimisation, writes for commands with read-back verification.

Not supported in v1: Modbus RTU over a local serial port (later through a remote host with a
serial port — same code with a `SerialTransport`), function codes 20/21/23/43, Modbus server
(slave) mode.

## 2. Dependencies

Abstractions, SDK (`ConnectorBase`, `PollingLoop`, `TcpRequestClient`, `FramedStream`,
`ResiliencePresets`). **No third-party Modbus library**: the client is implemented in the
package (≈ 600 lines; full control of timeouts, transaction ids and pipelining, no licence
question). Tests use the package's own `ModbusTestServer` (in the test project).

## 3. Layout

Log event ids: 5200–5299 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Integration.Modbus/
├── manifest.json, settings/modbus.settings.json
├── types/modbus.server.json (connection root), modbus.unit.json (one per unit id, optional grouping)
├── templates/                     built-in mapping templates (§5): generic-io-8di-8do.json, generic-analog-4ai.json, energy-meter-basic.json
├── schemas/template.schema.json   mapping template schema (validated by wptypes plugin)
├── knownTypes.json, i18n/, docs/
└── src/
    ├── Protocol/ModbusPdu.cs, MbapFrame.cs, RtuOverTcpFrame.cs (CRC-16), FunctionCodes.cs (and exception codes), ModbusException.cs
    ├── Transport/ModbusTcpClient.cs (transaction ids, pipelining up to maxInFlight), ITransport.cs
    ├── Mapping/MappingModels.cs, TemplateLoader.cs, AddressExpression.cs, TemplateException.cs, data types (decoders/encoders)
    ├── Engine/ReadPlanner.cs (block merge), IllegalAddresses.cs (§7.2), CommandMapper.cs, PulseEnds.cs (§7.4)
    ├── ModbusConnector.cs, ModbusLog.cs
```

## 4. Protocol implementation

- **MBAP** header: transaction id (uint16, incremented, wraps), protocol id 0, length, unit id.
  Responses matched by transaction id; unmatched or late responses dropped and counted.
- **Pipelining**: up to `maxInFlight` requests outstanding (default 1 — many devices do not
  support more; gateways often support 4–8).
- **RTU over TCP** (`transport: rtuOverTcp`): ADU = unit id + PDU + CRC-16 (poly 0xA001); no
  transaction ids → strictly one request at a time.
- Limits enforced per request: read registers ≤ 125, read coils/discrete ≤ 2,000, write
  registers ≤ 123, write coils ≤ 1,968 (spec limits), configurable lower for registers (`units[].maxRegisters`).
- **Exception responses.** To a read: 01, 02 and 03 are about the request, so the same request is never right (§7.2). All others (04 device failure,
  05/06 acknowledge/busy, 0A/0B the gateway has no path or no answer) can be over in a moment: the block is asked again in the next round, as after a
  request without an answer. To a write: the command fails and says the code.
- Connect and request timeouts run on the real clock (a request on the network), not on the connector's: a test that
  holds the connector's clock cannot wait for ever on a socket.
- Timeouts: `requestTimeoutMs` per request; 3 consecutive timeouts on a unit → that unit's devices
  offline (others unaffected); TCP errors → reconnect loop (`ConnectorBase` backoff), all devices
  `unknown`/offline with reason.
- **A gateway that is gone without a word** (power, cable; #928) leaves a link that looks open. After **10 requests in a row without an answer, a
  whole round of polls among them**, the link is made anew (log 5231; for each further link without an answer 5232, until something answers). When that works, nothing is said and polling goes on; when it does not, the
  connection is `Disconnected` with the reason, and `ConnectorBase` tries again.
  - The server `gateway` is `Unknown` from the loss of the link until the next one, then `Online`.
  - Why ten requests: a request waits `requestTimeoutMs` (1 s), the pause between two rounds is 0.5 s. One unit with one block is asked ten times in
    15 s: longer than a device that is busy for a moment or a packet that TCP sends again, and with the 5 s for the new link the loss is said after about 20 s.
    A number of rounds would be too short there (3 rounds are 4.5 s) and too long for many units (3 rounds of 50 units are 2.5 min).
  - Why a whole round: a unit that is off can leave ten requests of its own without an answer. As long as one unit answers, the link stays.
    A gateway with many blocks is noticed after at most two rounds: blocks × `requestTimeoutMs` each.
  - Every answer counts, also an exception (0A/0B: the gateway is there, the unit is not) and the answer to a command.
  - A gateway that takes the new link but answers nothing stays `Connected` without a sign of life; the link is made anew every ten requests, and
    after 30 min health warns (§7.3).
  - Where nothing is read there is no request: TCP keep-alive looks after 30 s and ends the link after three probes, 5 s apart (45 s). A link
    that the gateway closes ends at once.
- Addresses are **zero-based protocol addresses**. A template may also use the traditional numbers, which then say the table too: 40001–49999 and
  400001–465536 → holding 0…, 30001… and 300001… → input 0…, 10001… and 100001… → discrete input 0…. So a zero-based address of 10001 or more cannot be written
  as such; coils are always zero-based. A traditional number of another table than the one written beside it refuses the settings (§5.3).

## 5. Mapping templates

```json
{
  "id": "generic-io-8di-8do",
  "name": { "en": "Generic I/O module 8 DI / 8 DO", "fr": "…", "ar": "…" },
  "devices": [
    { "key": "di-{index}", "type": "generic.binary-input", "repeat": { "count": 8, "step": 1 },
      "name": { "en": "Digital Input {index}" },
      "points": [ { "property": "binaryValue.value", "table": "discreteInput", "address": "{index - 1}", "dataType": "bit" } ] },
    { "key": "do-{index}", "type": "generic.binary-output", "repeat": { "count": 8, "step": 1 },
      "points": [ { "property": "switchable.on", "table": "coil", "address": "{index - 1}", "dataType": "bit" } ],
      "commands": {
        "switchable.switchOn": { "write": [ { "table": "coil", "address": "{index - 1}", "value": true } ] },
        "pulse.pulse": {
          "write": [ { "table": "coil", "address": "{index - 1}", "value": true } ],
          "pulse": { "thenAfter": "{duration}", "thenAfterMs": 1000, "thenWrite": [ { "table": "coil", "address": "{index - 1}", "value": false } ] } }
      } }
  ]
}
```

`repeat` makes `count` devices; `{index}` counts them from 1. The addresses of points **and of commands** are written for the first device of a unit
without an offset: both get the `index` of their device and the `offset` of the unit (§6).

### 5.1 Point fields

| Field | Values |
|---|---|
| `property` | property path of the device type, `<capability>.<property>` |
| `table` | `coil`, `discreteInput`, `holding`, `input` |
| `address` | integer, or `{expression}`: whole numbers, `index`, `+ - * /` and parentheses, at most 200 characters |
| `dataType` | `bit` (coil/discrete, or `bit: 0–15` of a register), `int16`, `uint16`, `int32`, `uint32`, `int64`, `uint64`, `float32`, `float64`, `bcd16`, `bcd32`, `stringAscii`, `stringUtf8` |
| `wordOrder` / `byteOrder` | `bigEndian` (default) / `littleEndian`, e.g. "CDAB" float = wordOrder little, byteOrder big |
| `scale`, `offset` | value = raw × scale + offset (decimal arithmetic) |
| `enumMap` | raw integer → enum value of the property (e.g. 0 → "normal", 1 → "active") |

### 5.2 Where templates come from

- **Of the package**: embedded in the connector and named by `units[].template`, with or without `.json`. The name has only letters, digits, `.`, `-` and
  `_` (at most 64 characters). **The connector opens no file for a template.**
- **Of the site**: JSON documents in the setting `templates[]` of the connection, named by their `id`. One with the name of a template of the package goes
  before it.
- A name that neither has, or a document that is no template, refuses the settings at `/units/<n>/template`.
- The package's own templates are tested against the type library: each property and each command belongs to the type of its device (MODB-U-042).
  For those of a site the registry says at import what a type does not have.

### 5.3 What refuses a template

A wrong address switches an output that nobody meant, so it is found when the settings are read, not when a command comes. The settings schema does not look
into the entries of `units` and `templates`; the connector does, and refuses them (`common.validation.failed`) at the place in the first column:

| At | What |
|---|---|
| `/units/<n>/template` | An address of a point, a `write`, `thenWrite` or `verify` that is neither a number nor an expression with a value; or that is not within 0–65535 with the `offset`, for a value of several registers up to the last one. For each repeated device. The text names the device and the address |
| `/units/<n>/template` | A traditional number of another table; a write to `discreteInput` or `input` |
| `/units/<n>/template` | The `value` of a write that is not `true` or `false` for a coil, or not a whole number from -32768 to 65535 for a register (a negative one is written as the signed register it is); an `expected` that is not `true` or `false` |
| `/units/<n>/template` | A `dataType` that is not in §5.1 |
| `/units/<n>/template` | `repeat.count` below 1, or more than **10,000 devices** in a unit, all its entries together |
| `/units/<n>/template` | A device key that the unit has already; `prefix` tells two entries of one unit apart |
| `/units/<n>/unitId` | Not within 0–255 |
| `/templates/<n>/id` | A second template with the same `id` |

## 6. Settings (`settings/modbus.settings.json`)

| Field | Type | Default | Rules |
|---|---|---|---|
| `host` | string | required | host name or IP |
| `port` | integer | 502 | |
| `transport` | enum `tcp`, `rtuOverTcp` | `tcp` | |
| `connectTimeoutMs` | integer 100–60000 | 5000 | |
| `requestTimeoutMs` | integer 50–60000 | 1000 | |
| `maxInFlight` | integer 1–16 | 1 | 1 for rtuOverTcp |
| `templates` | array of template documents (≤ 100) | [] | templates of the site (§5.2) |
| `units` | array | [] | |
| `units[].unitId` | integer 0–255 | 1 | 255/0 common for direct TCP devices |
| `units[].template` | string (≤ 64) | required | name of a template (§5.2) |
| `units[].offset` | integer | 0 | added to every address of the template, of points and commands |
| `units[].prefix` | string | "" | prefix of generated device native ids (`<prefix><key>`) |
| `units[].customNames` | object key → name | {} | rename generated devices |
| `units[].exclude` | array of keys | [] | skip devices |
| `units[].maxGap` | integer ≥ 0 | 10 | addresses gap merged into one block read |
| `units[].maxRegisters` | integer ≥ 1 | 120 | registers of one read |

No secrets (Modbus has no authentication). The documentation insists on network segregation
(warning shown in the wizard).

## 7. Behaviour

### 7.1 Inventory

Server `modbus.server` (native id `gateway`, the TCP endpoint) → one `modbus.unit` server per
unit (native id `unit-<unitId>`) → devices from its template (native id `<prefix><key>`).

### 7.2 Read planning (`ReadPlanner`, pure)

For each (unit, table): sort point addresses, merge into blocks when the gap ≤
`maxGap` and the block size ≤ `maxRegisters` (2000 for coils and discrete inputs); points spanning several registers (32/64-bit,
strings) are never split across blocks. Plans are rebuilt when settings or the device map
change. Points of a device that is switched off are left out, and then blocks are merged without any gap, so that its registers are not read between two others
(INT §7.2).

**What a unit refuses** (`IllegalAddresses`). An exception names no address, so one wrong address would take the whole block with it:

- **02 and 03**: the block is made smaller, one cut a round, and the rest is read meanwhile: first at the gaps (an address in between that no point asked
  for can be the wrong one), then in halves until the address is alone. Finding one wrong address among 64 takes seven refused requests.
  A cut holds for **10 minutes**; then the block is asked for as a whole again. A block that is read keeps none of the cuts in it. One that is refused again (a
  hole, or a unit that gives only few registers at once) gets its cuts back with that one request.
- **01** (the unit does not have the function): all points of the block at once.
- The points found are reported with quality `Bad` and their last value, log 5210, and are left out for **10 minutes**; then they are asked for again, alone.
  A point that reads good again is reported like any other, and its cuts go. All other points go on. So a unit that refused everything while it started is
  read in the same blocks as before ten minutes later.
- The unit is there, so it is not "offline" (5202). The connection is `Degraded` and names the units, until it is made anew (INT §9): somebody has to look at
  the template.
- What was found is kept while the connection runs, also when devices are switched off or on.

### 7.3 Polling and reporting

- One loop, 500 ms between two rounds: the units one after the other, and the blocks of a unit too.
- Each value read is reported with quality Good; the platform keeps only changes. After a block without a value (no answer, an exception that can pass) its
  points keep their last value and are asked again in the next round.
- Each answer of a unit, an exception too, is a proof that the gateway is there (`ReportAlive`, INT §9); where no unit has anything to read, the open link is. When no
  unit answers there is none: §4 says when the link is made anew. After 30 min without a sign the health warns of a silent connector.

### 7.4 Commands (`CommandMapper`)

- Template `commands` map capability commands to writes: FC5 (single coil), FC6 (single
  register), FC15/16 (multiple) chosen by table and value width; the value is `true` or `false` for a coil and a whole number for a register (§5.3).
  The address is that of the command's own device (§5), in the unit of that device: two units may have devices with the same key.
- `verify` (table, address, expected) reads back after the write.
- **Pulse** (`pulse.thenWrite`): a second write after `thenAfter`, the argument of the command (`{duration}`), or after `thenAfterMs` when the command has
  none. Both from 0.1 s to 60 s, as the capability `pulse` says; anything else is refused before the first write. The command ends after the second write.
  - **The output goes back also when the command does not get that far** (link lost, command given up, its time limit): the second write is remembered
    before the first one is sent and is written when it is due, and until it works (also when a later write or the read of `verify` is refused; only when
    the very first write is refused is there nothing to put back): in each round of polls, also after a reconnect. Late is said once (5230), and its
    end (5235).
  - A newer command to the same device counts: what was left of an earlier pulse is then not written any more.
  - When the connection is stopped (settings changed, service stopped), open pulses end at once.
  - **Where it cannot work:** the process or the computer is ended by force, or the connection is stopped while the unit cannot be reached (5236). The output
    then stays as it is until the next command: nothing is written at the next start, because an operator may have switched the output on purpose
    meanwhile. Where that is dangerous, the module's own pulse function is the right one.
- Commands use `IRequestGate` priority from CMD (High/Critical commands jump ahead of polling).

## 8. Connection test

TCP connect, then one read per unit of the first point of the first instance (or FC3 address 0
length 1 if no point): steps "TCP connection", "Unit 1 responds (3 ms)", exceptions reported
with plain-language messages (`modbus.exception.illegal_address` "The device does not have
address 40001 — check the address style (zero-based vs 4xxxx)").

## 9. Diagnostics

| Action | Arguments | Result |
|---|---|---|
| `read` | `{ unitId, table, address, count, dataType?, wordOrder?, byteOrder? }` | Raw registers (hex) and decoded values in all common interpretations (helps find the right data type) |
| `write` | `{ unitId, table, address, value, dataType }` | Requires `config.integrations.operate` + confirmation in UI; audited |
| `scanUnits` | `{ from = 1, to = 247 }` | Unit ids responding to FC3/FC1 at address 0 (≤ 60 s) |
| `plan` | — | Current read plan: blocks per unit/interval, request count per second |
| `stats` | — | Requests, timeouts, exceptions by code, average latency per unit |

## 10. Observability

| EventId | Level | Message |
|---|---|---|
| 5200 | Information | Modbus connection to {Host}:{Port} ({Framing}) established |
| 5201 | Warning | Modbus connection lost: {Reason} |
| 5210 | Warning | Modbus unit {UnitId} answers {Table} {Address} with exception {Code}: left out for 10 min (§7.2) |
| 5202 | Warning | Modbus unit {UnitId} timed out or offline: {Reason}. Once, after the first round in which a request to it got no value |
| 5233 | Information | Modbus unit {UnitId} answers again: a whole round of its requests did |
| 5234 | Debug | Modbus unit {UnitId} still timed out or offline: {Reason} |
| 5220 | Information | Read plan: {Blocks} blocks, {RequestsPerSecond} requests/s |
| 5230 | Warning | The pulse of {Device} could not be ended in time, its output is still on: {Reason}. Once; it is tried again (§7.4) |
| 5235 | Information | The pulse of {Device} ended late |
| 5236 | Error | The connection stopped and the pulse of {Device} could not be ended: its output can still be on |
| 5231 | Warning | Modbus gateway {Host}:{Port} left {Requests} requests in a row without an answer: the link is made anew |
| 5232 | Debug | Modbus gateway {Host}:{Port} still answers nothing after {Requests} more requests: the link is made anew |

Protocol trace (IRT §8.1, INT §10): one line per request and per response or failure, e.g.
`SENT: unit 1 function 3 address 10, 5 bytes: 03000A0001` — unit, function, address, PDU size and at most 64 PDU bytes in
hexadecimal; an exception response as `exception code 2`, none as `no response (TimeoutException)`. Nothing is formatted
while the trace is off. It is the reference for the other connectors (T1.16g).

## 11. Tests

| Id | Layer | Test |
|---|---|---|
| MODB-U-001 | U | MBAP encode/decode, transaction id wrap |
| MODB-U-002 | U | PDU encode/decode for FC 1,2,3,4,5,6,15,16 (spec examples as golden vectors) |
| MODB-U-003 | U | Exception responses mapping (01,02,03,04,05,06,0A,0B) |
| MODB-U-004 | U | RTU-over-TCP framing and CRC-16 (spec example CRC values) |
| MODB-U-005 | U | Pipelining: responses out of order matched; late responses dropped |
| MODB-U-006 | U | Request size limits enforced |
| MODB-U-007 | U | Data types decode/encode: int16…uint64, float32/64 with all word/byte orders, bit, string, BCD |
| MODB-U-008 | U | Scale/offset decimal arithmetic and inverse for writes with range checks |
| MODB-U-009 | U | Enum mapping and unmapped values |
| MODB-U-010 | U | Deadband and keep-alive reporting |
| MODB-U-011 | U | Modicon address style conversion |
| MODB-U-012 | U | Template schema validation; repeat expansion; duplicate keys |
| MODB-U-013 | U | Template validation against type property paths and data types |
| MODB-U-014 | U | Instances: prefix, offset, names, exclude |
| MODB-U-015 | U | Inventory structure: gateway → units → devices; native ids |
| MODB-U-016 | U | Attribute points read once at connect |
| MODB-U-017 | U | Read planner: block merge with gaps, multi-register points never split, size limits |
| MODB-U-018 | U | Planner rebuild on settings/device map change; unsupported points removed and retried |
| MODB-U-019 | U | Quality on block failure (Uncertain then Bad); unit offline after 3 timeouts |
| MODB-U-020 | U | Busy/acknowledge retry |
| MODB-U-021 | U | Command mapping: FC selection, value expressions, toggle negation |
| MODB-U-022 | U | Pulse with second write; retry on reconnect; pulseIncomplete event |
| MODB-U-023 | U | Read-back after write |
| MODB-U-024 | U | Command priority over polling through the gate |
| MODB-U-025 | U | TestAsync steps and plain-language exception messages |
| MODB-U-026 | U | Diagnostics read interpretations; write audited; scanUnits; plan; stats |
| MODB-U-027 | U | Inter-request delay respected |
| MODB-U-028 | U | Built-in templates validate |
| MODB-U-029 | U | Settings validation errors with paths |
| MODB-U-030 | U | Translations coverage; manifest validates |
| MODB-I-001 | I | Against `ModbusTestServer` over real TCP: 3 units, 200 points, polling and changes reported |
| MODB-I-002 | I | Commands with verification end-to-end (CMD + STA) |
| MODB-I-003 | I | Server restart / TCP reset: reconnect, qualities, recovery |
| MODB-I-004 | I | RTU-over-TCP mode against the test server in RTU framing |
| MODB-I-005 | I | Interoperability smoke test against an independent implementation (`pymodbus` server container, BSD licence, test-only) |
| MODB-I-006 | I | Load: 50 units × 100 registers at 1 s with maxInFlight 4 — no backlog (benchmark) |
| MODB-U-031 | U | Protocol trace (T1.16e): off → nothing; request, response and exception lines; bounded excerpt |
| MODB-U-032 | U | A request over TCP times out although the connector's clock stands still |
| MODB-I-007 | I | Protocol trace download end-to-end (T1.16e): started on a polling connection → requests and responses in the file, no restart |
| MODB-C | C | Conformance suite with `ModbusTestServer` as `IVendorSimulator` |

## 12. Tasks

| Task | Sections | Tests |
|---|---|---|
| T4.05 | all | MODB-U-001…MODB-U-030, MODB-I-004, MODB-I-005, conformance (MODB-I-001, -003, -006 redone in T4.05c; MODB-I-002 moved to T1.17b) |
| T4.05c | §11 | MODB-I-001, MODB-I-003, MODB-I-006 (to spec; the T4.05 versions test other things) |
| T4.05e | §11 | MODB-I-003 (baseline taken once the outage is visible) |
| T1.17b | §11 | MODB-I-002 (end-to-end through the integration runtime) |
| T1.16e | §10 | MODB-U-031, MODB-I-007 |
| T4.05f | §tests (timeouts on the real clock) | MODB-U-032 |
| T4.05g | §6 (a refresh and the regular poll overlap, INT §6.1) | INT-C-041 |
