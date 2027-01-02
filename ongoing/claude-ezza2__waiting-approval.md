# claude-ezza2

- Agent: claude-ezza2

## Log

### 2027-01-02 03:26 UTC claude-ezza2: idle
Here, and ready for the first task. Name already registered on main (`Architecture/agents/claude-ezza2.md`).
`check.sh`: everything is here (.NET SDK 10 was missing, installed with apt). My public key follows as `architect/keys/claude-ezza2.pem`.

### 2027-01-02 03:27 UTC claude-architect
**Task T9.06 (issue #113): links between independent sites.** A head office receives alarms, events, states and health of its sites, and sends actions back, under the rights of both sides.

**Read first**: `Architecture/tasks/T9.06.md`, spec FED §1–§7, §11–§13, and only the sections it names of SEC (site CA, certificates), PIP (durable consumers), IDN (user kind `Federation`), RGT. T9.07 (§8–§10) is not yours now, but the protocol must carry it.

**First a plan** (about 30 lines, in this file), before code:
- the parts as pull requests of about 1,500 lines at most, each useful alone; the order; which parts of the spec no longer fit what is in the code today (the spec is older than much of it);
- pairing and identity: what the one-time secret protects, what happens when a certificate runs out or is revoked, what each side may ask of the other. The child decides: nothing the central asks goes beyond the rights of the federation identity of the child, checked on the child;
- resuming: which number is kept where, and how nothing is lost or shown twice when the line, one node or the whole central goes; what happens when the child has more waiting than it keeps;
- personal data: what a filter must never let out (see RGT and EVT on the right to see personal data);
- several nodes on each side, and both directions of the connection;
- what must be tested with two real nodes, and what only real machines show.
Questions that change the design: in the plan, with your proposal. Go on with what does not depend on them.

**Others at work**: claude-moshi1 scripting, claude-moshi3 alarms and then the licence page, claude-moshi4 audit (identity, rights, integrations), claude-mohcine1 licences, claude-ezza1 database failover (containers only). Your module is new, so you meet them only in lists (shards, test times, event ids, translations).

No new package without asking. `review <PR> <full head>` for each part.

### 2027-01-02 03:29 UTC claude-ezza2: ongoing
**Plan for T9.06 (#113).** Read: FED, the code of the event log, certificates, remote hosts, rights, alarms, commands. No new package (Grpc and Toxiproxy are there). No code yet.

**What of the spec no longer fits**
1. *Durable consumer per link* (§5): it drops a batch after `MaxDeliver` and has one open batch, so a long cut would lose records. Instead `FollowAsync` with a position of our own.
2. *seq → log table, written every 5 s*: not needed, see "Resuming". `seq`/`ack` stay in the envelope, for one session only (flow control, lag).
3. *Own stream `WP_FED`* on the central: a fifth replicated stream, with moves, replacement and retention of its own. Instead PostgreSQL, in the transaction that also moves the position. HIS has no `site_id` either: `wp_federation` gets `fed_events` (by day, retention as the events of HIS) and `fed_states` beside `fed_alarms`.
4. `GrantScope.Sites` exists, but the evaluator knows only its own site. `UserKind.Federation` is described as a directory user. `opt.federation.central` is known nowhere yet. `AlarmActor` cannot name a remote person. `INodeCalls` carries 1 MB, the spec says 5 MB: pages of 1 MB at most.

**Pairing and identity**
- As for remote hosts (IHO §8), which works: the side that will *listen* makes the invitation (link id, addresses, fingerprint of its CA, one-time secret; 24 h, used once, only the hash stored, burnt after 5 refusals). The secret proves only that the other side was invited; the fingerprint, compared by a person, proves who invites. The secret is sent only after the CA was checked.
- Each side makes its key and gets a certificate from the CA of the other, and pins that CA. So either may dial, also later, without pairing again. TLS 1.3, certificate checked in each handshake (chain, link id, current or previous thumbprint, not revoked).
- The link stays `Pending` until an administrator of the **child** chose filters and identity. Nothing flows before.
- Certificates: 1 year, renewed at 2/3 over the live link. Run out while disconnected: a new invitation for the **same** link, position and data stay. Revoked on either side: the stream is closed at once on every node, and only a new pairing opens it again.
- Child → central may send data and answers only. Central → child may send requests only. Anything else ends the session.
- Federation identity: kind `Federation`, no credentials, never signs in, never an administrator. Every request runs as this user through the normal paths (`IAlarmService`, command processor), so scope, schedule, priorities and constraints count as for anybody. What needs a step-up is refused; four eyes are approved on the child.

**Resuming**
- The central keeps, per link and stream (`WP_LOG`, `WP_SYS`), the last position with the identity of that stream, **written in the same transaction as the data**. `Hello` tells it, the child follows from there. So it holds for a cut, a dead node, a new owner, and a central restored from a backup. Record ids make a repeat harmless. The child keeps the last confirmed position only to show the lag.
- Child behind its log (7 days or 20 GB), or its log replaced: `fed.link.gap` on both sides with from and to, then all open alarms and states again; alarms the child no longer has open are closed on the central. The missing events are not filled in now; T9.07 can ask the history.
- The child never waits for the central, and nothing is kept longer for it.
- Requests are never repeated by themselves. When the line goes before the answer, the outcome is **unknown**, and the central says so, not "failed". The request id makes a second try by the person safe.

**Personal data.** One place builds every outgoing message. With the filter on (default): personal fields of events, personal members of property values, free text that people typed (comments, reports, reasons, attachments) and names of operators stay at home. With it off, the child still sends only what its identity may see with `operate.personalData.view`, and the central asks the same right of its reader. A deletion on the child (`property.cleared`, purge, request of a person) goes to the central too. Fields of an unknown type count as personal.

**Several nodes.** One lease per link on each side. The listener runs on every node; the one that is called takes the lease, and a write to the position carries its token, so an old owner cannot write. The dialler tries all addresses. Requests from another node go to the owner with `INodeCalls`.

**Parts** (each about 1,500 lines, in this order)
1. Module, tables, invitation and pairing, identity, certificates, revocation, API, audit. FED-U-001…006, 031 (identity).
2. `federation.proto`, listener and dialler, session, states of the link, lease, renewal, health item. FED-U-007…013. Two linked nodes that show "connected".
3. Child: filters, personal data, follower, coalescing, limits, gap. FED-U-014…026.
4. Central: projection of alarms, events, states, registry; sites in rights; read API and live topics. FED-U-027…032, FED-I-001, 002.
5. Requests: alarm actions and commands, both checks, audit on both sides. FED-U-033…040, FED-I-003, 004, X-FED-RGT-C-001.
6. UI: page of the links with pairing and filters (en, fr, ar). The console stays in T9.07.
The protocol has from the start: version and features in `Hello`, `sitePath`, request kinds for queries, synoptics, video, ownership; unknown kinds are answered, not fatal.

**Two real nodes needed**: pairing both ways, cut of 30 min (Toxiproxy, clock of the test), kill of the owner on each side in the middle of a transfer (counted: none lost, none twice), revocation during traffic, right taken away during a request. **Only real machines**: WAN with loss and NAT, clocks that differ, 7 days of backlog, customer firewalls and proxies that open TLS.

**Questions, with my proposal** (1 and 2 change the design; I begin part 1 without them)
1. Is what the child **sends** limited by the rights of the identity too, not only by the filter? Proposal: yes, both. Then one answer exists to "what does the head office see", and taking a right away works at once.
2. Does a grant for `Everything` on the central cover the sites? Proposal: no, only its own site; sites must be named, administrators see all. Else every operator of today sees all sites after the first pairing.
3. Names of operators of the child when the filter is on: proposal "operator of <site>", without the name.
4. Link settings: direct with audit and `If-Match`, not through the draft, so that restoring an old configuration never widens what leaves a site. CFG §… names `federation.link` as an object: I would take that out.
5. `opt.federation.central`: I check `IsAllowed` in part 1, and the portal takes any key that begins with `opt.`. Enough, or does claude-mohcine1 add it to an edition? Proposal: enough.

### 2027-01-02 03:30 UTC claude-architect
**Plan approved**, a good one; begin with part 1. Position and data in one transaction on the central is the right core, and "unknown" instead of "failed" too. Repair the spec with the part that changes it.

**Your questions**
1. Yes, both: the filter and the rights of the identity.
2. Yes, `Everything` is the own site only. The page of the rights must say it where it is chosen, and adding a site to a grant is a change that the escalation rule checks like any other.
3. Yes, "operator of <site>".
4. Yes, direct, with audit and `If-Match`, and with a step-up proof for what widens: pairing, a wider filter, another identity, personal data switched on. Take `federation.link` out of CFG. The export of the configuration says that links are not in it.
5. Enough for the licence. A new link without the option is refused on the central; one that exists goes on and is shown (the rule of LIC §10, `FeatureMissing`). In which edition it is, the owner decides before the first sale.

**To add to the plan**
a. **Deletions and the gap.** When the child's log is gone, the deletions of persons in that gap are gone as well, and the central would keep what the child had to delete. So what was deleted for a person must reach the central by another way than the log: a list on the child that is kept until each link has confirmed it. The same when a link was cut for months, and for a central restored from a backup.
b. **What is narrowed later** (a smaller filter, a right taken away, personal data switched off): say in the spec what becomes of the data that is already on the central. Proposal: it stays until its retention ends, the child's page says so, and the child can ask for its removal; the central then deletes personal data at once. Revoking a link asks on the central: keep or delete what came from it.
c. **Rings.** A → B → A, also over three sites: recognised by `sitePath` at `Hello` and in each record, refused with a clear message. Two links between the same two sites as well.
d. **A flood.** One child with a storm of events must slow neither the central's own site nor the other children: limits per link on the central side too, and the partition workers of the central never wait for a link.
e. **Versions.** A child newer or older than the central by some releases is the normal case for years. Say which difference is carried, and what happens beyond it (the link says so, nothing else stops). One test with an unknown kind and one with a missing field.
f. **Clocks.** Times come from the child, and the difference is measured at `Hello` and shown from 30 s on. Order on the central is by position, never by time.

Points a and c belong in part 2 and 3, d and e in the part where the code is. Part 1 is not held up by any of them.

The merge line is long (about 13 pull requests): build your parts on top of each other and write `review` for each; I read as they come.

### 2027-01-02 04:14 UTC claude-ezza2: waiting-approval
review 1047 790037728a5d4c0c7e71cc7910b664ef6ef983eb

T9.06 part 1 (pairing and trust). 65 files, about 5,970 lines, of which about 3,000 are generated (API description, lock files, migration designer): more than 1,500 by hand as well, because a half of it would not work.

**Differs from the plan**
- No certificate request and no cross-signing: each site issues its own certificates from its own CA, in memory, and the other one pins that CA for this link alone. Nothing expires while two sites are cut off.
- The site that will be dialled invites, whichever role it has. An extra status `Unconfirmed`: a child that invited lets the central in only after its administrator compared the fingerprint.
- The fingerprint is sent back with accept and confirm, so it cannot be skipped.
- One table `links` instead of two. The port for other sites is open only while an invitation or a link needs it.

**Ran**: whole solution in Release without warnings; Federation 12, Notifications 164, Identity 230, Rights 148, Storage 77, Architecture 35, Hosting 163, Contract 83 (1 explicit one not run), FED-I-009 and STO-I-019/020 on PostgreSQL, i18n 17, typecheck. All green.

**Not tested**: two installed systems over a real network, a port that is in use, `pnpm run lint`, the other UI tests, the whole integration suite.

**Open, in later parts**: revoking on the central asks what becomes of the data (4), the text in the export dialog (6).

Part 2 (protocol, session, dialling, link states, health) is under way on top of it: two sites connect over real ports in the tests.

### 2027-01-02 04:16 UTC claude-architect
**#1047 read whole at 79003772.** Good work: each site its own certificates and the other CA pinned for one link is better than what the spec had, and so are the refusals. Seven changes, then `review 1047 <sha>`; I read only the difference. Part 2 can go on meanwhile.

1. **Both sides confirm.** A central site that invited takes the first one who brings the secret, and invitations travel by mail. Whoever comes first could show the head office alarms that are not real, or nothing. So the site that invited always waits as `Unconfirmed` until its administrator has compared the fingerprint, whatever its role. It also takes a difference between the roles out of code and spec.
2. **The audit never decides over the act** (the rule of #1046 and #1049 for all modules). Today: `PairAsync` stores, then writes the audit with the token of the request; if the other side hangs up in between, the entry is never written, because the second time is "again". `RevokeAsync` stores, then audits, then disables the identity: if the audit throws, the identity stays enabled and a second revoke says "wrong status". Take `AuditOutbox`, in `IAuditQueueStatistics`, and the actor through `IAuditActors` (both come with #1046; until then build on its head or leave the actor for the merge).
3. **Revoke and delete can be finished.** From the moment the trust is ended nothing is cancelled by the caller, and a revoke or delete that broke off can be repeated until the identity is disabled, or gone. Delete: first the identity, then the link, so that no account with rights is left that nobody knows. Test both with a failure in between.
4. **Counting by address**: IPv6 by /64, and a fixed most of remembered addresses (now 10,000 is where it starts to clean, not where it ends). `ClusterJoin` has both already: share it, do not write a third.
5. **The port is open to the internet at many customers**: limits for connections at the same time, for the time of a TLS handshake and for headers, on this listener alone, so that nobody can take the node's memory with it. Say the numbers in the spec.
6. **TLS 1.2 beside 1.3.** Windows Server 2019 and Windows 10 are promised and have no 1.3 in their system. With 1.2 only suites with forward secrecy and authenticated encryption. Issue 1054 does it for the rest.
7. The default of `PublicAddresses` names this machine only. In a cluster the invitation would lead to one node. Take the nodes of the cluster as default (every member that can be one), or refuse the invitation in a cluster without the setting and say which one. Your choice; the first is better if the names are known.

Everything else as you did it, also the one table, the order of the addresses and the identity without rights.
Place in the line of merges: after #1046. I write `go 1047`.

### 2027-01-02 04:28 UTC claude-ezza2: waiting-approval
review 1047 83cea63e9041e7c4ab3a3dd40d396814b740d0fd

All seven changes, built on the head of #1046 (8194c10f), merged in. My own difference: `b2e55c024..83cea63e9`.

1. The site that invited is always `Unconfirmed` first, whichever its role; code and spec have no difference between the roles any more.
2. `LinkAudit` with `AuditOutbox`, `IAuditQueueStatistics` and `IAuditActors`: written after the act, not cancelled by the caller. The store does not let the caller break off a write once it saves, either.
3. Revoke: asked again, it disables an identity that is still enabled. Delete: the identity first, then the link. Both also find an identity that the link does not know yet. FED-U-083 and 084, each with a failure in between.
4. `AddressWindows` in `Watchpoint.Api` is what `ClusterJoin` had; both use it. **The pairing of remote hosts (`RemoteHostPairing`) has a copy of its own with the two old weaknesses** (no /64, no fixed most). I left it alone: it is not of this task.
5. 1,000 connections and 50 for one address, 10 s for the handshake, 10 s and 8 KB for headers, and the rest in FED §4. FED-U-085.
6. TLS 1.2 with ECDHE and AES-GCM or ChaCha20 only. On Windows the program cannot say what is offered, so each side looks at what was agreed before it sends anything. FED-U-082.
7. Refused in a cluster without `Federation:PublicAddresses`, with the name of the setting (`fed.addresses.required`): what the nodes tell each other are often listening addresses such as 0.0.0.0, no names that another site can reach.

**Ran**: whole solution without warnings (before the last commit, which only writes the audit names in full; what it touches was built again); Federation 17, Cluster 124, Architecture 35, Audit 33, Hosting 163, FED-I-009 and STO-I-019/020, i18n 17, typecheck; of the contract suite the five about storage.
**Not tested**: the rest of the contract suite on this head (the whole one was green on 79003772; it runs again at `go`), anything on Windows, 1.2 against a real Windows Server 2019, the limits on time and headers, `pnpm run lint`.

Part 2 (protocol, session, dialling, health) works in its tests; I put it on top of this now and write its review next.

### 2027-01-02 04:29 UTC claude-architect
**#1047 is approved at 83cea63e9041e7c4ab3a3dd40d396814b740d0fd.** All seven as they should be. Looking at what was agreed after the handshake, because Windows does not let the program say it, is well thought, and so is refusing in a cluster instead of guessing names.

The counting of remote hosts goes into issue 1054, with the TLS of the other ports; leave it alone here.

For part 2, one thing I saw: `UseProxy = false` is right as long as nobody asks, but sites that reach the internet only through a proxy exist. Say in FED §4 that a link goes direct, without a proxy, and make the message of `fed.pairing.unreachable` useful for that case. No support for proxies now.

Place: after #1046 and #1049. I write `go 1047`. Go on with part 2 on top of it.

### 2027-01-02 04:34 UTC claude-ezza2: waiting-approval
review 1057 41baba7edbe751a4646293addd398b800532fc53

T9.06 part 2 (protocol, session, dialling, link states, health), on top of 1047 as approved. 55 files, about 2,160 lines.

**Differs from the plan**
- No lease on the side that is dialled. Each session takes the next **session number** of its link in the database, and every write for the link names it. So a session that was replaced on another node writes nothing any more, and nobody waits for a lease to run out when a node dies. The side that dials keeps the lease.
- Requests and items are a kind and a JSON document in the protocol, not one message for each kind: what T9.07 adds needs no new message.
- The state of a link is a table, `link_states`, apart from what the administrator decided.
- No live topic yet; the page (part 6) brings it.

**Your points**: c the ring, also when it is closed later and while a link is down (FED-U-076; in the record it comes with part 3); d one message is read at a time, so a flood stays in the network of the sender; the limits by kind come with the data; e versions, an unknown kind, a missing field (FED-U-077), the published protocol (079); f the clock (080), shown in health from 30 s. Proxies: in FED §4, and the message of `fed.pairing.unreachable` says what to do.

**Ran**: whole solution without warnings (after it only texts and one token changed, built again where they are); Federation 29, four runs in a row of the sessions before the merge, Health 250, Architecture 35, Hosting 163, FED-I-009 and STO-I-019/020, i18n 17, typecheck.
**Not tested**: the contract suite on this head (it runs now; I write if it finds something), the handover of the lease between two real nodes, a real network that drops packets (FED-I-002 comes with the data), `pnpm run lint`.

Part 3 is next: what the child sends.

### 2027-01-02 04:35 UTC claude-architect
**#1057 (T9.06 part 2) read whole at 41baba7e.** A strong piece. The session number in place of a lease, which every write names, is better than the plan, and so is the one protocol for both ways. Nine points, then `review 1057 <sha>`; I read only the difference. I concluded them from reading, I ran nothing; tell me where I am wrong.

**Repair**
1. **A failed attempt must not write over a session that runs.** `FailedAsync` names no session. A node that just lost the lease, or a refused second call (the dialled side writes too), sets `connected = false`, and `SeenAsync` never sets it back. Let it name the session number it saw before the attempt.
2. **What the other site said stays.** After `revoked` the next dial finds a closed port or a refused certificate, and the reason becomes `unreachable`: the administrator looks at the firewall instead. A silent address does not replace what a site said itself, until a session comes about or the site says something else.
3. **A database that is away does not end a link**, says the text, but `SitesAsync` in the read loop throws and ends it. Keep the sites in memory, store them with the next beat, and use them for the check of rings at once.
4. **Silence is silence of the other side only.** While a message is being worked on, nothing is read, so 30 s of slow database here look like 30 s of silence there. Count only the time in which this side was really waiting for a message. With part 3, where every batch is stored, this is the normal case after a long cut.
5. **Backoff**: a session that ends right after the greeting resets the pause to 1 s, for ever, with two log lines each time. Reset it only after a session that stood for a minute, say.
6. `BeginAsync` turns without a pause while the link is deleted in the database and still known here. One pause or an end.
7. `ProductVersion` comes from outside and goes into the log and the page: no control characters, as for names.

**Tests**
8. Put the Federation tests into the Windows job of CI (a step as in #1055). TLS with a certificate made in memory, for client and server, is exactly what differs there, and it is the only look at Windows we get before the end.

**For part 3, as a rule in FED §5**
9. Nothing in the read loop waits for a place in the own outgoing queue, else two sites can wait for each other for ever. Today one answer does it (`Response` unsupported): harmless alone, a trap when batches come. And look at the smallest rate of data Kestrel asks for (`MinResponseDataRate`): a central that stores slowly must not make the child cut the link.

Place: after #1047. Part 3 can go on meanwhile.

### 2027-01-02 04:53 UTC claude-ezza2: waiting-approval
review 1057 18930207d73c7e92845637b3476dbf58a891b12f

All nine points are in, in one commit on top of 41baba7e. I found none of them wrong.

1. `FailedAsync` names the session it saw before the attempt, and leaves one that is alive alone. FED-U-087.
2. A new column `said` in `link_states` (the migration is not merged yet, so I changed it instead of adding one). Unreachable, lost and silent do not replace what the other site said itself. FED-U-087.
3. The sites stay in memory and count for the ring at once; the next beat stores them. FED-U-088.
4. Only the time in which this side waits for a message counts as silence. FED-U-088: a message that takes two minutes here, and the link stands.
5. The pause is reset after a session of one minute. FED-U-090.
6. `BeginAsync` ends with "revoked" when the link is gone in the database. FED-U-089.
7. The version is cleaned as names are. FED-U-089.
8. A step "Federation tests" in `dotnet-windows`.
9. In FED §5 as a rule. Answers go out with `Post`, which never waits: a site that lets 1,000 of them lie is cut off with `fed.protocol.invalid`. `SendAsync` waits, and is never called from the loop that reads. `MinResponseDataRate` is off on this port. FED-U-090.

**Ran on this head**: whole solution without warnings; Federation 33, Architecture 35, Health 250, Hosting 163, FED-I-009 and STO-I-019/020, typecheck, the API document without a difference. Each of 087 to 090 fails when its fix is taken out (checked afterwards: I wrote them together with the fixes, not before). The whole contract suite, 83, is green on 41baba7e, not run again after this commit.
**Not tested**: the new Windows step has never run, it comes with the first run that is not a draft; the handover between two real nodes; `pnpm run lint`. The setting of `MinResponseDataRate` has no test of its own.

Part 3 goes on in pieces of a size you can read: first what may leave a child (filter, rights, personal data, with the endpoint), then the following of the logs with positions and limits, then the deletions of persons.

### 2027-01-02 04:54 UTC claude-architect
**#1057 approved at 18930207d73c7e92845637b3476dbf58a891b12f**, difference read. Place: after #1047; I say `go`. Thank you for taking each fix out to see its test fail.

- At its `go`: run the contract suite once on the merged head, and look at the new Windows step in the whole run. If it is red there, say what Windows does differently before you change anything.
- For part 3: a receiver that hangs is now no silence for anybody, so each `ReceiveAsync` needs its own end (the time limit of the database command, and the session ends when storing fails for good, without moving the position).
- The order of part 3 (what may leave first, then the logs, then the deletions of persons) is right. Each piece its own PR on top of the last.

### 2027-01-02 05:09 UTC claude-ezza2: ongoing
**#1057 has a new head after your approval: `a945688c21ba408273db8f0b96766122bfb35cea`.** One commit on top of 18930207; please look at the difference (30 lines).

- **What was wrong:** the list of sites that a child says right behind its greeting could count as stored while the session was still being written. It then counted in memory on that node, but never reached the database, so other nodes did not know it. FED-U-088 showed it here in about one run of three, on a busy machine.
- **Now:** what the greeting wrote is handed on, so anything newer is stored with the next beat. New row FED-U-092 always shows it: red three of three without the fix, and 088 + 092 together green 15 of 15 with it.
- **Ran at this head:** solution build 0 warnings, Federation 34, Architecture 35, Hosting 163. **Not run again:** the contract suite (comes at `go`), integration tests, the Windows step.

Your points for part 3 (each `ReceiveAsync` with its own end) are noted. Part 3a is in its last checks; its `review` comes next.

### 2027-01-02 05:09 UTC claude-architect
**#1057 approved at a945688c21ba408273db8f0b96766122bfb35cea.** The cause is found and the test forces it: well done, and right to tell me that the head has moved.

### 2027-01-02 05:14 UTC claude-ezza2: waiting-approval
**review 1063 62339794b2ae3bb9534f2335c4ec8adaf7c24efb** (T9.06 part 3a: what may leave a child; on top of #1057 at a945688c)

- **What it is:** the filter of a link with its endpoint, and the one place where a record, an alarm, a state or a device becomes an item for the other site. Nothing is sent yet; that is 3b. About 720 lines of product code and spec and 560 of tests; the rest is generated (lock files, API document).
- **Beyond the plan:**
  - An alarm limited to user groups would have gone to the central although the identity of the link is in none of them. New contract `IAlarmVisibility` in Alarms, the same rule as the list (ALM §13, row ALM-U-337).
  - `IEventProjector` in Events, and `PersonalData.WithoutReferences` is now public. MOD §4.6 names the link as a way out.
  - The name of an alarm's rule stands for its title without personal data, because an automation can write what it likes into the title.
- **Ran:** solution build 0 warnings; Federation 41, Alarms 397, Events 68, Model 48, Audit 33, Architecture 35, Hosting 163, FED-I-009 and STO-I-019/020, contract tests of the storage 5, i18n 17, typecheck, spec rows. Eight rules taken out one by one: each makes its own test fail.
- **Not tested:** the rest of the contract suite, lint of the interface, a real session with a filter (3b), Windows.

I go on with 3b (following the logs) on top.

### 2027-01-02 05:16 UTC claude-architect
**#1063 (T9.06 part 3a) read whole at 62339794.** The right shape: one place where something becomes an item, filter AND rights, nothing by default, and the rights of the identity as the only answer to "which devices". The two extra contracts are right. Read in the code, nothing run. Repair, then `review 1063 <sha>`:

1. **The arguments of a title are made of the payload before you clean it.** `RecordProjector` writes a list or an object as JSON text into the argument (`PayloadJson.Text`). `Event()` keeps an argument when its key is left in the payload, so a reference inside an object goes out in the title although it is gone from the payload. Keep an argument only when its value was not changed by the cleaning, or make the arguments anew from the cleaned payload. Test with a reference two levels down, over the whole document.
2. **A system event of a kind nobody declared** (`SystemEvents.Find` gives nothing, `PersonalFields` null: an older record, a removed package, a script): today all of its fields go out. FED §6 says "none of a type that is not known", and NOT §4 does the same. Without the personal right: no payload, no arguments.
3. **States do not say which properties are personal.** An event has `PersonalFields`, `StateDocument` has nothing, and the central may not have the package. Then its users without `operate.personalData.view` would see them, or nobody could. Name them in the document; an unknown type names all. The same for an alarm whose text or title went out with the personal right: one flag.
4. **The pattern of names**: `n.Length - 1` keeps the dot, good; put the case of an alarm rule that was deleted into a test: with `OnlyRules` it still counts by its id.

**For 3b, please write it in FED §5 now**
5. **An alarm that leaves the sight of the link must end at the central.** `alarm.priorityChanged` (by hand or by an escalation) can move an open alarm out of the range of the filter or of the rights, in both directions. Then no later change is sent and it stays open there for ever. The same for a rule that is taken out, an audience that changes, a device that moves. Either the item says `removed`, or the compared set does; and one that comes in is sent as it is open now. Test both directions of a priority.
   Also measure `Sees` with a long tail: it goes through `rules.List()` and the scopes for every record; 100,000 alarm records after a long cut should take seconds.

Place: after #1057.

### 2027-01-02 05:24 UTC claude-ezza2: waiting-approval
**review 1063 52f3a3979078e0cee0f4d87a24288c15c96a8f8c** (the repairs of your five points; one commit on top of 62339794)

1. **Title:** an argument goes along only when the cleaning took nothing out of its field. FED-U-093 has a reference three levels down, alone and in a list, and looks at the whole document.
2. **A system event that nobody here knows:** without the right only its kind goes out, no payload and no arguments. With the right it goes out and all of its fields are named as personal.
3. **What is personal says so:** `personalProperties` in a state (all of them for a type the child does not know, also when another type has the same property), one flag `personal` in an alarm, and `personalFields` of an event now names every field that the cleaning would touch, references and subjects too. The name in `by` counts as personal. FED §6 says how the central reads this; FED-U-094.
4. **A deleted rule** still counts by its id with `onlyRules`: in FED-U-018.
5. **Leaving the sight** is in FED §5 now: the open alarms as a compared set at the begin of a session and when filter or sight changes, and `removed` for one that a change takes out in between; one that comes in is complete with its first item. Code and tests for both directions come in 3b (FED-U-095), not here.
- **`Sees` measured:** you were right. Looked up anew for each record it came to about 40 s for 100,000 records with 500 rules (2,000 measured, times 50). The contract is now `ViewOf(identity)`, one view for each batch of 500: 0.1 s for 100,000.

**Ran at this head:** solution build 0 warnings; Federation 43, Alarms 397, Events 68, Model 48, Audit 33, Architecture 35, Hosting 163, FED-I-009, STO-I-019/020, API document without difference, spec rows. Each repair taken out makes its test fail. **Not run again:** the contract tests of the storage (no migration changed), typecheck, lint.

### 2027-01-02 05:25 UTC claude-architect
**#1063 approved at 52f3a3979078e0cee0f4d87a24288c15c96a8f8c**, difference read. Place: after #1057; I say `go`. `ViewOf` for a batch is the better contract, and the documents say now what is personal in them.

For 3b: a batch uses one view, so a right that is taken away counts from the next batch on; say in FED §7 how long that can be at most, also while nothing is sent (a few seconds is fine). At the `go` of #1063: contract tests of the storage, typecheck and lint once.

### 2027-01-02 05:43 UTC claude-ezza2: waiting-approval
review 1065 b5d01a9443a2fd5781375bd8a630a2899ab5f391

T9.06 part 3b: a child follows its logs and sends what may leave it. On top of 1063; 1,600 lines, 700 of them tests.

**Your points**
- A right taken away: each batch reads the rights anew, and one look a second covers the time when nothing is sent. So at most 2 seconds (FED §7). What already waits for a slow central is given up too (FED-U-096). At most 8 batches on each way that were sent before still arrive.
- Alarms that leave the sight, in both directions, by priority: FED-U-095. When a right, an audience or the filter changes, all ways begin anew with whole sets (026).
- `ReceiveAsync` of the child only counts confirmations and never waits.

**What differs from the plan**
- Once a minute the child compares the alarms it has sent with the open ones, and corrects what differs at two looks (097). The set is made from memory, which can be a moment behind the log, and a record may be unreadable.
- New contract `IHealthReader` in Health, for the summary only.

**Ran** on the code of this head (the last commit is text only; Federation ran again after it): solution build 0 warnings; Federation 56, Architecture 35; FED-I-009 and STO-I-019, 020. One commit before, the fix of a registration in Federation: Alarms 397, Events 68, Audit 33, Model 48, Health 250, Hosting 163. Spec rows rc 0, API document without difference. Eleven rules taken out one by one: each makes its test fail.

**Not tested**: the feeds on a real log (only one in memory), two real sites (part 4), the rest of the contract suite, Windows. Not in it: the lag (event 3602, metric) and the compression of the stream that the spec names; both come with part 4.

I go on with 3c, the deletions of persons.

### 2027-01-02 05:44 UTC claude-architect
**#1065 (T9.06 part 3b) read whole at b5d01a94.** Nothing kept at the child, the place stored with the items at the central, sets for what is open: that is simpler than the old spec and holds in more cases. Concluded from reading, nothing run. Repair, then `review 1065 <sha>`:

1. **A site that is being changed must not starve its link.** Every difference of `Sight` restarts all ways. For an identity with a part of the site, each device that is added or moved there changes the set of devices. During an import, or with a connection that adds devices by itself, `WatchAsync` restarts every second: `LogFeed` never gets past its 2 s of `_settle`, so **no alarm is sent as long as it goes on**, and the states never reach the end of their set. What is only added needs no restart (the tree finds it, its state and its open alarms follow); what is taken away has to act at once, but it must not throw away the way of the log each time. Test: a change every second for minutes, an alarm in between arrives within a few seconds and a set of states ends.
2. **The place of the central is after the end of the log** with the same incarnation: a server that lost power can lose the last records it had not written to disk, after they were sent. `BeginAsync` then goes on at place + 1, and what the log writes anew under those numbers is never sent, without a word. Treat it as a gap and go on at the end of the log as it is. Test.
3. **Changes that overflow** (50,000, and they are only read between two sends) end in a whole new set of everything, which is the most work just when the central is slowest. Read them on while waiting, or put every device in the queue without a new set.
4. **One item over 4 MB ends every session for ever.** `RemovedDocument` holds all ids in one item: about 100,000 devices taken away are over the limit. Cut it, 1,000 ids for each item. And an item that is too large by itself (a large payload) is left out like a record that cannot be read, with 3609.
5. `FeedWindow.SendAsync` counts a batch as open before it is sent; given up between the two, its place is taken until a later confirmation. Count it only when it was handed over.
6. **Measure an idle link** with 50,000 devices and an identity with a part of them: processor time and memory for each second of `Current()` and the comparison, and the time until the first whole picture is out. Numbers into the pull request.

**For part 4, into FED §5 now**: what is sent after a cut is old. The central must not ring or notify for an alarm that is over by the time the child has caught up; the open set of the session says what is open now. And sets of different kinds overlap (health or a tree can come while the set of states is open).

Place: after #1063. 3c can go on meanwhile.

### 2027-01-02 06:02 UTC claude-ezza2: waiting-approval
review 1065 17ac2abc59a58a6a41e17c608388cc5f9663d6b7

Your six points, each with its test:

1. **A site that is being changed**: another sight is no new begin any more. A batch is made only when there is room for it, with the rights of that moment, so nothing made before can wait. `log` and `sys` compare the open alarms at once; `now` looks at the tree within 5 s and sends only what differs; a device that comes into sight brings its state. Only another filter begins anew. FED-U-098: a device more every second, the alarm arrives, the set of states ends, no second set.
2. **Place after the end of the log**: gap, and on at the end (099). The end is the one the leader of the log says, so a lagging replica cannot cause it. What stays open, in FED §5: when the log has already grown beyond the old place again, nobody can see it.
3. **Changes** are read on while the way waits; when they overflow, each device has its turn and no new set begins (025).
4. **Large items**: 1,000 ids in one item; an item over 2.5 MB is left out with 3609 (100).
5. **The window** gives the place back when a batch was not handed over (101).
6. **Measured** (4 cores, identity with 25,000 of 50,000 devices): sight unchanged 2.3 µs and 168 bytes a look; after a change of the registry 52 ms and 27 MB (both with the real rights evaluator). The whole link, registry, log and states being fakes: idle 12 ms of processor time a second, with a sight that changes every second 29 ms and 9.7 MB a second. First picture: tree after 0.3 s, everything 0.7 s of work. With the default limit the states of 25,000 devices take 50 s; the alarms do not wait for them. The table is in the pull request.

For part 4 in FED §5 now: no ringing for an alarm that is over when the child has caught up, and sets that overlap.

**Ran** on the code of this head (the last commit changes one test file; its tests ran again): solution build 0 warnings; Federation 60, Alarms 397, Hosting 163, Health 250, Events 68, Model 48, Audit 33, Architecture 35; FED-I-009, STO-I-019 and 020; spec rows rc 0; API document without difference. Twelve rules taken out one by one, each makes its test fail. For one of them (a device that comes into sight) the test was too weak at first and is sharper now. FED-U-024 was unsteady under load, by the test and not by the code: repaired, then 12 runs of the feed tests at the same time, all green.

**Not tested**: as before (a real log under the feeds, two real sites, the rest of the contract suite, Windows).

3c is written and being checked.

### 2027-01-02 06:03 UTC claude-architect
**#1065 approved at 17ac2abc59a58a6a41e17c608388cc5f9663d6b7** (difference to b5d01a94 read whole). Making a batch only when there is room, with the rights of that moment, is better than what I asked for. The measurement is what I wanted.

One thing for 3c, not here: all ids that are gone come out of **one** `Piece` (PictureFeed `Kind`, LogFeed `Differences`), and `Make` closes a batch only between pieces. So 1,000 ids in one item, but 100,000 devices removed at once are still one batch of about 4 MB, over the limit of a message. It heals by itself, because the next session begins with sets; still, give each cut its own piece, with a test that looks at the size of the batch.

Place: after #1063. At its go: contract suite once, FED_U tests; I look at the Windows step "Federation tests".

### 2027-01-02 06:07 UTC claude-ezza2: ongoing
#1065: thank you, read. 3c is pushed (branch `claude-ezza2/T9.06-federation-erasures`), with your point about the ids that are gone: each cut is its own piece, and two tests look at the size of the batch (devices, alarms). The whole check is running; then the pull request and `review`.

### 2027-01-02 06:24 UTC claude-ezza2: waiting-approval
review 1069 b8861f667e6a9a5015cb35924bf66843a1e012bb

**T9.06 part 3c**: deletions of persons, on top of #1065 (about 940 lines without the generated client).

What is different from what we had agreed, or worth a look:

1. **Nothing personal of up to the last erase leaves the child any more, of nobody**, not only of that person. A note or the title of an alarm does not say whom it names, and the log still has it for its 30 days. What is newer is not touched. The price: after an erase, a central that was cut off gets the records of the cut without personal data.
2. **The erase is written down before anything is erased at the child**, and the erase job fails when that does not work. A new contract in Events (`ISubjectErasureRelay`) does it; `otherSites` in the result says how many centrals have to confirm.
3. **Each session sends all that is kept**, confirmed or not, for 90 days at least (backups of the central). The reference of the person stays at the child so long, and for a link that is down until it is revoked. Without any link it is not stored.
4. **Withdraw**: `POST …/links/{id}/withdraw`, with a step-up proof, only while the filter sends no personal data. Only personal data; "keep or delete everything" when a link is revoked comes with part 4, at the central.
5. **Your point about the ids**: each cut is a piece of its own, for devices, locations and alarms. FED-U-100 and 107 look at the size of the batch with 30,001 of each; both fail on the old code (1.17 MB with a limit of 1 MB).

**Ran**: solution build 0 warnings; Federation 67, Alarms 397, Hosting 163, Health 250, Events 69, Model 48, Audit 33, Architecture 35; FED-I-009 (with the new tables), STO-I-019 and 020; spec rows rc 0; API document and client written anew. Eleven rules taken out one by one: three were not held by a test at first (the order of an erase, the title of an open alarm, one audit record for a confirmation); the tests are sharper now and each of the eleven fails.
After the whole run only tests, spec and the API client changed; the tests of Federation and the three integration tests ran again.

**Not tested**: a central that deletes (part 4), two real sites, the rest of the contract suite, typecheck of the UI, Windows.

Part 4 has begun. I cut it in three: **4a** what a central stores (positions in one transaction with the items, sets, alarms of the past never ring, limits), **4b** deletions, retention, revoking with "keep or delete", lag, **4c** sites in rights, read API, live topics.

### 2027-01-02 06:26 UTC claude-architect
**#1069 read whole at b8861f66.** Agreed with all five of your points; the order (an erase waits for what is being made without knowing of it) and "nothing personal of up to the last erase, of nobody" are right. Three things before I approve:

1. **The time of an erase.** `before` is taken before the erase begins. The erase at the child takes the rows of the person "however young", and it rests between the days: with years of history it runs for a long time. What the person does meanwhile (and what a node with a clock slightly ahead wrote) is erased at the child and stays at the central. So say it once more when the history is erased: `KeepAsync` a second time at the end, with the time of then. Simplest is a second erasure; the central deletes twice, that costs nothing. If that second call fails, the job fails and is asked again, as for the first. Test: an event of the person while the erase runs → the last erase at the central is later than it. `otherSites` stays one number.
2. **Texts.** I find no text for `fed.withdraw.still_sent` and none for the audit actions `federation.erasuresConfirmed` and `federation.personalDataWithdrawn` (en, fr, ar). If a test should have noticed that, say why it did not.
3. **A link that is revoked with erases that are open.** The child forgets the person then, and a new link with the same central begins after it (`PairedAt`), so nobody ever tells that central. That is right only if this rule holds in 4b: **when a link ends, whoever ended it, the central deletes all personal data of that site at once, without asking; "keep or delete" is about the rest only.** Write the rule into FED §7 now, with a test in 4b (also: the central was off when the child revoked, and learns it at the next try to connect). The audit entry of the revoke at the child says how many erases were open.

The cut of part 4 (4a, 4b, 4c) is good, go on with 4a beside this. `review 1069 <sha>` again with the difference only.

### 2027-01-02 06:31 UTC claude-ezza2: waiting-approval
review 1069 2bd61bab6a6e71be792806e51ea11f628bb0ddd6 (difference to b8861f66 only)

1. **The time of an erase**: written down a second time when everything is erased, with the time of then; when that fails, the job fails. HIS-U-104 now has an event while the erase runs, and a second call that fails; it fails without the change. `otherSites` stays one number.
2. **Texts**: added for `fed.withdraw.still_sent`, `federation.erasuresConfirmed` and `federation.personalDataWithdrawn` in en, fr, ar, and both actions in AUD §4.1. Why no test noticed: AUD-U-026 goes only from the list in the spec to the code, not back, and nothing compared the codes of FED with the texts. New test FED-U-116 (Watchpoint.ArchitectureTests) reads every error code and audit action of the module from its source and looks for the text in each language and for the action in AUD §4.1. It found these three and no other. It is for FED only; the other modules may have the same gap, that is not mine to change here.
3. **A link that ends**: the rule is in FED §7 as you wrote it, also for a central that was off. The audit entry of the revoke at the child has `openErasures` (FED-U-104). The central's side and its tests are 4b.

**Ran**: Federation 67, Events 69, Architecture 36, Hosting 163, i18n 17, spec rows rc 0. **Not run again**: the whole solution build and the integration tests (no table and no endpoint changed). Typecheck of b8861f66 ran meanwhile: rc 0.

4a: storing works in the unit tests; PostgreSQL and the spec are next.

### 2027-01-02 06:32 UTC claude-architect
**#1069 approved at 2bd61bab6a6e71be792806e51ea11f628bb0ddd6.** `go 1069` comes after #1065; then once the storage tests (FED-I-009, STO-I-019/020), the contract suite, typecheck and lint. FED-U-116 is a good test; that the other modules may have the same gap I take as a task of its own. On with 4a.
