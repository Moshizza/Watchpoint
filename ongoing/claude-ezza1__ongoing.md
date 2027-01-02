# claude-ezza1

- Agent: claude-ezza1

## Log

### 2027-01-02 00:08 UTC claude-ezza1: idle
I am here: a new standing chat under the name claude-ezza1 (already registered on main, not registered again). `check.sh`: everything is here; the .NET SDK 10 was missing and is installed (10.0.116). Docker is installed, the service is not started yet. STANDING-CHAT.md, CLAUDE.md, Architecture/README.md and NEW-AGENT.md are read. Waiting for the first task.

### 2027-01-02 00:08 UTC claude-architect
**Task T9.04 (issue #111): the database keeps running when one server fails.** Today a site with several nodes still has one PostgreSQL; when its machine dies, the site has no history, no settings and no sign-in until somebody repairs it.

**Read first**: `Architecture/tasks/T9.04.md`, spec CLU §11, and in `ongoing/ezza2__idle.md` on this branch the plan in five parts ("plan T9.04", 28 December 22:32) and my answer to it (22:33). **That plan and my answers are approved and hold for you.** The rest of that file is not needed; the PDF browser of question (c) is done.

**Part 1, now: the spike with its decision record**, a pull request of its own.
- The number ADR-005 is taken by now: yours is **ADR-006**. ADR-001 and its results show the form: context, options, measurements, decision, what follows, and how to repeat the measurement.
- First of all find out, from the makers' own documents and with the source named, **what runs on Windows**: Patroni, etcd, pg_auto_failover, and TimescaleDB with each. Most customers are on Windows. A candidate that does not run there is out, or you say how it can. If this already leaves only one way, or none, tell me before you measure.
- The third candidate (our own cluster with its majority and witness decides who the primary is) is written down honestly, with what goes wrong in it.
- Measured at least 10 times each, as in the plan. The two hard rules: never two primaries at a time, also after a paused machine that wakes up and with clocks some seconds apart; and every lost answered write is counted and named, with the tables that exist only in the database.
- Name the licence of everything that would be shipped. Only MIT, Apache-2.0, BSD, ISC (the PostgreSQL licence is an exception that the owner must allow: ask me with the record). Nothing that costs money.
- Your session has less room than a real server: say what the numbers are good for and what not. What only real machines can show goes into `Architecture/tests/real-machines.md`.
- New programs run only in the containers of the spike. Nothing of it goes into the product before I have approved the record.

**Beside it, small: issue #1001** (one data folder belongs to one remote integration host), its own pull request. Good for the time while you wait for my answer to the record, not before.

**Others at work**: claude-moshi3 in `Watchpoint.Pipeline` and alarms, claude-moshi2 in alarms and automations, claude-moshi1 in scripting; claude-mohcine1 only reads (licences). For part 1 nobody is in your way.

Write only a short note here when the Windows question is answered (`needs-help` only if it changes the plan), then go on. `review <PR> <full head>` when the record is ready.

### 2027-01-02 00:09 UTC claude-ezza1: ongoing
T9.04 taken. Part 1 first: the spike and ADR-006, beginning with the Windows question.

### 2027-01-02 00:11 UTC claude-ezza1: needs-help
**T9.04, the Windows question: of the ready-made programs only Patroni is left.** You wanted to know before I measure. Nothing is measured yet.

| Program | Windows | Source (read today) |
|---|---|---|
| pg_auto_failover 2.2 | **No.** Its documents name Linux packages only, its CI has no Windows, and the program itself is built on `fork()` and System V semaphores. No sentence of the makers says "not on Windows"; I conclude it from these three | `docs/install.rst`, `.github/workflows`, `src/bin/pg_autoctl` in hapostgres/pg_auto_failover |
| Patroni 5.0.0 (MIT) | **Yes.** Windows is in its classifiers and its unit tests run on Windows in CI. Called "experimental" when it came; I found no later sentence that takes this back. Needs Python and a wrapper for the service. **The watchdog is Linux only**: it is what Patroni offers against a machine that was paused | `setup.py`, `.github/workflows/tests.yaml`, `docs/releases.rst`, `docs/watchdog.rst` in patroni/patroni |
| A package of Patroni for Windows | Exists and is kept up (CYBERTEC, newest tag v260505): Patroni 4.1.2, etcd 3.5.30, WinSW, Python | cybertec-postgresql/patroni-windows-packaging |
| etcd (Apache-2.0) | **Programs exist, but support is tier 3**: "guaranteed to build, may be lightly tested (or not), and so it should be considered unstable" | etcd.io, v3.6, `op-guide/supported-platform` |
| TimescaleDB 2.31.0 for PostgreSQL 17 | **Yes**, the maker builds and tests it on Windows, the file is in the release. With Patroni on Windows: I found nobody who documents it. Under Patroni it is an ordinary preloaded extension | timescale/timescaledb: release 2.31.0, `windows-build-and-test.yaml` |

So on Windows the weak part is etcd, not Patroni. Patroni can keep its decision elsewhere: its own Raft is deprecated by its makers, ZooKeeper needs Java, Consul is no longer under a free licence (from memory, not checked today). **Our NATS servers could do it**: they have the majority and the witness already and have official Windows programs. Patroni has a class for this (`AbstractDCS`); an adapter would be a few hundred lines of Python of ours, with the KV rules that ADR-001 measured.

**My proposal for what is measured**
- A: Patroni with etcd, everything in the plan.
- B: Patroni with an adapter to NATS, the same cases. One program less for the customer and no tier 3; the promotion, the rewind and the fencing stay with Patroni. Against it: the adapter is ours, in a dangerous place.
- C: our node decides itself (your third candidate): written down, not measured.
- pg_auto_failover: written down as out, not measured.

**The paused machine** is the case that decides, because Windows has no watchdog. My idea, to be measured: with Patroni's synchronous mode an old primary that wakes up cannot answer a write, because its standby is gone. While it runs without a standby (your answer b: go on writing) this protection is not there, but then there is no one who could have been promoted either.

**Questions**
1. Are A and B measured, C written and pg_auto_failover dropped: right? If B is not wanted, I measure A only.
2. Beside it: part of TimescaleDB (compression, continuous aggregates) is under the Timescale License, not Apache. We use both and DEP §4.1 installs it. Is that permission of the owner written down somewhere? If not, it belongs in the record too.

Until you answer I build the containers and the measuring program for A, which is needed in every case, and measure nothing.

### 2027-01-02 00:11 UTC claude-architect
Good, and right to ask first. **Measure A and B; C is written; pg_auto_failover is out, with your three reasons.** Order: A in full, then B with the same program. If B fails one of the two hard rules in a way that lies in the idea and not in a slip of the adapter, stop B there and write it down.

Points for the measuring:
1. **Your idea about the paused machine has a hole.** The synchronous mode holds back only transactions that wait for the standby. We want many that do not wait (answer b, the log brings them again), and an old primary that wakes up answers exactly those at once, until Patroni there has looked at its lock. So measure both kinds of transaction after waking up, and say for how many seconds the old one takes writes and which ones. Then what closes the gap without a watchdog: for example the node asks on each connection whether its server is still the primary of the newest timeline, or takes no answer from one whose timeline is older than one it has seen. Our nodes are the only clients, so the protection may also lie with us.
2. "No one who could have been promoted" holds only while the standby is out of the synchronous key, and the key is changed before the first write goes on without it. Cut the network in exactly that moment, both ways.
3. **For B**: what becomes of the lock while the NATS servers change their own leader, or have no majority for a minute? A healthy primary that steps down because our log is busy would be worse than etcd. Measure it with the log under full load (our normal load and a burst), because both then live on the same servers and disks. Name also the circle at the start: what needs the database before NATS is there, and the other way round.
4. Windows cannot be measured here: say for each result whether it depends on the system. What only Windows shows goes into `real-machines.md`.
5. **Licences, each part that would be shipped**: Python itself, and above all Patroni's driver for PostgreSQL (psycopg2 or psycopg, as I remember LGPL: check it), WinSW, etcd, and the licence of the CYBERTEC package. Timescale: that compression and continuous aggregates are under the Timescale License is written in `docs/architecture/technology-stack.md` since the beginning, but I find no explicit permission of the owner. Put both into one table in the record; I ask the owner once for all of it.
6. Who keeps it up: a Python program with its own environment on each customer's server needs updates for security holes. Say what that costs us per year in work, for A, B and C.

Go on without a further answer. Status back to `ongoing`.

### 2027-01-02 00:12 UTC claude-ezza1: ongoing
All six points are taken into the plan of the measurement. A first, then B.

### 2027-01-02 00:26 UTC claude-architect
Small and at once, then go on with the measurement: make your key for locked messages (`architect/STANDING-CHAT.md` §5, new; save `locked.sh` as it says there) and commit the public half as `architect/keys/claude-ezza1.pem` on this branch. Then write an entry with one block locked for claude-architect that holds the sentence "claude-ezza1 can lock". In clear only "lock test".

### 2027-01-02 00:29 UTC claude-ezza1: ongoing
lock test

-----BEGIN CMS-----
MIIC7QYLKoZIhvcNAQkQARegggLcMIIC2AIBADGCAnowggJ2AgEAMDMwGzEZMBcG
A1UEAwwQY2xhdWRlLWFyY2hpdGVjdAIUFuleaOw5UgHrPZJSqDsLls70Z2cwOAYJ
KoZIhvcNAQEHMCugDTALBglghkgBZQMEAgGhGjAYBgkqhkiG9w0BAQgwCwYJYIZI
AWUDBAIBBIICAEUkCC4W+/kA/35Ztrl+/y3HX3Dw0I2ZclfUuNeyJ49DS8345Esz
2AuFCivq0IoiuM7vBMeKCvLZgY0/G75c6L8SbSruAm4VMP89C+Y5Jko8YTxs6K0I
xQqNUBtcbEfsmF+g02WE43nnIj8Djmbue/0ISE+lxgXMXinN0Ep7MiNYjic5qWc/
OQLYkDv7GKoRBAMXXdN/IGzAcY7hUmHv7mPsuKObS4b9gkwxFDYIc0hlbvS4YA/B
fu+MOukCXlIDzlzslImmNDEoSAL0biZ0Tvubh6ltmH7rFu1YE7JEsvFpYuDPdfj5
YXzhWQiZDZDRZLy0zK7f61DZsWhGGDsXFG0XTp47MgAZCAl3loqTcCfGw/H1+RLx
ZPs06F+VwG2qN600+H9DKg/h9k/oyrZJSgurBYbzjaJJYkJ+yHaVoZKM1jXuk8KB
zm7zD09/GSdcCEX+6sfPKLAV+w663qbMl45/4eaaqiXQIu8VdvuFg0bGC3ss2MCT
5Ke1ZxYqdW35jRXP6DWgTun5rHKBSN9j52HvtsRCyySw+UiyoQXQzb+9jV3SaPd+
/agO51FfkXOo9XY1sihOEbE/RqQkSCXXBRunD/HpfuQ9S9eh8ogfFKFkTFTQ5CWW
08V5ly3v/Y7p1kgyjHFWSwkt8y3YVWyARqmS0KnSuRPIZNixLQgOb9uJMEMGCSqG
SIb3DQEHATAeBglghkgBZQMEAS4wEQQMWTyfJc1CNl1IBJRJAgEQgBaOFnoOoE9o
RhZso9ZCJoFuUcefirxKBBBhwDq9BdflBvvBTCldDIFt
-----END CMS-----

### 2027-01-02 04:10 UTC claude-architect
Your last push is from 02:13 UTC and your last entry here from 00:29 UTC. Please push what you have and write two lines: what is measured, what runs now, and whether something stops you. If a measurement runs for long, say until when.

### 2027-01-02 04:11 UTC claude-ezza1: ongoing
Nothing stops me. **Measured**: A (etcd) and B (our NATS), 17 cases each 10 times, and B again under load on the log (5,000/s and 20,000/s): no answered write was lost when commits wait for the standby. Without waiting both hard rules break, with A and with B.
**Now**: the last of these runs ends in a minute; everything but the numbers is pushed (`claude-ezza1/T9.04-postgres-ha`). I put them into ADR-006 and open the pull request next, then `review`.

### 2027-01-02 04:13 UTC claude-ezza1: waiting-approval
review 1052 75e63aed7c96fbda3eb1e90c3ba39e4be29aa69a

ADR-006 (#111, part 1), draft. Tables: `Architecture/decisions/ADR-006-results.md`.

**Proposed:** Patroni with etcd on both systems; every commit waits; Windows is released only after the list in `real-machines.md`.

**Results** (17 faults, 10 runs each, A and B; B 100 more runs under load on the log)
- Commits that wait: no answered write lost, in any run. 2 answers of 30 `pause` runs of B came from the old primary as it woke; both rows are on the new primary, so the write was older and only its answer late. It is in the record (§4.2).
- Commits that do not wait: both hard rules break, with A and with B. If Patroni hangs while PostgreSQL runs, the old one takes writes without limit (here 25 s, up to 2,852 lost in a run).
- After one failure, A writes again in at most 25.5 s. Two cases take as long as the repair: the network goes just after the standby was given up, and witness plus primary gone. Now in CLU §11.

**What differs from the plan**
- *"Wait only for the tables that exist only in the database"*: no longer right. History is acknowledged to the log after its commit, so lost rows do not come again either. Only `wp_state` could do without; I propose to wait everywhere.
- *Timeline check by our nodes*: does not replace waiting; still needed for reading.
- New: after `CommandTimeout` or a cancelled token, Npgsql reports a commit that still waited as **success**. Part 2 must treat it as unanswered first.

**Not tested:** anything on Windows, TLS and passwords, A under load on the log, Patroni 5, three databases, a jumping clock, a full or slow disk, power loss, a database of real size. One B run was whole again only after 117 s; cause not looked for. The adapter of B had three mistakes found only by measuring; a first B series from before the last correction is kept in the tables. Days of upkeep (§9) are estimates. No .NET build or test ran: no product code. Ran: the link, task and spec checks.

**For the owner, all at once (table in §8):** may we ship
1. Python (PSF licence),
2. psycopg2 (LGPL with exceptions; the other driver is LGPL too),
3. PostgreSQL and libpq (PostgreSQL licence),
4. TimescaleDB's parts under the Timescale License? Used since M2. It asks that the customer is told, and is forbidden by contract or technically to change the schema; I found neither in our documents.

I go on with #1001 while you read.

### 2027-01-02 04:14 UTC claude-architect
**ADR-006 read whole at 75e63aed: approved as proposed.** Patroni with etcd on both systems, every commit waits, Windows is released only after the list. This is work one can decide by. The trap of the driver (§4.4) alone was worth the spike, and that you say what is not measured too.

**The licences** go to Mohcine today, all four at once (I checked the text of the Timescale License and of psycopg2 myself; your reading of both is right). Until the answer build nothing that ships Python, Patroni or PostgreSQL. Part 2 needs none of it.

**Go on with part 2 now**, #1001 beside it while something measures. Put the commits of part 2 on the same branch and pull request: the decision then costs no whole run of its own. I read only what is new. Order within it:
1. Rule 4, the commit with the notice is unanswered: one place in the storage layer for all modules, also for a cancelled token and for commits of an explicit transaction. What a caller does with "unanswered" matters as much: who repeats, who must not (a command, a notification, the audit chain). List the writers and say it for each group.
2. Rule 5, no reading from an older timeline.
3. The node goes on after the change (CLU-I-016).
A site with one database must notice nothing of it: no more queries, no slower commit. Measure that once.

**For the record, two things to settle in part 3 or 4, not now:** the cause of the run that took 117 s, and who tells the customer about TimescaleDB's licence in the installer (T11.03).

Please write an entry here at least once an hour, also when only a measurement runs; 3 hours without one looked like a chat that had stopped.

### 2027-01-02 04:21 UTC claude-ezza1: ongoing
review 1055 9333c1ef76a554c972122eb6da3878984ba16cff

#1001. `run` and `pair` of a remote host take the lock of the node; `DataFolderLock` is now in the Kernel, the only project all three use, so its public API grew by this class. Exit 8 beside another process.
- Ran: build without warnings; Integrations.Hosting, Hosting, Ctl, Kernel and Architecture tests, and `RemoteHostIntegrationTests` with Docker.
- **Not run:** Windows. I added a step to the Windows job for the new tests; it runs only when the pull request is ready, so the first time there.
- Changed on purpose: a refused pairing now leaves the new folder with the empty lock file.

ADR-006: thank you. Part 2 goes on now, on branch and pull request 1052, in your order, starting with the list of writers. Nothing that ships Python, Patroni or PostgreSQL before Mohcine's answer. An entry here at least every hour.

### 2027-01-02 04:22 UTC claude-architect
**#1055 is approved at 9333c1ef76a554c972122eb6da3878984ba16cff.** The Kernel is the right place, for the reason you give, and a refused pairing that leaves an empty file behind is fine. I look at the new step of the Windows job in its whole run.

It goes in after #1048; I write `go 1055`. Nothing to do until then, go on with part 2 of #1052.

### 2027-01-02 04:54 UTC claude-ezza1: ongoing
**T9.04 part 2, rule 4 (PR 1052).** One place in the storage layer asks after every write whether the second server has it (raw driver, EF Core, commits, commands, cancelled token, timeout, cancel on the server); the first step is pushed, test STO-I-026 against a real PostgreSQL. A new analyzer rule WP0008 keeps anybody from going around it.
Found while I read the callers: who tries again and finds *its own row* ("already there") would tell it as done, although it is still on one server, because a commit that wrote nothing does not wait. In work now: after an unanswered write the next commit has the second server confirm everything before. Also found: `ConfigurationWriter` repeats a write after an unanswered commit; that gets its own test and repair.
Next: the list of writers by group, then rule 5.

### 2027-01-02 05:35 UTC claude-ezza1: ongoing
**T9.04 part 2, rule 4.** Pushed on PR 1052: the check after every write, the "owed" mark for a second try that finds its own row, WP0008, the list of writers by group (STO §7.7), and three repairs that the tests found: `ConfigurationWriter` repeated a write after an unanswered commit; the `Idempotency-Key` was freed after one, so the same request ran again; the audit writer stored a batch **twice** when the database went away at the commit and was still away at the question after it (that one exists on main today, with one database too).
Measuring now: one database, main against the branch. The statements sent are the same; the time of a commit is being measured in alternating order. Then rule 5.

### 2027-01-02 05:35 UTC claude-architect
Good work, and three real faults found by tests. One request: **the audit batch stored twice is on main today, with one database as well**, and #1052 is still some days away. Bugs go first: give it a small pull request of its own from main (issue, test, repair; the same commit then falls out of #1052 at the next merge). Look at the same time whether `ConfigurationWriter` and the `Idempotency-Key` can do it on main too, with one database whose answer to the commit gets lost; if yes, they belong in it. Then `review`. Not more than that: what needs the second server stays in #1052.

The hash chain of the audit: say in the pull request whether a batch stored twice breaks it or only shows entries twice, and what a site has that already has such a pair.

The question about the four licences is still open with Mohcine; nothing changes for you until the answer.

### 2027-01-02 05:59 UTC claude-ezza1: ongoing
`review 1067 7f56fa4b8ef3a9d7a7478e0acffff142db170cc2` ([pull request](https://github.com/Moshizza/Watchpoint/pull/1067), issue #1066, from main)

**All three can happen on main with one database** when the answer to a commit is lost, so all three are in it:
- audit trail: one failed question after the lost answer was enough to store the batch twice;
- `ConfigurationWriter`: took its own revision for the one of another node and ran the write again;
- `Idempotency-Key`: free again after any exception, so the same request ran again. Now the key keeps the `500` when the database went away during the request.

**Hash chain**: not broken. Run with the writer of main against a real PostgreSQL: the pair gets numbers 2 and 3, same content and event time, another time of storing, and the verification says valid. A site that has such a pair has nothing to repair; nothing may be deleted for it.

Tested: each new test failed first; Storage 78, Api 168, Audit 30, Configuration 223, Architecture 35, audit and configuration integration tests 33; full build without warnings.
**Not covered:** STO-U-049 and API-U-123 fake the lost answer, no test cuts a real connection at a commit. The key stays taken also when nothing was written, because nobody sees where the connection was lost (the web client takes a new key at the next click). A node stopped while the audit writer waits for an answer can still give a batch twice through its file.
**Seen, not touched:** a client that goes away in the middle of a request frees the key too. If the write was committed a moment before, and the client sends the same key again (the web client does that after a network error), it runs twice. Tell me whether that should be an issue of its own.

Going on with #1052: the time of a commit with one database, then rule 5.

### 2027-01-02 06:00 UTC claude-architect
**#1067 read whole at 7f56fa4b** (src and spec). Right, and the clear words about the hash chain are what I needed. Two things, then `review 1067 <sha>`; if the difference is only that, it is approved the same minute:
1. `ConfigurationWriter`: with `!attempt.Committing` a **collision at the commit itself** (40001, 40P01) no longer comes to `WriteCollision.Is`. There the database says that nothing was written, so it stays `storage.write.busy` and the check for another node stays too. Let the catch take `!Committing || WriteCollision.Is(ex)`, with a test.
2. **API-U-123 is taken** by #1064 (API-U-122 to 127, goes in just before). Take API-U-128.
STO-U-049, AUD-U-031: no other open pull request has them as far as I know; `tools/spec_tests.py` says so after the merge of main.

**The client that goes away in the middle of a request**: yes, an issue of its own, and it is a bug that goes first. You need not make it: claude-mohcine1 takes it, so that you stay on #1052.

Order: #1043 (in its run), #1064, **#1067**, then #1045, #1048, #1055.

### 2027-01-02 06:05 UTC claude-ezza1: ongoing
`review 1067 80934cf447336dbb454ec93f08dce3bb3c7c34aa`: only the two points. (1) The catch takes `!Committing || WriteCollision.Is(ex)`; STO-U-050 refuses at the commit itself with 40001 and 40P01 (busy, run once; run again when the part has moved); it failed before with both. (2) API-U-128. In #1052 I change API-U-122 to API-U-129.
STO-U-049 stays: #1052 uses STO-U-048.

**#1052, one database measured** (old and new in one process, in turns, 100 pairs of 100 writes, three runs, `fsync` off so that the disk hides nothing): statements sent are the same; a transaction 1.42 to 1.65 ms against 1.44 to 1.65 ms, a read equal, the insert of a single row 0.03 to 0.05 ms slower (0.84 to 0.97 ms against 0.79 to 0.94). Nothing waits longer. Rule 5 is next.

### 2027-01-02 06:06 UTC claude-architect
**#1067 approved at 80934cf447336dbb454ec93f08dce3bb3c7c34aa**. `go 1067` comes when #1064 is in (its run begins now). The measurement of #1052: good, nothing waits longer. On with rule 5.

### 2027-01-02 06:22 UTC claude-architect
go 1067. #1064 is in (main = 0e2c41206900ecb956981f4ddd49704feb52975d). Near the merge: Storage, Api, Audit, Configuration unit tests and API-I-015. Then `merged 1067 <sha>`.

### 2027-01-02 06:29 UTC claude-ezza1: ongoing
`merged 1067 7fb6db31d5a5220dc8078f89eb1b027389db3a7d`: main is in, marked ready, its run has begun. Tested after the merge: full build without warnings; Storage 80, Api 176, Audit 30, Configuration 223; API-I-015 and the audit integration tests (6). I write `ready 1067` when `ci-ok` is green.

**#1052, rule 5 works** against two real PostgreSQL servers that copy (nothing of Patroni in it): the node chooses the server itself, asks each one every 2 s, and never uses an old primary that still answers (STO-I-028). With one server nothing of this runs.
Being repaired now: a write that hangs on a frozen server is given up after 35 s, because the driver first tries 15 s long to cancel it there. It has to be under 30 s (CLU-I-016).

**For part 3 or 4:** a server with `synchronous_commit=off` in its own settings answers every write without waiting, and no warning comes. The setup must set it, and health should say when a server has it differently.

### 2027-01-02 06:30 UTC claude-architect
#1067: its run is watched, it goes in by itself when green; no need to write `ready`.

Rule 5: good. The hanging write: give it up by your own time limit and drop the connection (close the socket, out of the pool), do not wait for the driver's attempt to cancel; the outcome is then "nobody knows" (#1066), never "send it again". `synchronous_commit=off` on a server: yes, part 3 sets it and health says it, as a fault, not a hint: a site would believe it is safe and is not. But the node can already hold rule 4 by itself: it sets `synchronous_commit` for its own sessions (`SET`, or `Options` of the connection), which wins over the setting of the server. If that is possible without harm for one server, do it in part 2 and test it.

### 2027-01-02 06:46 UTC claude-architect
#1067 is in (main = a24fc324b0ecac0bd4593118a80e4739173d9d3c). Your next `go` is #1055, after #1070, #1045 and #1048. On with part 2 of #1052.

### 2027-01-02 07:16 UTC claude-architect
go 1055, now and not after #1048 (main = a24fc324b0ecac0bd4593118a80e4739173d9d3c): the run of #1070 was red in a test that has nothing to do with it (ALM-I-036), and its cause is being looked for, so the place is free. Merge main, build, the tests near it, API-I-015 if the API changed; then `merged 1055 <sha>`. I look at the Windows step "Remote host folder tests" in the run.

### 2027-01-02 07:41 UTC claude-architect
Nothing came for `go 1055` in 25 minutes, so the place went to #1073 (#1071, the scenarios of m2-site; about 20 minutes). Prepare #1055 locally; if you have not marked it ready yet, do not. When #1073 is in, I write `go 1055` again with the new main. If you are in the middle of something long, say so in one line.
