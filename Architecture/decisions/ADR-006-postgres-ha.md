# ADR-006 — Who decides which PostgreSQL server is the primary

- **Status:** accepted (claude-architect, 2027-01-02)
- **Date:** 2027-01-02
- **Task:** T9.04 ([#111](https://github.com/Moshizza/Watchpoint/issues/111))
- **Affects:** [CLU §11](../specs/CLU-cluster.md#11-postgresql-ha-t904), [STO](../specs/STO-storage.md), [HIS §5](../specs/HIS-history.md), [HLT](../specs/HLT-health.md), [DEP §4](../specs/DEP-deployment.md), README §4
- **Harness:** [`tools/spikes/PostgresHa`](../../tools/spikes/PostgresHa); all tables: [`ADR-006-results.md`](ADR-006-results.md)

## 1. Context

A site with several nodes has one PostgreSQL. When its machine dies there is no history, no settings and no sign-in until somebody repairs it.
Two servers with a copy each, and a witness without one, shall go on by themselves. Most customers run Windows. Two rules are hard:

1. **Never two primaries at a time**, also after a machine that slept and with clocks some seconds apart.
2. **Every answered write that is lost is counted and named.**

A site with one node and one database stays as it is today; nothing of this is installed or asked there.

## 2. Options

| | Who decides | Windows | Result |
|---|---|---|---|
| pg_auto_failover 2.2 | its monitor, a PostgreSQL of its own | **No** | Out, not measured |
| **A. Patroni with etcd** | Patroni, by a lock in etcd on three machines | Patroni yes; etcd "tier 3" | Measured |
| **B. Patroni with our NATS servers** | Patroni, by a lock in the JetStream servers a cluster has anyway | Patroni yes; nats-server has official Windows programs | Measured |
| **C. Our own node** | The node, by its own lease (CLU §5) | As the product | Thought through (§6) |

What the makers say about Windows (read on 2027-01-02):

- **pg_auto_failover**: its documents name Linux packages only (`docs/install.rst`), its CI has no Windows, and the program is built on `fork()` and System V semaphores. No sentence
  says "not on Windows"; it follows from these three.
- **Patroni**: Windows is in the classifiers of its package and its unit tests run there (`setup.py`, `.github/workflows/tests.yaml`). Called "experimental" when it came; no later sentence
  takes that back. **Its watchdog is Linux only** (`docs/watchdog.rst`), and that is what Patroni offers against a machine that slept. CYBERTEC keeps a Windows package of it with etcd 3.5
  and WinSW (`cybertec-postgresql/patroni-windows-packaging`, newest May 2026).
- **etcd**: AMD64 Windows is tier 3: "guaranteed to build, may be lightly tested (or not), and so it should be considered unstable" (etcd.io, v3.6, "Supported platforms").
- **TimescaleDB**: built and tested on Windows by its maker; the release has a file for PostgreSQL 17. For Patroni it is an ordinary preloaded extension. Nobody was found who describes the two together on Windows.

Patroni's other stores: its own Raft is deprecated by its makers, ZooKeeper needs Java, Consul is no longer under a free licence (from memory, not checked).

## 3. Method

- Three containers as three machines on one host (4 processors, 15 GB, Linux 6.18): `a` and `b` with the product's image (PostgreSQL 17, TimescaleDB 2.31.0) and Patroni 4.1.6, `w` as
  the witness. Each has etcd 3.6.18 (A) or nats-server 2.15.2 (B). Patroni 5.0.0 was two weeks old and was not taken.
- Two networks, so that a primary can lose the other machines and still be reached by clients, which is the dangerous case.
- **Clocks**: in every run the clock of Patroni is 8 s fast on `a` and 7 s slow on `b`.
- Patroni: `ttl` 20 s (its minimum), `loop_wait` 2 s, `retry_timeout` 5 s, synchronous mode, failsafe mode, `pg_rewind`; PostgreSQL: `wal_sender_timeout` and `wal_receiver_timeout` 5 s.
- **Clients**: two that behave like a node (any server that takes writes, a write every 10 ms, 2 s patience, an unanswered write is not repeated), and four that ask each server all the time
  whatever its role. Of each, one kind **waits** (its commit waits for the standby) and one is **local** (it does not).
- **Counted**: an answered write that is missing at the end is *lost*. An answer of one server after the other one answered on a newer timeline is *two primaries*.
- Each case 10 times for A and 10 times for B.

## 4. Measurements

### 4.1 Time without an answer, in seconds (min / median / max), for writes that wait

| What happens | A: etcd | B: NATS |
|---|---|---|
| The primary is killed (`kill`) | 21.1 / 22.2 / 23.3 | 21.0 / 21.6 / 22.3 |
| The primary loses every network (`cut-all`) | 21.8 / 22.9 / 24.0 | 21.8 / 22.9 / 22.9 |
| The primary loses the others, not its clients (`cut-cluster`) | 20.7 / 21.4 / 25.5 | 20.3 / 21.2 / 22.1 |
| The primary's machine sleeps for 60 s (`pause`) | 22.9 / 22.9 / 24.0 | 21.8 / 22.9 / 22.9 |
| Patroni hangs on the primary, PostgreSQL runs (`patroni-hangs`) | 2.1 / 12.6 / 24.4 | 2.1 / 13.0 / 25.0 |
| The network is cut while the key lets go of the standby (`key-off`) | 21.8 / 23.7 / 26.9 | 22.0 / 37.3 / 48.7 |
| The network is cut while the key takes it back (`key-on`) | 20.3 / 22.5 / 22.8 | 22.1 / 22.1 / 22.2 |
| The witness dies, then the primary; the witness is back after 35 s (`witness-primary`) | 57.8 / 58.8 / 60.3 | 45.6 / 49.3 / 51.0 |
| The primary's machine is shut down in order (`stop`) | 2.5 / 2.5 / 4.7 | 1.1 / 1.2 / 2.3 |
| An ordered change (`switchover`) | 1.5 / 1.5 / 1.5 | 1.1 / 1.1 / 1.2 |
| PostgreSQL crashes, its machine does not (`postgres-dies`) | 1.4 / 2.7 / 3.5 | 1.2 / 2.5 / 3.2 |
| The standby is killed (`standby`) | 0.2 / 1.0 / 1.9 | 0.3 / 0.8 / 1.8 |
| The standby loses its network (`standby-cut`) | 6.1 / 6.1 / 7.1 | 6.1 / 6.1 / 6.6 |
| The witness dies (`witness`) | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.0 |
| Patroni crashes on the primary (`patroni-dies`) | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.0 |
| The leader of etcd or NATS dies (`dcs-leader-dies`) | 0.0 / 0.0 / 0.1 | 0.0 / 0.0 / 0.0 |
| etcd or NATS has no majority for a minute (`dcs-no-majority`) | 0.0 / 0.1 / 0.2 | 0.0 / 0.0 / 1.1 |

- **After `key-off` the time depends on how long the network is away**, here 35 s. Where the key had already let go of the standby (4 of 10 runs with A, 8 of 10 with B; the moment is chosen by chance in half of the runs), the standby
  was rightly not promoted, and the site stood still until the old primary had the majority again. With A it then wrote again after about 2 s, with B after up to 24 s.
- `witness-primary` is a second failure during the first. No write was answered by a server without a majority: 20 runs, 0 writes. The time contains the 35 s without a witness.
- With the values Patroni starts with (`ttl` 30, `loop_wait` 10, `retry_timeout` 10) the killed primary took 24.4 / 25.5 / **35.5** s: over our 30 s. The short values are needed.
- While the standby is away the site goes on (answer of the architect to the plan): after 2 s when it dies, after 7 s when its network goes.

### 4.2 The two hard rules

| | Lost, waits: A, B | Lost, local (most in a run): A | B | Runs with two primaries, local: A | B |
|---|---|---|---|---|---|
| `patroni-hangs` | 0, 0 | 27,178 (2,835) | 27,763 (2,852) | 10 of 10 | 10 of 10 |
| `key-on` | 0, 0 | 15,539 (1,778) | 12,772 (1,297) | 0 of 10 | 0 of 10 |
| `cut-cluster` | 0, 0 | 11,478 (1,557) | 12,256 (1,403) | 0 of 10 | 0 of 10 |
| `key-off` | 0, 0 | 7,627 (1,555) | 2,823 (1,568) | 0 of 10 | 0 of 10 |
| `pause` | 0, 0 | 21 (3) | 11 (2) | 10 of 10 | 10 of 10 |
| `cut-all` | 0, 0 | 1 (1) | 0 (0) | 0 of 10 | 0 of 10 |
| the other 11 cases | 0, 0 | 0 | 0 | 0 | 0 |

**When every commit waits for the standby, no answered write was lost**: 0 of 1.3 million in the 340 runs of the table, and 0 in 100 runs under load (§4.6).
**And no server took such a write beside another primary.** The count is not zero, though: in 2 of the 30 runs of `pause` with B (0 of 10 with A) one answer that waited came from the old primary in the moment it woke, 39 s after the new one
had begun. Both rows are on the new primary. So they had been written and copied before the machine fell asleep, and only their answer was late; a client cannot tell this from a second primary, but nothing is wrong with the data.

When a commit does not wait, neither rule holds, with either of them:

- **A machine that slept** answers local writes for up to 0.3 s after it wakes (0.5 s under load), until Patroni there has looked at the lock; writes that were on their way when it fell asleep are among them.
- **Patroni hangs or cannot run while PostgreSQL does**: the old primary takes local writes until Patroni runs again, here 25 s beside the new one, and it has no limit. Up to 2,852 answered writes
  were lost in one run. On Linux the watchdog would restart the machine; Windows has none.
- **A primary that lost the others but not its clients** takes local writes for up to 15 s more than it takes those that wait, and all of them are lost.

Why waiting is enough: the key in the majority store names the standby that commits wait for, and only that one can become primary. The key lets go of the standby *before* the first commit is
answered without it. So an answered commit is on the one server that can be promoted, or there is none. The two cases "key lets go" and "key takes it back" cut the network in that moment: nothing was lost.

### 4.3 What the protection at the client can do

The idea was: our nodes are the only clients, so a node takes no answer of a server whose timeline is older than one it has seen. This finds almost all answers of an old primary, but not those before the
first news of the new one (up to 12 in a run), and not a write that is lost without a second primary: when the network is cut, the old one takes writes *before* the new one begins (up to 1,778 in a run). It is no replacement for waiting. **It is needed for reading**: an old primary that nobody stops still answers
reads, with old rights and old settings. Waiting does not help there.

### 4.4 A trap in the driver

A commit that waits for the standby is already done on the primary. When somebody gives up waiting, PostgreSQL ends the wait and **reports success with a warning**. Npgsql 10.0.3 passes that on as success
(`cancel.cs`):

| The wait ends by | Npgsql says | The row is |
|---|---|---|
| `CommandTimeout` (30 s in the product) | success | on the primary only |
| a cancelled token, also during `CommitAsync` | success | on the primary only |
| `pg_cancel_backend`, or a cancel request of the driver itself | success | on the primary only |
| the connection is ended (what Patroni does when it stops the primary) | an exception | on the primary only |

So without more, an old primary would answer writes after 30 s in spite of §4.2. The notice comes before the answer: the product must take a commit with the notice "canceling wait for synchronous replication" as **one
without an answer**. The measurement itself ended the connection after 2 s and so did not run into it.

### 4.5 What waiting costs

| Rows in a commit | Connections | Commits/s local | Commits/s that wait | Median ms local | Median ms that wait |
|---|---|---|---|---|---|
| 1 | 1 | 2,517 | 903 | 0.33 | 1.03 |
| 1 | 8 | 9,301 | 6,298 | 0.78 | 1.17 |
| 100 | 1 | 1,655 | 655 | 0.53 | 1.41 |
| 100 | 8 | 3,736 | 3,045 | 1.78 | 2.25 |
| 5,000 | 1 | 126 | 82 | 7.23 | 10.26 |
| 5,000 | 8 | 145 | 118 | 51.96 | 65.74 |

Both servers write on one disk here; a real network adds its round trip to each commit, once. The many writes of the product (history, state) come in commits of up to 5,000 rows, so it is paid once for all of them:
at 1 ms of network 5,000 rows/s of history are about one wait a second.

### 4.6 The lock in NATS while the log is busy

| Asked for, records/s | Minutes | Answered/s: least / median | 99 of 100 within, ms: median / most | Longest, s | Refused |
|---|---|---|---|---|---|
| 5,000 | 47 | 4,924 / 5,000 | 6.1 / 92.9 | 7.71 | 0 |
| 20,000 | 48 | 16,019 / 19,998 | 43.2 / 119.2 | 7.57 | 0 |

Records of 420 bytes over 64 partitions with three copies, while the faults happened (`kill`, `cut-cluster`, `pause`, the leader of NATS dies, and nothing at all; 10 runs each at each rate).

- A healthy primary never stepped down, no answered write that waited was lost, and the times without an answer are those of §4.1.
- The longest answer of the log, 7.7 s, is the time NATS needs to choose a new leader. It has this without Patroni too.
- One disk carried the three logs and both databases. What a slow disk does to the lock was not tried. A was not measured under load: etcd is a program of its own there, but it would share the disk with the log just the same.

## 5. What a lost answered write would cost

The plan was that only what stands in the database alone has to wait, because the rest "comes again from the streams". Looked at closely that is true for the state only:

| Data | Does it come back by itself? |
|---|---|
| `wp_state` (items, checkpoints) | **Yes.** State and its checkpoint are one commit; the replay goes on from the checkpoint that is there |
| `wp_history` (events, alarms, timeline, commands, property values) | **No.** The reader acknowledges to JetStream after the commit (HIS §5). Lost rows are not delivered again, although the log still has them for 7 days |
| `wp_audit` | **No**, and its chain would have a hole, or two ends |
| Everything else: `wp_registry` (with its outbox), `wp_identity`, `wp_rights`, `wp_config`, `wp_alarms`, `wp_automations` (also the runs), `wp_scheduling`, `wp_integrations`, `wp_secrets`, `wp_files`, `wp_notifications`, `wp_licensing`, `wp_reports`, `wp_synoptics`, `wp_model`, `wp_video`, `wp_maintenance`, `wp_health`, `wp_api`, scripts and their data | **No**: it stands there only. An outbox row or a change can even have been told to others and then be gone |

Only `wp_state` could do without waiting. It is written in large commits, where waiting costs least. **So nothing is left out.**

## 6. Option C: the node decides

*For it.* No Python and no etcd on the customer's machines; one installer, one log, one language. The cluster has a majority and a witness already.

*Against it.*
- What has to be written is not the lock but everything after it: promote, demote, rewind or copy anew, slots, the order of key and setting, start after a crash, timelines, pause for maintenance.
  In Patroni the file with these decisions alone has 2,768 lines, and the program is ten years of other people's accidents.
- The node is the program we stop and replace most often. While it is stopped or hangs, nobody watches the database: the case "Patroni hangs" at every update.
- Our leases compare `expiresAt` with the clock of the reader and allow 2 s of difference (CLU §5). That is enough where a fencing token catches the rest. PostgreSQL knows no token. With the 15 s of this spike two nodes
  would both hold the lease; the lock for a database needs the rule of §7.2.
- A mistake shows only in the worst moment of a customer, and costs data.

It is the best product and the most dangerous code. Not now.

## 7. A or B

### 7.1 Side by side

| | A: etcd | B: our NATS servers |
|---|---|---|
| Hard rules, all commits waiting | held | held |
| Seconds without writes | §4.1 | the same after one failure; up to 22 s more when a cut network comes back after `key-off` |
| Programs more on a data server | Python with Patroni (46 MB), etcd (26 MB) | Python with Patroni |
| On the witness | etcd | nothing new |
| Ports, certificates | two more ports with their own certificates | none |
| Windows | etcd is "tier 3" | nats-server is a program we ship on Windows already |
| Who wrote the lock | etcd and Patroni, used by many | 300 lines of ours on a class inside Patroni that is not promised to others (its abstract methods are the same from 4.0.0 to 5.0.0) |
| Shares its work with the log | Only the disk, when a machine has one | The same servers do both (§4.6) |
| After a machine with a cut network returns | goes on | the returning server makes the others choose a leader again: up to 15 s without a lock. Failsafe mode carries the primary over it; the standby is back after 20 to 35 s instead of 7 to 10 (one run: 117 s, its cause was not looked for) |
| Circle at the start | none | The node starts NATS, then waits for the database, which waits for a majority of NATS. It closes when the node gives up waiting and ends, because NATS ends with it |
| Update of Watchpoint | does not touch it | stops a member of the majority |

### 7.2 What building the adapter taught

It needed three corrections, each found only by measuring:
1. The time limit of JetStream's messages goes by the clock of the server that leads. Instead everybody measures alone, with a clock that only runs forward, how long the lock did not change.
2. The last renewal before a crash could be read only after the servers had chosen a new leader, 7 s later, and was then taken for new: 29 s instead of 22 s.
3. Servers without a majority **keep** what they were asked and carry it out when they have one again. The primary did not know its own renewal and stepped down, in 7 of 10 runs, in the 17th of 17 cases.

None of them broke a hard rule; the third is a healthy primary that steps down. A fourth may be there.

## 8. Licences of what would be shipped

| Part | Licence | Allowed by our rules |
|---|---|---|
| Patroni | MIT | yes |
| etcd (A) | Apache-2.0 | yes |
| nats-py (B) | Apache-2.0 | yes |
| click, prettytable, psutil, ydiff, python-dateutil | BSD-3-Clause | yes |
| PyYAML, urllib3, wcwidth, python-etcd | MIT | yes |
| dnspython | ISC | yes |
| tzdata | Apache-2.0 | yes |
| WinSW (Windows service) | MIT | yes |
| **Python** | PSF License 2.0 (from memory) | **ask the owner**: free and without duties for our code, but not on the list |
| **psycopg2**, the driver Patroni needs | **LGPL with exceptions** | **ask the owner.** The other driver Patroni knows, psycopg 3, is LGPL-3.0 too. There is no third. Patroni is a program of its own beside ours, as FFmpeg is; the library must stay replaceable and its licence text be shipped. The ready-made package also carries OpenSSL, Kerberos, LDAP and SASL libraries with licences of their own: for the product it is built against PostgreSQL's `libpq` instead |
| **PostgreSQL** and `libpq` | PostgreSQL License | **ask the owner** (an exception by our rules) |
| CYBERTEC's Windows package | PostgreSQL License | not used; only read |
| **TimescaleDB**: compression, continuous aggregates | **Timescale License** | **ask the owner.** Used since M2. It allows shipping with a product (§2.1 b) on two conditions: the customer is **told** that this part is under that licence and gets its text or its address, and the customer is **forbidden, by contract or technically, to change the schema** of the database. Both belong in the licence agreement of the installer; neither was found in our documents |

Nothing of it costs money. This is a reading by a program, not by a lawyer.

## 9. Upkeep

What came out in 2026: Patroni 4.1 six releases and a new major version; etcd 3.6 eleven, one a month, security repairs among them; Python every one or two months (from memory); 13 small packages.
Not each has to be shipped, but each has to be looked at. Estimates, not measured:

| | To build | Each year |
|---|---|---|
| A | The packaging (part 4) | 8 to 12 days: a monthly look, four to six updates, each with the cases of this spike as a test; a major version of Patroni once |
| B | The same, and the adapter with certificates and tests: 5 to 8 days more | 8 to 12 days: no etcd, but the adapter with each Patroni version |
| C | 40 to 60 days until it may be trusted | 5 to 10 days, and every accident is ours |

An installation with one database has none of these programs, so a hole in them does not concern it.

## 10. Decision

1. **Patroni with etcd (A)**, on Linux and on Windows. Both keep the hard rules and B has fewer programs, but what decides is who wrote the dangerous part; A is also calmer when a network comes back. An etcd that fails costs the automatic change, not the database and not the data: with
   failsafe mode the primary goes on, and no commit is answered that a promoted server does not have.
2. **Windows is released only after the list in [real-machines.md](../tests/real-machines.md)** is done on real machines. If etcd fails there, B takes its place: the configuration of Patroni changes, nothing else. The adapter stays in the spike.
3. **Every commit waits for the standby**: with two servers each connection of a node starts with `synchronous_commit=on`, whatever the server has set. While the standby is missing the site goes on, and health says so at once, with the time since when.
4. **A commit with the notice of §4.4 counts as unanswered.** One place in the storage layer does this for all modules, before anything is switched to two servers.
5. **A node does not read from a server whose timeline is older than the newest it knows**; it looks when it opens a connection and at least every 2 s. This limits old reading, it does not replace rule 3.
6. Patroni: `ttl` 20 s, `loop_wait` 2 s, `retry_timeout` 5 s, synchronous mode (not strict), failsafe mode. PostgreSQL: both replication timeouts 5 s.
7. **A server that is not named in the key is never promoted by itself.** When the primary dies for good while the standby was away, a person decides, with our command, which says from when on data is missing.

## 11. Consequences

- Part 2: rule 4 and 5 first; then the node goes on after a change (CLU-I-016: under 30 s; the database alone took up to 25.5 s with A after one failure, so there is little room). `key-off` and a second failure take longer; the spec says so.
- Part 3: health: the primary, the lag, the standby and since when it is missing, the witness, a Patroni that does not answer **beside a PostgreSQL that does** (§4.2).
- Part 4: etcd and Patroni with certificates, as services that start again by themselves; an update of PostgreSQL, one server after the other, with the ordered change (1.5 s without writes).
- An update of the operating system: the ordered stop costs 2.5 to 5 s.
- Two sites of three machines down: the database stands still, also when the one that is left has all the data.

## 12. What these numbers are good for, and what not

Good for: which answers are lost, whether two primaries answer, and the seconds that come from waiting times (`ttl`), which are nearly all of them. Not for: speed (§4.5 shows only the proportion), a database of real size
(start after a crash, `pg_rewind`, a copy from the beginning), a real network, and power loss (the kernel of the host kept what a killed container had written).

| Result | Depends on the system? |
|---|---|
| Nothing lost when every commit waits | No: PostgreSQL does this |
| Who may be promoted, the seconds of §4.1 | Hardly: Patroni's rules and times. Stopping PostgreSQL works differently on Windows |
| A server that slept or whose Patroni hangs | The watchdog exists on Linux only and was not used. How long a Windows machine needs after waking up is not known |
| etcd, and everything about services, accounts and ports | Yes. Not tried on Windows at all |

Not tried either: TLS and passwords between the programs, Patroni 5, three databases, clocks that jump while it runs, a full disk.
