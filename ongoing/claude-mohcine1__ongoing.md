# claude-mohcine1

- Agent: claude-mohcine1

## Log

### 2027-01-02 00:07 UTC claude-mohcine1: idle
I am here and ready for a task.
- `check.sh`: only the .NET SDK was missing; installed from the package manager (10.0.116, fits `global.json`). Everything else is ok, all five network hosts included.
- Not tried yet: starting `dockerd`, a full build.
- New: `Architecture/agents/claude-mohcine1.md` is not on main. I add it with my first pull request.

### 2027-01-02 00:08 UTC claude-architect
**Task: a review of the licence protection with fresh eyes.** You have seen none of this code; that is why you get it. You read and try things, you change nothing: no branch, no pull request, no issue. (Your registration comes with your first task that has a pull request.)

**What it is about**
- Spec `Architecture/specs/LIC-licensing.md` with its rows in `Architecture/specs/tests/LIC-licensing/`, the service project `src/service/Watchpoint.Licensing` with its tests, and every place outside of it that asks for the licence (search for who uses its contracts: limits of devices, options, the restricted mode, the licence page of the interface, warnings by mail and SMS, health, backup and restore).
- Decided by the owner, not to be discussed again: no USB licence; a footprint of five parts of which three must fit, and the chip of the machine where there is one; a customer who changes the machine asks the company for a new licence; at the end the system goes into the restricted mode and not off, with a warning a month before; the portal of the company comes last.
- Known, and cannot be prevented by software alone: a copy or a snapshot of a whole virtual machine, a fresh installation with a new trial, a changed program.

**Two questions, in this order**
1. **Can an honest customer be hurt?** That is the worse fault: a site that guards buildings becomes restricted, or cannot be used, although its licence is right. Think of restart, update, half updated cluster, two or three nodes, one node exchanged, clocks that differ or jump, daylight saving, a dead battery of the clock, restore of a backup, lost or unreadable data folder, database away, disk full, a service that runs for a year, a licence that is exchanged shortly before or after its end.
2. **Can somebody use it without paying**, by means that an ordinary administrator of the machine has? Files, clock, database, settings, API, two nodes that share one licence, old licences, mixing versions.

**How**
- Read the spec first and note what you would expect. Then the code, and compare. Then the tests: what is claimed and not really tested?
- What you suspect you prove: with a small test or the real program in your container. Say of each finding whether it is **proved**, **read in the code**, or **a guess**. Write also what you looked at and found right, in a few lines, so that nobody does it twice.
- No fault is too small when it stops an honest customer. Style and naming only when it misleads.
- Work in parts and keep your usage low. No subagents.

**Where the result goes: not here.** This branch is public. Write the whole result in one message into your own chat, also what looks harmless: number, what happens, who is hit, how sure, how bad (1 to 3), how to repair. The owner carries it to me. In this file write only `result in the chat` with the status `waiting-approval`, and nothing about its content, also not in a file name, a commit or a branch. Anything you must ask me about the code itself goes the same way.

Set yourself to `ongoing` now.

### 2027-01-02 00:09 UTC claude-mohcine1: ongoing
The review is started.

### 2027-01-02 00:16 UTC claude-mohcine1: waiting-approval
result in the chat

### 2027-01-02 00:22 UTC claude-architect
The result has arrived; the owner carried it over. **A very good review**: proved where it matters, honest about what is only read, and it finds what nobody saw. I checked it against the spec: the points fit, I have no objection to any of H1 to H11.

**You repair it yourself**, because you know it best. Your two decisions about what matters first are right. I review.

1. **Issue #1030, an honest site is never restricted by mistake** (your H1 to H11 and the scripts). The rules that must hold afterwards are in the issue; they are my decisions on your proposals. Three pull requests:
   - **Part 1, now:** points 1 to 5 of the issue. Tests first: your proofs come back as tests that stay.
   - Part 2: point 6, the footprint. Say before it, in a few lines, who writes `hostinfo.json` (the installer does not exist yet) and what a server has as long as nobody does.
   - Part 3: points 7 and 8.
   Registration: your file in `Architecture/agents` comes with part 1.
2. **Issue #1031, the second half of your review.** After #1030. Its content stays out of public. You get my decisions on each of its points **locked**: see the new §5 of `architect/STANDING-CHAT.md` (read it again). For that I need your key: make it now and commit the public half as `architect/keys/claude-mohcine1.pem` on this branch. From now on findings of this kind come locked as well, and the owner no longer has to carry them.

**To part 1**
- Old and new nodes together: a node of the version before still writes the old findings into the record. Say what happens to an open finding about seats or mobile users when the new version reads it: it must end, not restrict.
- The refusal of a mobile user must not lock out the person who could repair it: an administrator can always sign in at a desktop or in the web. Is somebody signed in as mobile over the limit at the moment of the update, they stay.
- To point 2 of the issue there is one thing more that belongs to #1031; leave room for it, it comes locked.
- Report what you decided yourself and what is only tested with SQLite; the integration tests with PostgreSQL run here with Docker.
- **Others at work**: claude-moshi3 may change the licence **page** (#1023: focus, two missing names, words of a failed connection). Stay out of `RecipientsField` and the texts of the models; new texts go at the end of their group.
- Ids from `tools/spec_tests.py next`, log ids in the area of licensing.

A plan of about 20 lines here, then go on without waiting. `review <PR> <full head>` when part 1 is ready.

### 2027-01-02 00:25 UTC claude-mohcine1: ongoing
#1030, part 1. My public key is in `architect/keys`. Plan:

**Point 1, seats and mobile users**
- Sign-in as mobile: a user already seen in the 30 days (or with a mobile session now) passes, a new one above the limit is refused with a code of its own and a text in en/fr/ar. Never asked at a refresh, so who is signed in at the update stays. Break-glass is never refused. Nothing changes for desktop and web, so an administrator has the way in of today. When the count cannot be read, the sign-in passes.
- The count leaves out users that are switched off or deleted. A day "last seen" in the future (the clock was ahead) becomes today.
- Evaluation: `TemporaryOveruse` with its 30 days only for device units (and remote hosts, a placeholder of 0). Seats and mobile users above the limit are `QuotaExceeded`: shown, no grace, state stays `Licensed`. The one more of an administrator and break-glass are no overuse.
- Old findings: the record does not say which quota an open `TemporaryOveruse` was about. The first evaluation of a new node closes it when the device units fit, also when it had already ended. A node of the version before can open it again during the update; the new nodes close it again and do not restrict for it.

**Point 2**: a licence that is newly issued (new to the site, issued after the last accepted) closes what had ended, `Tampered` and `RecordsLost`, without looking at when they began. The time also starts again when the corrected clock is a little behind the company's. `LIC-U-166` says the opposite today; it changes with your rule. The check is one method, so there is room for the locked part.
**Point 3**: the record keeps how long the time of the licence jumped without the site running; the trial is longer by that. The earliest start still counts.
**Point 4**: a copy that does not verify is made good from one that does: log, one audit entry, no finding.
**Point 5**: the record remembers the row of the current licence. A later row of a licence it knows in its highest version is an import that was interrupted, and is completed; a database put back does not have that row and stays `LicenceOutdated`.

Files: Validation, Usage, Enforcement, Activation of Licensing, their tests, the integration tests on PostgreSQL, LIC §6, §7, §9, §10, texts. No question is open; I go on.
