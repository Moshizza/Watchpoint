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
