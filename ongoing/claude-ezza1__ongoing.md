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
