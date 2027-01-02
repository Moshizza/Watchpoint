# LIC — Licensing (in the product)

| | |
|---|---|
| Spec id | LIC |
| Projects | `src/service/Watchpoint.Licensing`, `src/service/Watchpoint.Licensing.Format` (shared with the portal: document model, canonical serialisation, signature verification), `tools/wphostid` (container host-id generator) |
| Milestone | M7 |
| Tasks | T7.01 (§4–§7), T7.02 (§8–§11) |
| Event id range | 3400–3499 |
| Design docs | [Licensing](../../docs/modules/licensing.md) |

## 1. Purpose and scope

- Licence file model, signature verification, footprints of every node, tolerance matching.
- Quotas and usage: device units by licence class, seats, mobile users, nodes, remote hosts,
  integration feature keys and options.
- Activation, modification, re-host and renewal requests (online and offline files), licence
  import, online check-in for online-validated licences.
- Enforcement that **never stops supervision**: grace periods, restricted mode, hooks into CFG,
  IDN, IRT, HIS, CLU; banners; UI panel.

Not in scope: the company's portal and issuance (LPT).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, STO (`wp_licensing`), SEC (the vault holds the installation key that signs request files; installation id), REG (device counts), MOD (licence class per type), IDN (sessions, mobile named users), IRT (packages feature keys, hosts count), CLU (node list, M9), AUD, NOT (notifications to configurators), API (system topic banners), NSec (Ed25519, MIT), System.Management (MIT, Windows WMI) | CFG (publish quota check), IDN (`ISessionAdmission` seats), IRT (connection creation for unlicensed packages), HIS (restricted mode history limit), SCR/FED/RPT (option checks), UIF (licence panel), LPT (shares `Licensing.Format`) |

## 3. Layout

Log event ids: 3400–3499 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Licensing.Format/            (no dependencies beyond Kernel; referenced by the portal)
├── LicenceDocument.cs, LicenceRequestDocument.cs, Footprint.cs, FootprintComponent.cs
├── CanonicalJson.cs (RFC 8785 JCS), Signatures.cs (Ed25519 sign/verify), EmbeddedKeys.cs (public keys + ids)
└── FootprintMatcher.cs (tolerance rule)
Watchpoint.Licensing/
├── Contracts/ILicenceService.cs, LicenceStatus.cs, Usage.cs, ILicenceGate.cs, LicensingErrors.cs
├── Internal/
│   ├── Footprints/IFootprintCollector.cs, WindowsFootprintCollector.cs, LinuxFootprintCollector.cs, ContainerHostId.cs, VirtualisationDetector.cs, ChipKeys.cs, LinuxChip.cs, WindowsChip.cs
│   ├── Validation/LicenceValidator.cs, ClockGuard.cs, ValidationScheduler.cs
│   ├── Usage/UsageCalculator.cs (units, seats, features), Forecast.cs (draft projection)
│   ├── Requests/RequestBuilder.cs, PortalClient.cs, RequestFileWriter.cs (.wprq), RequestPoller.cs
│   ├── Activation/LicenceImporter.cs, CheckInService.cs (online-validated)
│   ├── Enforcement/EnforcementState.cs, Gates/ (CfgQuotaGate, SeatAdmission, FeatureGate, HistoryWindowGate, NodeGate)
│   ├── Trial/TrialService.cs
│   └── Storage/LicensingDbContext.cs
├── LicensingModule.cs, LicensingLog.cs
```

## 4. Licence document (T7.01)

`.wplic` file = UTF-8 JSON:

```jsonc
{
  "format": "watchpoint-licence/1",
  "payload": {
    "licenceId": "LIC-2026-000123", "version": 3, "issuedAt": "2026-11-03T10:00:00Z",
    "customer": { "id": "C-0456", "name": "Example Bank" }, "partner": { "id": "P-0012", "name": "…" },
    "site": { "name": "Head office", "installationId": "0192…" },
    "type": "hardwareBound",                       // hardwareBound | onlineValidated
    "nodes": [ { "nodeId": "…", "footprint": { "v": 1, "components": { "board": "…hash…", "cpu": "…", "os": "…", "disk": "…", "nic": "…" } },
                 "chipKey": "…SHA-256…" } ],   // chipKey: only where the node has one (§5.4)
    "model": { "kind": "perpetual", "supportUntil": "2027-11-03" },   // perpetual | subscription {termEnd} | trial | demo | nfr | developer {expiresAt}
    "edition": "professional",
    "quotas": { "deviceUnits": 500, "desktopSeats": 8, "webSeats": 5, "mobileUsers": 10, "nodes": 2, "remoteHosts": 5 },
    "features": ["int.salto", "int.milestone", "int.spc", "opt.scripting", "opt.reports.scheduled"],
    "constraints": { "maxVersion": null, "countries": null },
    "replaces": ["LIC-2025-000045"]                // optional: the ids of the licences that this one replaces (§9)
  },
  "signature": { "alg": "Ed25519", "keyId": "lic-2027-1", "value": "base64…" }
}
```

- Signature over `CanonicalJson(payload)` (RFC 8785). Public keys embedded in
  `Licensing.Format` (`EmbeddedKeys`, with ids and validity periods); unknown key id →
  `licensing.licence.unknown_key`. The developer build additionally trusts a test key **only** when
  compiled with `WATCHPOINT_DEV_KEYS` (Debug only: any other build configuration fails with it).
- **The company's signing key**: made in the HSM or hardware token of the licensing portal's signer (LPT §7), with an encrypted
  backup in a second one that is kept offline; in production it is never in a file, and never in this repository, in CI or on a build machine. Only the public key and its id are added to `EmbeddedKeys`.
  Until then the release set is empty and a licence is refused (`licensing.licence.no_release_key`); `RetiredKeyIds` are
  refused always and never used again. No setting, environment variable or table adds a key; tests use keys made in the run.
- **The key of the portal's answers** to check-ins (§9) is another one, in a list of its own (`EmbeddedKeys.AnswerKeys`, more than one while it is changed). A key is never in
  both lists, and neither list is used for the other's documents. It has no test key in any build.
- **Before a release that has a key for licences**: `AnswerKeys` holds the portal's key (LPT §8), else no online-validated licence can check in. LIC-U-313 fails without it.
- Unknown payload fields are ignored (forward compatibility); `format` major version must be 1.
- The file is untrusted: at most 256 Ki characters, no duplicate properties, and the order is format, signature over the
  payload as it is, then the payload's content.
- Edition defaults (limits, included seats/integrations, options) are a table in
  `Licensing.Format/Editions.cs`; explicit quotas in the payload override them.

## 5. Footprints (T7.01)

### 5.1 Components

Each component value is normalised (trimmed, upper-case for hex identifiers) and hashed:
`hash = hex(SHA-256("wp-fp-v1|" + componentName + "|" + value))[0..32]`. Raw values never leave
the node or appear in logs.

| Component | Windows | Linux | Rules |
|---|---|---|---|
| `board` | WMI `Win32_ComputerSystemProduct.UUID` (fallback `Win32_BaseBoard.SerialNumber`) | `/sys/class/dmi/id/product_uuid`, which only root may read; then `board` of `/etc/watchpoint/hostinfo.json`, which root writes before each start of the service (DEP §4.2): it counts only when root made it; then `/sys/firmware/devicetree/base/serial-number` (a machine without DMI) | ignore all-zero/`FFFFFFFF…`/`To be filled by O.E.M.` values (component absent) |
| `cpu` | `Win32_Processor.Name` + `ProcessorId` | `/proc/cpuinfo` `model name` + `cpu family/model/stepping`; without a name (64-bit ARM) the numbers of implementer, architecture, variant, part and revision | |
| `os` | `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid` | `/etc/machine-id` | |
| `disk` | Serial of the physical disk hosting the system volume (`Win32_DiskDrive` via partition association) | serial of the disk holding `/` (`/sys/block/<dev>/device/serial`, or `ID_SERIAL` from `/run/udev/data`, or `/sys/block/<dev>/serial`); below LVM, a software RAID or encryption those of all disks under it (`slaves`) | several disks: see below |
| `nic` | MAC of the **primary NIC**: physical (not virtual/VPN/loopback/Hyper-V/Docker), Ethernet or Wi-Fi, lowest numeric MAC among those | same rule with `/sys/class/net/*/device` present | |

**Several disks.** A licence and a request name one: the one this node named before when the system is still on it, else the first in the order of the hashes. When a licence is held against
the node, the part is equal when it names any of the disks that hold the system. So it is lost only when that very disk goes, and another disk, or one more, changes nothing.

**A part that is absent has a reason** (`PartAbsence`): `missing`, `placeholder` (a text of the maker that is no number), `notAllowed`, `unreadable`. Each part is read on its own: one that fails
stops neither the others nor the evaluation. As long as the process runs, a part that could not be read keeps the value it had before; one that can be read counts as it is now. The reasons are in
`GET /licensing/footprints`, and in the log (3436) once for each answer.

Context (not matched): OS name/version, Watchpoint version, node role, virtualisation kind
(`none`, `hyperv`, `vmware`, `kvm`, `xen`, `virtualbox`, `container`, `other`; from `/proc/1/cgroup` and `/.dockerenv` (Docker) or `/run/.containerenv` (Podman) first, because a
container sees the SMBIOS of its host, then from SMBIOS manufacturer/product; `other` for the clouds and other products known by name, and on Linux for every
machine whose processor says that it is virtual).

### 5.2 Matching

`FootprintMatcher.Match(licensed, current)`: match if **≥ 3 of the 5** components are equal
(absent components count as not equal); returns matched components (shown in UI as "4/5
components match").

With five parts or four, the exchange of one leaves a match. With three it does not. A node that goes by its parts and has fewer than five is therefore named, with the missing parts and what would give
them, in the preview of a request (`weakNodes`) and as a quiet line on the licence page; with three or fewer it says that the change of one part needs a new licence. It is no finding, and nobody gets a
message. Not for a node with a key in its chip (§5.4), and not with a licence that checks in online.

No match only because licensed parts could not be read (`notAllowed`, `unreadable`) is the finding `FootprintMismatch` with the reason `parts_unreadable`: the text says so, and not that the hardware is another.
It ends by itself when they can be read again.

### 5.3 Containers

- **Recommended for containers: the online-validated licence** (§9), on every platform. A container has no hardware of its own to compare; what follows serves sites that cannot reach the portal.
- `tools/wphostid` (run on the container host, root) generates `/etc/watchpoint/hostid`
  containing `{ hostId (random 128-bit), board/os/nic hashes of the host }`; mounted read-only
  into the container at `/run/watchpoint/hostid`.
- In a container, components = host-id file values (board, os, nic from the host) + `cpu` from
  the container view + `disk` replaced by `hostId` (component name `disk` reused) — so the same
  3-of-5 rule applies.
- No host-id file in a container → footprint invalid (`licensing.footprint.container_without_hostid`);
  only online-validated licences work there.

### 5.4 The key in the security chip

A physical server with a TPM 2.0 chip has a key in it that never leaves it ([ADR-005](../decisions/ADR-005-licence-chip-key.md)).

- `chipKey` in an entry of `nodes` names it: the SHA-256 of the public key (`SubjectPublicKeyInfo`), 64 lower-case hexadecimal digits. At each evaluation of a licence that names one, the chip signs
  a random value with its key. **For an entry with `chipKey` the key decides**; the five parts are collected and shown, and do not count. An entry without it goes by the parts (§5.2).
- Linux: the device `/dev/tpmrm0`, which the service must be allowed to use (group `tss`); the chip makes the same ECDSA P-256 key every time, and nothing is stored.
  Windows: a key of the machine in the "Microsoft Platform Crypto Provider"; **off** until it was tried with a real chip (`WindowsChip.InUse`, [real-machines.md](../tests/real-machines.md)).
- No key (`ChipState`): `missing` (no chip, or switched off), `virtual` (a virtual machine or a container, whose chip can move with it and is not asked), `unusable` (it does not answer within 5 s, or
  the service may not use it; the log says so once), `notSupported` (this version does not use it on this system). The licence then goes by the parts, and the licence page says why.
  A licence that checks in with the portal is the firmer choice there; the page names it only when sites can have one.
- A chip that did not answer in time is not waited for again: what it says later counts at the next evaluation. So it holds up the start of a node for 5 s at most.
- A server that has the parts of an entry and not its key has the finding `FootprintMismatch` (in a cluster of which another node is licensed: `NodeNotLicensed`), with the reason `chip_key` (cleared, switched off,
  or another mainboard) or `chip_unusable`: 14 days of full use, a message with the cause, and the request for a new licence one click away. It ends by itself when the key is back. ADR-005 §4 lists
  what an honest site can meet.

## 6. Usage and quotas (T7.01)

`UsageCalculator` (recomputed on REG/IDN/IRT change events, debounced 5 s):

| Quota | Counting rule |
|---|---|
| `deviceUnits` | Σ over devices that are **enabled and not orphaned** of the type's licence class weight (full 1, light 0.1, free 0) — decimal, rounded up to 0.1 for display; servers free |
| `desktopSeats` / `webSeats` | Concurrent sessions by client kind (IDN registry; a desktop session counts once even with several windows) |
| `mobileUsers` | Distinct users with a mobile session or registered device in the last 30 days of the time of the licence (named-user licensing). An account that is switched off or deleted frees its place at once |
| `nodes` | Cluster members that have not left (1 without a cluster) |
| `remoteHosts` | Remote hosts (IHO §8) that are paired, switched on and not deleted, connected or not |
| features | `int.<key>` of each connection that is switched on, from the manifest of the package version it runs (`licence.featureKey`); `opt.scripting` when a published script is switched on; `opt.reports.scheduled` when a schedule is. A package of the class `included`, or without a key, needs no feature |

```csharp
public interface ILicenceGate
{
    LicenceStatus Status { get; }                                    // cached, updated by validation
    bool IsAllowed(string feature);                                  // feature or option
    QuotaCheck CheckQuota(string quota, decimal projected);          // projected = after change
    event Action<LicenceStatus>? Changed;
}
```

**What is not known is never a zero** (#1031). The remote hosts and the connections are loaded in phase `Connections`, after the licence is looked at for the first time;
a package can be missing on a node, and a module can fail to answer (3438). Then `remoteHosts` is null or `featuresKnown` is false: the page and the preview of a request say "not known", a
request and a check-in leave the field out (§8, §9), and no line is opened because of it. What is known of the features is still shown and held against the licence.

**Forecast**: CFG publish hook computes projected units = current − units of devices
disabled/deleted in the draft + units of devices created/enabled → `CheckQuota`.

**Looked at in more than one place** (#964):

- *The use*: `UsageCalculator` counts what the registry has in memory. `SecondCount` counts the rows of the database (`IRegistryDeviceCounts`, REG §7.1) with a
  sum of its own, at every evaluation and when a draft adds units; there the larger of the two counts. When they differ, both numbers are logged (3429). A
  difference that lasts 30 minutes is the finding `CountsDiffer` of that node (§10), and from then on the larger of the two is held against the limit in the
  evaluation as well: a change is in the database a moment before every node has it in memory. The finding restricts nothing; an overuse has its own. A second count that fails
  says nothing: it opens no finding and closes none.
- *The limits*: the evaluation keeps the limits together with the signed licence they come from. Publish, seats and new connections read that licence again themselves, with its
  signature, and go by what it says; when the evaluation has other limits, both are logged once (3430). Without such a licence (a trial, a licence that cannot be read or
  is gone from the database) the limits of the evaluation count.

## 7. Validation (T7.01)

At start (phase `Edge`, before connections start in phase `Connections`, HST §5.1) and every 10 min, plus on licence import:

1. Load the current licence (DB `licences` current row; replicated in M9).
2. Signature, format, key validity at `issuedAt`.
3. Footprint: the local node's footprint must match one entry in `nodes` (`onlineValidated`: the
   installation id must equal `site.installationId` instead).
4. Dates, held against the time of the licence (step 6): model expiry/term; `supportUntil` of a perpetual licence vs the **release date** of the running version: a version released before
   it runs without an end, a newer one has the issue `SupportExpired`, which is shown and restricts nothing (§10); DEP refuses to install such versions in M11.
   The release date is the day (UTC) of the commit the version was built from. The build writes it into the program; sources without a git folder (the build of an image or an installer) get it
   handed in (`-p:WatchpointCommitDate=`), and a release build in CI fails without one. A build that does not know it has no such issue, and the licence page says "not known".
5. Quotas vs usage: device units above their limit have a time of grace; seats, mobile users and remote hosts are only shown (§10).
   Features in use that the licence does not include are one line (`FeatureMissing`, §10), looked at only with a signed licence: not in the trial, and not without a licence.
6. **The time of the licence** (`LicenceClock`): everything about the licence (its term, the trial, times of grace, the days since the last check-in) goes by
   a time of its own, which never goes back. It is the latest of the time already reached, the running time that the service measures itself (the counter of
   the machine, not its clock), what another node of the site wrote, the issue date of a licence that is imported, the time of a check-in that the
   portal accepted, and the system clock. The system clock counts only as far as it did not jump: **a step forward of more than five minutes counts after
   it has held for 24 h of running**, or as soon as one of the others proves it. So a clock that is wrong in either direction and put right within a day
   changes nothing, a server that was off has its right time after a day at most, and a clock that is set back stops no end.
   The time is kept in the record of the site (step 7). The file of a node also holds what the node needs to find
   a change that happened while the service was stopped: its system clock, the start of the machine (boot id) and its running time, and the steps that
   do not count yet. On Windows the number of the start is not certain to go up (prefetch switched off, fast start): there the start reckoned from clock and
   running time must be the same too, and what does not fit is taken for a start of which nothing is known.
   **A change of the system clock** of more than five minutes, in either direction, found while the service runs (every 15 s) or at its next start, is told:
   the system event `licence.clockChanged { node, before, after, seconds, atStart, more }`, the audit entry `licence.clockChanged` with the same, and the health
   item `node.<id>.systemClock` (HLT §5), a warning that an alarm rule can use. At most once an hour on a node; `more` counts the changes told
   together. A change that cannot be told is told later. Summer time does not touch UTC; usual corrections and drift are no change. A server that was
   off for less than a day is told nothing; after a longer pause it cannot know whether the clock is wrong, and says so.
   As long as the system clock is behind the time of the licence the issue is `ClockRollback`, and while a step forward does not count yet `ClockAhead`.
   **Both are told and restrict nothing** (§10).
7. **The record of the site** (`SiteRecord`, kept by `LicenceRecords`): the time of the licence, the start of the trial, the last check-in, every licence accepted
   with its highest version and the latest issue date, what they replace (§9), which of them is the current one, the open findings and those closed in the last seven days (§10), and when each node last wrote. It is signed (HMAC-SHA256) with a **key from the
   secrets vault**, one per site, and names the installation (`Site:Id`). It is in three places: one row in the DB that the nodes share (`record`), a file of each
   node (`licensing/record.json`, with the clock and the last evaluation of that node), and a copy of that file in the bootstrap secrets of each node (SEC), written when it
   changed and once a day. Once a day each node also looks whether the key is still in both of its places. The key is in the vault and in those bootstrap secrets, sealed like every other secret: in no row, no file, no diagnostics package
   and no backup in clear. Every write reads all copies, merges them and writes them again; the row goes up by one each time, and a writer that read an
   earlier one reads again. What counts of two copies: the newer one, and of the time the later, of the start of the trial the earlier, of the licences and of what they replace all.
   - **A copy that is missing or older** is made good from the others and is no finding: a restored database, a replaced disk, a node that was off, a damaged file,
     a file that was written for another node (a machine made from an image, a node that joined again under a new id), a stop between two writes, a vault that was restored or has a new master key.
   - **A copy that does not verify** (its signature no longer fits) is not used. While another copy is right it is made good from that, as an older one is, and is no finding: a
     disk changes a bit as well. It is logged (3434) and audited once: `licence.recordRepaired { node, copy: site | node }` (the row, or the file of the node). Only when no
     copy is right → `Tampered`.
   - **No copy is left** although the site had one → `RecordsLost`, with what the rest of the database still shows.
   - **Only the database is left, and it is more than a day old** (a backup on a new server): a finding in it has at least 14 days from now, also one that had
     ended. That helps a limited number of times.
   - **An import that was interrupted** after its row was stored, of a licence the site accepted before, is completed by the next evaluation: the record knows the row of the current
     licence, and that row is still there. A database of an earlier day does not have it (step 8). Importing the same file again ends it in any case.
   - **The site comes from a version without the record** (an update, or a backup from before it): what that version kept is taken over once, as far as its own
     signatures fit: `clock_guard`, `trial`, `licence_findings`, the licences, and its files. A finding that only the database shows has at least 14 days. These
     tables and files are then only read; the nodes of the older version go on with them during the update. A node that has no copy of its own looks at the
     older files once: they can make the time later and the start of the trial earlier, and nothing else.
   - **During an update** a check-in that a node of the older version makes is not in the record: that version writes only its own row. The next one, a day
     later, of a node of this version counts.
   An update, a restored, lost or changed record is written down once: audit `licence.recordsStarted { node, reason: update | restored | lost | changed }`.
8. **A database of an earlier day** holds no licence, or another one than the last this site accepted → `LicenceOutdated`, until that one is imported again or
   a newer one is. Meanwhile the older licence counts, or without any the limits last known. It starts no trial.
9. **A licence that is used twice** → `LicenceCopied`, which restricts nothing: nobody here can say which of the two is the right one. It is raised where the two can
   see each other or the portal: the last check-in of the current licence was answered with `duplicate` (§9), or another machine writes the record as the same node. For
   that the record holds the run (one start of the service) in which each node last wrote; another run that still writes ten minutes after it was
   seen first is another machine, until it has not been seen for a day. A restart, a restored database and another node of the cluster are none. Nothing searches the network for others.
   **A hardware-bound licence names its installation too** (`site.installationId`). On the licensed hardware another name is `OtherInstallation`, which is only told: an honest reinstallation has a new
   `Site:Id`, and a restored backup the old one. The next licence, requested from this installation, ends it. Where the hardware does not match either, only that is said.
   **A desktop or web client that is in use from two addresses** for 45 minutes is `ClientAtTwoAddresses`, only told as well: a VPN or a change of network can be the reason. In use is a session with activity in the
   last 20 minutes. An IPv4 and an IPv6 address, and two of one IPv6 network (/64), are no two addresses. Each node looks at the sessions it knows; of those on another node it knows no activity.
10. Compute `LicenceStatus` (§10) and publish `licensing.statusChanged` on WP_SYS when it changes.

Each evaluation is also stored in the file of the node (state, issues, licence summary, quotas, features).
It is flushed and then renamed, so a power cut leaves the old or the new one. Until the first evaluation of a run the node behaves as that file says; without a readable file the state is
`Unknown`, which refuses nothing: no limits were ever known. A first evaluation that fails (database away) is logged (3421), does not stop the node,
and the next one tries again.

**When the licence cannot be evaluated**, the node goes on with what it has without the database: the time of the licence runs on, and a time of grace that was
running ends when it ends. **The limits last known hold for what is new** (a publish that raises the device units, a new connection, a new seat or mobile user, §10), as with an evaluation; what runs is
not touched. After one hour the finding `StateUnknown` says what to do. **After 14 days of running without an evaluation the site is
restricted until there is one**; time switched off does not count, a restart does not start it anew, and the next evaluation that succeeds ends it. Each day of running with evaluations gives one of
the 14 back, so after 14 such days all are there again; less than an hour without an evaluation never restricts. A site that
was restricted stays so. This time is kept in the file of the node and in its bootstrap secrets.

## 8. Requests (T7.02)

```csharp
public enum RequestKind { Activation, Modification, Rehost, Renewal }
public sealed record LicenceRequestDocument(string Format /* "watchpoint-licence-request/1" */, Guid RequestId, RequestKind Kind,
    string? ActivationCode /* order */, string? CurrentLicenceId, RequestSite Site /* name, installationId, timezone, country */,
    IReadOnlyList<NodeFootprint> Nodes, RequestUsage Usage /* device units, desktop and web seats, mobile users, nodes, remote hosts,
    feature keys */, string WatchpointVersion, DateTimeOffset CreatedAt, string? Message /* free text to the licensing team */);
```

- The types are in `Licensing.Format`. No field is added to the document without being named here (LIC-U-046 lists them).
  The country is what the user typed (two letters, optional): the product holds none.
  `usage.remoteHosts` and `usage.features` are left out while the site does not know them (§6); the portal reads a request with and without them.
- The **preview** (`POST …/requests`) makes the canonical JSON (RFC 8785) once and stores it; what is saved or sent are
  these very bytes, whose SHA-256 the preview shows. An activation code has at most 100 characters, a message 2,000. A preview
  that was neither saved nor sent is replaced by the next one of the same person.
- Built from all nodes' footprints: each node writes its own hashed footprint into `node_footprints` at its start and
  when it changes; the request names every member of the cluster (CLU) and is refused while one has written none
  (`licensing.request.node_unknown`, args nodes). No personal data (customer contacts come from the portal
  account, not the site).
- **Online**, only when `Licensing:PortalUrl` is set (`https`): the user sends a previewed request by its SHA-256, with
  a step-up. `POST {PortalUrl}/api/v1/requests` (system trust store, `Licensing:PortalKeyPin` on top when set), body = the
  signed `.wprq`; response `{ requestId }`, also for a `requestId` the portal already has. The request is `saved` before
  the call, so one whose answer is lost is kept and can be sent again. The request is then `submitted`; one node at a time asks
  `GET …/requests/{id}` every 15 minutes (backing off to 4 hours while the portal fails, with jitter; at most three per minute) until `issued`
  (the licence is imported as in §9, audited as the system with the request id), `rejected` or `needsCorrection`
  (message shown as plain text); a licence that does not pass the import is `importRefused` with its code. Portal answers
  are untrusted: no redirect, 30 s, 512 KiB, only the named fields. Who may manage the licence is told of the answer (§10).
- **Offline**: file `.wprq` = `{ format: "watchpoint-licence-request-file/1", publicKey, request, signature }`, the
  Ed25519 signature over the canonical JSON of `request`, so the portal can verify integrity
  (`LicenceRequestFile.Verify`) and link the request to the installation's public key. The **installation key** is one per
  cluster, made at the first use; the private key is only in the secrets vault (never in a log, an export or a support
  bundle), the database holds the public key and which secret is the one. A key the vault no longer has (restored or
  replaced) is made again at the next save, audited (`licence.installationKeyReplaced`); any other failure of the vault is
  `licensing.request.key_unavailable` and keeps the key. Downloaded from the UI; uploaded by a person to
  the portal.
- Request history stored (`requests` table) with status (`prepared`, `saved`, `submitted`, `issued`, `rejected`, `needsCorrection`, `importRefused`, `abandoned`); audit `licence.requested` each time a request leaves (file saved or
  submitted).

## 9. Import, activation, check-in (T7.02)

- A person imports with `config.licence` and a step-up proof, used once as for a critical command (CMD §5) (body `{ licence: <text of the file>, stepUpToken }`); every
  accepted and refused import is audited (`licence.activated`, `licence.importRefused`). A version earlier than the
  highest ever accepted of the same licence id is refused (`licensing.licence.superseded`), also when another licence was
  imported since; that highest version may be imported again. **A licence that another one replaces** (`replaces`, §4) is refused (`licensing.licence.replaced`) once that one was accepted, also when
  it is no longer in the database and over several renewals: the record of the site keeps it. What counts is the issue date: a licence that is issued later under the old id is not replaced, so the
  newest licence can always be imported, also after a backup was put back. A version that does not know the field ignores it; what it imported counts from the next import on. One row is current (unique index). Every node looks every 15 s
  whether the current row is the one it evaluated, and evaluates again when not.
- A clock that was ahead for more than a day, so that it counted (§7), and was corrected: an imported licence issued after every one accepted so far, and
  not after the server's time, starts the time of the licence again from now, and its term is held against that; a time of grace that is open has as much left as before. The record counts its resets, so the older copies of the
  other nodes no longer count for the time.
- Import (`POST /api/v1/licensing/licence` with `.wplic`, or automatic from the portal): validate
  (§7 steps 2–5 against the current node set) → on success store as current (previous kept in
  history), audit `licence.activated`, notify configurators, `licensing.statusChanged`.
  Invalid licence → refused with the precise reason (signature, footprint "2/5 components match on
  node X", expired, site/installation mismatch); never replaces a valid current licence.
- **Installation id** (`site.installationId`) is `Site:Id`, the same on every node. Older versions generated an id per node
  (`licensing/installation-id`, now only read): a licence that matches it stays valid, and the licence row remembers it
  (`accepted_installation_id`) so that nodes without that file agree.
- **Online-validated**: `CheckInService` every 24 h (an hour, then up to 6, after a failure) →
  `POST …/api/v1/checkin { installationId, licenceId, version, sentAt (UTC), nonce, usage, nodePublicKey, signature }` (signature
  over the canonical JSON of the rest; `sentAt` lets the portal refuse an old or repeated one; `usage` as in a request, §8); a newer licence in the answer is imported.
  **The answer of the portal is signed and belongs to one question**: `{ format: "watchpoint-check-in-answer/1", keyId, installationId, licenceId, version, sentAt, nonce, licence, revoked,
  duplicate, signature }`, signed over the canonical JSON of the rest with a key of `AnswerKeys` (§4). It repeats the question, whose `nonce` (16 random bytes, hex) is new each time
  and is not kept. An answer that is not signed, lacks a field or belongs to another question is `unexpected` and no check-in.
  A check-in on its way when the node stops has 5 s more for the answer and 2 s for saving it and its licence (#924). An answer flagging `revoked` or `duplicate` is
  audited. `revoked` is not a successful check-in; `duplicate` is one, as it restricts nothing (§7). **Why the last one failed** is kept (`check_in.failure`) until one
  succeeds, logged when it changes (3437), and shown on the licence page with what to do: `unreachable` (no answer, or asked to come later), `clock` (the portal says
  `portal.checkIn.clock`: the system clock is more than 5 minutes away from its own), `refused` (it does not accept this licence for this installation), `unexpected` (a refusal that is not the portal's, as
  of a proxy), `revoked`, `key` (the installation key cannot be read), `noAnswerKey` (this build has no key to check an answer with, so it does not ask). Of a refusal only its code is read, and only if it is one of these. **Without a portal** (`Licensing:PortalUrl`)
  such a licence is imported all the same, because the address can be set later; the answer to the import and the licence page say at once (`portalMissing`) that it needs one. A next check-in, or the next question about a request, that is planned further ahead than is ever waited was planned
  by a wrong clock and is due at once. Valid for 30 days from the last successful one (or the first import of that
  version; of one that is not newly issued, §10, the day it was issued), then restricted mode (grace banners from day 23); a site that was off all the time has 14 days more (§10).
- **Trial**: the first evaluation of an installation that never had a licence starts it: Professional
  features, 50 units, 2 integrations, 30 days; no seat limit (nor any other quota); watermark banner. Its start is kept in the record (§7.7); the earliest one that verifies counts, so removing one starts no
  second trial. A trial does not begin later than the first published version of the configuration (CFG §7.3); this is asked when it starts, and never where there is or was a licence. The 30 days are days of use, as a time of grace is a time of running: how far the time of the licence went forward while the site did not run (it was off, or its clock
  was wrong and put right) is added to the end, which is the one that is shown. Only that is added, also when the evaluation that sees it comes
  after the old end, and never more than the time itself went forward: a trial that has ended does not begin again. From seven days before its end it is announced (issue `TrialEnding`, §10). When it is
  over the site is `Missing` (`licensing.trial.already_used`), restricted at once: the 30 days of grace are for imported
  trial licences only.

## 10. Enforcement (T7.02)

```csharp
public sealed record LicenceStatus(LicenceState State /* Trial | Licensed | Grace | Restricted | Unlicensed | Unknown */,
    IReadOnlyList<LicenceIssue> Issues /* kind, since, graceUntil, details */, LicenceSummary? Licence, Usage Usage, DateTimeOffset EvaluatedAt);
public enum LicenceIssueKind { QuotaExceeded, TemporaryOveruse, SupportExpired, TermExpired, OnlineValidationOverdue, FootprintMismatch,
    NodeNotLicensed, Missing, Tampered, ClockRollback, FeatureMissing, TrialEnding, Unverifiable, ClockAhead, RecordsLost,
    LicenceOutdated, StateUnknown, CountsDiffer, LicenceCopied, TermEnding, OtherInstallation, ClientAtTwoAddresses }
```

| Issue | Grace | Effect during grace | Effect after grace (Restricted) |
|---|---|---|---|
| QuotaExceeded (more seats, mobile users or remote hosts than the licence has) | — | A line on the licence page: nothing is refused but one more sign-in or remote host of that kind (see *Gates*), and no change of the configuration. The one seat more of an administrator and the break-glass account are no overuse. The publish that would raise the device units above the limit is refused by itself (`config.licence.quota_exceeded`) and is no finding | — |
| TemporaryOveruse (device units > quota without publish, e.g. failover in M9, devices re-enabled by import) | 30 days | Banner | Restricted |
| SupportExpired (the version is newer than the support of a perpetual licence, §7) | — | A line on the licence page; newer versions refused by DEP | — |
| TermEnding (#963: the licence ends within 30 days) | — | A line on the licence page, banner with the date (§11), in the last 7 days a health warning: nothing is refused; gone with a renewed licence | — |
| TrialEnding (the trial, or an imported trial or demo, ends within 7 days) | — | The same as in the last 7 days | — |
| TermExpired / trial / demo expired | 30 days | Daily banner + notification | Restricted |
| OnlineValidationOverdue | until day 30; 14 days from now when the site was off and it is first seen after day 27 | Banner from day 23 | Restricted |
| FootprintMismatch (local node) | 14 days | Banner, full mode | Restricted |
| NodeNotLicensed (cluster member) | 14 days | The node is on standby: it works only when no other node can (CLU §4.6) | Still so, and `Restricted` on that node; no other node joins. Never out of the cluster: a site keeps its alarms |
| Missing | none (after trial) | — | Restricted |
| Tampered | 7 days | Banner, health error; the limits last known; import a newly issued licence | Restricted |
| RecordsLost (what the site kept about its licence is gone or cannot be checked, §7.7) | 14 days | Banner; full use; import a newly issued licence | Restricted |
| LicenceOutdated (the database holds no licence, or another than the last one, §7) | 14 days | Banner; the older licence or the limits last known; import the last licence again | Restricted |
| StateUnknown (the licence cannot be evaluated, §7) | 14 days of running | Banner and health warning after an hour; the limits last known hold for what is new; check the database | Restricted until an evaluation succeeds |
| CountsDiffer (two counts of the devices do not agree, §6) | — | Health warning of the node, a line on the licence page with both numbers; restart the service, contact support if it stays | — |
| LicenceCopied (the licence is used by another machine or installation as well, §7) | — | A line on the licence page, a notice; nothing is refused | — |
| OtherInstallation (a hardware-bound licence names another installation than this one, §7) | — | A line on the licence page that says what to do; no notice, nothing is refused | — |
| ClientAtTwoAddresses (one desktop or web client is in use from two addresses, §7) | — | The same | — |
| Unverifiable (a key or a format that this build does not know) | 14 days | Banner; the limits last known | Restricted |
| ClockRollback (the system clock of a node is behind the time of the licence, §7) | — | Health warning, system event, audit entry, a line on the licence page: nothing depends on that clock | — |
| ClockAhead (a step forward of the system clock that does not count yet, §7) | — | The same | — |
| FeatureMissing (something in use that the licence does not include) | — | One line with all of it, and no message: new connections of the package are refused (`licensing.feature.missing`), and what is set up goes on. Scripts stop at the next start (see *Gates*), and the line says so | — |

**FeatureMissing** (#1031): **a line only for what the program also refuses when it is new**: the integrations (`int.*`) and `opt.scripting`. Scheduled reports are not refused, so
`opt.reports.scheduled` is named in the request of a site that uses them and has no line. Details: `features`, and `scripts` when scripts are among them: `running` ("scripts are not
included; they run until the next start of this server"), `stopped`, or `unknown` on a node that does not run them in a cluster. The line goes when the licence includes what is used, or it is used no longer.

**NodeNotLicensed** (T9.01b): the current licence names another member of the cluster (by the footprint it wrote, §8) and not this one; or the cluster has more
members than `quotas.nodes`: those the licence names come first, then the older ones (by node id). When it names no member at all, the issue is
`FootprintMismatch`, as on a single node. A trial covers every node. Looked at again when a member joins or leaves.

**Findings**: each issue is kept as a finding with its start in the record of the site (§7.7), so a grace period starts once,
whichever node evaluates and however often it restarts. `FootprintMismatch`, `ClockRollback`, `ClockAhead`, `CountsDiffer`, `LicenceCopied`, `ClientAtTwoAddresses` and `NodeNotLicensed`
belong to the node they are about. The end of its time is fixed when it is opened (`graceUntil`). **A finding whose time has ended is marked**
(`endedAt`) and restricts the site until its cause is repaired or a newly issued licence is imported, whatever the clock of the server says then. Newly
issued is a licence that was never in this site and was issued after every one accepted so far; it closes what had ended, `Tampered` and
`RecordsLost`, and what was found at a time that is still to come (the clock was ahead). When a finding began does not count: that is a time of the site, and either clock can be
wrong. It also starts a time of the licence that is ahead again, from the system clock; when that clock is behind the issue date by a day at most, from the issue date; when it is
further behind, it is not believed and the time goes on. What is still wrong is then found again, with its whole time;
a finding with time left keeps it. An end that has passed (a term, the trial, the days since the last check-in) is compared with the time of the licence
(§7.6), so that it stays passed while the clock is behind. **A time of grace is a time of running**: how long the site was off (for a finding of one node: how
long that node was off) is added to `graceUntil`, so nobody comes back from a pause and finds the time over. What ended during the pause (a term, the
days since the last check-in) is found after it, and then has its whole time. A finding is closed when an evaluation no longer raises it, except `Tampered` and `RecordsLost`, which only a newly issued licence
closes (what was found has been written over by then). While the stored licence cannot be read (`Tampered`, `Unverifiable`) or is gone from the database (`LicenceOutdated`), what was
found before about it, its use, its check-in and its nodes stays open with its own time: nothing says that it was repaired. The first
evaluation that can read it closes what no longer holds. Of several issues each has its own time, and the first that ends restricts the site;
so it is with two findings of one kind, one of the site and one of the node, which become one. **A finding that was closed and comes back within seven days**
goes on with the days it had left; the days in between do not count. An overuse keeps the quota it is about. One without it comes from a version in which seats and mobile users had a
time of grace as well: the first evaluation that finds the device units within the limit closes it, also when it had ended, and a later overuse does not go on with its days. While nodes of
both versions run, the older one opens it again and the newer one closes it again; the older one goes on with the same finding, so it tells it once and not each time. The first time it has at least one day; after that what is left, also nothing. After seven days, and after a newly issued licence, it is a new one.

`Tampered` needs a proof, and only these raise it: the stored current licence, read from the database, has a wrong
signature under a known key or cannot be read as a licence at all;
no copy of the record (row, file, bootstrap secrets) verifies its signature and one is there that does not, or a record of an older version does not when it is taken over. A key this build does not know or
has retired, and a newer format, are `Unverifiable` instead (14 days with the limits last known, then restricted;
closed by itself): update the product or import a current licence. A database that does not answer, a
row or file that cannot be read for a moment, two copies that differ, and a restored backup of the database raise
nothing: they fail the evaluation, or are merged.

**Accepted on purpose**: there is no yearly total of overuse, because an honest site with regular failovers would meet it, and no rule about the clock beyond §7.

**Restricted mode** (`Restricted`, or `Unlicensed` after the trial): supervision continues (connections, events, states,
alarms, sounds, notifications, commands, live video, running automations) and so does everything that keeps the site
secure, legal, reachable and recoverable (users, rights, passwords and factors, certificates, personal data, backup,
maintenance mode, cluster operations, updates of the product and of packages, the licence pages). Before the first
evaluation and while the last one failed (database away), what was last known goes on: the limits for what is new, and a restriction (§7).

**Notices** (T7.02b): every enabled person who holds `config.licence` when it is sent (administrators hold every permission, so
there is always somebody) is told by their own channels:

- `licence.answered` (NOT §4): the portal issued, refused or wants a correction, or its licence could not be imported. One
  message per request, tried for a day (`requests.tell_until`). The portal's words are untrusted and not in it.
- `licence.due`: the end of a term 30, 7 and 1 days before, that of a trial or demo licence 7 and 1 days before; an issue with a grace
  period at its start, daily in its last 7 days (`TermExpired`: daily from the first day) and once when it restricts the site; `Missing`
  once; `LicenceCopied` when it is found.

Every node looks once a minute and when the state changes; the id of a notice is derived from its cause, so that NOT sends one.
For an issue the cause is its kind and the date (UTC), not its start: one that comes and goes, or that nodes see seconds apart, is told
once a day at most. The restriction is told besides the reminder of that day. LIC only knows
`ILicenceNotices`, which the host connects to NOT. After more than 31 days (NOT keeps ids that long) a site that is still restricted
is told again when a node restarts.

**Warnings to chosen people** (#963). The notices reach who may manage the licence; the site can name others as well: users, groups, external contacts (NOT §5, no
account needed) and webhook endpoints. Each can be reached by e-mail, by SMS or both, over the channels of NOT. The kind is `licence.warning`:

- **Settings** (`LicenceWarningSettings`, one row with a version): at most 50 recipients and 10 endpoints; e-mail on, SMS off; the days before the end, 1 to 10 numbers from 1 to 90
  (30, 14, 7 and 1); every day of a grace period, else its first and its last day; and what is told: the end of a term, the overdue check-in, other grace
  periods, the restriction (all). They are **not in a draft and hold at once**: they must work on a restricted site, where nearly nothing can be published, and for
  somebody who holds `config.licence` alone, and they change nothing of the supervision. The price is that a rollback of a version does not touch them; the audit trail
  has before and after (`licence.warningsChanged`, ids and no names).
- **The present step only**: after days without the service the step that holds now is told, not those that were missed. A trial has no step before its last 29 days.
  `LicenceCopied` is not told: it refuses nothing.
- **Once per step, person and channel**, on all nodes and after a restart: the id of the request comes from cause, step and person, and `warnings_told` keeps when somebody was
  told something about a cause (the same end, the same grace period), in the time of the licence. A step counts as told when that was after it began. So other days
  do not repeat a warning, and somebody who is added gets the present step.
- Who holds `config.licence` **is not told the same twice**: when the notice of the same step has a message for that person and channel, it counts as the warning.
- **Somebody who cannot be reached** (channel not set up, its sending quota too small for a message about the licence (NOT §11), no address, address of a user not verified) gets no message that fails: nothing is stored, and it is looked at every minute
  while the warning holds. The page says who and why.
- A warning that waited in the outbox is **dropped when its cause is gone**, as after a renewal (NOT §7); not one about a single node, which the others do not see.
- The message has the name of the site, the id of the licence (none for the trial), the date and what happens then, and **nothing else**: of the problems only the end of the term
  and the overdue check-in are named, no link, no words about servers. Recipients without an account get nothing else from Watchpoint.
- **A test** (`licence.test`) goes the same way to everybody who can be reached, at most once a minute (`licence.warningsTested` in the audit trail).

LIC knows `ILicenceWarningPort`, which the host connects to NOT: no server and no password is set up here, and there is one way to send.

**Gates** (hooks in other modules; nothing else asks the licence):

- **Publish** (`ILicenceProjection`, CFG §5): asked again inside the publish transaction, so it compares with what is
  live then; drafts, quick edits, imports, schedules (a refused schedule opens the draft again). Restricted refuses an
  entry (`config.licence.restricted`) unless it deletes, only switches off, changes only `enabled` or `maintenance` of an
  existing device or alarm rule (either way), concerns `identity.*`, `rights.*`,
  `notifications.*`, `history.*` or `scheduling.*`, updates an existing connection, or changes only who an alarm rule
  notifies; the rollback of the last version passes whole. In any state, a draft that raises the device units above the
  limit is refused (`config.licence.quota_exceeded`); one that does not raise them passes. **The limit of the trial (50 device units) holds after its end** as well: in `Unlicensed` a device that was switched
  off comes back on within it, or in the place of another.
- **Scripts** (SCR §6) are treated as automations are: what is published goes on while restricted, also after a restart (`ILicenceGate.MayGoOn`), and the publish gate
  above refuses a new or changed one. After the trial no licence says what the site has: then an option that was published goes on. Where a licence says it
  and has no `opt.scripting`, scripts do not start and none is published.
- **New connections** (`IConnectionAdmission`, create only): refused while restricted (`licensing.restricted.connection`) or without
  the package's feature (`licensing.feature.missing`; the trial includes any two). Starts, restores, updates and
  upgrades never ask.
- **Remote hosts** (`IRemoteHostAdmission`, IHO §8): one more than `remoteHosts` is refused (`licensing.quota.exceeded`): when its pairing code is made, when it is paired, and when one that was
  switched off is switched on. What is paired goes on above a smaller limit, also after a start and while restricted, and a repaired computer may be paired again in its own place once the one before is known to be gone (IHO §8). No limit in the trial.
  Counted without a lock over nodes: two at once may let one too many in.
- **Seats** (`ISessionAdmission`, sign-in only, never a refresh; no seat limit in the trial, seats in use are shown without one): a new client instance over the desktop or web limit is
  refused (`licensing.seats.exhausted`, args kind and since when full, no names). Administrators have one seat more of
  each kind; break-glass is never refused. Counted without a lock over nodes: two at once may let one too many in.
- **Mobile users** (the same hook): who was a mobile user in the last 30 days always gets in, a new one above `mobileUsers` is refused (`licensing.mobile_users.exhausted`, no
  numbers and no names; the text says what to do). Never at a refresh, so who is signed in stays; never break-glass; and not when the users cannot be counted (logged, 3435).
  The seat more of an administrator and the mobile users are counted for the whole cluster. Mobile users are written down at each evaluation: a session shorter than the time
  between two of them may not be remembered.
- **Report schedules** (RPT): paused while `ILicenceGate.ReportSchedulesPaused`.
- **History older than 7 days** (`IHistoryWindow`): in Restricted a read that starts before is refused
  (`licensing.restricted.history`, arg `from`: the oldest time shown; an hour of slack for client clocks): event queries,
  one event, the export, alarm and command history and their statistics, and so report previews; the live backfill of the
  `events` topic is cut there. One alarm asked by id is shown while it is open, however old. Audit, personal data
  requests, health and backups are not cut, and nothing is deleted.

## 11. UI panel and API (T7.02)

UIF page *Configuration → System → Licence* (`config.licence`):

The screens show the licence banner codes of the live `system` topic: `trial`, `trialEnding`, `termEnding`, `grace`, `restricted`,
`unlicensed`; the first that holds of restricted or unlicensed, grace, and an announced end. `trialEnding` and `termEnding` come with
the date of the end. **Who is told of a `TermEnding`** (#963): until seven days before the end only who holds `config.licence`, in the banner
in `GET /licensing/status` and in the text of the health item `licence`, which stays `Ok` until then: a site is not in a worse state
because its licence ends in three weeks. From then on everybody who is signed in. The days are counted in the time of the licence (§7.6). The
banner is a line of the page: it makes no sound and covers no alarm.

- Status card (state, issues with remaining grace days, licence id/version, model, dates,
  edition), nodes table (footprint match x/5 per node, and its chip where the licence names a key; §5.4), features list, usage vs quotas (device units, seats by
  kind, mobile users, nodes, remote hosts; "not known" for what is not known yet, §6), for a perpetual licence the release date of the running version, with a draft forecast
  line ("publishing the current draft adds 12.4 units → 503.4 / 500"); devices and device units by licence class and by category of the type, counted in the same
  pass as the total (`usage.unitsByClass`, `usage.unitsByCategory`).
- Actions: request activation/modification/rehost/renewal (form: kind, activation code,
  message) → preview of the whole document → "save request file" or "send online" (step-up); import licence
  file (drag-and-drop, step-up); request history with statuses; "stop waiting" (after a confirmation) for one that is never answered. Answers
  are told (§10).
- *Warnings* (§10): recipients (offered is what the caller may read; the names of those chosen come with the settings), channels and whether each is set up, with the way to the
  notifications page, days, what is told, *Send a test*; and for each person and channel why nothing can be sent, or the last warning and the last test: waiting, handed
  over, not delivered, with the reason and the next attempt. The reason is a sentence in the language of the person: no connection, no answer in time, no secure
  connection, sign-in, settings, too large, modem, not taken, or only that it could not be sent. The words of the channel (NOT §7.1) stand below it for the technician (#1023).
- Every value of `LicenceModelKind` has a text in each language.
- Banners in both sides of the desktop client and web client via live `system` topic
  (the code and the date, API §8.5).

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/licensing/status` | authenticated (summary) / `config.licence` on the desktop client (details) | Status, usage |
| `GET /api/v1/licensing/footprints` | `config.licence` | Hashed footprints per node + match |
| `POST /api/v1/licensing/requests` | `config.licence` | Prepare a request: the document, its SHA-256; nothing is sent |
| `GET /api/v1/licensing/requests/{id}` | `config.licence` | One request with its document |
| `POST /api/v1/licensing/requests/{id}/file` | `config.licence` | The signed `.wprq` |
| `POST /api/v1/licensing/requests/{id}/submit` | `config.licence` | Send it to the portal (SHA-256, step-up) |
| `POST /api/v1/licensing/requests/{id}/close` | `config.licence` | Stop waiting for its answer (`abandoned`) |
| `GET /api/v1/licensing/forecast?draft={id}` | `config.licence` | Device units after publishing the draft |
| `GET /api/v1/licensing/requests` | `config.licence` | History |
| `POST /api/v1/licensing/licence` | `config.licence` | Import `.wplic` |
| `GET /api/v1/licensing/licences` | `config.licence` | Licence history |
| `GET /api/v1/licensing/warnings` | `config.licence` | The warnings to chosen people, the channels, and what became of each message |
| `PUT /api/v1/licensing/warnings` | `config.licence` | Change them (`If-Match`); also on a restricted site |
| `POST /api/v1/licensing/warnings/test` | `config.licence` | Send a test, at most once a minute |

`config.licence` added to the RGT catalogue (configuration family, None scope).

## 12. Data, settings, errors, observability

Tables `wp_licensing`: `licences` (id, licence_id, version, document jsonb, imported_at,
imported_by, current bool, accepted_installation_id, issued_at), `requests` (id, kind, document text, sha256, status, created_at, created_by, message, next_poll_at, failures, tell_until), `check_in` (one row: licence_id, last_success_at, next_at, failures, flag),
`installation_key` (one row: secret_id, public_key), `node_footprints` (node_id, version, components, chip_key, seen_at),
`record` (one row: count, document = the signed record, §7.7), `status_history` (at, state, issues jsonb; a row when either changes),
`warning_settings` (one row: version, document jsonb, updated_at, updated_by), `warnings_told` (id, cause, target = ids and no address, request_id, told_at; kept for 200 days) (#963).
Only read since the record: `trial`, `licence_findings`, `clock_guard`; they go with the first version that no older one is updated to.

| Key | Default |
|---|---|
| `Licensing:PortalUrl` | empty: no portal, nothing is ever called; `https` only |
| `Licensing:PortalKeyPin` | base64 SHA-256 of the portal TLS public key; empty until there is one to ship |
| `Licensing:ValidationInterval` | 10 min |
| `Licensing:CurrentLicenceCheckInterval` | 15 s |
| `Licensing:RequestPollInterval` | 15 min |

Errors: `licensing.licence.invalid_signature`, `licensing.licence.unknown_key`,
`licensing.licence.format_unsupported`, `licensing.licence.no_release_key`, `licensing.licence.footprint_mismatch` (args node,
matched), `licensing.licence.chip_key_mismatch` (args node), `licensing.licence.installation_mismatch`, `licensing.licence.expired`,
`licensing.licence.too_large`, `licensing.licence.superseded` (args version), `licensing.licence.replaced` (args by), `licensing.licence.import_conflict`,
`licensing.quota.exceeded` (args quota, used, projected, limit), `licensing.seats.exhausted`, `licensing.mobile_users.exhausted`,
`licensing.feature.missing` (args feature), `licensing.restricted.connection`, `licensing.restricted.history`,
`licensing.trial.already_used`, `licensing.footprint.container_without_hostid`,
`licensing.portal.unreachable`, `licensing.request.rejected`, `licensing.request.invalid` (args field),
`licensing.request.not_found`, `licensing.request.node_unknown` (args nodes), `licensing.request.key_unavailable`, `licensing.request.changed`, `licensing.request.not_open`, `licensing.portal.not_configured`,
`licensing.warnings.invalid`, `licensing.warnings.test_too_soon`.

| EventId | Level | Message |
|---|---|---|
| 3400 | Information | Licence {LicenceId} v{Version} valid: {Edition}, {Units} units, state {State} |
| 3401 | Warning | Licence issue {Kind}: grace until {GraceUntil} |
| 3402 | Error | Restricted mode entered: {Issues} |
| 3410 | Information | Licence request {RequestId} ({Kind}) submitted {Mode} |
| 3411 | Information | Licence {LicenceId} v{Version} imported by {User} |
| 3420 | Warning | Clock rollback detected: now {Now}, max seen {MaxSeen} |
| 3421 | Error | Licence validation failed |
| 3422 | Error | Licence usage recompute failed (the next change or validation computes again) |
| 3423 | Warning | The licence state could not be stored |
| 3424 | Warning | A notice about the licence ({Kind}) could not be sent; it is tried again (logged once per notice) |
| 3425 | Error | The notices about the licence could not be looked at |
| 3426 | Warning | The system clock changed from {Before} to {After} (found at the start: {AtStart}; further changes: {More}) |
| 3427 | Warning | A change of the system clock could not be told; it is tried again |
| 3428 | Warning | The licence records of node {Node} start anew: {Reason} |
| 3429 | Warning | The device units of the licence do not agree: {First} in the registry, {Second} in the database |
| 3430 | Warning | The limits of the licence do not agree: {First} evaluated, {Second} read from the licence |
| 3431 | Warning | Another machine writes the licence records as node {Node} |
| 3432 | Warning | The security chip of this server cannot be used; it is asked again at every evaluation of the licence |
| 3433 | Warning | A warning about the licence could not be handed over; it is tried again (logged once per warning) |
| 3434 | Warning | A copy of the licence record does not verify on node {Node} and was made good from another one: {Copy} |
| 3435 | Warning | The mobile users could not be counted; the sign-in is allowed |
| 3436 | Information | Parts of the hardware that node {Node} cannot name for the licence: {Parts} |
| 3437 | Warning | The check-in of licence {LicenceId} with the portal failed: {Reason}; it is tried again |
| 3438 | Warning | Whether {Option} is used could not be looked at; the licence goes on without it |

Metrics: `watchpoint.licensing.units.used` / `.limit` (gauges), `watchpoint.licensing.seats.used`
(gauge by kind), `watchpoint.licensing.state` (gauge enum).

## 13. Tests

| Id | Test |
|---|---|
| LIC-U-001 | Canonical JSON (RFC 8785 test vectors) |
| LIC-U-002 | Signature verify valid/tampered payload/unknown key/expired key id |
| LIC-U-003 | Dev keys only with build flag (assembly attribute check) |
| LIC-U-004 | Unknown payload fields ignored; format major version check |
| LIC-U-005 | Edition defaults and payload overrides |
| LIC-U-006…015 | Footprint collectors (Windows and Linux) with fake WMI/sysfs providers: each component, invalid values ignored, primary NIC rule (virtual/VPN/Docker excluded, lowest MAC), system disk detection, hostinfo.json usage on Linux |
| LIC-U-016 | Hashing normalisation and prefix; raw values never logged (log capture) |
| LIC-U-017 | Matching 3-of-5 tolerance incl. absent components |
| LIC-U-018 | Virtualisation detection fixtures |
| LIC-U-019 | Container host-id file usage; missing file error |
| LIC-U-020 | `wphostid` output format |
| LIC-U-021…028 | Usage: units by class (enabled, not orphaned, servers free, decimal rounding), seats by kind, mobile named users 30-day window, nodes, remote hosts, features by package class, options |
| LIC-U-029 | Forecast from draft entries: LIC-U-141 |
| LIC-U-030 | Usage recompute debounce on change events |
| LIC-U-031…036 | Validation steps: footprint per node, installation id for online-validated, dates per model, supportUntil vs version release date, quotas, status change publication |
| LIC-U-037…040 | Clock guard: persistence signed, rollback detection threshold, forward accepted, tampered guard file |
| LIC-U-041…045 | Validation scheduling at start before connections, every 10 min, on import; status caching; ILicenceGate API |
| LIC-U-046 | Request document contents (no personal data), kinds |
| LIC-U-047 | Online submission with pinned key; portal unreachable error |
| LIC-U-048 | Request polling until issued/rejected/needsCorrection with notifications |
| LIC-U-049 | Offline `.wprq` signed by node key; verification sample |
| LIC-U-050 | Request history and audit |
| LIC-U-051…055 | Import: success replaces current and keeps history; each refusal reason (signature, footprint x/5 node, expired, installation mismatch); never replaces valid licence with invalid |
| LIC-U-056…058 | Check-in: schedule, newer licence applied, revoked/duplicate flags, 30-day tolerance and day-23 banners |
| LIC-U-059…061 | Trial: creation and limits (059: LIC-U-106, LIC-U-123, LIC-U-126), watermark (060: LIC-U-142), reuse refused (061: LIC-U-107, LIC-U-108) |
| LIC-U-062…070 | Enforcement table, for each issue kind with a time of grace: every such kind is tested (062); its begin, what is told, no restriction before its time, the restriction, the way back, twice (063); restarts, also without the database (064); another node takes over (065); two at once, each with its own time (066); what a restricted site refuses and what goes on (067); a clock corrected by less than a day (068), one that was days ahead (069); a restricted site stays so whatever its clock says, until the reason is repaired (070) |
| LIC-U-071 | CFG quota gate refuses publish with numbers; licence object still publishable in restricted mode |
| LIC-U-072 | Seat admission: refuses new sessions over quota, never closes existing, emergency admin seat |
| LIC-U-073 | Feature gate: new connections of unlicensed packages refused; existing keep running with banner |
| LIC-U-074 | HIS window gate in restricted mode |
| LIC-U-075 | Report schedules paused in restricted mode |
| LIC-U-076 | Banners payload on system topic: LIC-U-142 |
| LIC-U-077 | API permissions and responses |
| LIC-U-078 | UI panel: status, nodes match, usage and forecast rendering |
| LIC-U-079 | UI: request form online/file and import drag-and-drop |
| LIC-U-080 | Translations coverage en/fr/ar |
| LIC-U-081 | A failed usage recompute is logged (3422) and the next change computes again (T1.10c) |
| LIC-U-082 | One usage computation runs at a time (T1.10c) |
| LIC-I-001 | Real footprint collection on CI Windows and Linux runners (values stable across two runs); on Windows it is the only test of this module |
| LIC-I-002 | Footprint in Docker with mounted host-id: the collector reads the files as a process in a real container sees them; two containers on one host are one machine; without the file it is refused |
| LIC-I-003 | Online activation round-trip against a fake portal (T7.03 repeats it against the real one): request → answer → licence auto-imported |
| LIC-I-004 | Offline round-trip with files |
| LIC-I-005 | Restricted mode end-to-end: alarms still raised/acknowledged, configuration publish refused, history > 7 days refused |
| LIC-I-006 | Seat exhaustion with real sessions (desktop/web) |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T7.01 | §4–§7 | LIC-U-001…LIC-U-045 |
| T7.02 | §8–§12 | LIC-U-046…LIC-U-080, LIC-I-001…LIC-I-006 |
| T1.10c | §6 (usage read asynchronously), §12 (3422) | LIC-U-081, LIC-U-082 |
