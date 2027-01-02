# CLU — Cluster (redundancy and scale-out)

| | |
|---|---|
| Spec id | CLU |
| Projects | `src/service/Watchpoint.Cluster`, `tools/wpwitness` (witness packaging), `deploy/ha/` (PostgreSQL HA templates) |
| Milestone | M9 |
| Tasks | T9.01 (§4–§6), T9.02 (§7–§8), T9.03 (§9–§10), T9.04 (§11) |
| Event id range | 3500–3599 (Cluster/Federation range; FED uses 3600–3699) |
| Spike | T0.09 decision record (JetStream KV CAS as lease store) |
| Design docs | [Redundancy, scale-out and multi-site §1–§3](../../docs/modules/redundancy-and-multi-site.md) |

## 1. Purpose and scope

Make one site run on **several nodes** as one system:

- membership (join with pairing, node identities, roles, health), witness;
- **leases with fencing tokens** in JetStream KV for every owned task: pipeline partitions,
  connections, singletons (schedulers, retention jobs, notification workers' leadership…);
- failover of partitions, connections, command queues and timers in < 30 s without lost events
  and **without split brain** (a node without majority stops acting);
- placement of connections and partitions by roles and load, drain and rolling upgrades;
- client node lists; file replication; PostgreSQL HA integration.

Not in scope: multi-site links (FED).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST, PIP (NATS connection, JetStream KV/Object Store, partition workers), STO (cluster DB tables), SEC (node certificates, cluster join, shared signing keys distribution), IRT/IHO (connection runtimes, hosts), CMD (dispatch fencing), FIL (`IFileTransport`), LIC (node licensing), AUD | PIP (partition ownership), IRT (connection ownership), CMD, ALM/AUT/SCH/NOT/RPT (singletons), API (node list, `front` role), HLT, DEP (rolling upgrades) |

## 3. Layout

Log event ids: 3500–3599 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Cluster/
├── Contracts/
│   ├── Nodes.cs (NodeRole, NodeState, NodeLoad, NodeInfo, MembershipChange, IClusterMembership)
│   ├── Leases.cs (LeaseKey, FencingToken, Lease, LeaseChange, ILeaseManager, OwnershipChange, IOwnership)
│   ├── ClusterErrors.cs, ClusterSettings.cs, ClusterNodeOptions.cs (+ IClusterLifecycle), ClusterEndpoints.cs
│   └── IPlacementEngine.cs (constraint, context, source)                                 (T9.03)
├── Internal/
│   ├── Kv/IClusterKv (ClusterKv.cs), JetStreamClusterKv.cs, DeferredClusterKv.cs (opened at start-up)
│   ├── Membership/MembershipService.cs (KV bucket wp_members), JoinService.cs (wp_join_tokens), QuorumMonitor.cs
│   ├── Leases/JetStreamLeaseManager.cs (KV bucket wp_leases), LeaseRenewer.cs, ClusterLeaseGate.cs
│   ├── Ownership/OwnershipService.cs (partitions, connections, singletons)
│   ├── ClusterRuntime.cs (IClusterLifecycle), ClusterMetrics.cs, ClusterHealthCheck.cs, ClusterWriteGate.cs
│   ├── Placement/PlacementEngine.cs, LeasePlacement.cs, LoadReporter.cs, Rebalancer.cs                   (T9.03)
│   ├── Drain/DrainService.cs                                                              (T9.03)
│   ├── Files/ObjectStoreTransport.cs (FIL IFileTransport over JetStream Object Store)
│   └── Storage/ClusterDbContext.cs                                                     (open item below)
├── ClusterModule.cs (AddWatchpointCluster), ClusterLog.cs
```

The host module (`Watchpoint.Host/Modules/ClusterModule.cs`, after PIP in the catalogue) calls `AddWatchpointCluster`;
without `Cluster:Enabled` nothing is registered and the PIP defaults stay (`SingleNodeWorkOwnership`,
`AlwaysHeldLeaseGate`: one node owns everything, M1). With it, `IWorkOwnership` and `ILeaseGate` are replaced,
`IClusterLifecycle` starts in phase `Infrastructure` (order 30, after the event log streams) and stops at
shutdown in phase `Schema`, before the bundled event log server that it needs (T9.01c) and after the workers drained: ownership stops, held leases are released (the others take them at once
instead of after expiry), the node writes `Left`. The cluster uses its own NATS connection to the local server
(`IEventLogConnectionOptions`, PIP), so renewals never queue behind log traffic. The buckets are opened in the
background until JetStream answers; until then every write fails and counts against the quorum.

**Open item (CLU-U-028, architect 2026-12-05):** the singleton DB fence (`cluster_fences`, `Storage/ClusterDbContext.cs`
with migrations for every STO provider) is deferred to the first task that adds a singleton job writing to the
database (likely T9.02: SCH/retention). The registry outbox publisher, today's only singleton, writes idempotently.

## 4. Membership (T9.01)

```csharp
public enum NodeRole { Front, Integration, Pipeline, History, Media }      // flags; default all
public enum NodeState { Joining, Active, Draining, Drained, Standby /* licence or majority */, Isolated, Left,
    Unreachable /* not seen for Cluster:UnreachableAfter; shown by the others, never written */ }
public sealed record NodeInfo(NodeId Id, string Name, IReadOnlySet<NodeRole> Roles, NodeState State, string Version,
    IReadOnlyList<Uri> Endpoints /* https, nats */, string Os, DateTimeOffset LastHeartbeat, NodeLoad Load)
{ public Guid SiteId { get; init; } }

public interface IClusterMembership
{
    NodeId Self { get; }
    IReadOnlyList<NodeInfo> Members { get; }
    bool HasQuorum { get; }                                    // KV writes succeed; the leader of the event log servers is watched apart (below)
    event Action<MembershipChange>? Changed;
    event Action<bool>? QuorumChanged;
}
```

- T9.01 as built: the first stored heartbeat is `Joining`, the next ones `Active`. A node whose registry site differs
  from `Site:Id` (REG §4 R1) writes no heartbeat (log 3504, reason `siteId`; a registry that is not loaded yet is no error, log 3563) and stays not ready through the
  registry's check (CLU-U-081); heartbeats of another site in the bucket are ignored. The join endpoint, `wpctl cluster join`, certificate issuance, licence
  `Standby` and CLU-I-003/005 are **T9.01b** (§4.1).

- **NATS cluster**: every node runs embedded-supervised `nats-server` (as in M1) configured as a
  cluster member (routes to peers, `jetstream: { store_dir }`, cluster name = site id); the
  **witness** (`tools/wpwitness`: a packaged `nats-server` + tiny health agent, Windows service /
  systemd / container) is a third JetStream member with `--js` but no Watchpoint role. Streams
  and KV buckets replicated R3 (two nodes + witness, or ≥ 3 nodes). **With two nodes and no witness only the first has the event log** (§4.5).
- **Join** (§4.1): an admin creates a join token on an existing node; the new node's setup (`wpctl cluster join <address>`) obtains
  its certificates, the secrets of the cluster, NATS routes, and DB connection settings; then appears `Joining` → `Active` after its first successful heartbeat and
  licence check (LIC `NodeNotLicensed` → `Standby`, §4.6).
- **Heartbeat**: each node writes `wp_members.<nodeId>` every 2 s (roles, state, version, load:
  CPU, memory, partitions owned, connections owned, devices, event rate). Members not seen for
  10 s are shown `Unreachable` (their leases expire on their own).
- **Quorum monitor**: if the node cannot write to KV for 10 s (`Cluster:QuorumLossTimeout`; no JetStream majority), it enters
  **Isolated**: stops partition workers, stops connections, refuses commands
  (`cluster.no_quorum`), API stays up read-only with a banner; recovers automatically when writes
  succeed again (re-acquires leases normally). Every KV write (heartbeats, lease writes) reports success or failure
  to the `QuorumMonitor`. As built: isolation drops every held lease (their work stops), the readiness check
  `cluster` turns Degraded (reason `noQuorum`), and the API refuses mutating requests with `cluster.no_quorum`
  (503) through `IApiWriteGate` (API §4); every response then carries `Wp-Read-Only: cluster.no_quorum`, which
  clients show as the banner. Reads and sign-in stay up, also the reads of the operation side that are sent with POST
  (`.OperationRead()`, API §5.1). A node that cannot reach the database has its own rule (IDN §6.2).
- **Leader of the event log servers** (#886, `IEventLogLeader`): the servers elect one that decides about streams and consumers. Without it what runs goes on (a
  stream with one copy is written and read, so the quorum monitor sees nothing), but nobody can create a consumer, and whatever has to read the log anew fails: a
  partition whose worker has started within 10 min reads back what is recorded before its first operation, so commands are refused
  (`pipeline.operation.not_confirmed`, `…not_taken`), and the event feed and the automations do not start. Each node asks for the leader every second. **No answer for 15 s is an
  error**: `hasQuorum` of `GET /api/v1/cluster` is false and `noLogLeaderSince` says since when, health has `log.leader.<node>` (HLT §5), log 1187. The node is **not
  isolated**: what works goes on. An election takes 4.5–8.7 s (10 kills of the leader of three nodes) and is not reported. When half of the servers are killed, the old leader itself notices only after 10–20 s
  that it leads nobody, so the error shows about 32 s after the kill in the API and 36 s in health (measured).
- **Start of a node** (T9.02e, CLU-U-085…088): a node that had no acknowledged write yet has no quorum after
  `QuorumLossTimeout` either (same health, same refusals, state still `Joining`), but it lost nothing: it logs 3507 once
  instead of 3502, and its first quorum is not logged as regained (3503).
- **Opening the KV buckets**: create first, update only a bucket that exists with another configuration. The client's
  create-or-update sends the update first; when two nodes start together, an update that meets the other node's create of
  the same bucket leaves **both** requests without an answer, and each waited 5 s per bucket (nats-server 2.15.2; found by
  T9.02e, CLU-I-021). With create first, two nodes own their partitions about 3 s after the start with the test timings.
  **The name in use** (`10058`) says only that somebody asked for it: until the stream is made it cannot be read (PIP §5.1). So the bucket is read before it is
  updated; when it cannot be read, no update is sent and the next try opens it. The store of files (§10) looks once more in the same way.
- **Leader election after losing one server** (measured by T9.02e, 3 servers, the killed one leading `wp_members` and
  `wp_leases`): 4.5–6 s without an acknowledged write in 8 runs, half of them on a loaded machine; 0.5 s (one heartbeat)
  when it leads at most one of them. It stays below `QuorumLossTimeout`, so it is not reported as a loss.

### 4.1 Join (T9.01b)

A node that joins gets every secret of the site, so this exchange trusts neither the network nor a copy of the bucket.

- **Token**: `<id>.<secret, 32 bytes base64url>.<SHA-256 of the site CA, hex>`, 15 min, one node. `POST /api/v1/cluster/join-tokens` with
  `config.system.cluster` and a step-up proof used once (IDN §10); shown once. `wp_join_tokens` holds the SHA-256 of the secret under the master key
  (SEC §6.4): whoever has that hash can join, so a backup of the bucket must not give it. `wpctl` reads the token from a file, stdin or a prompt, never
  from its arguments.
- **Request** (`POST /api/v1/cluster/join`, anonymous, 16 KiB, 10 a minute per address, with IPv6 per /64): `{ tokenId, payload, proof }`. The payload is the JSON of
  `JoinRequest`: node id, name, version, roles, names and addresses, two CSRs for two keys of its own (HTTPS server; node, for the connections between
  nodes, `CN` = node id) and a fresh ECDH P-256 key. The proof is an HMAC-SHA256 over the token id and the payload with the hash of the secret. **The
  secret itself is never sent**, so no proxy or log can have it.
- **Answer**: `JoinBundle` (site id, database settings without passwords, routes, CA, the two certificates, the known nodes (§4.2), the secrets) under AES-256-GCM; the key comes by
  HKDF-SHA256 from an ephemeral ECDH agreement and an HMAC of the request with the token. Who reads the connection cannot open it; who answers in place
  of the cluster without the token cannot make one. The new node checks the
  certificate the server showed with the answer (§4.5): only then it knows the CA whose hash is in the token.
- **Once**: the token is used up (compare-and-set) just before the answer is made; the same request again gets nothing. Unknown, used, expired and wrong are
  one answer after the same work. The audit record `cluster.nodeJoined` is written before the answer.
- **A refusal costs nothing** once the token is proved: a version that does not work with this one (§10), an id or name that is a member, fields or CSRs that cannot be used, two nodes without a
  witness that nobody accepted (`withoutWitness`, with the token or the request: only the first has the event log, and while it is away both stop, §4.5), no quorum. It is told, logged and audited. An
  unproved request is only logged.
- **The database** must have an address every node reaches: with `localhost` no token is made (`cluster.join.database_local`).
- Logs, audit details, addresses and `ToString` never hold the token, its secret or its hash.

The code of both sides is `JoinToken` and `JoinCrypto` in `Contracts/`.

### 4.2 Known nodes and removal (T9.01b)

The event log servers of the nodes trust each other completely, so they let in only the servers of the known nodes. "Signed by the site CA" is not enough:
the CA also signs the certificates of remote integration hosts, and one of these opened a route (measured, nats-server 2.15.2).

- **Known**: a node is known by the SHA-256 of the public key of its node certificate (`ISiteCertificateService.GetNodeLink`; a renewal keeps the key). The
  bucket `wp_nodes` holds one entry per node (`PeerDirectory`), written with compare-and-set: at the join, at the first start of a node that has a list, and
  at a removal. Each node also keeps the list in `<nats>/peers.json`: a node that starts alone could not reach the others to read the bucket.
- **Let in**: `nats.conf` has TLS with `verify` and `pinned_certs` for the routes (HST §7.4). A change is applied without a restart: the system user of the
  server, which only this node knows, asks it to read its configuration again (no signal, which Windows does not have). A new key opens the route; a key that
  is gone is cut at once.
- **The certificate** is looked at once a day: when it was renewed, the server reads it again, also on a node that runs for years with the same list.
- **Shut out** is only a node the bucket names as removed. An empty bucket, one read half or a missing entry cuts nobody off; a node that finds itself
  removed changes nothing and says so (3554).
- **A list the server refuses** is not left behind: the files of before are put back, the old list stays in force, it is said once (3553) and tried again
  every heartbeat interval.
- **Without `peers.json`** (routes written by hand) nothing of this is on, and routes belong on a trusted network.

`DELETE /api/v1/cluster/nodes/{id}` removes a node that is `Left` or `Unreachable` (else `cluster.node.not_drained`):

1. Would enough servers answer without it? With `n` servers in the majority of the event log, `(n − 1) / 2 + 1` others must answer now, else
   `cluster.node.no_majority_without` and nothing changes. And have the others all of the event log? When its server has the only complete copy of a stream or
   durable consumer, or nobody has one now, it is `cluster.node.only_copy`; without a count that holds (§4.4) `cluster.no_quorum`, ask again.
2. The bucket names it as removed; every node cuts it off.
3. It leaves the majority (`$JS.API.SERVER.REMOVE`). A dead server counts until then: three servers with one killed stay three, then two (measured). When this
   does not work, the answer says `outOfMajority: false`; the same request can be sent again.
4. Its entry in `wp_members` goes. Audit `cluster.nodeRemoved`.

**A removed node still knows** the master key, the CA key and the database passwords. The answer says so with the help page (`docs/operations/removed-cluster-node.md`), and
health warns (HLT §5) until somebody with `config.system.cluster` acknowledges it with a reason (`POST …/acknowledge-removal`, audit
`cluster.removedNodeAcknowledged`). Changing the secrets is not automatic.

### 4.3 The first node (T9.01c)

A server that becomes a cluster member does not find the streams of a single server ("stream not found", nats-server 2.15.2). So the event log is copied
once when a single node becomes the first one of a cluster. No command: `Cluster:Enabled` and a restart do it (bundled server, no `Nats:Routes`). In
`BundledNatsStartupTask`, before the server starts (`FirstNodeConversion`):

1. **Room**: the log is on the disk twice for a while. With less than its size + 10 % + 256 MB free, nothing is begun; log 1165 and health say how much is needed.
2. A cluster of one is founded on other ports: JetStream needs two servers to form, so a helper server is there for a moment and leaves the majority again.
   The lead goes to the server that stays first: a leader that removes itself can take the decision with it (measured).
3. The old server runs beside the new one, and the snapshot of each stream goes straight into a restore: no file between, no client connected, the old store is
   only read. All streams of the server, the buckets and `WP_AUT` too.
4. Compared per stream: last number, no new hole, the front (only what is older than the stream keeps may be gone), and where each durable consumer is
   (a cluster puts the consumers in place after it has answered that the restore is complete, so they are waited for).
   **Once, 30 s after its start, a cluster server deletes consumers it knows no assignment of, those of a stream that is being restored too** ("Detected
   orphaned durable consumer", measured with 5 and 20 GB). The small streams are copied well before that moment and a large one after it; when a consumer is
   missing all the same, its stream is copied once more.
5. Flushed to the disk; `<nats>/first-node.json` says `switching`; `store` → `store-single`, `store-new` → `store`; `peers.json` with the node itself; `done`.

- **Cut off** (the power, or a service manager with a time limit): before `switching` the next start begins again, after it the next start finishes the
  renames. This is settled at **every** start of the bundled server: when the node founds no cluster any more
  (the setting was taken back, or routes were set), it goes back to the log of before and forgets the copy (1174), so no server starts in the middle of
  the renames or writes into a log that is replaced later. A lock file lets one host at it. systemd is asked for more time every 5 s (`EXTEND_TIMEOUT_USEC`); a Windows service is already running then.
- **It says how far it is**: log and console, every 5 s (1163).
- **When it fails** the node goes on alone with the log it had (1166, health); the next start tries again.
- **The old store** stays until a later start has found every stream with at least the last number copied. Its size is in health until then.
- **The same log**: numbers, holes and positions stay, only the creation time of the streams changes. Positions stay valid (PIP §5.6).
- **Time** (measured with the start of the host, 4 cores): 5 GB 1 min 36 s, 20 GB with 68 million records 3 min 42 s, 40 s of it the wait of step 3; the next start
  alone 6 s.
- **A member that starts alone** needs a route before JetStream begins. The first node has one to itself, and a helper server without JetStream runs until
  JetStream answers (about a second). `peers.json` alone decides that the server is a member: without `Cluster:Enabled` it stays one, a single server would
  not find the streams.

**When the first node is lost for good** (#886). "First" is only who has the event log now: from three servers on every one has a copy, and any node can be removed. With two
nodes and no witness the first cannot be removed (`cluster.node.no_majority_without`): the second has no copy. It is as when a single node is lost: install a new first node and
restore the backup with the settings and secrets of the site (DEP §9), and let the second join it anew. The database keeps what was written to
it; the new event log is empty, the node recognises that (STA §8.4), and what had not reached the database is gone. The backup does not hold the event log, with one node or with two.

### 4.4 Copies (T9.01c)

`Log:Replicas` and `Cluster:Replicas` say how many copies there should be. Where the cluster grows by itself (bundled server, not `Nats:Routes` by hand) a
stream or bucket has as many as there are servers with a part of the event log (§4.5) for: 1 with one or two servers, 3 with three, 5 with five, up to the setting; without `Log:Replicas` up to 3.

- One node (lease `event-log-copies`) looks every 30 s and raises what has fewer, the small ones first, until every one has them; a refusal is said once (1171).
  A question to the event log is asked again when nobody answers it or it is unavailable for now: a cluster without a leader for a moment drops it (CLU-I-032).
- The positions of the durable consumers get their copies after the stream has its own; until then a copy is not complete and does not count.
- A server that leaves never lowers them. A smaller setting does, at the next start.
- With one copy, health says so (`cluster.copies`): if this server fails, the event log stops. That is also so for some seconds after the third server came, until
  the copies are complete: whoever stops the first server before health is good stops the event log until it is back. No answer is `Unknown`, not good.
- **One count** (#838): every node counts in the background every 10 s (`IEventLogCopies`: for each stream and durable consumer the servers with a complete
  copy, and the servers that answer). Health, `GET /api/v1/cluster` and later the pages read it, so reading them asks the event log nothing and they cannot
  contradict each other. **How old it may be**: 15 s from the beginning of the count, and not at all once something changed since then: a node that joined,
  left, stopped answering, changed its state (a drain too) or lost or regained the majority; that begins a new count at once. So the age only covers what the
  members do not show, such as an event log server that ends while its node runs; a shorter one would leave `Unknown` between two counts. A count that fails
  (log 1186 when unexpected) or takes longer is none: `Unknown`, and no node may be stopped. A stream or consumer whose server does not answer is still listed,
  with no complete copy (measured, nats-server 2.15.2).

### 4.5 The new node (T9.01b)

`wpctl cluster join <https://address[:port]>` (`src/service/Watchpoint.Ctl`, DEP §10) on a node that was installed and configured for its machine, and never
started. It does not talk to the service, which must not run: the command takes the lock of the data folder (HST §4) before the token is used, and the host cannot start until it ends.

1. **A site of its own** (`Site:Id`, `secrets`, `certs` or an event log in its folders) is refused before the token is read: it would be lost.
2. **A master key provider** that can hold no key here (`environment` without its variable) is told next. **The token** comes from `--token-file`, a prompt that shows nothing, or the input; a word too many on the command line is refused and not repeated.
3. **The request** of §4.1. The id of the node is the same at the next try. The CA is known only from the answer (a server does not send it, the token has only
   its hash), so the certificate the server showed is checked with the answer: of the site CA, or one this machine trusts for the address. Until then nothing
   secret was sent, and only a holder of the token can make the answer. `http` only to this machine.
4. **`<Data>/join.pending`** (this account only; on Windows SYSTEM, the administrators and the service, set before the first secret is written) holds everything in the layout of a data folder: the secrets sealed under the master key (SEC §6.4), the
   certificates, and last `plan.json`, which has no secret. No key is a plain file, except the master key of the provider `file`, as on every node.
5. **Tried with it**: the database of the site with its password, and the event log servers: TLS with the new certificate, a known key on the other side,
   and its greeting, which a server gives only to a node it knows. One must answer; the first is reached by the address that was typed.
6. **Put in its place**: `secrets`, `certs`, `peers.json`, `watchpoint.json` (site, node id, database, routes, `Cluster:Enabled`; everything else of the node
   stays, but not `Nats:ServerName`), then the folder is renamed to `join.done`, which ends the join in one step, and deleted. As root, what is new gets the owner of the
   data folder; the settings file keeps its own.

- **Cut off or not reached** (exit code 75): `--continue`, without a token. While `join.pending` exists the host does not start (log 1108, exit code 78): half
  of a join would begin a site of its own with the secrets of the cluster. Before the folder is complete there is nothing to continue: a new token.
- **Two nodes without a witness**: `--without-witness`; without it the cluster says so and the token stays good. Known nodes and servers are counted, so the third node is not asked.
- **The second node has no part of the event log** (#886). With two servers each would stop the other: the leader (§4) needs both. So the server of a node that joins
  begins without a store and only passes on what the services ask the first. While the second is away, planned or not, the first does all the work, commands too, and starts alone;
  while the first is away, both stop and nothing can be done twice: there is one log and one place for the leases.
  - **What decides is on the disk**: `<nats>/without-log`, written by `wpctl` before `peers.json`. Without this file, or with a store, a server has its part at every start;
    it is never counted anew.
  - **With the third server** every server gets its part (`IClusterPeers.TakeLogAsync`, looked at every 10 s by each node with the file): the known nodes and the servers with a part
    that answer (so a witness counts, in whatever order they join) are three or more, those with a part have a leader and each knows of all of them. One after the
    other, by name: two new ones at once could elect a leader without the one that has the log. So while only one has a part, every known node must answer: a silent one may be
    the one that is just restarted with its part. A node that is gone for good must be removed first (§4.2). A witness is no known node, so one that is
    just starting at that moment is not waited for; that was not tried. The file goes, and the server is restarted once (log 1189; 1190 when it
    does not work, tried again). Restarted and not reloaded: a server that switches its store on while it runs does not know its own name afterwards, and as soon as it leads, nobody can
    say who leads or which copies are complete (measured, nats-server 2.15.2). Then the copies follow (§4.4).
  - **When the third goes away in between**, two servers have a part and need each other, until one is back: this is said (§4), and by `cluster.witness`. It goes on by
    itself. No server gives its part back. The same holds when one of three nodes is removed.
- **Not ready** (`cluster.join.log_alone`): no token and no join while the event log of the asked node is not the one of a cluster (§4.3), or its routes are
  written by hand (no `peers.json`).
- The first heartbeat makes the node a member. Work moves to it by the placement (§9).

### 4.6 A node without a licence (T9.01b)

LIC §10 says when the licence does not cover a node (`INodeStanding`, asked at each heartbeat). It is a member like the others, a full server of the event log
and of the majority, and serves clients (last in the list of nodes), but on **`Standby`**:

- **It works only when no other node can**: no partition, connection or singleton is proposed to it while an `Active` or `Joining` node has the role. When none
  is left it takes everything, in the first 14 days and after them: **a site does not lose its alarms because of a licence** (architect 2026-12-26).
- **It gives the work back**: at once when a node with a licence is there and has settled (`SettleDelay`), singletons too. Each piece of work is finished before it is
  released, by the handover of §10.
- **After the 14 days** it takes over all the same, but its own licence state is `Restricted` (LIC §10: monitoring, alarms and commands go on, the configuration
  is locked), health shows an error instead of a warning, and no other node joins (`cluster.join.not_licensed`).
- The takeover is logged (3559) and audited (`cluster.standbyTookOver`). When a licence names the node it is `Active` again by itself.
- The heartbeat carries `standbyUntil`, so every node can show it.

### 4.7 Clocks (T9.01b)

A lease is safe only while the clocks agree within `Cluster:MaxClockSkew`. Each node compares the time in a heartbeat with the time it arrives; the youngest of
the last 15 counts, because a heartbeat only gets older on its way, and at least 5 are needed. Health shows the largest offset (HLT §5: over 1 s a warning,
over 2 s an error). No clock is right by itself: with two nodes both show the offset, with opposite signs.

## 5. Leases and fencing (T9.01)

```csharp
public readonly record struct LeaseKey(string Value);       // "partition.17", "connection.<id>", "singleton.scheduler"
public readonly record struct FencingToken(ulong Value);    // KV revision of the acquisition
public sealed record Lease(LeaseKey Key, NodeId Owner, FencingToken Token, DateTimeOffset ExpiresAt)
{ public ulong Revision { get; init; } public DateTimeOffset AcquiredAt { get; init; } public TimeSpan Ttl { get; init; } }

public interface ILeaseManager
{
    ValueTask<Result<Lease>> TryAcquireAsync(LeaseKey key, TimeSpan ttl, CancellationToken ct);   // CAS create or take-over if expired
    ValueTask<Result<Lease>> RenewAsync(Lease lease, CancellationToken ct);                       // CAS update on revision
    ValueTask ReleaseAsync(Lease lease, CancellationToken ct);
    Lease? Find(LeaseKey key);                                                                      // watched cache
    IReadOnlyList<Lease> List(string prefix);                                                       // watched cache, by key
    IAsyncEnumerable<LeaseChange> WatchAsync(string prefix, CancellationToken ct);
}
```

- Modules that need "one per cluster" work (PIP registry outbox publisher, later HIS consumers, NOT
  delivery, SCH timers) depend only on the Kernel `ILeaseGate` (K §6.1); CLU registers its
  implementation backed by this lease manager (`WaitUntilHeldAsync` returns while the lease is held,
  its token is cancelled when the lease is lost). Single-node and M1 installs use the always-held gate.
- Store: JetStream KV bucket `wp_leases` (R3, history 1). Value `{ owner, expiresAt, acquiredAt, token, ttlMs }`
  (`token` carried by renewals, which change the revision; a missing token = the entry's revision).
  **Acquire**: `Create` (key absent) or `Update(expectedRevision)` when the current value's
  `expiresAt` < now − clock skew allowance (2 s); the new KV revision is the **fencing token**
  (monotonic per key across the cluster).
- TTL 15 s, renewal every 2 s (`LeaseRenewer` batches renewals); renewal failure for the TTL →
  the owner **must** stop the work before `expiresAt` (local deadline = last successful renewal +
  TTL − 2 s), guaranteeing no overlap with a new owner when clocks are within 2 s (NTP required;
  HLT checks skew). "Renewal" counts from when the stored renewal was **sent** (its stored `expiresAt` − TTL), not
  from when its answer arrived, and "held" is checked against the clock, not only by a timer (T9.02, CLU-U-050).
- **Only an acknowledged write proves anything** (T9.02c, CLU-U-083/084). The stream leader checks the expected revision
  before it replicates, so a leader cut off from the majority keeps answering "wrong last revision" (§8), and any replica answers KV reads. Therefore:
  **acquire**: a conflict is `cluster.lease.held`, nothing more. **Renew**: after a conflict the lease is read back; another
  owner or token, no lease, or no answer → `cluster.lease.lost`, dropped at once; still this node's → only its *revision* is
  used, for one more compare-and-set before the deadline (a renewal whose acknowledgement was lost, e.g. during a leader
  change); unless that one is acknowledged the lease keeps the deadline of its last acknowledged write, and the new expiry
  counts from before the first attempt. **Release**: one more delete with the
  revision read back if it is newer, then the lease is left to expire; the work stopped before the first delete.
- **Release and renewal take turns** (T9.03, CLU-U-099): a release waits for a renewal of the same lease that is under way and uses its revision. Otherwise the delete
  is refused, a replica that is behind shows the old revision, and the lease stays until it expires.
- **A read never hides a release** (T9.03, CLU-U-069): what the watch showed as released is free, whatever an older read says. Such a read is neither
  believed nor kept, and the acquire is an update with the revision of the release.
- Every side effect that must not be duplicated carries the token. PIP, IRT and CMD see ownership only through the
  Kernel contract `IWorkOwnership` (K §6.1; CLU's `OwnershipService` implements it). CMD dispatch
  (`IConnectionCommandChannel.ExecuteAsync(…, fencingToken)` — IRT runs the command only when the connection is
  owned here and the token equals its current lease token; otherwise `ConnectionDown` with message
  `cluster.fence.stale_token`, log 1870), partition record writes (PIP adds header `Wp-Fence` and the
  partition writer checks it against `IWorkOwnership.PartitionFence(partition)` before publishing; JetStream
  publish with `Nats-Expected-Last-Subject-Sequence` **and**
  `Nats-Expected-Last-Subject-Sequence-Subject: wp.log.<pp>.>` prevents two writers interleaving —
  the exact-subject check alone does not, a partition has one subject per kind), singleton jobs
  (DB writes include the token in a `cluster_fences` check).
- Fenced partition writes ([ADR-001](../decisions/ADR-001-nats-jetstream-event-log-and-leases.md)):
  T9.01 implements per-record fenced publishes on the PIP lanes; CLU-U-082 measured them below 2,000 records/s per
  partition at R3 (PIP §5.4), so the atomic-batch path comes before T9.02. Preferably one **atomic batch** per worker batch (expected-sequence headers on the first
  message), at most 32 concurrently open batches per stream (64 fail: server in-flight batch limit);
  otherwise per-record fenced publishes. On `10071`/`10164` "wrong last sequence" the writer reads
  the last record on `wp.log.<pp>.>`: its own record id → adopt that sequence; equal to the
  expected sequence → retry; otherwise → fenced out (`cluster.fence.stale_token`, stop the worker).
- Measured (ADR-001): a stream leader loss blocks KV writes for 5–7.5 s and log appends for up
  to ~12 s; TTL, renewal and quorum timeouts are sized so that a leader failover alone never
  makes owners stop.

## 6. Ownership (T9.01)

```csharp
public interface IOwnership
{
    IReadOnlySet<int> OwnedPartitions { get; }
    bool OwnsConnection(ConnectionId id);
    bool IsSingletonOwner(string singleton);
    FencingToken? CurrentToken(LeaseKey key);
    event Action<OwnershipChange>? Changed;      // gained/lost (with token)
}
```

Rules as built (T9.01, T9.03): the preferred owner of a free key is the one the placement engine chooses (§9) among the
eligible members (state `Active` or `Joining`, with the role: `Pipeline` for partitions, `Integration` for
connections). A node acquires nothing during `Cluster:SettleDelay` (4 s) after it **joined and read the members** (its
watch of `wp_members` delivered its own first heartbeat, hence every member stored before it; not after the process
start, because opening the buckets can take longer), so that the nodes starting with it appear first; then it acquires
the free keys it is preferred for at once and the other free keys after `Cluster:TakeoverGrace` (4 s), so that a missing
preferred node does not leave work unowned. When the preferred node has just appeared, that grace starts only after its
settle delay, during which it may not acquire anything (T9.02e). A held lease stays
where it is until it moves (§9, §10). A lease still recorded for this node but no longer held (dropped at
isolation, or before a restart) is treated as free. Connections are leased only once the IRT connection manager
declared them (`IWorkOwnership.DeclareConnections`); leases of connections no longer declared are released.

Integration points (implemented in the owning modules by T9.01/T9.02):

| Module | Change |
|---|---|
| PIP | `PartitionRouter` starts/stops workers on ownership changes (M1 behaviour = own all); on gain: restore snapshot + replay tail (PIP recovery path), then live; observations for a partition owned elsewhere go to its owner (PIP §8.1); invocations are refused with `pipeline.partition.not_owned` (Unavailable) |
| IRT | `ConnectionManager` runs only owned connections; on gain: start connection (resync, catch-up); on loss: stop within the deadline (stop reason `irt.connection.notOwned`) |
| CMD | Command queues are per partition → follow partition ownership; dispatch carries the connection lease token |
| ALM/AUT timers | In partition state → restored by replay on gain |
| Singletons | `scheduler` (SCH triggers), `automations` (AUT §7: the engine), `site-health` (HLT §6 events of the site-wide items), `retention` (HIS/AUD/FIL jobs), `reports.schedules`, `reports.export` (writes into the export folders, RPT §8.6), `maintenance-timers`, `licensing.checkin`, `alarm-notifications` (reads the alarm records for messages, ALM §14.1), `notifications.dispatch` (workers can run on all nodes thanks to SKIP LOCKED — singleton only for summariser windows) |

A node that holds a connection but cannot run its package version (platform, refused, not yet fetched) shows why and keeps
the lease (IRT §4.6). Handing the lease to a node that can run it is part of placement (T9.03).

## 7. Failover (T9.02)

Sequence on node loss (A owns partitions P and connections C):

1. A stops renewing; within 15 s its leases expire.
2. `Rebalancer` on each remaining node watches `wp_leases`: for expired keys, the **placement
   engine** (§9) proposes the target; the target node acquires (CAS); others back off.
3. Partition gain on B: snapshot restore + replay of the tail since the last snapshot
   (`State:SnapshotInterval`, 5 s; target < 10 s for up to 1.5 M records — ADR-001 measured
   ≈ 180k records/s whole-log replay, so "1 h of tail" at 20,000 records/s would take minutes), start live consumption; **commands** pending in those partitions are
   resumed by CMD (pending → re-evaluated: not yet dispatched → dispatched with B's tokens;
   dispatched but not completed → `Unverified` reconciliation per CMD rules, never re-sent
   blindly).
4. Connection gain on B: start connector (in-process/isolated per host mode; remote hosts
   reconnect to B via their address list), `IStateRefresh` + `IEventCatchUp` from the replicated
   connection store cursors → no lost events from systems that support catch-up.
5. Clients reconnect to other nodes (API node list §10), live streams resume from sequences
   (API §8).

**Work of one device on two nodes (T9.02b).** A connection and its devices' partitions can be on different nodes. The rule: requests
go to the owner, everything shown is read from the log. Observations go from the node of the connection to the owner of the partition
(PIP §8.1). Every node follows the whole log and so has the state and the live events of every device it knows (PIP §7.5, STA §8.5),
every alarm with its popups (ALM §9.1) and every command with the counters of the groups it took (CMD §8.1).
What a person does to an alarm, and requests, cancels and approvals of commands, are done by the owner and answered on the node of the person (PIP §8.3,
ALM §7.3, CMD §6.2). The commands of a connection wait in a queue on its node; the owner of the partition writes down that a command is sent before it is
(CMD §7.2).

As built (T9.02):

- **Detection** (`Internal/Failover/FailoverMonitor.cs`, run by the ownership loop before and after each round): a member
  shown `Unreachable` (10 s, always before its leases can expire at TTL + skew) or holding a partition/connection lease
  expired beyond the skew allowance is lost; its partition and connection leases (with their tokens) form one failover,
  complete when none is still that node's lease with the same token. A node reachable again with none of its leases
  expired was only slow: dropped, nothing reported. The active member with the lowest id reports (log 3520, histogram
  `watchpoint.cluster.failover.duration`, from the lost owner's last renewal to the last lease taken), so each failover
  counts once.
- **Proposal**: the placement engine (§9) over the reachable eligible members. Unreachable owners are not candidates, so the proposed live node acquires at the first round
  after expiry; the others wait `TakeoverGrace`; the CAS settles races (CLU-U-038).
- **Command queues** (CMD §7.2, T9.02b): the queue follows the connection. On partition loss its commands wait there for the next owner (log 2442,
  not an error), each batch child separately. A command that was sent is settled by CMD §8 once the connection has a newer token
  (idempotent first attempt → attempt 2 with the new connection token, otherwise `commands.outcome_unknown`).
- **Connections**: the connection store (cursors) is in the shared database, so the new owner's `IEventCatchUp` resumes from
  the previous owner's cursor (CLU-U-045).
- **Clients**: sign-in/refresh/OIDC exchange answers carry `nodes` (active `Front` nodes' https endpoints, also anonymous at
  `GET /api/v1/cluster/nodes/public`; drain exclusion: T9.03); access/refresh tokens are valid on every node (shared signing
  keys, sessions in the shared database). Live streams resume only within the serving process's feed epoch (API §8.4): a
  client reconnecting to another node gets a snapshot (CLU-U-058…060).
- **Forwarding** of command dispatch and partition invocations to the owner on another node: T9.02b (CLU-I-012 belongs to the
  automations, T8.01); the Object Store replicator and CLU-I-014 are T9.03.

Targets (verified by CLU-I tests): failover < 30 s p95 for 2,000 devices and 20 connections; zero
lost events from catch-up-capable connectors; zero duplicate command dispatch. An event can be in the log twice when the node
dies between writing it and storing the cursor of the connection (the log and the database are two stores): only events of that moment.

**While no node has the connection** (T9.02z). A connector on a node ends with it, and the next one reads what happened since from the cursor: once.
A connector on a remote host goes on without a node, for the whole takeover or longer. Its events and its cursor wait together on the host,
and the next node gets the cursor after the events (IHO §10), so these are in the log once too, also those at the moment of the death. A
second copy comes only when the connection moves to another host before the buffer is empty, when the buffer had to drop events, or when the dead
node wrote a batch without confirming it and the next node comes after the duplicate window of the log (2 min, PIP §5.1).

## 8. Split brain protection (T9.02)

- Isolated node (no quorum): stops acting before its leases could be taken (§5 deadline).
- Old owner coming back with stale state: its writes fail fencing checks; it observes lease loss
  and stops.
- Connector-level protection: for vendor systems allowing one client session, the new owner's
  connection may kick the old one — acceptable since the old owner is fenced.
- Tests inject partitions with Toxiproxy between nodes/witness (CLU-I).
- As built (T9.02), verified at the lease level: quorum loss drops every lease at `QuorumLossTimeout` (10 s), a frozen node's
  leases end at the local deadline (TTL − skew) — both before another node can take them (TTL + skew); a node that comes
  back after the takeover gets `cluster.lease.lost` on renewal and acquires nothing held; one that comes back before re-acquires
  with **new** tokens (CLU-U-046…050). A connection whose lease was lost is not restarted by a fault of its (kicked) session
  (CLU-U-051).

- Quorum = acknowledged writes only (create, update, delete, heartbeat put). A compare-and-set conflict neither keeps nor
  regains it: a node cut off together with the leader of `wp_leases` would otherwise believe in its quorum for as long as
  that leader answers (T9.02c, CLU-U-083; CLU-I-008 cuts A off with that leader). A healthy node that holds nothing and
  loses every acquisition proves its quorum with its heartbeat (R3 put into `wp_members` every `HeartbeatInterval`).
- Measured on nats-server 2.15.2 (R3 bucket, 9 isolations of the leader, 3 per server): the isolated leader still answered
  conflicts 18.3–18.8 s after the cut, longer than `QuorumLossTimeout` (10 s), acknowledged no write, and answered every
  read with the last committed value (`allow_direct`: any replica answers reads, so a read proves no majority either).

## 9. Placement (T9.03)

```csharp
public interface IPlacementEngine
{
    NodeId? ChooseOwner(PlacementConstraint constraint, PlacementContext context);       // deterministic given members, leases and loads
}
public sealed record PlacementConstraint(LeaseKey Key, NodeRole RequiredRole, IReadOnlySet<NodeId>? PinnedTo, IReadOnlyList<string>? Platforms,
    Guid? RemoteHost, NodeId? Avoid);
public interface IPlacementSource                                                        // implemented by the host over IRT, IHO and REG
{
    ConnectionPlacement? Find(ConnectionId connection);                                  // devices, platforms of the package, remote host
    IReadOnlyList<Guid> LinkedHosts { get; }                                             // remote hosts linked to this node, sent with the heartbeat
}
```

- **Eligibility**: node `Active` or `Joining`, with the role (`Integration` for connections, `Pipeline` for partitions). Among those, one after the other: not the
  node to avoid; a runtime (`NodeInfo.Runtime`, e.g. `linux-x64`) the package names in `platforms`; the node the connection's remote host is linked to; a node
  it is pinned to. **What would leave no node does not count**: work has an owner while any node has the role. A pin to a node that is gone, or that cannot run the
  connection, never keeps it stopped, and a package that runs on no node is reported by the node that takes the connection.
- **Load** of a node: the sum of four parts, each about 1 for "all there is": its share of the 64 partitions; its share of the connections, each weighted by its
  devices + 1; its observations per second / 10,000; twice its CPU above 50 %. The two shares come from the leases and the registry, which every node sees
  alike; the two measures come with the heartbeat, averaged over about 30 s, and matter only on a node that is really busy. The lowest load is chosen, among
  equals the lowest node id.
- **Devices of a connection**: the host counts them beside the loops that ask, one count at a time and at most every 30 s; meanwhile the last count is used, 0 before the
  first. A heartbeat never waits for the registry. Measured with 100,000 devices on 20 connections: 0.2 s for one count (7 s when read in pages of 1,000, which sorts the
  devices again for each).
- **Free leases** (`Internal/Placement/LeasePlacement`): in each round of the ownership loop a node counts the leases that are held for their owners, then gives out
  the free ones one after the other, the heaviest connection first, and acquires those that fall to itself. Every node comes to the same result; where two see
  something else for a moment, `TakeoverGrace` and the CAS decide (§6). Leases that are held stay where they are until the rebalance moves them.
- **Rebalance** (`Internal/Placement/Rebalancer`): the node that holds the singleton `cluster.rebalance` compares the loads every 5 min and as soon as a node joined, left
  or changed. First it moves work that would run better elsewhere (the remote host is linked there, a pin, the platforms), then work of a node whose load exceeds the
  mean by more than 25 %: the heaviest piece that leaves that node at least as loaded as the one that gets it, so that no move calls for the opposite one. At most 2 moves a
  minute in the whole cluster (each stops its work for a moment), a piece that moved stays for 10 min (`Rest`), and nothing moves while work is free, a move is under way, or more than
  5,000 observations wait on a node, and not before every active node is past its own settle delay (§6): until then it would not take what is given to it. Two equal nodes, one of which had all 64 partitions, end at 40 and 24.
- **Moves** (`Internal/Placement/PlacementMoves`): one entry `moves` in the bucket `wp_placement` with the moves of the last 10 min `{ key, from, to, token, at }`, written with the
  revision that was read. Of two nodes that decide at once one loses, and the limits, read from the same entry, hold also when the singleton changes hands. A move is about the
  lease with that token and no later one, and is forgotten after 60 s.
- **Pins** (T9.03): somebody pins a connection to a node when moving it by hand. A pin is in the entry `orders` of `wp_placement` with who and when, **not in the configuration: a
  backup or an export of the configuration does not hold it**. A pin to a node that is gone, is drained, or lacks the role, the platform or the remote host does not count:
  the connection runs elsewhere, health says so (HLT §5, `cluster.pin.<connection>`), and it goes back with the next rebalance once it can. A pin never keeps a connection stopped.
- **By hand**: a move by hand goes ahead whatever the loads and however short ago the last one was, and rests afterwards like any other. `cluster.move.constraint_violation` with
  `reason` `eligibility` (the node cannot run it) or `pin` (it is pinned to another node, and would come back).

## 10. Drain, rolling upgrade, client node lists (T9.03)

- **Drain** (`POST /api/v1/cluster/nodes/{id}/drain`, `config.system.cluster`): node state
  `Draining`; its singletons are released, its partitions and connections get moves to the nodes the placement chooses, with the handover below;
  when empty → `Drained` (ready for maintenance). `undrain` returns to `Active`; the rebalance then gives it work again.
  - The order is in the entry `orders` of `wp_placement` (`PlacementOrders`), with who and when, and stays until it is taken back: a node that restarts while it is drained
    takes nothing. A node takes no work before it has read the orders. Clients do not get it in the node list (below), and no other node gives it work.
  - A node is not drained when no other active node has one of its roles `Pipeline` and `Integration` (`cluster.node.no_other_active`); the entry is written with the revision
    read, so two orders at once cannot leave no node. When the others fail after the order, a node that is still `Draining` keeps its work; one that is `Drained` takes none.
  - **The connections first, then the partitions**: while every partition has an owner a connector that stops knows that all it reported is recorded, and stores its cursor. With
    both at once the next node asked for some events again, and they were in the log twice (CLU-I-030).
  - **Without a licence** (§4.6): a node that is drained shows `Draining`/`Drained` and takes nothing, with or without a licence; its `standbyUntil` is still shown. One
    on standby is no node a drain can count on (`cluster.node.no_other_active`), but when it does the work a drained node is not alone.
  - **Drained and alone**: a drained node takes nothing, also when all the others fail; whoever works on the machine relies on it. When no other active node has the role
    `Pipeline` or `Integration`, its health is an error that says so and what to do (HLT §5, `cluster.drained.<node>`), and each of its screens shows it (topic `system`,
    `clusterAlert: drainedAlone`). `undrain` works then too, as long as the event log has its majority.
  - Only `Pipeline` and `Integration` are asked for: `History` and `Media` have no work of their own that is given to a node by its role.
  - Work goes only to nodes past their settle delay (§6), 100 pieces at a time; such a move is forgotten after 60 s and does not have to rest (§9).
  - **At most 1 min for modules that hang**: 15 s for a piece, 60 s for the whole drain, then 1 s for each piece that is left.
- **Handover** of a lease that moves (`OwnershipService`, T9.03): a lease has one holder, so the old node stops, releases, and the new one starts; there is a short pause, no overlap.
  0. Handovers run in a loop of their own, eight at a time: a module that hangs does not keep the node from taking free leases.
  1. The owner sees its move and gives the work away only while the node named is `Active`. Modules register what finishes their work with `IWorkOwnership.OnHandover`.
  2. A **partition** takes nothing more; what waits in its queue is processed and written while the lease still allows it (PIP); then the lease is released and the loss
     announced. A **connection** is announced as lost first, so that no command is sent to it any more, then its connector stops (IRT), then the lease is released. A command that
     was sent may end first, for 5 s at most; then its outcome is unknown. It is never sent again blindly.
  3. After 15 s, or when a module fails (logs 3532, 3533), the work is given away as it is, which is what a failure does.
  4. The node named acquires as soon as its watch shows the release; the others wait `TakeoverGrace`, so a target that dies leaves the work to them.
  Observations that arrive meanwhile wait for the next owner (PIP §8.1): none is lost or written twice (CLU-I-029).
  **Measured** with three servers on one machine, 40 runs, 24 partitions given away at once under load: a partition has no owner for 0.2 s in the middle and 0.9 s at most; the
  longest call of a sender that reports for all of them took 1.3 s.
- **May it be stopped now** (#838): a drain says nothing about the event log, which stays on the server of the drained node. Each member of `GET /api/v1/cluster`
  therefore carries `stop` (`safe`, `reason`), from the count of §4.4. It is a **warning**: the drain and its answer stay as they are, and nothing is refused.
  Safe means that without this node's server every stream and durable consumer keeps a majority of its copies, and the servers keep theirs.
  - **A script waits for the state `drained` and `stop.safe`; when that is `oneServer` or `twoServers…` it never comes**: it reads the reason.
  - Reasons: `unknown` (no count that holds, a server nobody knows, routes written by hand), `oneServer`, `noMajority` (another server does not answer),
    `copiesIncomplete` (wait), and with two servers, by where the copies are, `twoServersStops` or `twoServersDegraded`. With `Nats:Mode` External the log is
    not on the nodes, and every node is safe.
  - **Two nodes** (§4.5): the second is safe, the first is not (`oneServer`): only it has the event log. The second takes over the work when the first is drained, but it
    cannot work without the first one's event log.
  - **Two servers that both have a part, when one is stopped** (a cluster of three that lost one, §4.5): without the server that has what the other lacks that part of the event log
    stops for both. Without the other one, the first goes on writing and reading what it has, but there is no leader (§4): commands may be refused even after a drain (measured on whole
    nodes: every command to a partition that changed hands less than 10 min before), nothing is recorded when the node was stopped with work on it, and the first does not start again until the other is back.
    A drain then does not help, and waiting neither.
  - While a node is `Draining` or `Drained` and not safe, health says so with its name and the reason (`cluster.stop.<node>`, HLT §5). The pages: #879.
- **Rolling upgrade**: nodes of the same or of two neighbouring minor versions work side by side, for as long as it takes; health says so and names the nodes with
  their versions (`cluster.versions`, a warning). DEP drives: drain → upgrade → undrain per node, one minor version at a time.
  - **Join**: a node of another version than the same or a neighbouring minor one is refused (`cluster.version.incompatible`, `VersionCompatibility` in the kernel).
  - **Start**: a program that does not fit the database, or the nodes that run on it, stops before it changes anything (STO §6.3). That works without the event log.
  - Migrations only add (STO §6.3), so the older nodes still find what they use.
  - **Not yet** (T9.03b): a singleton that needs a newer schema must wait until every running node has that version. None does today; T9.03b comes before the first one.
- **Client node list**: `/auth/sign-in` and `/auth/refresh` responses include `nodes: [{ url,
  roles }]` (front nodes) — UIC live client reconnect logic tries them in order of last success;
  API `GET /api/v1/cluster/nodes/public`. Optional virtual IP/DNS documented in deployment.
- **File copies**: every node keeps a copy of every file up to 1 GB in its own file directory, and of a larger one when somebody reads it there; who has what, who asks and in which order
  is FIL §8. The cluster only carries the content (`ObjectStoreTransport`, FIL `IFileTransport`): the JetStream Object Store bucket `wp_files` on a
  connection of its own, one object per content, named by its SHA-256 (over 64 MB: per piece of 64 MB), taken away as soon as nobody asks for it.
  - One copy (R1), at most `Cluster:FileTransportBytes` and at most an hour old: nothing in it is needed. When the servers cannot reserve that much, half
    of it, down to 256 MB; below that nothing is sent and health says so. The event log has its room first. A bucket that does not answer for a minute
    while the node has a majority (its only server stopped) is deleted and made again elsewhere.
  - **Nothing of an object for 10 s** ends the reading: it is taken off the way and sent again if somebody still asks for it. The client itself waits for ever for parts that
    are gone, for example when the other node takes the object away at that moment because both stored the same content; all copies of the node stood still then (#1029).
  - A witness has no file directory and keeps no copies. Content that is on its way can pass through its event log server.
  - The nodes tell each other that there is something to do on `wp_files.news`; a message that gets lost costs at most half a minute.

## 11. PostgreSQL HA (T9.04)

- The spike compared **Patroni** with etcd, Patroni with the JetStream servers of the cluster, and the node itself; **pg_auto_failover** does not run on Windows. Measurements, licences and
  the decision: [ADR-006](../decisions/ADR-006-postgres-ha.md).
- Writes go on within 30 s after **one** failure. It takes as long as the repair when the primary loses its network just after it has given up a missing standby (the standby may lack answered writes
  and is not promoted by itself), and when the witness and the primary are both gone.
- The node goes on by itself after a change (STO §7.8): it uses the primary of the newest timeline, and a write without an answer is not repeated blindly (STO §7.7).
  CLU-I-016 tests this with two real servers, without the tool: four writers, the first server freezes, the second one is promoted, the first one wakes up again.
- Product integration either way:
  health checks of replication lag in HLT, backup/restore procedures, witness package installs
  the chosen monitor/etcd.
- SQL Server provider (M11): uses Always On availability groups listener (documented, no CLU code).

## 12. API, settings, errors, observability

| Method and path | Permission | Description |
|---|---|---|
| `GET /api/v1/cluster` | `admin.health.view` | Members, roles, states, quorum, `noLogLeaderSince` (§4), leases summary; per member whether it may be stopped (§10) |
| `GET /api/v1/cluster/leases?prefix=` | `admin.health.view` | Lease owners and tokens |
| `POST /api/v1/cluster/join-tokens` `{ stepUpToken, withoutWitness }` | `config.system.cluster` | Join token, shown once (§4.1) |
| `POST /api/v1/cluster/join` `{ tokenId, payload, proof }` | anonymous, by the proof | A node joins (§4.1) |
| `PATCH /api/v1/cluster/nodes/{id}` | `config.system.cluster` | Roles, name |
| `POST /api/v1/cluster/nodes/{id}/drain` / `undrain` | `config.system.cluster` | Empties a node for maintenance, and lets it work again (§10). 204 when ordered; the state shows how far it is |
| `DELETE /api/v1/cluster/nodes/{id}` | `config.system.cluster` | Remove a node that has left or does not answer (§4.2) |
| `POST /api/v1/cluster/nodes/{id}/acknowledge-removal` `{ reason }` | `config.system.cluster` | Somebody knows what it still has (§4.2) |
| `POST /api/v1/cluster/connections/{id}/move` `{ toNode, pin }` | `config.system.cluster` | Moves a connection now, and pins it there with `pin` (§9). 204 when ordered |
| `DELETE /api/v1/cluster/connections/{id}/pin` | `config.system.cluster` | Takes the pin away; the connection stays where it is for now |
| `GET /api/v1/cluster/nodes/public` | anonymous | Front node URLs (no internal details) |

T9.01 maps `GET /api/v1/cluster` (`ClusterDto`: `enabled`, `self`, `hasQuorum`, `state`, `members`, `leases` with
counts per owner; a node without the cluster module answers `enabled: false`) and `GET /api/v1/cluster/leases`
(page of `{ key, owner, token, acquiredAt, expiresAt }` from the watched cache). Without the
module the endpoints that change something answer `cluster.disabled`. T9.03 adds to `ClusterDto` the `pins` (`connection`, `node`, `by`, `at`, `counts`) and to each member `drain`
(`by`, `at`); #838 adds to each member `stop` (`safe`, `reason`, §10). Audited, each with severity Sensitive and only when something changed: `cluster.nodeDrained`, `cluster.nodeUndrained`, `cluster.connectionMoved`,
`cluster.connectionPinned`, `cluster.connectionUnpinned`. `PATCH /nodes/{id}` is not built: roles and name come from the node's own settings.

| Key | Default |
|---|---|
| `Cluster:LeaseTtl` / `RenewInterval` | 15 s / 2 s (ADR-001) |
| `Cluster:QuorumLossTimeout` | 10 s (ADR-001: leader failover blocks KV writes up to 7.5 s) |
| `Cluster:Rebalance:Enabled` / `Interval` / `Threshold` / `MaxMovesPerMinute` | true / 5 min / 0.25 / 2 |
| `Cluster:Rebalance:Rest` / `MaxBacklog` | 10 min / 5,000 observations |
| `Cluster:MaxClockSkew` | 2 s |
| `Cluster:Enabled` | false (single node, owns everything) |
| `Cluster:HeartbeatInterval` / `UnreachableAfter` | 2 s / 10 s |
| `Cluster:SettleDelay` / `TakeoverGrace` (§6) | 4 s / 4 s |
| `Cluster:Replicas` / `BucketPrefix` / `RenewalConcurrency` | 3 / `wp_` / 256 |
| `Cluster:FileTransportBytes` | 2 GB, at least 256 MB; files on their way between the nodes (§10), read when the bucket is made |
| `Nats:ServerName` / `ClusterPort` / `Routes` (HST §4) | `Node:Id` / 6222 / written at join |

Errors: `cluster.disabled`, `cluster.no_quorum`, `cluster.join.token_invalid`, `cluster.join.rate_limited`, `cluster.join.no_witness`,
`cluster.join.node_exists`, `cluster.join.database_local`, `cluster.join.log_alone`, `cluster.join.not_licensed`, `cluster.node.not_found`,
`cluster.node.not_drained`, `cluster.node.not_active`, `cluster.node.no_other_active`, `cluster.connection.not_found`, `cluster.node.no_majority_without`, `cluster.node.only_copy`, `cluster.lease.held`, `cluster.lease.lost`, `cluster.fence.stale_token`, `cluster.site.mismatch`,
`cluster.version.incompatible`, `cluster.move.constraint_violation`.

| EventId | Level | Message |
|---|---|---|
| 3500 | Information | Node {Node} joined with roles {Roles} (version {Version}) |
| 3501 | Warning | Node {Node} unreachable |
| 3502 | Critical | Quorum lost; node isolated, all owned work stopped |
| 3503 | Information | Quorum regained |
| 3504 | Error | Node does not join the cluster: {Reason} |
| 3505 | Information | Node {Node} left the cluster |
| 3506 | Warning | Heartbeat failed: {Reason} |
| 3507 | Warning | No cluster quorum {Seconds} s after the start: the node waits for the KV and is read-only |
| 3510 | Information | Lease {Key} acquired by {Node} token {Token} |
| 3511 | Warning | Lease {Key} lost by {Node} |
| 3512 | Warning | Lease {Key} reached its local deadline without renewal; its work is stopped |
| 3513 | Information | Lease {Key} released |
| 3520 | Information | Failover of {Partitions} partitions and {Connections} connections completed in {ElapsedMs} ms |
| 3521 | Warning | Stale fencing token {Token} rejected for {Key} |
| 3530 | Information | Rebalance moves {Key} from {From} to {To} |
| 3531 | Information | Lease {Key} handed over after {ElapsedMs} ms |
| 3532 | Warning | The work of {Key} did not finish within {Seconds} s; it is given away as after a failure |
| 3533 | Warning | A module could not finish the work of {Key}; it is given away as after a failure |
| 3534 | Information | Move of {Key} from {From} to {To} ordered by {User} |
| 3535 | Information | Node {Node} is {State} now |
| 3540 | Error | Cluster loop {Loop} failed; restarting |
| 3541 | Warning | The NATS connection of the cluster did not close cleanly: {Reason} |
| 3550 | Information | Join token {Token} created by {User}, valid until {ExpiresAt} |
| 3551 | Information | Node {Node} ({Name}) at {Address} got its certificates and the secrets of the cluster |
| 3552 | Warning | Request to join from {Address} refused: {Reason} |
| 3553 | Warning | The event log server did not take the list of the known nodes: the one of before stays in force, tried again |
| 3554 | Critical | This node {Node} was removed from the cluster: the others do not let it in any more |
| 3555 | Warning | Node {Node} ({Name}) removed from the cluster, out of the majority of the event log: {Counted}. It still knows the secrets of the site |
| 3556 | Information | The event log server took the list of the known nodes: {Count} |
| 3557 | Warning | The licence does not cover this node: it is on standby and works only when no other node can; it has until {Until} to get a licence |
| 3558 | Information | The licence covers this node: it is not on standby any more |
| 3559 | Warning | No other node can work: this one takes over although it is on standby |
| 3560 | Information | This node is on standby and has given its work back |
| 3561 | Warning | The bucket {Bucket} that carries files between the nodes does not answer, it is made again |
| 3562 | Information | Parts of a file that was not sent stay in the bucket {Bucket} for an hour at most |
| 3563 | Information | Node joins the cluster as soon as its registry is loaded |

Metrics: `watchpoint.cluster.members` (gauge by state), `watchpoint.cluster.quorum` (gauge),
`watchpoint.cluster.leases.owned` (gauge per node), `watchpoint.cluster.failover.duration`
(histogram, T9.02), `watchpoint.cluster.fence.rejections` (counter: partition writers fenced out). Readiness check
`cluster`: Degraded with reason `noQuorum` while isolated.

## 13. Tests

| Id | Test |
|---|---|
| CLU-U-001…008 | Membership: heartbeat writes, unreachable detection, roles, states, join token lifecycle, certificate issuance and secrets bundle (ECDH wrap) |
| CLU-U-009…012 | Quorum monitor: isolation after timeout, stop actions, read-only API banner, recovery |
| CLU-U-013…022 | Lease manager against embedded NATS: create, CAS take-over after expiry, renewal, release, token monotonic, skew allowance, watch, batch renewals, local deadline stop |
| CLU-U-023…028 | Fencing: CMD/IRT stale token rejection, PIP partition writer check and expected-last-subject-sequence, singleton DB fence |
| CLU-U-029…035 | Ownership events drive PIP worker host, IRT connection manager, singletons; M1 compatibility (single node owns all) |
| CLU-U-036…045 | Failover sequence: expiry detection, placement proposal, CAS race between two candidates, partition restore + replay, command reconciliation (not dispatched vs dispatched), connection restart with cursors |
| CLU-U-046…052 | Split brain: isolated node stops before expiry; returning stale owner fenced; connector kick tolerance |
| CLU-U-053…060 | Client reconnect lists; live stream resume after node loss; auth tokens valid on all nodes |
| CLU-U-061…068 | Placement: eligibility (roles, pins, OS, remote host affinity), scores, determinism, rebalance thresholds and move limits, no moves during floods |
| CLU-U-069…074 | Drain handover zero-gap order; undrain; remove node |
| CLU-U-079…080 | A file stored on one node gets to the others and nothing stays on the way; large files only when somebody asks |
| CLU-U-081 | Node with a foreign `Site:Id` (REG §4 R1 mismatch) stays not ready (reason `siteId`) and does not join |
| CLU-U-082 | R3 lane throughput measured (PIP §5.4): records/s per partition and over 64 partitions written to the test output; below 2,000/s per partition the atomic-batch path is required before T9.02 |
| CLU-U-083 | A lease KV answering conflicts while the node is isolated (no majority) does not keep or regain quorum: only committed writes count (T9.02c) |
| CLU-U-084 | A renewal conflict answered by an isolated leader does not adopt an uncommitted renewal nor stretch the local deadline (T9.02c) |
| CLU-U-085 | Nodes whose buckets open after the settle delay still split the partitions (T9.02e) |
| CLU-U-086 | The settle delay starts once the members were read, not at the first heartbeat (T9.02e) |
| CLU-U-087 | A start longer than the quorum timeout logs 3507, not 3502; a later loss logs 3502 (T9.02e) |
| CLU-U-088 | The takeover grace of a node that has just joined starts after its settle delay (T9.02e) |
| CLU-I-001 | 3-node cluster (2 nodes + witness containers) forms; streams R3 |
| CLU-I-002 | Leases distributed; partitions split across nodes |
| CLU-I-003 | Join a node with a token; certificate and secrets work: two whole hosts, `wpctl cluster join` with and without `--without-witness`, a half join does not start (T9.01b); neither of the two may be stopped, each with what it would do, and health says so for a drained one; that one drained and stopped, the first records an event, and restarted alone it does not start (#838; commands after that stop: #886) |
| CLU-I-004 | Witness down: cluster continues with 2 of 3 |
| CLU-I-005 | Clock skew > 2 s detected by HLT warning |
| CLU-I-006 | Lease store throughput: 5,000 leases renewed every 2 s |
| CLU-I-007 | Kill node A under load (simulator 2,000 devices, 200 events/s, 5 commands/s asked on node B) → failover < 30 s, every event in the log, again only one that came within 2 s before the end of A, every command sent once |
| CLU-I-008 | Network partition A ↔ {B, W} (cut route links; Toxiproxy not needed): A isolates, B takes over; heal: A rejoins without conflicts |
| CLU-I-009 | Partition between A and B only, witness reachable by both: single owner per lease |
| CLU-I-010 | Remote host follows its connection to the new owner: A dies with the connection → the host goes on on B, events and commands as in CLU-I-007 |
| CLU-I-011 | Alarm timers and escalations continue after failover: a start delay and an escalation of 35 s begin on A, A dies → each happens once on B, at its time |
| CLU-I-012 | Automation run waiting continues on the new owner |
| CLU-I-013 | Clients (desktop/web) reconnect and resume streams: a client of A goes to B with its sign-in → a snapshot, and with it every event of the log; a client of B sees every event too, without a new connection |
| CLU-I-014 | File stored on A readable on B after A dies |
| CLU-I-015 | 5 consecutive failovers back and forth with load: each < 30 s, events and commands as in CLU-I-007; the same leases, members and stream consumers as before. Runs every night ([TST §8.1](TST-test-infrastructure.md#81-test-shards-in-ci)) |
| CLU-I-016…020 | PostgreSQL HA with the chosen tool: primary kill → writes resume < 30 s; replication lag health; witness/monitor loss; backup/restore; Windows and Linux packaging smoke |
| CLU-I-021 | Two nodes open the same buckets at once: every request is answered; another configuration is updated (T9.02e) |

## 14. Tasks

| Task | Sections | Tests |
|---|---|---|
| T9.01 | §4–§6, §12 (`ILeaseGate` implementation, NATS cluster keys) | CLU-U-001…CLU-U-035 (028 deferred, §3; 007 without the certificate), CLU-U-081, CLU-U-082, CLU-I-001, 002, 004, 006 |
| T9.01b | §4 join: endpoint `POST /api/v1/cluster/join-tokens`, `wpctl cluster join`, node certificate issuance (SEC), secrets bundle delivery, licence `Standby`, route TLS and authorization | CLU-U-007 (certificate), CLU-I-003, CLU-I-005 |
| T9.02 | §7–§8; API §8.4 feed epoch; client node list (§10 endpoint, without drain exclusion) | CLU-U-036…CLU-U-060, CLU-I-008, 009 |
| T9.02c | §5, §8 quorum safety: conflicts are not proof of quorum; no adopting uncommitted renewals | CLU-U-083, CLU-U-084, CLU-I-008 (repeat) |
| T9.02e | §4, §6 start of a node: settle delay from the join, no quorum loss before a first quorum, buckets created first | CLU-U-085…CLU-U-088, CLU-I-021, CLU-I-002 and 004 (repeat) |
| T9.02b | §7 cross-node forwarding (ingest, command channel, partition invocations) | CLU-I-007, 010, 011, 012, 013, 015 |
| T9.03 | §9–§10; Object Store replicator | CLU-U-061…CLU-U-076, CLU-U-079, CLU-U-080, CLU-I-014 |
| T9.04 | §11 | Spike report, CLU-I-016…CLU-I-020 |
