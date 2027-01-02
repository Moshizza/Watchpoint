# FED — Multi-site Federation

| | |
|---|---|
| Spec id | FED |
| Projects | `src/service/Watchpoint.Federation`, `schemas/proto/federation.proto`, UI `src/ui/packages/operation/src/federation/` (central console parts) and `src/ui/packages/configuration/src/federation/` (links) |
| Milestone | M9 |
| Tasks | T9.06 (§4–§7), T9.07 (§8–§10) |
| Event id range | 3600–3699 |
| Design docs | [Redundancy, scale-out and multi-site §4](../../docs/modules/redundancy-and-multi-site.md#4-multi-site-federation) |

## 1. Purpose and scope

Links between **autonomous sites**: a **central** site (head office, monitoring centre) receives
selected alarms, events, states, aggregates, health and a configuration summary from **child**
sites, and sends back alarm actions, commands, on-demand queries and video requests — under
the rights of the central user **and** of the child's **federation identity**. Links resume after
WAN outages from acknowledged sequences. Alarm handling ownership modes (local, central,
handover schedule, fallback). Multi-level federation (country → region → site).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, PIP (durable consumers on WP_LOG/WP_SYS for the outbound stream; records for inbound federated items), SEC (site CA, link certificates), IDN (federation identity user kind `Federation`), RGT (site scopes, constraints), ALM (ownership, actions), CMD, HIS (remote queries), REG (summary), VID (remote stream requests), HLT (link and child health), LIC (`opt.federation.central`, child allowed by edition), AUD, CLU (link endpoint ownership as a singleton per link), Grpc.AspNetCore | UIO (federated console, site map), UIF (links configuration), RPT (federated alarm stats later) |

## 3. Layout

Log event ids: 3600–3699 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Federation/
├── Contracts/FederationLink.cs (direction, peer, filters, identity, ownership mode), FederatedSite.cs, IFederationService.cs, FedErrors.cs
├── Internal/
│   ├── Links/LinkManager.cs (singleton lease per link), LinkSession.cs (gRPC bidi stream), Pairing.cs
│   ├── Outbound/OutboundPublisher.cs (durable consumer → filtered messages, coalescing), Filters.cs, SummaryBuilder.cs
│   ├── Inbound/InboundIngestor.cs (federated alarms/events/states into local stores as "remote" records), RemoteRegistry.cs
│   ├── Actions/RemoteActionGateway.cs (child side: executes central requests with federation identity), RemoteCalls.cs (central side)
│   ├── Ownership/AlarmOwnershipService.cs (modes, handover schedules, fallback)
│   └── Storage/FederationDbContext.cs
├── FederationModule.cs, FederationLog.cs
```

## 4. Links and pairing (T9.06)

- A link has two ends: **child** (sends data, executes requests) and **central** (receives, sends requests). Either of them may be the one that
  **dials**, whichever the firewalls allow; that one is the gRPC client of `/watchpoint.federation.v1.SiteLink/Session` at the listener of the other site. What
  follows is the same either way.
- **Who listens invites.** The site that will be dialled makes the **invitation**, whichever role it has. A link of two sites that both can be reached is
  invited from either side.
- **Invitation**: `wpfed1.<base64url(JSON)>` with the link id, the role of the invited site, the id and the name of the inviting one, its addresses, its
  whole **site CA certificate** and a secret of 32 random bytes. It is shown once; only the SHA-256 of the secret is stored. It is valid 24 h by the clock of
  the site that made it, and counts once. Asked again with the same secret by the same site (id and CA) within that time, the listener gives the
  same answer again: the first one may have been lost.
- **Accepting**: an administrator of the invited site sees the name and the fingerprint (SHA-256 of the CA) of the inviting one, compares the fingerprint with the
  other administrator, and sends it back with the accept (`fed.fingerprint.mismatch`). Only then this site dials the addresses in their order.
  It sends the secret only to a server whose certificate has the name `watchpoint-federation` and was issued by the CA in the invitation; what the
  TLS of the operating system trusts does not matter. It sends its own site id, name and CA.
- **Confirming**: invitations travel by mail, and the first site that brings the secret gets the link. So the site that invited lets nobody in yet, whichever its
  role: the link is `Unconfirmed` until one of its administrators has compared the fingerprint of the site that came.
- **Trust** is the pinned CA of the other site, for this link alone. **Each site issues its own certificates** from its own CA, on each node, in
  memory: the listener's (`watchpoint-federation`, 90 days, renewed after 2/3) and the dialler's (`CN = fed-<link id>`, for clients only). No
  certificate request goes from one site to the other, no private key is stored, and nothing expires while two sites are cut off from each other. A site that renews its
  CA is paired again.
- **TLS**: 1.3, and 1.2 for the systems that have no 1.3 (Windows Server 2019, Windows 10), then only ECDHE with AES-GCM or ChaCha20-Poly1305. Where the
  system decides what it offers, each side looks at what was agreed before it sends anything, and ends the connection if it is less.
- **No proxy**: a site dials the other one directly, whatever proxy the system or the service has for the internet. Where the way out leads only through a proxy, the
  firewall has to let this one address and port through, or the other site dials.
- **The listener** is a port of its own (`Federation:Urls`). It is open only while this site has an open invitation or a link that the other site
  dials. A certificate that is shown must belong to a link that is not revoked; only `POST /federation/v1/pair` needs none. That
  request is limited to 10 in a minute for each address and 32 KB, and before the secret is right every refusal is `fed.invitation.invalid`.
  With IPv6 an address is its /64; 10,000 addresses are remembered, and while that many are, new ones share one count.
- **The port is open to the internet at many sites**, so it has limits of its own: 1,000 connections at the same time and 50 from one address, 10 s for the TLS
  handshake, 10 s for the headers of a request, 8 KB and 32 of them, 30 s for a connection without a request, 4 streams on a connection.
- **One link between two sites**: a second one is refused (`fed.link.exists`; a unique index has the last word between nodes), as is a link of a site with itself or with
  a copy of itself, which has the same CA (`fed.loop.detected`).
- **The identity** (child): accepting or confirming creates one user of the kind `Federation` for the link, `federation-<link id>`, with the name
  of the central site. Nobody signs in as it, it is never an administrator (IDN U2, U11), it starts without any right, and the link never acts as another
  account.
- **What an administrator decided** is the status of the link: `Invited`, `Unconfirmed`, `Paired`, `Suspended`, `Revoked`. Revoking ends the trust in the
  other site at once, then disables the identity; it needs nothing from the other site, and only a new pairing connects the two again. An open invitation or a
  revoked link can be deleted, the identity before it, so that no account stays that no link names. Nobody who asked can break off either once it has begun, and one that
  failed half way is finished by asking again. Inviting, accepting and confirming need a fresh step-up proof (IDN §10), each proof once.
- **Licence**: a site becomes the central one of a **new** link only with `opt.federation.central`, else `fed.licence.central_required`. Links that exist go on
  without it (LIC §10).
- **The audit** is written after the act and never decides over it: a record it does not take waits in a queue (AUD §5).
- **Addresses in a cluster**: an invitation names the addresses of every node. A site of several nodes invites only when `Federation:PublicAddresses` says them
  (`fed.addresses.required`): the name of one machine would lead to that node alone.
- Links are changed directly, with audit and `If-Match`, not by a draft: a pairing cannot be published, rolled back or imported.
- **How a link stands** is apart from that, in `link_states`, and written by the node that has the session: connected or not, since when, why not (an
  error code of §11), the version of the other site and the difference of the clocks. Every node reads it there (`GET …/connections`).
- **Dialling**: one node of the site that dials, by the lease `federation-<link id>`. It tries the addresses in their order, again after 1, 2, 4… up to 60 s (with
  some chance in it, so that many children do not come back at once), and 1 s after a link is lost that was up for a minute. A site that answers and refuses says why, and
  that is shown rather than that another address is silent, also later: a site that ended a link closes its port next. It stays until there is a session again, or the site says something else.
- **Being dialled**: every node listens. The newest session of a link counts: each one takes the next **session number** of the link in the database, and every
  write for the link names its number, so that a node that does not know yet that it was replaced writes nothing any more and ends its session within 10 s.
  An attempt that failed names the last session before it, and changes nothing when there is a newer one or that one is alive.

## 5. Protocol (`schemas/proto/federation.proto`, T9.06)

One stream in each direction of `Envelope` messages, at most 4 MB each.

- **`Hello`** is the first message of both sides, the one that dials begins: link id, site id and name, role, product version, protocol version, features, clock;
  from the child the sites whose data reaches it; from the central where it wants the child to go on. A side that does not go on answers `Refused` with an error code, which is
  also the last message of every session that ends in order.
- **Both sides check** the link id, the site id and the role against what the pairing agreed (`fed.link.peer_mismatch`), on top of the certificate.
- **Versions**: each side says the newest and the oldest protocol version it speaks; the newest one that both speak is used, and without one the link says
  `fed.protocol.unsupported` and nothing else stops. A release speaks the versions of the releases of the last three years. The version is raised only for a change that an older site would
  get wrong. Everything else is carried: a field that misses has its default, a message or a kind of item that is not known is passed over, a kind of request that is not
  known is answered with `fed.request.unsupported`. Items and requests are a kind and a JSON document for that reason. `descriptors/federation.pb` is the published protocol.
- **Loops**: the child says its own site and every site whose data reaches it, in `Hello` and in `Sites` when that changes (looked at every 10 s). A central that is one of
  them refuses (`fed.loop.detected`), over any number of sites, also when a ring is closed later; the sites a child had are kept while its link is down. Each item has the
  path of sites it came through as well.
- **Signs of life**: each side sends one every 10 s, and ends the session after it has waited 30 s for a message. The time in which
  it works on one does not count: a database that is slow here is no silence there. They carry the clock; a difference is shown
  from 30 s on. Times of items are those of the site they come from and are never changed; the order is that of the positions, never that of the times.
- **The database away** ends no session: what the child says about its sites counts from memory and is stored with a later sign of life.
- **Reading never waits for writing**, else two sites could wait for each other for ever: what answers a message is sent without waiting for a place, and a site that
  takes none of 1,000 answers is cut off. Nothing is asked about the speed of a connection: a central that stores slowly reads slowly, and the child waits. Who is
  gone does not answer the pings of HTTP/2 (20 s).
- **An alarm that the link no longer sees ends at the central.** The open alarms the link sees are sent as one set at the begin of each session; the central closes what is not in it. Between two sets the
  child knows which open alarms it has sent. What takes one out of sight, such as another priority, a right, an audience, a rule or a device at another place, is sent as `removed`, and nothing else of it.
  Each item of an alarm is the alarm as it is after the change, so one that comes into sight is complete with its first item. Once a minute the child compares what it has sent with what is open, and puts
  right what differs at two looks.
- **What comes after a cut is old.** The central does not ring and notifies nobody for an alarm that is over by the time the child has caught up: the set at the begin of the session says what is open now.
- **Sets overlap**: between `set.begin` and `set.end` of one kind come items of other kinds, and sets of other kinds.
- **Nothing waits for a link**: each side reads one message at a time, so a flood stays in the network buffers of the one that sends it.

**What a child sends** (T9.06 part 3b). A `Batch` is items and the place after them (`upto`): the name of the way, its incarnation, its position.

| Way | Items |
|---|---|
| `log` (WP_LOG) | Events and alarms of devices, in the order of the log |
| `sys` (WP_SYS) | System events, notes and alarms of the site itself |
| `now` | What is now: locations, devices, states, the summary of health. No log: each session begins with all of it |

- **Nothing about the progress is kept at the child.** The central stores the position in the same transaction as the items and says in its `Hello` where it is. So after a cut nothing is
  lost, and a central that was restored gets again what it lost. Items that come twice have the same id. A node that takes the link over needs nothing from the one before.
- **A new link** begins 10,000 records before the end of each log; older history stays at the child (T9.07).
- **The central confirms** with `Stored`; at most 8 batches (of 500 records, and of 1 MB unless one item is bigger) wait for it on each way. So a slow central holds back this way of this link and nothing
  else at the child: no other link, no other way, no partition. When nothing of the log is for the other site, its place is told every 10 s at most.
- **What the log no longer has** (its retention is over, or another log took its place) is told as a `gap` with the number of records, and event 3603; the child goes on with the oldest record there is. The
  open alarms come anew, so the gap is one of the history only.
- **The place of the central is after the end of the log** when a server lost power before it had written its last records to the disk. That is a `gap` too: the child goes on at the end as it is, and the
  place the central stores goes back. When the log has already grown beyond that place again, nobody can see it, and the records written anew under numbers the central has are missing there.
- **Limits**: events of each second of the child's own clock above the limit are left out and counted in `skipped`. A flood after a long cut is no flood: each event counts in the second it happened in. Alarms are never
  left out. A device that changes often is sent once a second as it is then; above the limit of states it waits for its turn and is sent as it is at that moment.
- **Rights and filter** are read for each batch at the moment it leaves, after the wait for room, and looked at every second (§7). Another **filter** begins all ways again with what is now, as whole sets.
  Another **sight** does not, because it changes with every device that is added: `log` and `sys` compare the open alarms at once, `now` the tree within 5 s; a device that comes into sight comes with its state, and with a
  device that is `removed` its state goes at the central.
- **Large**: a batch is sent from 1 MB on, one item names at most 1,000 ids, and one over 2.5 MB is left out with event 3609, as it would end every session again.
- **One record that cannot be read** is left out with event 3609; a log that is away is tried again after 5 s (3608). Neither ends the link.

**What a central stores** (T9.06 part 4a). One batch after the other of a link; the next message is read only when the batch is stored.

- **The place and the items are one transaction** (`link_cursors`), which also holds the row of the link: of two nodes that both believe they have the link only the newer session stores, and the older one ends. After a
  cut or a failure nothing is missing and nothing is there twice. What the database does not take is tried again every 5 s (3643); the link stands, and the child waits.
- **Each row names its link and its site.** Ids are those of the child. Documents are kept as they came, as text; the columns beside them are for searching. An item of a site that the child has not named in `Hello` or `Sites`, one
  that is no valid document and one with an impossible time are left out (3644). A kind that is not known is passed over, a way that is not known gets no `Stored`: what it asks for was not done.
- **Events** never change: one that comes twice is kept as it is, as its personal data may be deleted since.
- **Sets have numbers**, each session higher ones than the sessions before it. A row carries the number of the set it came in or after, and `set.end` takes away the rows of the link with a lower one. So a set
  that a cut ends takes nothing away. A device, location or state that is gone is deleted; an alarm stays as what was, no longer open, with the mark that it left the sight of the link and not that it was closed.
- **Nobody is called for an alarm of the past.** The child says in each batch of a log where the log ends (`end`). Until the log has come to the end it had when the session began, it tells the past: an alarm that it tells as
  open, and that was not in the set, is **held** and counts as open for nobody; one that it tells as closed is closed. An older state never goes over an alarm that is open by the set. When the log is there, what is still held is open.
- **How far behind** a child is, in records, is in `link_cursors.behind`, with the time of the newest record that came; what the child had no more (`gap`) and what its limits left out (`skipped`) are added up there.
- **Limits**: 20,000 items of one link in a second, then the rest waits; 200,000 open alarms, devices, states and locations of each link, and what is above is left out (3645). Events have no such limit: they come at the
  pace at which this site stores, and go with their retention (part 4b).

- **Requests (central → child)**: each request carries the central user identity (id, display,
  site) and rights context; child executes with §7 rules and answers with `Response` (result or
  error code). Timeouts: actions/commands 30 s, queries 60 s; unacked requests after link loss
  are failed on the central (`fed.link.down`), never replayed automatically.
- Bandwidth: the limits above, compression (gRPC gzip), a sign of life every 10 s; the lag of a link is measured at the central.

## 6. Filters (T9.06)

Chosen on the **child**, which owns the data, for each link; the central shows what it is told. A link whose filter nobody has chosen yet sends nothing.

| Filter | Options |
|---|---|
| Alarms | none, or all of a range of priorities, only some rules, not some rules |
| Events | none, or only some, not some (`accessEvents.denied`, or a whole group `armable.*`), from a severity on |
| States | none, or of every device the link sees: always the overall state, the connectivity and the faults; the properties that are named, as for events |
| Health | a summary of this site, yes or no |
| Personal data | sent or not; **not** unless it is switched on |
| Limits | events for each second of the child's clock (200), states in a second (500), each at most 5,000. Alarms have none |

- **Which locations and devices** a link is about is no filter: it is what its identity may see (§7), and so are the priorities and the audience of alarms (ALM §13) and the system events. One place answers what the other site sees.
  Something leaves the site only when the filter **and** the rights allow it, as they are at the moment it is sent.
- **Without personal data** there go out: no field declared personal, and none of a type that is not known; no reference to a person, at any depth of a value; no subject of a
  system event, and nothing at all of one whose kind is not known here; no note, comment, report or reason that people wrote; no name of who works at the child, only that it was somebody ("operator of <site>"); and the name of its rule as the title
  of an alarm, because an automation can write what it likes there. Switched on, the same still holds for each device whose personal data the identity may not see
  (`operate.personalData.view`), and for what belongs to no device unless it may see that of the whole site.
- **The title** is made of the payload: an argument goes along only when nothing was taken out of its field.
- **What is personal says so**: a document that went out with personal data names the fields of an event, the properties of a state (all of them when the child does not know the
  type), or that the names, the title and the text of an alarm are personal. The central shows these only to readers who have `operate.personalData.view` there; it need not know the package
  of the device for it.
- **Never sent**: who was notified of an alarm, and the notes, addresses and custom fields of devices and locations.
- `PUT …/links/{id}/filter` needs a step-up proof when anything can leave the site that could not before; to narrow needs none. Both are in the audit (`federation.filterChanged`).

## 7. Rights across sites (T9.06)

- Central side: users get **site scopes** in their grants (`GrantScope.Sites`, RGT §5) — a
  central user sees federated items only for sites (and locations within them, by remote location
  ids) covered by their grants, and may request actions requiring the corresponding permission
  (e.g. `alarms.acknowledge` scoped to site X).
- Child side: the link maps to a **federation identity** (IDN user kind `Federation`, created at
  pairing) with explicit grants (copyable with the rights-copy tool); every request is authorised
  for the federation identity **and** checked against the request's declared central permission
  (the central already checked its user) — both must allow (`fed.rights.denied` with which side
  denied).
- **A right that is taken away**, or a filter that is narrowed, counts for every batch made after it: nothing that was made before waits for a slow central. What was sent, at most 8 batches on each way, still
  arrives. What the central has is taken away there within 2 seconds for open alarms and 7 for devices and their states, also while nothing else is sent, and later only when the central itself is slow.
- Audit on the child records actor `AuditActor(Kind=Federation, DisplayName="M. Fati @ HQ via
  federation link", Via=linkId)`; central audit records the request too.
- Personal data permission on the central is required to see holder names even if the child
  sends them (filter off).

**What is deleted at the child is deleted at the central** (T9.06 part 3c). Way `erasures`, items `erase`: `{what, person, before}`, where `what` is `person` or `personalData`, and everything from up to
`before` is meant.

- **An erase of a person** (HIS §12) is written down in `erasures` before anything is erased at the child, with the links whose centrals have to confirm it in `open_erasures`; the answer of the erase says how many (`otherSites`).
  So an erase that is done was never forgotten for one of them, and one that fails is asked again. When everything is erased at the child it is written down **once more**, with the time of then: an erase of years
  takes long, and what the person did meanwhile is erased at the child as well.
- **Every session begins with all that is kept**, confirmed or not: a central that was restored from a backup has the person again. The id is the same each time. It goes also to a central to
  which nothing is sent any more, and never to one that was paired only after the erase.
- **Kept** until each central has confirmed it, however long a link is down, and for 90 days at least. Then it is deleted; the reference of the person goes as soon as no link is left that was there
  before the erase. A site without a central keeps only the time, for the next point.
- **Nothing personal of up to the last erase leaves the child any more**, of nobody: the log still has it for its retention (HIS §12), and a note or a title does not say whom it names. So after a cut, or on a new link, records
  older than the last erase go without personal data, and the alarms that were open then are sent again with the name of their rule as the title. What is newer is not touched.
- **The order**: a node looks for erases every 5 s. One that it finds is sent after everything that was made before it knew of it, so nothing of the person comes behind.
- **The limit of the child for personal data** (HIS §8) goes along as `personalLimit`, in days: the central keeps personal data of the child no longer than the child does, and no longer than its own limit. What is past it is not sent.
- **What was sent and is no longer**: to narrow the filter deletes nothing at the central. `POST …/links/{id}/withdraw` asks it to delete all personal data of this site, with a step-up proof, and only while the filter
  sends none (`fed.withdraw.still_sent`).
- **When a link ends, whoever ended it, the central deletes all personal data of that site at once, and asks nobody.** The child forgets then whom that central still had to delete, and a new link begins after it. What the
  central is asked about, "keep or delete", is the rest only. A central that was off or cut off when the child ended the link learns it at its next attempt to connect, and deletes then. The audit entry of the
  child, `federation.linkRevoked`, says how many erases were not confirmed (`openErasures`). (The central's side: part 4b.)
- **The proof**: `GET …/connections` has the number of erases that are not confirmed (`openErasures`), and the audit has `federation.erasuresConfirmed` and `federation.personalDataWithdrawn`.

## 8. Alarm ownership (T9.07)

| Mode | Behaviour |
|---|---|
| `local` | Child operators handle; central observes (actions refused unless `allowCentralActions`) |
| `central` | Central handles; child consoles show "handled by HQ" and can only comment |
| `schedule` | SCH calendar on the child: inside → local, outside → central (e.g. nights/weekends) |
| `fallback` | Local first; if not acknowledged within `fallbackAfter` (e.g. 2 min), ownership moves to central automatically |

- Ownership is part of the child's alarm state (ALM gains `HandlingSite` field with timeline
  entries `alarm.ownershipChanged { from, to, reason }`), so both consoles agree; the change is a
  child-side record → federated to the central.
- Central console sounds/pop-ups only for alarms it owns (and observed ones silently).

## 9. Central console (T9.07)

- **Federated alarm console**: UIO console with a **Site** column (site name, site local time),
  filter by site, ownership badge; actions routed to the child (inline status "sent to site A…",
  result). Alarm details fetched from the child on demand (procedure, timeline, linked video).
- **Site map**: MapLibre map of child sites (coordinates from site settings) with aggregated state
  per site (alarm/fault counts), link status, lag; drill-down → remote location tree (from the
  config summary) → device list (remote states) → remote device page (properties from
  `RemoteStateCache`, commands through requests) → child synoptics fetched on demand
  (`synopticFetch`, rendered read-only with remote states).
- **Site health**: per link: status, lag (seconds and records), throughput, child cluster health
  summary, licence state of the child.
- Video: `videoStream` request → child returns a stream ticket on its own gateway (direct WebRTC
  from the central client to the child gateway when routable) or **proxied** through the link's
  central node (configurable per link: `video: direct | proxied | off`; proxied uses a gRPC
  stream relay with bitrate cap).

## 10. Remote queries and multi-level (T9.07)

- Queries: history (events/alarms/commands of the child within filters), device details, alarm
  details, synoptic documents — paged, size-limited (≤ 5 MB per response), cached 60 s on the
  central.
- **Multi-level**: a site can be child of one central and central of others; outbound streams of
  a regional site can **forward** federated items from its children (`forward: true` per link,
  with the filters applied again), keeping the original site path (`sitePath: [country, region,
  site]`). Loops prevented by site id paths.

## 11. Data, API, settings, errors, observability

Tables `wp_federation`: `links` (id, name, role child|central, status, dials, addresses jsonb, peer site id/name, peer CA, identity_user_id, the hash of the
invitation's secret and its end, created_at/by, paired_at, revoked_at, filter jsonb, row_version; with later parts: ownership jsonb, video mode),
`link_states` (link_id, session, node, connected, since, seen_at, reason, said (the other site gave the reason), peer_version, protocol, clock_difference_ms, sites jsonb),
`erasures` (child: id, before, person, link_id when it is for one link only), `open_erasures` (child: erasure_id, link_id; not confirmed yet),
`link_cursors` (central: link_id, log, incarnation, position, behind, at, lost, lost_at, skipped), `fed_sites` (central: link_id, site_id, health, health_set, personal_days),
`fed_alarms`, `fed_events`, `fed_states`, `fed_devices`, `fed_locations` (central, §5: link_id, id, site_id, personal, document, and columns to search by; alarms also log, set_no, open, held, left_sight). All of them go with their link.

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/federation/links`, `GET …/links/{id}` | `config.federation.view` | Links |
| `GET …/connections` | `config.federation.view` | How each link stands (§4) |
| `PATCH …/links/{id}` (`If-Match`) | `config.federation.edit` | Name; addresses, when this site dials (later ownership, video mode) |
| `PUT …/links/{id}/filter` `{filter, stepUpToken?}` (`If-Match`) | `config.federation.edit` | What this site sends (§6), on the child |
| `POST …/links/{id}/withdraw` `{stepUpToken}` | `config.federation.edit` | Asks the central to delete the personal data it has from this site (§7), on the child |
| `DELETE …/links/{id}` | `config.federation.edit` | An open invitation or a revoked link |
| `POST …/invitations` `{name, role, stepUpToken}` | `config.federation.edit` | The invitation, shown once; `role` is that of this site |
| `POST …/invitations/read` `{invitation}` | `config.federation.edit` | What an invitation says, to compare the fingerprint |
| `POST …/links/accept` `{invitation, name, fingerprint, stepUpToken}` | `config.federation.edit` | Pairs |
| `POST …/links/{id}/confirm` `{fingerprint, stepUpToken}` | `config.federation.edit` | The site that invited confirms the one that came |
| `POST …/links/{id}/suspend`, `resume`, `revoke` | `config.federation.edit` | |
| `POST /federation/v1/pair` on the listener for other sites | the secret of the invitation | Between two sites |
| `GET /api/v1/federation/sites` | `alarms.view` (site scope) | Child sites with state, lag, health |
| `GET /api/v1/federation/sites/{siteId}/tree` / `devices` / `devices/{id}` / `synoptics/{id}` | site-scoped view permissions | Remote browsing |
| `POST /api/v1/federation/sites/{siteId}/alarms/{alarmId}/acknowledge` (and other actions), `…/commands` | as local equivalents, site-scoped | Remote actions |
| `GET /api/v1/federation/sites/{siteId}/history/events?…` | `operate.events.view` site-scoped | Remote queries |

Live topics: `federatedAlarms`, `federationLinks`. Settings: `Federation:MaxRequestBytes` (5 MB),
`Federation:FallbackDefault` (2 min), `Federation:Urls` (`https://0.0.0.0:7445`, a list; empty: this site is never dialled),
`Federation:PublicAddresses` (what an invitation says, of every node; default `https://<machine>:<port>`, needed in a cluster), `Federation:InvitationLifetime` (`PT24H`).

Errors: `fed.link.not_found`, `fed.link.down`, `fed.link.gap`, `fed.invitation.invalid`,
`fed.invitation.expired`, `fed.rights.denied` (args side), `fed.request.timeout`,
`fed.request.too_large`, `fed.ownership.not_owner`, `fed.licence.central_required`,
`fed.loop.detected`, `fed.link.status` (args status), `fed.link.exists` (args site), `fed.fingerprint.mismatch`, `fed.pairing.unreachable` (args addresses),
`fed.pairing.wrong_site` (args address), `fed.pairing.rate_limited` (args retryAfterSeconds), `fed.addresses.required` (args setting), `fed.filter.child_only`,
`fed.withdraw.still_sent`, `fed.request.unsupported`. Why a link is not connected:
`fed.link.unreachable`, `fed.link.lost`, `fed.link.silent`, `fed.link.suspended`, `fed.link.unconfirmed`, `fed.link.revoked`, `fed.link.replaced`, `fed.link.stopping`,
`fed.link.peer_mismatch`, `fed.protocol.invalid`, `fed.protocol.unsupported`, `fed.loop.detected`.

Health (HLT §5): a link that should be connected and is not for 5 min, or whose clocks differ by 30 s, is a warning.

| EventId | Level | Message |
|---|---|---|
| 3600 | Information | Federation link {LinkId} to {Peer} connected (session {Session}, version {Version}, protocol {Protocol}) |
| 3601 | Warning | Federation link {LinkId} disconnected: {Reason} |
| 3602 | Warning | Federation link {LinkId} lag {LagSeconds} s ({LagRecords} records) |
| 3603 | Error | Federation link {LinkId}: the log {Log} no longer has {Records} records that the central has not stored (log replaced: {Replaced}); it gets what is open and now, not what happened |
| 3604 | Warning | The clock of {Peer} on federation link {LinkId} differs by {Seconds} s from the one of this node |
| 3605 | Debug | Federation link {LinkId}: {Address} does not answer |
| 3606 | Warning | The state of federation link {LinkId} could not be stored; the link goes on |
| 3607 | Error | Dialling federation link {LinkId} failed; tried again |
| 3608 | Warning | Federation link {LinkId}: sending {Log} stopped; it goes on from the same place in a few seconds |
| 3609 | Error | Record {RecordId} cannot be read and is not sent over federation link {LinkId} |
| 3610 | Information | Remote {Action} on {SiteId}/{Target} by {User}: {Outcome} |
| 3620 | Information | Alarm {AlarmId} ownership {From} → {To} ({Reason}) |
| 3630 | Information | Invitation for federation link {LinkId} created, valid until {ExpiresAt} |
| 3631 | Information | Federation link {LinkId} paired with site {Site} (CA {Fingerprint}): {Status} |
| 3632 | Warning | Request to pair from {Address} refused: {Reason} |
| 3633 | Information | Federation link {LinkId} is now {Status} |
| 3634 | Information | Listening for other sites on {Address} |
| 3635 | Information | No link needs the listener for other sites any more; it is closed |
| 3636 | Error | The listener for other sites on {Addresses} could not be opened, closed or renewed; tried again within an hour |
| 3637 | Warning | {Address} did not answer the request to pair: {Reason} |
| 3638 | Warning | The audit did not take a record about a federation link; it is tried again |
| 3639 | Error | The audit takes nothing and the queue for it is full, or the service stops: {Action} is not in the audit; {Lost} lost since the start |
| 3640 | Warning | Federation link {LinkId} was changed, but the links could not be read again; the next change does it |
| 3641 | Information | The central of federation link {LinkId} has confirmed {Count} erases |
| 3642 | Warning | Erases that no central has to be told any more could not be forgotten; tried again later |
| 3643 | Warning | What came over federation link {LinkId} could not be stored; tried again in a few seconds, and the other site waits |
| 3644 | Warning | Item {ItemId} of federation link {LinkId} cannot be read and is left out |
| 3645 | Error | More than {Limit} of {Kind} came over federation link {LinkId}; what is more is left out |

Metrics: `watchpoint.federation.lag.seconds` (gauge per link), `watchpoint.federation.messages`
(counter direction/kind), `watchpoint.federation.requests` (counter outcome).

## 12. Tests

| Id | Test |
|---|---|
| FED-U-001…006 | Pairing: invitation contents/expiry, fingerprint confirmation, certificates of each site by its own CA, pinning, revocation |
| FED-U-007…010 | Either side dials; switching off, ending and losing a link, and the reason at both sites; the order of the addresses; a silent site |
| FED-U-011…016 | The order and the places of a log; going on where the central is; a slow central; a gap and what is open then; a record that cannot be read; a new link |
| FED-U-017…022 | What leaves a child: the rights of the identity, alarm priorities/rules, event names/severity, state properties, personal data, the id, time and site of an item |
| FED-U-023…026 | The limits of events and states; what is now and how it changes; a right or a filter that changes |
| FED-U-027…030 | What a central stores: after a cut each event once with its time, and only the alarms that are open now (the rest: FED-U-108…114) |
| FED-U-031…035 | Rights: central site scopes; child federation identity; both-sides check; denial side reported; audit actor format |
| FED-U-036…040 | Requests: timeouts, failure on link loss without replay, size limits, error mapping |
| FED-U-041…046 | Ownership modes local/central/schedule/fallback with FakeTime; timeline entries; console sound rules |
| FED-U-047…052 | Federated console: site column and local time, filters, inline remote action status, alarm details fetch |
| FED-U-053…057 | Site map aggregation, drill-down remote tree/devices/synoptics read-only |
| FED-U-058…061 | Video direct vs proxied vs off; bitrate cap |
| FED-U-062…065 | Remote queries paging, caching, size limits |
| FED-U-066…070 | Multi-level forwarding with site paths; loop detection; filters reapplied |
| FED-I-001 | Two sites (compose: two clusters) paired; alarms of child appear on central with lifecycle |
| FED-I-002 | WAN cut 30 min (Toxiproxy); child keeps working; resume delivers all events in order with original timestamps |
| FED-I-003 | Central acknowledges a child alarm; child timeline shows "via federation link" |
| FED-I-004 | Remote door command passes both rights checks; denied when child identity lacks the right |
| FED-I-005 | Handover schedule switches ownership at calendar edges |
| FED-I-006 | Child failover (CLU) during active link: link resumes from the new owner node |
| FED-I-007 | Proxied video from child gateway to central client |
| FED-I-008 | Three levels: site → region → country forwarding |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T9.06 | §4–§7, §11 | FED-U-001…FED-U-040, FED-I-001…FED-I-004 |
| T9.07 | §8–§10 | FED-U-041…FED-U-070, FED-I-005…FED-I-008 |
