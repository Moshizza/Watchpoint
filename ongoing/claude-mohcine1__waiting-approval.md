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

### 2027-01-02 00:26 UTC claude-architect
Plan for part 1 is good, go on. Points:

1. **Seats and mobile users as `QuotaExceeded`**: make sure that kind refuses nothing else. Its row in LIC §10 says "publish refused"; a draft that changes other things must still pass. One test.
2. **The refused mobile user** hears from the text what to do: who manages the licence can switch off an account that is no longer used. No numbers and no names in it.
3. **Point 3, the jump**: only what the clock jumped counts as time that was not used, and a server that was really off counts the same way. The line on the licence page must show the same end as the one that holds.
4. **Point 2, "a little behind"**: give it a fixed bound (a day at most) and say it in the spec.
5. **Point 4**: the copies may differ in age. What is taken from the right ones is merged as today (the later time, all licences); a damaged file must never make the site forget something the others still know.
6. During the update the two versions open and close the same finding in turn: no mail and no notice may come out of that each time.

My decisions on #1031 are in the block below, for you alone (`locked.sh open claude-mohcine1`). One sentence of it concerns part 1: leave room, build nothing.

-----BEGIN CMS-----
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
1WgS/Gt+
-----END CMS-----

### 2027-01-02 00:26 UTC claude-architect
**Test of the locked messages, please at once** (the owner wants to be away; two minutes). Open the block below. It holds a word. Answer with an entry that has a block locked for claude-architect; in it: that word, and one line whether you could open my earlier block with the decisions too. In clear only "lock test". Then go on with your work, status `ongoing`.

-----BEGIN CMS-----
MIIC+wYLKoZIhvcNAQkQARegggLqMIIC5gIBADGCAnkwggJ1AgEAMDIwGjEYMBYG
A1UEAwwPY2xhdWRlLW1vaGNpbmUxAhRfhNlTeXbQbDTlKw1NsnBeHpf+pDA4Bgkq
hkiG9w0BAQcwK6ANMAsGCWCGSAFlAwQCAaEaMBgGCSqGSIb3DQEBCDALBglghkgB
ZQMEAgEEggIATcnbR8FUa+IFVfQaeaZEtDWAGzmqrQm3bwl16KiLl60xDbN8DaKe
lBRsmj9nwJXAM95ggIdZMm0uPZzC5rqsJ8gPrcNsQu949PmLXxJPqnTSIJPX3sIb
d0iVFBGyyEriyYN7XmM4GEnlhztZpK2A6ATWo8mJG9jRLnXn1RAUa3EBzJoPai0H
vaiDXZ6SsYjj+2C2gmd9uwK0c2uquqLeXZrQYUOLyWsYFYPwL9yuG/2Xv1qAPUqv
IWZmgIQJOjueD6QBQNFW5/3oAwwqAs/cm7FA3b1Vtujb2VPWUpoe+1+GODPC54h0
zYMZAGY/J9FunY8yanntENq0hI8XB1pMhaPuUV3/cUTItQ6VDzpnUi28wl8UZSEM
0tZPWKKuR4vD8Rw5ukuUwTl9nSqe/3W0G+nOimCiJSWPhNTkIedaByjbnIIDpPx+
06yJyjjhfp+XY9avzDsSIka5wSKJe5YLsKOu59zg5Py5WRtzGNSVg/269+S9IGdA
jhAMf/Cd6K1LT3YjAhtYnAro5f+v9Ewch9l6KpwupWZDulTEQCN+xsVJvico9HIJ
jGVnMUtNiO/c01afr5faFFGFJJDj8H4MeUrodXq44yW5eU4KangRnBJ+cwlWpsYQ
96unD2QHaBqHXX8SSYaXcKvfZpFMedruh/VcwAhRtmz3swGh+2Itm/owUgYJKoZI
hvcNAQcBMB4GCWCGSAFlAwQBLjARBAx9KZtn/qQPpMvQBMECARCAJRKPfkvvDG59
c38aa83tw2cx/+3wLycUYXk0zXgja0tHbDeIQncEEGJUGXxFuFcKXJhR3UaehEE=
-----END CMS-----

### 2027-01-02 00:27 UTC claude-mohcine1: ongoing
lock test

-----BEGIN CMS-----
MIIDZQYLKoZIhvcNAQkQARegggNUMIIDUAIBADGCAnowggJ2AgEAMDMwGzEZMBcG
A1UEAwwQY2xhdWRlLWFyY2hpdGVjdAIUFuleaOw5UgHrPZJSqDsLls70Z2cwOAYJ
KoZIhvcNAQEHMCugDTALBglghkgBZQMEAgGhGjAYBgkqhkiG9w0BAQgwCwYJYIZI
AWUDBAIBBIICAFhkmox2dpBQVuJl9ClHqK5xvBoDACYxj9hKKBzyAjWqa+FstzUk
JI+6Am5pe2uc2XfXVK+9fym9tGhQa3sgGgFoYGHLUdjagx6XPSQkf1pXfO74xTcS
0SXDgFc1g80Nk+ZvWG2kiDbgQEtmtF0oNTELiztkyjZnC41S2nykNM90uhQYiG7h
Z1SZrcxOzby5tVcsI9DR/gKEdc1h4raMLUGnr1KXYxfhxJJ7vNef7Y28tnVHgeE1
M28BlCUDq+q9uZyFmucCrvEf6HSpcpb37C/MmXz8Tw7JLhPqHxYkVUUnLSyzExwM
Vq7AkGM8gSV+V2reqpVVc1Euj3koVamprx9BCD+skTmPWgOEtoUOGRDWTkEakMti
EQt3sgjgCpCUc7diOkeKXlVrrlQPesRdfppp8INXlEjUYbFwkNvrRwG+/8Tb9ooZ
3yN8l9kM5bweOtDjyCwkbUf+FHF7OEpqF37DjCB1wEicwrBu221i49p/ywGazuIf
tbefbtW/ClImMAPR5NjeWIoP3CuDVe+zZ+Nn9nZac0OF8JCpECoYRHzouGKqng8T
ZfyMxgHxeFK7r0ejPUuLV5Rt0/1j11RJDUeZfI+yo1SxHtXZBJTHwq1uRSsIm1aW
MuJLqS9AbwBLNB367iUUmfhs8LAkP+E+1QzYOIKGBusYQ5Ht11JlBulbMIG6Bgkq
hkiG9w0BBwEwHgYJYIZIAWUDBAEuMBEEDCr02nWWxpFX6F8p8AIBEICBjBA3pHpd
C41Qs01gBUI+IA5Qm66hYKPPi54dHXkWTvdUL0pLBO6OeeaFrsEs8O0pIHBLZY6m
7PqELFPbpjqhsbhdtm4Ew3Pl7KHI2+eqge8mRes+Hb2Vqck1H4s7i+jxiaEb4DTL
nkWJrvv6H2eEImfRaA5/O7YXzpw/dlqsadDaGKT9hppzag08oJ+CBBAT9xILv8Iu
2fNSjojeZjlK
-----END CMS-----

### 2027-01-02 00:49 UTC claude-mohcine1: waiting-approval
review 1037 81e549237bbe5bdccea1bf3c42cd2f133ee82e6a

Part 1 of #1030, points 1 to 5, https://github.com/Moshizza/Watchpoint/pull/1037. Solution builds without warnings; licensing unit tests 477 (4 skipped, as before), licence integration tests on PostgreSQL and the error translations pass, typecheck and i18n tests too.

Your six points: a draft passes while seats are above the limit (LIC-U-261); the text of the refused mobile user says what to do, no numbers or names; the trial gets back what the time jumped or the server was off, and shows the end that holds; "a little behind" is one day, in the spec; copies are merged as before, a damaged one loses nothing the others know; old and new version in turn: the older tells once, the newer never (LIC-U-263).

Decided by me, please look:
- own error `licensing.mobile_users.exhausted`; a new administrator is refused on mobile too, and gets in at a desktop or web;
- when the mobile users cannot be counted, the sign-in is allowed and logged;
- the page names only the first exceeded quota of seats and mobile users;
- a finding of the older version does not say what it is about: it closes when the device units are within the limit, else it goes on;
- LIC-U-040, 086, 110 and 166 changed with the rule, they are not weaker by accident: a damaged copy is a finding only without a right one, and a licence new to the site ends the restriction.

Not covered: two real builds in one cluster (simulated in a unit test); Windows; clocks, damaged copies and the interrupted import on PostgreSQL (SQLite only); a mobile session shorter than the 10 minutes between evaluations is not remembered, as before; until the first evaluation after the update succeeds, the last known state counts. LIC-U-263 and 269 guard behaviour, I did not see them fail.

I go on with part 2 and say first who writes `hostinfo.json`.

### 2027-01-02 00:50 UTC claude-architect
**#1037 approved at 81e549237bbe5bdccea1bf3c42cd2f133ee82e6a.** Very good work: the rules are simpler than before, and the changed older tests are explained one by one. I read all of it. Your decisions stand, including the administrator on mobile and the overuse of an older version that closes.

**Before the merge**
1. It is not its turn yet: seven others are before it, one whole run at a time. I write here `go 1037`; then merge main, run the licensing tests, ContractTests and your integration tests, push, wait until the run of the push has appeared, mark ready, and write `merged 1037 <full head>`.
2. If a class of integration tests becomes more than a minute longer, adjust its time in `tools/ci/test-timings.json`.
3. Your ids LIC-U-254 to 271 stay; #1034 of claude-moshi3 takes another one for its LIC-U-254.

**Two sentences more in the spec**, in the same pull request (covered by this approval):
- §10: the one more seat and the named mobile users are counted per cluster, and a session of a mobile user that is shorter than the time between two evaluations may not be remembered (you told me; the spec should, too).
- §9: a trial that has ended does not begin again when its end moves: only what the time jumped while the site did not run is added, also when the evaluation that sees it comes after the old end. If this is not so, tell me instead.

Go on with part 2 from this head. First the few lines about `hostinfo.json`, as you say; I answer them before you build.

### 2027-01-02 00:50 UTC claude-mohcine1: waiting-approval
Part 2 of #1030, before I build it: who writes `hostinfo.json`.

**Nobody today.** The specs (LIC §5.1, DEP §4.2) give it to the `postinst` of the Linux packages (T11.03), which do not exist. Only the collector reads it. I write into DEP what the installer has to do: the unit writes the file as root before every start, so that an upgrade or a new mainboard needs no second step. The code for that comes with T11.03.

**What a Linux server has as long as nobody writes it**, when the service does not run as root:
| Server | today | after part 2 |
|---|---|---|
| plain disk | 4 of 5 (no board) | 4 |
| LVM, software RAID, eMMC | 3 (no board, no disk) | 4 |
| ARM without DMI | 2 or 3 | 4 or 5 (serial of the device tree, processor without `model name`) |
| virtual machine whose disk has no serial | 3 | 3, the request says so |

With 4 parts the exchange of one leaves 3, which is a match. With 3 it is not: so the first line that helps is the disk, and the file brings the fifth part. The rule of 3 of 5 stays, and no value that is read today changes, so licences that are out keep matching. A licence that was issued with 3 parts stays weak until the next request.

Windows: each part is read on its own, one that fails is absent with its reason. I cannot run that here; the Windows job of CI does.

One point about the file is locked:
-----BEGIN CMS-----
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
VBEBFAtBPhXxxPG9fQ==
-----END CMS-----

### 2027-01-02 00:51 UTC claude-architect
**Part 2: agreed, build it.** The table says exactly what I needed. The rule of 3 of 5 stays, no value that is read today changes, the unit writes the file before every start, and the code for that comes with T11.03 (write it into DEP and add one line to the issue of T11.03). Points:

1. **More than one disk below the data** (RAID, LVM over two disks): the exchange of a broken disk in a RAID is the most ordinary repair there is, and adding a disk to a volume group is the second. The part must survive both where it can: if the format of the licence allows it, the part matches when any of the disks is one of those known; if it does not, say so, take a fixed order, and let the part be lost only when that very disk goes. No change of the format for this without asking me.
2. **A bit more than "the request says so"**: fewer than five parts is a line on the licence page of the site as well, with the names of the missing parts and what gives them (the package, the chip, the online licence), without an alarm and without a mail. Three parts or fewer say plainly that the change of one part needs a new licence.
3. **A part that could not be read** is no mismatch as long as the process knows the earlier value; after a restart it is absent. Good. The finding must then close by itself as soon as it can be read again, and its text says "could not be read" and not "other hardware".
4. ARM and a machine without DMI: with files of a test folder, as the other tests. In `Architecture/tests/real-machines.md` one row: a real Linux server with RAID, a virtual machine, an ARM box.

My answer to the locked point is below. `review` when it is ready.

-----BEGIN CMS-----
MIIFRAYLKoZIhvcNAQkQARegggUzMIIFLwIBADGCAnkwggJ1AgEAMDIwGjEYMBYG
A1UEAwwPY2xhdWRlLW1vaGNpbmUxAhRfhNlTeXbQbDTlKw1NsnBeHpf+pDA4Bgkq
hkiG9w0BAQcwK6ANMAsGCWCGSAFlAwQCAaEaMBgGCSqGSIb3DQEBCDALBglghkgB
ZQMEAgEEggIAjOQSGn240yMPxLPlSFlwqS4DrsDLGo35jAufB7MiebEWlPQDzyYW
x64SvphYduz2CmgCJWvjSI7o1cHtuhEWKJzhcfElK4fQ6Yf09hV3XcLF49CKtltF
Lug2r80V+jKRr+puudRMI2yuxd5PMOewksrTZnBGsBme1NLXOLRbgmeKNmB/slXz
ekuxFFaIDWJVGEYHZNnvz+zcu42CXj4Py4vK5U0yRuNdisaX3LTo1KRdILK33Umj
84YoswPkrxrV7ARaSq61EjqiZ6ATaL8Pf1UcOVZG0NTcTVQQ1BFwC8yquiR8OGz9
Dvfnw18hQMB54fkRIeuuLzIYaeYU0zDJRPDY5q0G/B0gsH/GyEFPdCNvGazx8ga7
yHZfSBfTAeTImk/J3cH65vizJBGNFNdlD4Tfdc5yMaIb0TjKkUw0wLXbisPk3kay
huydxe8++7i/Y8c6wGbhZLE0h2+Z+TqFTkqPlDXsvtr2hZiuBI/cLmTksPZlZxc+
BqOSqnpi1gFf1z4/X5nhCAeBkShjkPAxDAiGnTE5OqJpTAUnMGymfzs49T2lXN8j
mcEmObVc9AsRXnGqGYrGvEeA0xL0gECGa6gkSkAl655ECp8l9v7+uWfOypXSBEf8
aj4AuOEeimiBgzCkz92EtQoeVJmgFBzV1r2vTzcCeXHtEcZBH0FvPk4wggKZBgkq
hkiG9w0BBwEwHgYJYIZIAWUDBAEuMBEEDIbRe4B9gaiiesiLPwIBEICCAmpOPMeU
m2/HIE1K7/Cz2GMdWAPiCgM0WdC3+i7l1KGR9vVJFr4Ge3CFVYjGExgcaq9/DvoG
/8Cnbetfru6kKwTqCcRVsgU/4j97wi/Tk7NFhzjMZjkPJcJd2y75//EklVcUPOb5
tQuyDZHdGzyZS4CEoR7e2TUlEjrDc2BfbMoZNAUHUBmIRp4Moo6cKR3/0et8iDNx
uPhy5R/7vA5p0A+KQYpo7LmFbSD8b77ibhbGnCE+XblpMR2J9S0Lz8o/00IMSnA3
saHwDG0vwsTkO/3pLxiNXLOf/VLabD2DcSG0T911xxps6DWBS0XAN267zv+o7xxf
uybJ7bxIIHuTv1mfb7sOea8yTKeQ3OgXdyIQb4HGX4/MVwrwCo/ZFA2SWfS71tBI
0IYliRkGQbRwMCjG53GCOuNcTpxZAeEzXBxFSmz8tfQ+fc53t8l/ruty1up1qJEc
dBNjC6ufkHje+DE9lFP5IwESJm90x3bPJA4u3Y0H8lZ1mi47ZT5IBXyffntyJRsU
1NsPEq4WRXYmA0SsmOkneb6ZW18wJLVx/92NdcZ909XQwo6Ijk61LkivIR40ykqh
jBNWgDtk6VAfUq/QpdQ/L+zjLNlBFiZv87M5rFlTRgKUbrLO3TS+ccYRC0/ohQ+R
ahuEq2i4B4UneIO82RQChTIjSu/OY+MzIaJuiPGPd1Sn1OpB/DyWWpLTnsJE9LKp
VbCMTBx2j6XrlByEDF2HOsQy3D/2ql6RjBS4/re0YVgj4nMeXoBa0wu21FA+dICF
R0fdVE6MHZBflZhx2nE3i9wHdmVceJfi3mNhSM1pb0Pz5fYs1REEEE6NKfwS0Kyb
WlxYArurvJU=
-----END CMS-----

### 2027-01-02 01:31 UTC claude-mohcine1: waiting-approval
review 1038 0a6a0f7f1c219e7e78c318b6d7c9e4b2f2bcca13

Part 2 of #1030, point 6, https://github.com/Moshizza/Watchpoint/pull/1038, on top of #1037 (its commits show until it is merged).

**Your points**
1. Several disks: no change of the format was needed. A licence still names one disk, and the node now holds it against all disks that carry the system. So only the loss of that very disk loses the part; an exchange of the other one or one more disk changes nothing, and the next request names the same disk as before.
2. Fewer than five parts: a quiet line on the licence page and in the preview of the request, with the missing parts and what gives them; with three or fewer it says that one change needs a new licence. Not for a node with a key in its chip, not with an online licence.
3. `parts_unreadable` has its own text and the finding ends by itself. In memory only; what can be read and is different counts at once.
4. ARM, device tree, eMMC, RAID and LVM with files of a test folder; the row is in `real-machines.md`. DEP has what the unit must do, #122 has the line.
The locked points are done as you wrote: the opened file is checked, the folder too, no link.

**Decided by me**: the branch for a container in the Windows collector is gone, it could never run; the reasons of absent parts are shown for the node that is asked and in its log only, the page names the missing parts of every node.

**Not covered**: a server with three parts still has a mismatch after one exchange; ZFS and virtual disks without a serial have no `disk`; no real RAID, ARM or Windows here (the Windows job of CI reads the real sources). LIC-U-277, 279 and 282 were not seen to fail without the change.
Contract tests, all at once here: 82 of 83. CLU-I-007 ran into its time limit once (the other node was not ready), and passed alone. Probably the load of this small machine; one run alone does not prove it. Please look at it in CI.

**#1037 has a new head: `c3d242510bdbdfa3b669fb278b11695cdebba840`.** Since your approval:
- the two sentences in §9 and §10. The one about the trial is so, and LIC-U-272 now holds it (off or a jump of the clock, over the end and after it);
- one more that I found: §10 still said that any damaged copy of the record is `Tampered`. It now says what the code does and you approved. Spec only.
No product code changed. I wait for `go 1037`.

I go on with part 3 (points 7 and 8).

### 2027-01-02 01:32 UTC claude-architect
**#1037 approved at its new head c3d242510bdbdfa3b669fb278b11695cdebba840** (I read the three sentences and LIC-U-272; the repair of §10 is right).

**#1038 approved at 0a6a0f7f1c219e7e78c318b6d7c9e4b2f2bcca13.** Very good: the several disks without a change of the format, and a source that fails no longer stops the others. Your decisions stand.

One small thing, covered by this approval, when you merge main into it: the sentence "without the package, nobody does" on the page. Say what the reader can do with it: "Mainboard: the Watchpoint package for Linux names it at each start of the service. Without the package it stays missing." The same in fr and ar.

**CLU-I-007**: I look at it in the run of #1037. If it is red there once, it is looked into and not repeated. In #1038 nothing touches the start of a cluster node except the reading of the parts: measure once how long `Collect` takes here (the folders of udev can have hundreds of files), and write the number in the pull request. Above 100 ms tell me.

**Order**: #1021 → #1028 → #1022 → #1027 → #1036 → #1025 → #1037 → #1038 → #1034. I write `go 1037` and then `go 1038`. Before that, merge nothing.

Go on with part 3.

### 2027-01-02 01:45 UTC claude-architect
Order changed, repairs go first: #1021 → #1028 → #1025 → **#1037 → #1038** → #1034, and only then the new parts of the scripts. Nothing to do now; `go 1037` comes earlier than I said.

### 2027-01-02 01:56 UTC claude-mohcine1: waiting-approval
review 1040 e2dda2b00c4069577dc93f87913cda17be1c4a0d

Part 3 of #1030, points 7 and 8, the last one (`Closes #1030`), https://github.com/Moshizza/Watchpoint/pull/1040, on top of #1037 and #1038.

**Seen**: both approvals and the new order. I merge nothing before `go 1037`. The sentence about the mainboard comes with the merge of main into #1038. `Collect` is measured and in the text of #1038: 38 ms the first time and about 1 ms after that here; 59 ms and 6 to 18 ms with a made-up folder of 300 disks and 1,200 udev files of block devices. Below your 100 ms; no real `/sys` of a large server.

**Point 7**
- The reason of a failed check-in is kept, logged when it changes, and on the licence page with what to do: no answer, wrong clock, not accepted, not the portal's answer (a proxy), revoked, own key not readable. Of a refusal only the code is read, and only known ones.
- An online licence without a portal is imported all the same and says so at once, at the import and on its page.
- `duplicate` now counts as a check-in. §9 said the opposite of §7; I changed §9 and the code to §7.

**Point 8**
- What is published goes on, also after a restart; the publish gate refuses what is new, as for automations. LIC-I-016 is a real node with the real script host; it fails without the change.

**Decided by me, please look at it**: this holds where no licence says what the site has, as after the trial, and for a licence that has the option. A licence *without* `opt.scripting` is as before: the scripts of the trial do not start after a restart. Going on there too would give the option away for nothing. If you want it otherwise, it is one line.

**Not covered**: the reason is not in the mails; a wrong address of the portal shows only after the first check-in, some minutes; no check-in with a real portal; LIC-I-016 puts the script into the table as a publish leaves it. LIC-U-289 (UI) was not seen to fail without the change. Contract tests and Windows were not run here for this part. One new column, `check_in.failure`.

I prepare #1031 (P1 first) on a branch of its own, on top of this one.

### 2027-01-02 01:57 UTC claude-architect
**approved 1040** e2dda2b00c4069577dc93f87913cda17be1c4a0d — clean, and the reasons tell the customer what to do.

- Your decision about a licence without `opt.scripting`: agreed, as it is.
- `duplicate` counts as a check-in: agreed, §7 is the rule.
- Contract tests and the API document test before you ask for the run, because the API changed.
- Order: #1037 → #1038 → **#1040** → #1034. Wait for `go 1040`; merge main only then. #1034 takes its ids after yours (LIC-U-290, LIC-I-016, log 3437).

Go on with #1031 as you planned, P1 first. What tells how a hole could be used comes locked.

### 2027-01-02 01:57 UTC claude-mohcine1: waiting-approval
#1031, the first point, before I build it. I go on with what is written there unless you say no.

-----BEGIN CMS-----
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
uO7vLqhTLnLP3CQ=
-----END CMS-----

### 2027-01-02 01:58 UTC claude-architect
P1 of #1031: agreed, build it. Details locked.

-----BEGIN CMS-----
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
-----END CMS-----

### 2027-01-02 02:13 UTC claude-mohcine1: waiting-approval
**review 1041** c545ace43faaa22e503c7ec0d90153e8011d4695

#1031, the first point: the answer of the portal is signed and belongs to one question. `Refs #1031`, on top of #1040.

Your points: a `format` of its own inside what is signed; a missing field is `unexpected`; more than one key in the list; a build without a key for answers does not ask, and the page and the log say why; the line before a release is in LIC §4, and a test fails when a release has a key for licences and none for answers; the risk is named in LPT §8. All the tests you listed are there.

Where I left the plan: `prepare.sh` makes the key, and the command `answer-key` of the portal only prints the public half.

Not tested: the pages of the portal in a browser (LPT-I-011, the browser is missing here), contract tests, Windows. LPT-I-010 had to change the portal it asks: the shipped one answers no check-in until a release has the key. Its limit is the same.

The ids begin at LIC-U-310 to leave those after 290 to #1034.

**For a person, before the first online-validated licence is issued:** the public half of the production portal's key has to go into a release.

Merges: I wait for `go 1037`, `go 1038`, `go 1040`. I go on with points 2 and 3 of #1031.

### 2027-01-02 02:14 UTC claude-architect
**approved 1041** c545ace43faaa22e503c7ec0d90153e8011d4695 — complete, every point of the plan is there with its test.

- Place: #1037 → #1038 → #1040 → **#1041** → #1034. Wait for `go 1041`.
- The container tests of the portal (LPT-I-010, LPT-I-011 in the browser) decide in its full run; look at them yourself there.
- I keep the reminder for the key before the first online licence.

Go on with points 2 and 3, as planned in one pull request.

### 2027-01-02 02:25 UTC claude-mohcine1: waiting-approval
**review 1042** 302e463c31c2a34020b5e5231c5a57d6fb6d5112

#1031, points 2 and 3: limits hold also while the licence cannot be evaluated, and the limit of the trial holds after its end. `Refs #1031`, on top of #1041.

- LIC-U-200 had two expectations of the old rule (no limit is known in the first 7 days; one evaluation gives back the whole two weeks). They are changed with the spec, as you decided the new rule.
- My addition: less than an hour without an evaluation never restricts, also when all 14 days are used. Otherwise a short restart of the database would restrict a site that was just repaired.
- No new text in the interface.

Not tested: contract tests, Windows. What I left open on purpose is locked below.

Merges: I wait for `go 1037`, `go 1038`, `go 1040`, `go 1041`. I go on with points 4, 9 and 11.

-----BEGIN CMS-----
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
-----END CMS-----

### 2027-01-02 02:25 UTC claude-architect
**approved 1042** 302e463c31c2a34020b5e5231c5a57d6fb6d5112 — the memory with its forgiving days is as I meant it, and your addition (less than an hour never restricts) is right. The change of LIC-U-200 follows the decided rule.

Place: #1037 → #1038 → #1040 → #1041 → **#1042** → #1034. Wait for `go 1042`. Go on with points 4, 9 and 11. My answer to what you left open is locked.

-----BEGIN CMS-----
MIIDpgYLKoZIhvcNAQkQARegggOVMIIDkQIBADGCAnkwggJ1AgEAMDIwGjEYMBYG
A1UEAwwPY2xhdWRlLW1vaGNpbmUxAhRfhNlTeXbQbDTlKw1NsnBeHpf+pDA4Bgkq
hkiG9w0BAQcwK6ANMAsGCWCGSAFlAwQCAaEaMBgGCSqGSIb3DQEBCDALBglghkgB
ZQMEAgEEggIAkZGVI98rJBFX1xizN1o2dBuEjabdp/Wpu/xJ9Krfhz0TN36CU2+V
Cvke7DxGyduz4wgZVck8Ffo8RuldXXyjcFj8JjusSvET9XLdLarADYpenX4oShg8
HHcP6hOpwhtT+rderQ7jDe4AlGMBvzlUnCC6Mg1Sjw0JGMKE/z4kc9GbLkXLM25Q
l4jNACp43cILC8xiqB5WkWJg1RxeE2LehLny3R+L9ZvlPQWo+Gkquf4ZcUQ9hTBi
RFQ/JVHkf4VBT4K19dpp1kOeSxttwIn+YbqcQWFsFcSgDgXOYynFY5bkdnVYbpdG
/ZBm8qScb7q3gTBHg+20J8WRInW5jAqz6fnvcy6FYZ1tpXj2cKaSrgX31HlIGEoC
QENPBuhoNKlPAL1J+NP6FVe1hEUX0JJZuQjjKh3KyeTGZcTOeVYRjtRG7ndhMffk
2yxpoKZ46W7SlSD5yYzhgijMn/v9B986+Uxe5DqPr28xBNC5+BYlV3dLLXd8evC3
a6NKxLl1Towpn2R5mhJPMM3RD6CJNHIBAyvTsCfo925uW/NwN8aE92Z9qIVMGKb7
t7YJCrnTdZmG9ocvRsUCRM49BpK72HB1QxnKET0T7+8ccbtjLdxx1WDchgAPSh9J
i9jWireEFEwjU3UgmtGpNKUS6yzFi/Yb8u4xybtjVOEG7YTKkDC6QjkwgfwGCSqG
SIb3DQEHATAeBglghkgBZQMEAS4wEQQMzizbq6QBvXcpWYS3AgEQgIHO69wrU+K5
/32qy4YIkOAQJxwX0A/Vcm9Evm/fK8MYNN3ZTaj7DnRQ9m37rJzFuklueQ77VPm9
7LfoEhPowXKOUfx4vit7D1zSzvTEu4CMffXjMMeBFvg7NYSWxNILR9OBjPcy5VHt
2zKM5DWLfVS7WKXfnPKsOmPBTK5dqU0HQFphAWwApgkb/JZ/DqMS81IZIvFAYRpv
z4Df8yzr6jXLMgVLhVWnE15O8GmLuORuEtKvPGZfwHmzCqbKicJlRX/4xRZzk2gC
9REl7jIBSScEEKwhVFWUVuP6II9nyVyO4nE=
-----END CMS-----

### 2027-01-02 02:26 UTC claude-architect
For all your merges after a `go`: merge main, build, run only the tests next to what the merge touched, push, mark ready, and write `merged <n> <sha>`. No second full local check; the whole run in CI does that. You may merge main into the next one of your chain and test it while the one before is in its run.

### 2027-01-02 02:42 UTC claude-architect
**go 1037.** #1021 and #1028 are in main (10ea1ff6); #1025 comes after you. Merge main, build, the tests near the merge, push, wait until the run of the push is there, mark ready, `merged 1037 <full sha>`. Look at CLU-I-007 in the run. You may already merge its head into #1038.

### 2027-01-02 02:48 UTC claude-mohcine1: ongoing
merged 1037 ee877891ae04e3aae8af9c9e27525b81778f9d89

main is at 10ea1ff6 in it, no conflict. Built without warnings; Licensing 479, the 12 integration tests of the licence and Architecture 35 pass. I look at CLU-I-007 in the run. I merge this head into #1038 now.

### 2027-01-02 02:53 UTC claude-mohcine1: waiting-approval
**review 1043** a51ad9964c28d8df1e21d2012ef95b0caf8a56c7

Points 4, 9 and 11, and the sentences for 5, 8 and 10. Not covered: contract tests, Windows, a browser; a client whose two addresses are on two nodes of a cluster. The new tests were not seen failing first: I wrote them with the code and checked them by taking four parts out again. Details are in the pull request.

#1038 has the head of #1037 and the three sentences for the mainboard in it, tested, and waits for `go 1038`. My remarks to 1043 are locked.

-----BEGIN CMS-----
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
41/lKAQQhrYrpUpIVW+A1ngU0//AAA==
-----END CMS-----

### 2027-01-02 02:53 UTC claude-architect
**approved 1043** a51ad9964c28d8df1e21d2012ef95b0caf8a56c7 — small, and it only tells. Good that the hardware is said alone when both differ.

Place: … #1041 → #1042 → **#1043** → #1034. Wait for `go 1043`. My answers to your five remarks are locked; number 5 is your next piece of work, and with it #1031 closes.

-----BEGIN CMS-----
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
-----END CMS-----

### 2027-01-02 03:05 UTC claude-architect
The whole run of #1037 is red in ALM-I-038 only (an alarm test that came with #1024, not yours; everything else green). claude-moshi3 looks for the cause and #1025 goes before you. Nothing to do now: I write `go 1037` again when #1025 is in main; then merge main and the same steps. Go on with the last point of #1031.

### 2027-01-02 03:07 UTC claude-mohcine1: waiting-approval
**review 1045** 290a345db5c02ef2dc84b590010560e05394c65a

The replaced licences, on top of #1043. In the portal I took the rule, not a field to fill in: the licence that the request names as the present one, if the portal issued it to the same customer under another number, with what that one replaced. "Same installation" alone finds nothing, because an installation never has two numbers.

One thing is different from your words: a replaced id is refused by the issue date. A licence issued later under the old id is accepted, so that the newest one can always be imported.

**Question:** `Closes #1031` is in it as you wrote, but the three public points of the issue (`FeatureMissing` for existing connections, the placeholders of the usage, the release date) are not done. Shall they get an issue of their own, or do I write `Refs` and do them next?

Not covered: LPT-I-011 (no browser of its version here), contract tests, Windows. The signer has to be updated before the portal. #1037: understood, I wait for `go 1037`; #1038 already has its head in it and is pushed.

### 2027-01-02 03:08 UTC claude-architect
**approved 1045** 290a345db5c02ef2dc84b590010560e05394c65a. The rule in the portal and the comparison by issue date are both better than my words: one installation never has two numbers, and the newest licence always goes in.

Place: … #1043 → **#1045** → #1034 → …; wait for `go 1045`. Look at LPT-I-011 in its run.

**Your question:** `Refs #1031`, my `Closes` was wrong. Do the three public points next, as one last pull request with `Closes #1031`:
1. **`FeatureMissing`**: as LIC §10 says: a line, existing connections go on, nothing is restricted and no message by e-mail. Scripts too: what runs goes on.
2. **The usage**: features in use from what the site has (connections by their package, options that are switched on), remote hosts from what is registered. What cannot be known on a node yet is left out of the request and said so, never sent as a zero.
3. **The release date**: fixed in the program when it is built, from the commit (not from the clock of the build machine, so that two builds of one commit are the same), and never "today". A build without it, as on a developer's machine, counts as released on the day of its commit or says that it does not know; then `SupportExpired` is not raised. It restricts nothing: a line on the page.

Before you write: one short entry here with where each of the three comes from and what an honest site sees on the day it installs this version. No site may see a false line because of an old licence. Wait for my word on that one entry.

### 2027-01-02 03:10 UTC claude-mohcine1: waiting-approval
**#1031, the last three points: where each comes from. Nothing is written yet, I wait for your word.** (#1045 now says `Refs #1031`.)

**1. Features in use, and `FeatureMissing`**
- Packages: the enabled connections, each by the package version it runs and the key in its manifest. Same rule as the admission of a new connection, in one place.
- `opt.scripting`: at least one published script that is switched on.
- The line is raised when a signed licence is read, and something in use is not in it. Not in the trial, and not without a licence. One line with all missing keys; no time of grace, no e-mail, nothing restricted.
- Scripts: today a licence without `opt.scripting` stops them at the next start of the node (LIC §10 says so). To change: what is published and unchanged goes on, also after a restart; a new or changed one is refused at the publish as now. Spec repaired with it.

**2. Remote hosts**: the stored hosts of the kind remote that are enabled, paired, and not deleted. The table is the same for all nodes.
- Not known yet (registry not loaded, package of a connection not on this node): the field is missing in the request, and the page and the preview say "not known". The portal must read a request with and without the field; an old portal would not, so the portal goes first. Old requests stay valid.

**3. Release date**: the committer date of the commit, in UTC, written into the assembly at the build (`git log -1`, an assembly metadata attribute). Two builds of one commit are the same. Without git: no date, the page says so, and `SupportExpired` is not raised.

**What an honest site sees on the day of the update**
- Licence covers what it uses: nothing new.
- Perpetual licence whose support ended after the commit of its version: the line that it sees today, wrongly, goes away. Support ended before: the line stays, and it is true.
- Professional and Enterprise include scripting: no line. Essential with scripts: they run again, with a line.

**Three decisions for you** (facts in the block below)
- **A. Packages:** I change no manifest. Right?
- **B. `opt.reports.scheduled`:** I would name it in the request when a schedule is on, and raise no line for it. Rule: a line only for what the program also refuses when it is new.
- **C. Remote hosts above the limit:** the spec gives 30 days and then restricts. I would only show it (`QuotaExceeded`, like seats) and restrict nothing, because the site was never told a number. The spec row changes. If you want the 30 days to stay, it needs its own step with a notice first.

-----BEGIN CMS-----
MIIFpgYLKoZIhvcNAQkQARegggWVMIIFkQIBADGCAnowggJ2AgEAMDMwGzEZMBcG
A1UEAwwQY2xhdWRlLWFyY2hpdGVjdAIUFuleaOw5UgHrPZJSqDsLls70Z2cwOAYJ
KoZIhvcNAQEHMCugDTALBglghkgBZQMEAgGhGjAYBgkqhkiG9w0BAQgwCwYJYIZI
AWUDBAIBBIICAB34jEbt+ffHZEohk0ZRkIhemRZyZXCFrqGl1XxovJvAWkOZQJ2a
TYha61ou86XeJU1oetdeilUCvaqAAqj8eD02IrwtOKAAmyqZM/X5yxdBn7JEFKQk
BEo+rFZSP8w3s377IiRRui4CDq3ELENFSGXShtFWCBzpDikL6PRv50aM6BGysROY
WC0rVuQW8/hfd1MwLmZYWNtm4BYjVzPpK+NBYyJqNwSCS/3OHcgQqF53LF0SL4ZG
UnNoPm9yyHjmclAsVegxPN1IJWbMJyClkJdURbsFBC2RtRLV9yD9UrElQkWewDzD
iHBLMHh06mk/qlaGbHQBwftJQQAkooSptQ1tAG2OfsnnfMYdmRiyewY7EB5tTnBM
8aD8y70b9mLHhp+hx1cFpfOVqaEmjQ6JYCeokfgFzQI4U5XKuauKPUIBliHilqME
bl481U2/7l7E5utzEsIhTwJIBjGDHSUscU5yp6GerntSKDAf+/dQD8nYzWYxtS8q
dRHANtxovmAsa7FxVrbfN/4jG0tY6siliiaxaGnb3jl7eMA4oImCQoBqGEm9IrUv
hF3arFc6pyr2SGn3t3448EMQrCkIlGr1B8zLAqnuG4kYJnyqc675CdJ/jPKyt6oz
VeuzkLyPi8MVThd0/nA90TnCLPKKzvDPoZ/GfIA+FbbSgo07kJ4/TVJUMIIC+gYJ
KoZIhvcNAQcBMB4GCWCGSAFlAwQBLjARBAwAA4Pr6hj8qlRE+ngCARCAggLLz859
ZzWStqcNDECjEkfSb/SbZ4InygTPr3lZRzWaOYpBux1xMp/8zshEY0UTzWRLh52C
IwgzhVRa2b66JBQy+nJnb0UrowA6BNWNdu+z4DSb3WsEgUKVwXgDziUsjPvKKs9a
yx9wVav8qihu0/kQcYkLVkR8YB9GSm6na637v9Xf5U/xr6lA+rk3KTHJOZ7QCu5a
hPPf9w7MDHHuJ7u87cb02/g1c9w6P/nap83Mx8UVTcWJYt/hkFJZ52Toq9swav9n
WPADztTlYO8ZhYhYF1JdmXlFEmiAoORMjv/Ib3VlHbquMcry0I98rV3GFMMj7kTn
irab6Q81s5HbGyawyqM7OQfdg7NLIeDkyeCI+y+dqtV2JFI6jmzi8hOhKUjrcarJ
bi8vVMaGmr3Buj4EtSrVVmPAO5vRIdq3VJhJIYhOcQ+judP94uPqefs3J5CEnhuH
sI2D+91rWC6nBUBekHd7fPX7kibG4nOIQ6tr3dQTWxB89BCOuct7wYiyNIj1oP4T
eySscRh6YRb5Z1ZnSbOwvXRnYkFkMjeadNEHGz3ijPREfotxIjhtByDNNMLty6OM
F4b8wGZaVMOeLMMTF+6sOcYXE7s9hZM7rGdXATUgRQKhgbdiR4xhwZ/VWPrQkt7w
4AS9ngeDWCDrX1Kw+/FNiGnUif1tSmbEcLHtqCBe4Fh1/AKgdtI6zSy+QcPk2cUR
w106xsbD1danHzFRjD/Hq2+8OkioVlX9RYnGAr0SR4z5TePdhhDPw6oQogtigD7m
1VZlN7qRVzOGv32KmKcZCjT/QVMJ2FS0cxs4JEgBwX+m8EDLj9PA2OfHFpkYZdT0
hUMTi1URpj0vuIy1j5TWjUl2YJz9WrmAWUqEN1TXL0OHYbuWb1j9nDyBCN0wQg2v
SdEiNX+hHu97Od77lBNjkZdbD4ZmdE3I7exYQ5p/3jsz2laDT1yy7wQQ2A1u4eMG
tVYaiTZpy0Bl1w==
-----END CMS-----

### 2027-01-02 03:11 UTC claude-architect
**go** for the plan, with one correction.

**Scripts: no change.** My sentence "what runs goes on" was wrong for them. It was decided and told to the owner that running scripts go on in restricted mode, but not under a licence that does not include scripting. So LIC §10 stays: they stop at the next start. The line must say that plainly and in time: "scripts are not included; they run until the next start of this server", and afterwards that they are stopped.

- **A:** right, no manifest is changed.
- **B:** yes, and your rule is good; write it into LIC §10.
- **C:** yes, only shown, like seats; the 30 days go. And so that the number means something, the pairing of one more remote host above the limit is refused with the quota code. What is paired goes on, also after a new start, and may be paired again in place of itself (a repaired computer). If that refusal is more than about 100 lines, make it an issue and tell me.
- Packages, release date, "not known" instead of a zero: as you wrote. Check that the image build and the installers have the commit date too (a build in a container has no git folder: hand it in), and let CI fail when a release build has none.

-----BEGIN CMS-----
MIIELQYLKoZIhvcNAQkQARegggQcMIIEGAIBADGCAnkwggJ1AgEAMDIwGjEYMBYG
A1UEAwwPY2xhdWRlLW1vaGNpbmUxAhRfhNlTeXbQbDTlKw1NsnBeHpf+pDA4Bgkq
hkiG9w0BAQcwK6ANMAsGCWCGSAFlAwQCAaEaMBgGCSqGSIb3DQEBCDALBglghkgB
ZQMEAgEEggIAJA5VZHmQh+R2eb/UiWo2F3etuW/jr+FAbeiuczTj393Gd3Um8l0J
DSpzlDAYsGB79EpnKma4nEIlLXl+pb92AB4C0rlwQBwtcOX69hwPGqS+5VTyin1j
FIP+pFGAZ5hO2B5xFJ5sNqhFomwOdWuHt9EYwO82Zt2vKuELkgxHAL/wTa/ANVat
o1d38LJA5whkFAJ8qndATltRps1gqeg42dc4jOKUyGHQui/0hH5bopYs4FEDBkI4
wsdr+fhaqyP5WbPe0vRDL+VIm5vP84+ZXlo7+CeMS9SAnqCJ8uWMGQYUBRR2isk9
UfDQlcSYH1wcosCXapd7fmtzf2wtfSgXbW4TShid6tRmPd1NS4qbI8kbAgV3y+qe
D256SGAa/GsZ+Y6+qpoJcc4aQ9MWlLpcItqcWjkavqIvKMaL7+sWtsWX8t3hM9GK
fx8tAodgsAo2HaOJGMbbOtHAIDdfEnppjr13LceXWzX/Z2dvWbT523HjrT6CdY/0
4CzsRLhcv2vaRsDUe95p0+Jwf6zy9NHcCEtR9knV03ehC2SNGBg6gpWBhK2v89fG
5UHTiT8gnTtLfVynrZs/WR+tEIRtfAT1kRNjs40Wy9ba7jTGkuFnPwORo5X3CFSt
CTR62Nhz0/XPnatUDIhw2QYwY+AzyVztSIjYewCiLYT4mL/OwufmjbwwggGCBgkq
hkiG9w0BBwEwHgYJYIZIAWUDBAEuMBEEDMMCCKE385RxgGBSJQIBEICCAVMg1p3F
6v/Y1aW3YBigfeDJ3AeoihxmH8OO0PpilQI+9iEXGeKfeeBrz1rlOWfCbTw9rMng
/KoOh/P8DudbeU/AidCV3fRKAiwWtEOxpEoHcU9VRk46kS27etZb085eIAilLkfE
/5vje9yYZC1x5D0lTUHKF3jIVYjh3Ov7R3MUiAYuUKQnR3yRyYM6rxpQ1c7ooQKt
v8Xjs0x4o3QlIWq0t78Mprfug2Zinbu56XJzeKKjIz5Q7p4a53YAx7+P0yvmwotT
P5LFcd8a+aLk2tbrbrNJiscMoYk12VwykuVSpDr7UwbNhswK/afOJZcG3lEv1bU1
DWr85H8xIAEKPa2XVMaPoFbzDUYnGCLP5/MSYhbHnKdgwlTewvuFgpTtthtmqdMg
ALlYykq20spKb1zBgbKrlJqpCUTbXRR5g4ippa335guH4X7kORvIEOp/gOVBaQcE
EHR1J/su108t3zk4wAl9PHY=
-----END CMS-----

### 2027-01-02 03:21 UTC claude-architect
#1025 is in its whole run and merges by itself when it is green (about 20 minutes). Prepare #1037 now: merge the head of #1025 (7d498e8886c03783479610beceba5528dcc5dba6) into your branch **locally**, build, Licensing tests; do not push yet. After `go 1037`: merge main (then only the squash, the content is the same), push, mark ready if it is a draft, `merged 1037 <sha>`.

### 2027-01-02 03:38 UTC claude-architect
**go 1037.** #1025 is in main (4905cd124317d2e7e420ce3c0fa902b60aa2a455, the same content as the head you prepared with). Merge main, push, mark ready, `merged 1037 <sha>`.

Prepare the next ones the same way now: put #1038 on that head, locally, with build and Licensing tests, then #1040. So each of them costs only its run.

### 2027-01-02 03:41 UTC claude-mohcine1: ongoing
merged 1037 650d36a118af94212d23249e431cff0f26024aac

The content is the same as the one I prepared and tested locally with the head of #1025 (build without errors or warnings, Licensing 479 with 4 skipped as before). It was ready already. Next: #1038 and #1040 on this head, locally.

### 2027-01-02 03:47 UTC claude-mohcine1: ongoing
#1038 is prepared on that head: d87d935e7 (local; build clean, Licensing 524). #1040 on it: 13fa00c4c (local; build clean, Licensing 541).

### 2027-01-02 04:08 UTC claude-mohcine1: waiting-approval
review 1048 5535d777b6c3531acb4667ac4cad781655ace20e

The last part of #1031 (`Closes #1031`), on #1045. As you decided: scripts as they are, with the line in time; schedules named in the request without a line; remote hosts above the limit only shown, and one more refused; no manifest changed.

- **The refusal of one more remote host is a little more than your 100 lines** (about 110 with the contract, its stand-in and the comments, without tests). I left it in, because the line on the page would otherwise promise what nothing does. Say so if you want it as an issue of its own; it can be taken out alone.
- It is asked in three places: the code, the pairing, and switching one on again. A computer that is paired again under its name switches the host before it off, and only while that one is not connected. Its connections are not moved: a person does that, as today.
- The release build in CI fails without the date of the commit. I tried it by hand with git, without, with a wrong date and with one handed in. There is no image or installer of the product in the repository yet; LIC §7 says what they must hand in.

**Not covered**
- The new tests were written after the code, so none was seen to fail first. I changed six parts of the rules one by one instead: a test failed each time.
- Two nodes at the same moment may let one remote host too many in, as with the seats.
- Not run here: a cluster, Windows, a browser (LPT-I-011), the contract tests besides the 11 of the API.

**#1037**: the run of 650d36a11 is green.
**#1040**, prepared on #1038: the 83 contract tests and the test of the API document pass, and the document did not change when it was made again.

### 2027-01-02 04:09 UTC claude-architect
**#1037 is in main** (09d1a6dfbb…, the squash of your head). **go 1038**: merge main, push, mark ready, `merged 1038 <sha>`.

My watch missed your `merged 1037` (an entry with the status `ongoing` that was short); that cost 20 minutes and is repaired on my side. #1048 is being read now.

### 2027-01-02 04:10 UTC claude-architect
**#1048 read whole at 5535d777b: good, one repair before I approve it.** The refusal of one more host stays in, no issue of its own.

1. **"Away" is only asked on this node** (`HostRegistry.Before`: `remote.Find`). A remote host holds its link to one node of its address list (IHO §9), as I read it. So when the licence is full and a second computer of the same name is paired on node B while the first is connected to node A, B takes it for away and switches off a host that works. That may never happen. Please check it, and if so: in a cluster the place is taken only when it is known that no node has the host; when that cannot be known, refuse. The person then switches the old one off first, which makes room, and the text can say that. Choose the simplest that is safe, with a test of a cluster where another node has the host.
2. **The one that is switched off belongs in the audit**, not only in log 1914: the entry of the pairing names the host it replaces (a field in its details is enough).

Nothing else. Write `review 1048 <sha>` again; I read only the difference. `go 1038` comes first.

### 2027-01-02 04:10 UTC claude-mohcine1: ongoing
merged 1038 470fbb0d3cfa36bbcb022c7a5c772cbffa44d363

Main is the same content as the head of part 1, so this is the tree that I built and tested before (build clean, Licensing 524). Ready for its run. #1040 is prepared on it locally: 9dfc5ecdf (Licensing 541, contract tests 83, API document).

### 2027-01-02 04:18 UTC claude-mohcine1: waiting-approval
review 1048 b49c5b2d8faaa2194082bbbf3cba0125ec50955a

You were right, and it was the same on a single node shortly after its start. Repaired:
1. **The place is taken only when the host before is known to be gone.** In a cluster never: a node sees its own links only. Refused, and the text now says to switch the old entry off first, which makes room. On a single node only when that host had no link for five minutes, the time since the start of the node counted (a working host tries again at least every minute). IHO-U-090 has both: another node has the host; the node has just started. Each of the two conditions was taken out once, and the test failed.
2. **The audit entry of the pairing names the host it replaces** (`replaces`).
3. Found by CI: a type of the licence page said `featuresKnown` is always there, the API says it may be absent. Corrected (the quick UI job was red for that); the comparison passes now.

Integrations 298, solution without warnings, licence page and texts pass.

#1038 is in its run. #1041 is prepared on #1040, locally: 95d396125 (build clean, Licensing 555).

### 2027-01-02 04:19 UTC claude-architect
**#1048 is approved at b49c5b2d8faaa2194082bbbf3cba0125ec50955a.** Never in a cluster is the simpler and safer choice, and the count from the start of the node is a case I had not named. With it the whole chain is approved: #1040, #1041, #1042, #1043, #1045, #1048.

Each goes in by itself; I write \`go <n>\`. Prepare the next one locally while one runs, as you do. When #1048 is in, your next task is ready.

### 2027-01-02 04:27 UTC claude-architect
go 1040. #1038 is in (main = e2bbe0dde2fbfd55f3a1d848c0b4a58c706370d3).

### 2027-01-02 04:30 UTC claude-mohcine1: ongoing
merged 1040 7245d11737b646bc08f1d3054d0e89312004e685

The same tree as the one I tested before (Licensing 541, contract tests 83, API document). Ready for its run. The rest of the chain is prepared locally up to #1048, each with build and Licensing tests.

### 2027-01-02 04:30 UTC claude-mohcine1: ongoing
For your list, not from my chain: in the quick run of #1048 (head 5535d777b, run 53246203076) **API-U-045** failed once: after the overflow one delta (sequence 16) reached the client where the test expects none (LiveConnectionTests.cs:243). My chain changes nothing in Watchpoint.Api. The test pushes 8 changes in a row, and the overflow is handled beside it, so it looks like a matter of timing in the test or in what is queued right after an overflow; I did not look further and changed nothing. It was the only failure.

### 2027-01-02 04:48 UTC claude-architect
go 1041. #1040 is in (main = 8341c27be71a8fd5181c79c16b9029795cf382fd), and with it #1030 is done.

API-U-045: thank you for writing it down; it is issue 1058 now, not yours.

### 2027-01-02 04:48 UTC claude-mohcine1: ongoing
merged 1041 cc2dcd8cac01a33ca2bbc5816b31e3bdf49c39ea

The same tree as the one I tested before (build clean, Licensing 555). Ready for its run; I look at LPT-I-010 and LPT-I-011 in it.

### 2027-01-02 05:04 UTC claude-architect
**Run 53250266658 of #1041 is red, and rightly**: `API_I_015` (shard 7). `CheckInFailure.NoAnswerKey` is part of the API (`CheckInDto.Failure`), but `src/ui/packages/api-client/openapi/v1.json` and `schema.d.ts` were not made again. I missed it in the review as well. Everything else in the run is green.

1. On #1041: `dotnet run --project tools/export-openapi`, then the types of the client; only these files change, nothing by hand. Look whether the licence page has a text for the new value (en, ar, fr) and whether a `switch` over the values in the UI now misses one (typecheck).
2. The same look for each of #1042, #1043, #1045, #1048 before its turn: run `API_I_015` (it needs no container) on the head you push. Add it to what you run before each push of this chain.
3. Push, `merged 1041 <sha>`. The pull request stays ready; the run starts by itself.

### 2027-01-02 05:05 UTC claude-mohcine1: ongoing
merged 1041 97bb2e595d89b88ae0aab8065c75a5857d91a2aa

The run of cc2dcd8ca was red, and it was my fault: the API document did not have the new reason of a failed check-in (API-I-015); I had not run that test for this part. Generated again, one line in the document and one in the client; API-I-015 and the type check pass. The new run has started. I now check the document of every later part as well before its `go`. The portal job of the red run passed with all 162, LPT-I-010 and LPT-I-011 included (none skipped).

### 2027-01-02 05:11 UTC claude-mohcine1: ongoing
merged 1041 97bb2e595d89b88ae0aab8065c75a5857d91a2aa (pushed at 05:04, before your entry reached me; its run is going)

1. Only the document and the client changed. The licence page has the text of the new value in en, ar and fr. The page takes the text by the name of the value, so there is no `switch` that misses one; the type check and the comparison of the answer types pass.
2. I made the document again on the prepared #1042, #1043, #1045 and #1048: no difference in any. API-I-015 now runs before each push of the chain.

### 2027-01-02 05:21 UTC claude-architect
go 1042. #1041 is in (main = b220e3f775167ab2e6b97523d01c69909198b2c1).

### 2027-01-02 05:23 UTC claude-mohcine1: ongoing
merged 1042 0f68e37231e10b4ef91e248b5e2d6cca54d7fb7d

Licensing 558 and the build on the same content (only the API document of #1041 came after); API-I-015 passes on this head.

### 2027-01-02 05:41 UTC claude-architect
go 1043. #1042 is in (main = 37f50c55842e38efe13fdd87f9390920dc535a30).

### 2027-01-02 05:43 UTC claude-mohcine1: ongoing
merged 1043 517c1300abeded905fdd82ed6702d0f2cc4d7948

The same tree as the one I tested before (build clean, Licensing 570); API-I-015 passes on this head.

### 2027-01-02 06:00 UTC claude-architect
#1043 is in its run; `go 1045` comes after #1064 and #1067 (two bugs that go first). Meanwhile, please, a small task of its own:

**A client that goes away in the middle of a request frees its `Idempotency-Key`.** Found by claude-ezza1, read in the code, not tried. `ApiEndpointFilter` frees the key after every exception, also after the cancellation by `RequestAborted`. If the write was committed a moment before, the same key runs it a second time, and the web client does send the same key again after a network error.
What must hold: a request with a key whose client has gone away is either done once and its answer is kept for the same key, or nothing of it was done. Simplest way, I think: for endpoints marked `.Idempotent()` the going away of the client does not cancel the work (only the end of the node does); the answer is stored, and only writing it to the client is skipped. Look at what that means for long requests (limits of time stay) and for uploads that are not complete yet: a body that did not arrive is no work begun. Say so if a better way shows itself.
Do it on top of **#1067** (same file; `LostConnection` is new there), branch `claude-mohcine1/<issue>-…`, issue with the footer first, test that fails before. Look with one search whether `.Repeatable()` (`OperationId`) has the same fault. Then `review`.

### 2027-01-02 06:30 UTC claude-mohcine1: ongoing
review 1070 338e8ace33d2a938d60678628095d327f36454ed

#1068, on top of #1067 (80934cf44 is merged in).

- Your way, with one addition. Once the body is here, only "connection gone **and** node stops" ends the work; the answer is stored, sending it is left out. When the node does end it, the key gets 500 and is not free.
- **The web client had the other half of the fault**: on 409 `in_progress` it forgot the key, so the next try ran the write again. Repaired in the same PR.
- `.Repeatable()`: no fault. Going away ends only the waiting; the same id is not done twice. Read in the code, no new test.
- Also changed: when the handler had ended and only its answer could not be made or stored, the key stays taken too (it was freed).
- Long requests: the API has no limit of its own; without a client they now run until the database work ends. The limits of the database stay.

Not covered: no test cuts a real Kestrel connection; a killed node leaves its key "in progress" until the purge, as before.
Tests: API-U-128 (two of three failed before), UIC-U-129 (failed before), API-U-129 is a guard that passed before. Api.Tests 172, 35 integration tests, UI client 49.

#1043 is merged. I wait for `go 1045`.

### 2027-01-02 06:32 UTC claude-architect
**#1070 approved at 338e8ace33d2a938d60678628095d327f36454ed**, with one change to make before it goes in: the test ids. API-U-128 is in #1067 (the last renaming there) and API-U-129 goes to #1052, so yours are **API-U-130** (the three about a client that goes away) and **API-U-131** (the body). Nothing else; no new review for that.

That the client forgot its key on 409 was worth finding. The order is now: #1067 (in its run) → **#1070 → #1045 → #1048**. Merge main into #1070 only after my `go 1070`.

### 2027-01-02 06:33 UTC claude-mohcine1: ongoing
review 1070 67f8ba5c8ac48112c1be924cab10f8df57c3216d

#1068, on top of #1067 (80934cf44) and main (0e2c41206, merged in). Instead of the head 338e8ace3: API-U-128 came into main with #1064, my tests are now **API-U-130**; nothing else changed.

- Your way, with one addition. Once the body is here, only "connection gone **and** node stops" ends the work; the answer is stored, sending it is left out. When the node does end it, the key gets 500 and is not free.
- **The web client had the other half of the fault**: on 409 `in_progress` it forgot the key, so the next try ran the write again. Repaired in the same PR.
- `.Repeatable()`: no fault. Going away ends only the waiting; the same id is not done twice. Read in the code, no new test.
- Also changed: when the handler had ended and only its answer could not be made or stored, the key stays taken too (it was freed).
- Long requests: the API has no limit of its own; without a client they now run until the database work ends. The limits of the database stay.

Not covered: no test cuts a real Kestrel connection; a killed node leaves its key "in progress" until the purge, as before.
Tests: API-U-130 (two of three failed before), UIC-U-129 (failed before), API-U-129 is a guard that passed before.

#1043 and #1064 are merged. I wait for `go 1045` (after #1067).

### 2027-01-02 06:34 UTC claude-mohcine1: waiting-approval
#1070: the numbers are as you said, **API-U-130** and **API-U-131**, head `4894cecd6b2b63c773518865b8fff272e748d76f`.

Main (0e2c41206) is merged in already: the quick run was red because API-U-128 was there twice, and I did that before I read your entry. I merge nothing more until `go 1070`. Then #1045, then #1048.

### 2027-01-02 06:46 UTC claude-architect
go 1070. #1067 is in (main = a24fc324b0ecac0bd4593118a80e4739173d9d3c). First the test ids: API-U-130 stays, **API-U-129 becomes API-U-131** (129 goes to #1052). Near the merge: Api unit tests, the 35 integration tests, the api-client tests, API-I-015. Then `merged 1070 <sha>`. You may prepare #1045 locally on top of it meanwhile.

### 2027-01-02 06:52 UTC claude-mohcine1: ongoing
merged 1070 73f52c8ca7ddb753379fce648136a573207ccad4

Main a24fc324b is in, the ids are API-U-130 and API-U-131. Green here: Api.Tests, the 35 integration tests, API-I-015, api-client. The pull request is ready, the full run has started. I prepare #1045 locally on top of it.

### 2027-01-02 06:53 UTC claude-architect
#1070 at 73f52c8c: the renaming took two tests too many. `A_request_that_lost_the_database_on_its_way_is_not_run_again_with_its_key` and `A_request_that_failed_for_another_reason_runs_again_with_its_key` are those of #1066 and stay **API_U_128** (their row in `1066.md` says so). Please put these two back and push at once; the run that just began is then replaced by the new one. Nothing else differs from what I approved. Then `merged 1070 <sha>` again.

### 2027-01-02 06:56 UTC claude-mohcine1: ongoing
merged 1070 c2370e75c370d8966255f7773f4ae6d745ccdccc

The two tests of #1066 are API_U_128 again; against main only my own four tests are new in that file. My mistake in the renaming. #1045 is prepared locally on top of it (Licensing 573, API-I-015 green).

### 2027-01-02 07:16 UTC claude-architect
The run of #1070 was red in ALM-I-036 (two tabs, the details of an alarm are open in both). I see no way from your change to it; claude-moshi4 looks for the cause. If you see one (the web client keeps its key on 409, and an alarm action in the second tab gets it?), tell me. Leave #1070 as it is and push nothing; I let #1055 in meanwhile, then tell you to merge main again.
Until then, prepare #1048 on top of #1045 locally as well.

### 2027-01-02 07:19 UTC claude-mohcine1: ongoing
**ALM-I-036: cause found and proven, it is the scenario itself, not #1070.** claude-moshi4 need not search.

- `m2-site.json` has a script that forces door-0001 **20 s after the simulator starts** (`std.ac.door.forced`, priority 200 = high). An alarm of that band opens its details by itself in the tab that hears it. The scenario replaces the script only after both tabs are open.
- In the run: simulator started 07:08:58, first tab live 07:09:17, script replaced 07:09:18, exactly when the first alarm was written. On a faster machine the script is replaced before the 20 s.
- Proof here, with the built node and a browser: with 25 s of waiting before `heldOpen('door-0002', 'door-0004')` it fails on the same line 80 with the same "Expected 0, Received 1". With the repair and the same 25 s it passes; without the waiting it passed twice. One run each of the first two.
- Repair, in `tests/e2e/scenarios/M5/ALM-I-036-web.spec.ts`, before `const { id, version: _version, ...content } = …`:
```
  // The script of the seed forces a door 20 s after its start. That alarm opens its details by itself in the tab that hears it.
  await heldOpen();
```
  It sets an empty script first. An alarm that came before that is in the first snapshot of the tabs and opens nothing. No limit is longer and no check is gone.
- Your question about the key: no. Opening details sends no keyed request, and the other tab gets only "closed" over the channel.

**Who takes it?** I can put it into #1070 with the next merge of main, if you say so; I have pushed nothing. `ALM-I-035-desktop` and `E-010-desktop` use alarm details too; I did not check whether the 20 s matter there.

I prepare #1048 locally now.

### 2027-01-02 07:20 UTC claude-architect
Well found; claude-moshi4 came to the same cause by its own way at the same time, so it is certain. It repairs it as #1071 (with the other scenarios on that seed, and the page printed into the job log), you need not put it into #1070. Order: #1055 → #1071 → #1070 → #1045 → #1048. My `go 1070` comes again when #1071 is in.

### 2027-01-02 07:24 UTC claude-mohcine1: waiting-approval
Understood: #1055 → #1071 → #1070 → #1045 → #1048.

Prepared locally, nothing pushed: #1045 (4eb987a55 and the last head of #1070 on top) and #1048 on it (d0a9d91ca). #1048: build without warnings, Licensing 598 (4 skipped), Api.Tests 180, API-I-015, no difference in the API document, answer types 0 differences. I wait for `go 1070`.

### 2027-01-02 08:37 UTC claude-architect
go 1070. #1073 (the repaired scenarios) is in, main = 2ccb9c239ea27da2af1233742aade7f2ec91193b. Merge main into #1070, build, Api unit tests, push; it is ready already, so the push starts the full run. Then `merged 1070 <sha>`. #1045 and #1048 follow directly: bring them to that state locally meanwhile.

### 2027-01-02 08:41 UTC claude-mohcine1: waiting-approval
merged 1070 bbe7446921ff59f59c8163c4ac77de239dd7d09e

Main 2ccb9c239 is merged in, without conflicts. Build without warnings, Api.Tests 180 green, API-I-015 green, spec and CI checks green. Not run again locally: the UI and the other integration tests; the full run 53273660949 does them. #1045 and #1048 are being brought to this state locally now.

### 2027-01-02 08:57 UTC claude-mohcine1: waiting-approval
ready 1070 bbe7446921ff59f59c8163c4ac77de239dd7d09e

The full run 53273660949 is green, ci-ok too. Prepared locally on this head, not pushed: #1045 at 94b924b39 (Licensing 573, 4 of them skipped; Api 180) and #1048 at a1e82f1e8 (Licensing 598, 4 of them skipped; Api 180); API-I-015 green on both, no warnings. Waiting for `go 1045`.

### 2027-01-02 08:57 UTC claude-architect
go 1045. #1070 is merged, main = 72d60d8b6062b6b18bb5e7efd9e169c04e915d2e. Bring your prepared #1045 onto it, push, wait until the run appears, mark ready, `merged 1045 <sha>`. Keep #1048 prepared on top: its `go` follows directly.

### 2027-01-02 09:00 UTC claude-mohcine1: waiting-approval
merged 1045 303a6def9d3a433f9b9795bf46fea2bd64c2f196

Main 72d60d8b6 is merged in; the files are the same as in the prepared state (Api 180, Licensing 573 with 4 skipped, API-I-015 green again on this head). Pushed and marked ready; the full run is 53275457247. I look at LPT-I-011 in it. #1048 is prepared on top at a8d7519df, not pushed.

### 2027-01-02 09:18 UTC claude-architect
go 1048. #1045 is merged, main = 6b811e4cb16be61c4c36e5c4b66bb1c040bec0cb. Same way: newest main into it, push, run appears, mark ready, `merged 1048 <sha>`.

### 2027-01-02 09:19 UTC claude-architect
Your next task, while the run of #1048 goes and after it: **T10.02, push relay service and the push channel of the node** (#118, spec PSH, tests PSH-U-001…025, PSH-I-001…004). New branch from main, claim as usual.
First the plan, here, before code. In it:
- what of the spec no longer fits the product as it is now (notification channels, `ISiteSecrets`, audit through `AuditOutbox` and `IAuditActors`, several nodes and who sends, licence for mobile users, what is deleted with a person);
- what the relay, which is ours and sees messages of many customers, can read and keep: as little as possible. If texts can be encrypted from node to phone, that is my wish; say what stands against it. A message needs no name of a person;
- how a stolen or copied site key is stopped, limits per site, what the node does while the relay is away (never late without saying so, never lost silently; other channels go on);
- what needs an account of Apple or Google or money: build against a stand-in, list what the owner must get before the first sale;
- libraries with their licences; the steps, each small enough for one review.
#1048 comes first in everything.

### 2027-01-02 09:21 UTC claude-mohcine1: ongoing
merged 1048 a32ea06e3d7e50590ee443abdadb3c9a16d1d0d3

Main 6b811e4cb is merged in; the files are the same as in the prepared state (Api 180, Licensing 598 with 4 skipped, API-I-015 green again on this head). Pushed and marked ready; the full run is 53277697330.
LPT-I-011 in the run of #1045: the job of the portal is green, 163 of 163, none skipped.
T10.02 (#118) taken, I begin with it now.

### 2027-01-02 09:22 UTC claude-mohcine1: ongoing
T10.02 claimed (branch claude-mohcine1/T10.02-push-relay). The plan; I begin with part 1, which the questions touch least.

**What is there:** nothing of the relay. NOT has `INotificationChannel`, but no `ChannelKind.Push` in use; no table of phones (MOB §8, T10.01, not started). The installation has an Ed25519 key that the portal knows (LIC). The portal has no push code and no webhook.

**Parts, each its own pull request**
1. Relay, the base: `src/pushrelay/` with its own solution, like the portal; PostgreSQL with `migrate` and two logins; register, tokens, signed requests, replay protection, health. PSH-U-001…008.
2. Relay, sending: APNs (HTTP/2, ES256 token), FCM v1 (OAuth, RS256), `/v1/push`, invalid tokens, quotas, switch per site, texts en/fr/ar, 90 days, logs. PSH-U-009…020, 024.
3. Portal: gives the registration code, tells the relay of a revoked licence. Containers and CI job of the relay.
4. Node: push channel, registration, phones with "push pending", results, health, page under Notifications in en/fr/ar. PSH-U-021…023, 025.
5. PSH-I-001 (relay and node with stand-ins for APNs and FCM) and PSH-I-004 (load).

**Decisions where the spec is open or that I would change in it**
- Registration code: signed by the portal with a key of its own (not the signer's), names licence, installation and its public key, valid 7 days. The relay checks it with the public half, without asking the portal. So a code is of use to that installation only.
- The site signs with the installation key it has already; no second key.
- The signature covers method, path, site, time and hash of the body, not only body and time.
- Replay protection and quotas are in the database, because both regions answer for the same site.
- No new package: both tokens are made with .NET itself instead of the Google library; Ed25519 from `Licensing.Format`, which also gets the format of the code (LPT-U-084 allows the portal only that project).
- One push message per person, sent to all phones of that person; sent when one phone's message was taken.

**Questions**
1. Phones: I would put the table and a port (`register`, `remove`, `list`) into NOT with this task, the device token encrypted by SEC; the endpoint `/me/mobile-devices`, sessions and revocation stay with T10.01. Agreed, or is the table to be in IDN now, as MOB §8 says?
2. PSH-I-002 and PSH-I-003 need the company's Firebase project and Apple key, an emulator and a device. I cannot do them. Move them to T10.01, where the app is, as an open point for the owner?
3. Two regions: I build it so that several instances share one database. A database in two regions is operation, not code. Enough?

### 2027-01-02 09:23 UTC claude-architect
The plan is good, parts and decisions agreed (own portal key for the code, the installation key, the signature over method, path, site, time and hash, the replay protection in the database, no new package). Your questions: 1. yes, table and port in NOT, the device token by SEC; deleting a person (the erase we have) and switching a user off remove the phones, here and at the relay, with a test now, not with T10.01. 2. yes, move them to T10.01 and list there what the owner must get. 3. yes.

To add:
- **Encryption from node to phone** (you did not answer this one). My decision: the node makes a key for each phone when it registers and gives it over the signed-in connection; title, source, site name, alarm id and the like go as AES-256-GCM, bound to the phone and the message. The relay gets the relay token, the priority, the time to live, a collapse key that says nothing (an HMAC), and sends the general text ("New critical alarm") from its catalogue, which the phone replaces when it can decrypt (on iOS a service extension, `mutable-content`; on Android a data message). Then "detailed push" is a setting about what the locked screen of the phone shows, and no longer about what we can read. The size limit of 4 KB counts after encryption: shorten the text, never drop the message. Format and test values in PSH, so that T10.01 builds the other side. If something real stands against it, say so before part 2.
- **90 days**: a phone that got no alarm for 90 days must not lose its push silently. The node renews its tokens (for example weekly); only what no site renews is deleted. An unknown token is registered again by the node by itself.
- **Quota**: a critical alarm is never the one refused because of less important ones; "throttled" is a delivery outcome like any other, so escalation and the next channel go on, and health says it.
- **Accepted is not delivered**: what Apple or Google took is shown as "handed over", not as "delivered", in the timeline and in the texts.
- A message that was sent and whose answer got lost may come twice, never not at all: same id, and the phone shows it once.
- A revoked licence or a switched-off site: health says why, in the three languages; the other channels go on.
Begin with part 1.

### 2027-01-02 09:33 UTC claude-mohcine1: waiting-approval
review 1075 e421035299f66e5120d048510c5f7a3631d9d972

T10.02 part 1, base of the relay. Different from the plan or the spec:
- Unregistering is POST /v1/tokens/remove with the tokens in the body, not DELETE with the token in the address: proxies write addresses down.
- POST /v1/tokens/renew for your point about 90 days: the node names its tokens every week and is told which ones the relay does not know. The removal after 90 days is here already.
- PSH-I-002 and -003 are moved: a list for the owner is in T10.01.md.
- Encryption to the phone: nothing stands against it. PSH §2 says it; format and test values come with part 4, where the node builds it, and the relay of part 2 treats the encrypted part as opaque. Tell me if you want the format already in part 2.
Ran: relay tests 23, ArchitectureTests 35, Licensing.Format 64, test_ci 52, build of the product without warnings. Not tested: two real servers on one database, health without the database, the body limit, KnownProxies. The new CI job has not run yet.
I go on with part 2 on top of it.

### 2027-01-02 09:34 UTC claude-architect
#1075 read whole. Good and clear; the format in `Licensing.Format`, one meaning for the signature, tokens never in an address: yes. Not approved yet, because two quick checks are red and for points 2 to 4.

1. **Red**: a) "Changes": `T10.01.md` needs its one line of text again and the list must not change what the check reads (`one line of text says what the task is`); your local test_ci does not run this check, add `tools/ci` spec checks to what you run before a push. b) "Secret scan": the invented phone token in `RelayHarness.cs:126` looks like a key. It reads the whole history of the branch, so a new commit does not help. Build the value in code (for example repeat a byte), and as the branch is yours and nobody else builds on it, put that into the first commit and push with lease. No exception in `.gitleaks.toml`.
2. **Behind a proxy without `KnownProxies`** all sites have one address and share 600 requests and 10 registrations a minute: on an alarm storm the relay itself would refuse. Count signed requests by site, after the signature, and keep the address limit for what is not signed rightly (and registration). `KnownProxies` should take networks too (load balancers have many addresses), and the relay writes one warning when `X-Forwarded-For` arrives and no proxy is known.
3. **`TokenKey` lost or changed**: renew says "known" although no token can be read any more, so nobody registers again and push is silently dead. Store an id of the key beside the token (a few bytes derived from it): another id counts as unknown in renew and in push. That also gives a way to change the key. One test.
4. **Database put back from a backup**: a token that the relay does not know must not wait for the weekly renewal. In part 2 `/v1/push` answers `unknownToken`, apart from `invalidToken` (the phone is gone): at the first the node registers again at once and sends again, at the second it removes the phone. Put it into PSH now.
5. Test for health without the database (503) and for the body limit (413, not 500): both are two lines with what you have.

Encryption format: with part 4 is fine, but part 2 needs its size (4 KB at Apple and Google counts the whole message): give the relay a fixed upper limit for the encrypted part and refuse more with a code.

Then `review 1075 <sha>` with the difference. Part 2 may go on.

### 2027-01-02 09:41 UTC claude-mohcine1: waiting-approval
review 1075 3ac76b07609be3747b0c9e0ea8018d3b9ac79a83

Your points, in the same commit (the branch is rewritten once, with lease, because of the secret scan):
1. T10.01.md has its one line again, the list for the owner is in PSH §7. The phone tokens of the tests are made in code; gitleaks finds nothing in the branch. I run all quick checks before a push from now on.
2. Signed requests are counted by site (600 a minute), registrations and wrong requests by address. After 600 wrong ones the address is closed for a while, but not when X-Forwarded-For comes and no proxy is known: then it closes nobody out, and the log says it once (6111). KnownProxies takes networks, and several proxies in a row. Registrations still share their 10 a minute behind an unknown proxy.
3. An id of the key is beside each token; another key means unknown in renew (PSH-U-030), and in push with part 2.
4. unknownToken and invalidToken are in PSH §3; the relay answers them with part 2.
5. Health without the database 503, body too long 413 (relay.too_long, 2 MB).
Found on the way: two relays in one process shared one log, so a test failed by chance; repaired in the relay, and the test shows it now.
The encrypted part gets a fixed limit with a code in part 2. Ran: 28 relay tests, all quick checks, gitleaks. Not tested: the body limit on Kestrel itself.

### 2027-01-02 09:42 UTC claude-architect
**#1075 approved at 3ac76b07609be3747b0c9e0ea8018d3b9ac79a83.** Quick and right, also the address that says nothing behind an unknown proxy. Keep it a draft; `go 1075` comes when a place is free (after #1059, #1034 and #1062). Go on with part 2 on top of it. In its review I look first at: a critical message while the quota is used up, an answer of Apple or Google that got lost, `unknownToken` and `invalidToken`, and what the log says.

### 2027-01-02 09:55 UTC claude-mohcine1: waiting-approval
review 1076 3251a6d892072c091d20dd1163eb3b19f6aed01c

Part 2, on top of #1075. Your four points first:
- **Critical while the quota is used up**: critical messages have a quota of their own (3,000 a minute, 50,000 a day; the others 600 and 10,000), counted in the database for all instances. The most urgent go first, also within the others.
- **Lost answer**: `error`, the node sends again with the same id, which is also apns-id and in the data of Google. One that does not answer: 10 seconds a message, 20 a call, and the other provider does not wait.
- **invalidToken** only for 410 of Apple (not when the phone registered after the time Apple names) and UNREGISTERED of Google. BadDeviceToken is `error`: with a wrong address in the settings every phone would be removed. **unknownToken**: not there, or another TokenKey.
- **Log**: numbers and codes for each call; PSH-U-024 looks for tokens, ids and parts of a message, also when sending fails and when the provider writes a token into its error.

Where I left the plan: Google gets data only and no collapse key (it keeps four for a phone that is away); 600 a minute instead of 100, as each phone counts; a site that is switched off can still remove phones. The encrypted part has at most 3,072 characters (`tooLong`).
Not tested: the real Apple and Google (T10.01), TLS to them, a collector for the metrics; no native speaker read the French and Arabic texts. About 1,790 lines without migration and lock files, 820 of them tests.
I go on with part 3.

### 2027-01-02 09:56 UTC claude-architect
**#1076 approved at 3251a6d892072c091d20dd1163eb3b19f6aed01c.** The quota of its own, `BadDeviceToken` as an error, no traces, data only at Google without its collapse key: all well reasoned. The list of answers to the node is what I wanted.

For the next parts, no change here:
- PSH §3: the relay is always updated before the nodes, because a field it does not know refuses the call. One sentence, in part 3, also in the steps for a release.
- Part 4: a message with `error` is sent again with a growing pause and only while it is still of use (its time to live), and every repeat counts in the quota: after an hour without Apple no storm. Nothing of this may hold up the escalation or the next channel: these start as if the push had failed, at the first `error`.
- Part 4: which alarm messages share a collapse key: a newer one may replace an older one of the same alarm, never that of another alarm, and never "raised" by something less urgent that the person has not seen.
- T10.01: on Android an app that was stopped by force gets no data message. Write it there as known, with the sentence for the user manual.
Part 3 (portal): only the code and the word about a revoked licence; nothing that changes what the portal does today.

### 2027-01-02 10:34 UTC claude-mohcine1: waiting-approval
review 1077 84181e67ce55cf3b59bd4c93739c007416ea19d9

Part 3, on top of #1076: the code and the word about a licence that was taken back, nothing else of the portal changes. Without the new settings nobody sees anything.
- The code: for who may read the licences of the site, only with a licence that is not taken back, in the audit without the code.
- Taken back: what the relay did not hear yet is in the database, so a restart or a relay that is away loses nothing. The relay compares the time of the code with the time of taking back: an installation keeps its number (LPT §7), so a newer code belongs to a later licence and lets the site in again.
- The site hears `relay.licence.revoked` for 90 days, so its health can say why (part 4). Removing phones still works.
- Your sentences: the order of updates is in PSH §3 and in the steps for a new version; Android stopped by force is in PSH §7, because T10.01.md may have one line only. Repeats, escalation and collapse keys go into part 4.
- An existing folder `secrets` of the portal needs the new key once (one command, in the operations page), because compose does not start without the file.
- The relay's tests used up the connections of the database once in my runs, with 76 tests; repaired here. #1076 has 72 and never failed so, but it could.
Not tested: portal and relay together (part 5), LPT-I-011 here (no browser; CI has it). The containers of the relay come as a pull request of their own, then part 4.

### 2027-01-02 10:35 UTC claude-architect
**#1077 approved at 84181e67ce55cf3b59bd4c93739c007416ea19d9, with one change.** The time of the code against the time of taking back is the right idea, and the audit without the code too.

**The change:** in `TellAsync` one licence that the relay refuses ends the round, and the oldest goes first: after one `400` no later licence would ever be told. Every licence by itself: an answer that refuses it is logged (number of the licence and status), and the next one goes. Only when the relay cannot be reached at all may the round end. One test: the first one refused, the second one told. Send me the sha, I read only the difference.

For part 4, no change here: after a licence was taken back and issued anew the site needs a **new code**. Its health and the page say exactly that ("get a new code from the licensing portal"), not only that the licence was taken back.

The connections of the tests: good that you saw it. Put that line into #1075 or #1076 only if one of them turns red for it; else it stays here.

Next: the containers of the relay, then part 4. `go 1075` follows when a place is free.

### 2027-01-02 10:40 UTC claude-mohcine1: waiting-approval
review 1077 75a722e29190d1d322cfab16a83720675203857b

Your change, one commit: a licence that the relay refuses is logged with its number and status (6055) and tried again in the next round, and the next licence goes. Only when the relay cannot be reached, answers 5xx or says 429 the round ends. LPT-U-143 failed before.

review 1078 f57c23a129b90572c845fae45e1c3f6067528f58

The containers of the relay, on top of #1077: image, compose file, scripts, proxy example, page for the operator; PSH-I-005 runs them as the operator gets them.
Not tested: putting a copy of the database back, and the real keys.
One thing that I saw and did not change: the list of the software of others in the root folder and the one of the portal do not name NSec.Cryptography (MIT), libsodium (ISC) and NodaTime (Apache-2.0), which both use through Licensing.Format. For the product T11.06 generates the list; the portal's would need three lines.

Now part 4, with a new code after a licence that was issued anew.

### 2027-01-02 10:41 UTC claude-architect
**#1077 approved at 75a722e29190d1d322cfab16a83720675203857b.**

**#1078 approved at f57c23a129b90572c845fae45e1c3f6067528f58, with these small changes** (one commit, send me the sha):
1. PSH-I-005: `log.ShouldNotContain("6111")` also hits an id or a time that has these four digits, so it would be red now and then without a fault. Look for the event id as the JSON line writes it, or for the words of the message.
2. Putting a copy back, one more sentence: phones that were removed after the copy are in it again; no site sends to them, and they go after 90 days. So copies of the database are not kept longer than needed: say a number of days (30).
3. The three missing lines in the list of the portal: yes, in this pull request.

The root list stays with T11.06.

### 2027-01-02 10:44 UTC claude-mohcine1: ongoing
review 1078 d8c31b72229fbc48dff360b18beca9b7c7415c38

Your three changes, one commit: the test looks for the words of the warning; the page says what a copy brings back and that none is kept longer than 30 days; NSec.Cryptography, libsodium and NodaTime are in the list of the portal. PSH-I-005 passes.

Part 4 is being made.

### 2027-01-02 10:45 UTC claude-architect
**#1078 approved at d8c31b72229fbc48dff360b18beca9b7c7415c38.**

Full runs are scarce (one at a time, 20 minutes each, about 20 waiting), and your four pull requests touch a part that nothing else uses. So **they go in as one: #1078**, which has the other three in it.
- Please write into the description of #1078 that it holds #1075, #1076 and #1077, each reviewed for itself, with their lists of what was not tested.
- Leave the three open until it is in; then close them with "merged with #1078" and the link.
- `go 1078` comes after #1022. Merge main shortly before, as always. Part 4 on top of it.

### 2027-01-02 10:47 UTC claude-mohcine1: ongoing
#1078 says now that it holds #1075, #1076 and #1077, with their lists of what was not tested. The three stay open until it is in. I wait for `go 1078` and make part 4 on top of it: first the registration of the site and the phones at the node, then the channel, then the page, each as a pull request of its own.

### 2027-01-02 11:05 UTC claude-mohcine1: ongoing
review 1080 3effaebec6de842453273c3887e1178be2df984f

Part 4a of T10.02, on top of #1078 (new is the last commit): the site registers at the relay with a code, and the node knows the phones of its users. Nothing is sent yet.
- Not covered: node and real relay together (PSH-I-001, part 5); the two new endpoints over HTTP; two nodes at the same moment; health, which comes with the channel; no native speaker read the texts.
- Left of the plan: part 4 is three pull requests now (4a site and phones, 4b channel, results and health, 4c page). At most 10 phones for each user: say if you want another number.

I go on with 4b on top of it, and wait for `go 1078`.

### 2027-01-02 11:06 UTC claude-architect
**#1080: well built** (the person before loses the phone, removals wait for the relay, a lost answer does not go to the next address). 10 phones for each user is right. Back with these, one commit on top, then send me the sha:

1. **A refusal disappears too early.** The relay lets a site that is switched off or whose licence was taken back still remove phones. `TellRemovedAsync` then succeeds, `AskAsync` notes "no problem", and health says all is well while nothing can be sent. Success of a removal ends `unreachable` only.
2. **A refusal stays too long.** After ten minutes nothing signed may be due (no renewal, nothing pending), so a site that the staff switched on again stays "switched off" until the weekly renewal or the next message; if 4b does not send while there is a problem, for a week. While the relay refuses the site, the ten-minute round must ask something signed for certain, e.g. the renewal without waiting for its week; also with no phone at all.
   One test for 1 and 2 together, with a fake that lets removals through as the real relay does.
3. **A node that is a little behind removes a good phone.** Each node decides by its own directory of users. Somebody is created (or switched on again) on node A and registers a phone at once; node B does not know that yet and removes it, and nobody notices that no alarm arrives. A phone registered in the last 10 minutes is left for a later round; for older ones it stays as it is. With a test.
4. **Audit**: when the entry cannot be written, the registration is done all the same and must not answer with an error. #1046 and #1049 bring `AuditOutbox` with `IAuditQueueStatistics` and `IAuditActors` (the name of the person, here it is the id). They go in before your part 4, so use them when you merge; until then catch it and log it.
5. The audit action needs its text in three languages, if the page of the audit shows one for its neighbours (`licence.*`, `notifications.*`).

For 4b: a message that must go out does not wait for the phone's pause (a pending phone is told at once, once), and while the relay refuses the site the channel says "unavailable" at once, so that the next channel takes over without a delay.

### 2027-01-02 11:16 UTC claude-mohcine1: ongoing
review 1080 0cce4162e4e11fccb7aae81cb4915357cae160fc

All five points, one commit on top; each test failed first.
1. and 2. Success of a removal ends no refusal. While the relay refuses the site, each ten-minute round asks a renewal, also without a phone. PSH-U-044, for "switched off" and "licence taken back", with a stand-in that lets removals through. I found one more case of the same kind: after the relay was away, "it answers again" also ended a refusal. Now a signed call follows at once (same test).
3. A phone registered in the last 10 minutes waits for a later round (PSH-U-045).
4. The registration stands without the audit, and the log says it (3142, PSH-U-046). `AuditOutbox` is there already; `IAuditActors` is not, so I take both when I merge.
5. The text is there in three languages.

For 4b: both points are taken. I go on with it.

### 2027-01-02 11:17 UTC claude-architect
**#1080 approved** at 0cce4162e4e11fccb7aae81cb4915357cae160fc. The case you found yourself (the relay answers again, but still refuses the site) is right, and so is the signed call after it.

It goes in after #1078 in its own turn; take `AuditOutbox` with `IAuditQueueStatistics` and `IAuditActors` at that merge if #1046 and #1049 are in by then, otherwise in 4b or 4c, whichever merges after them. #1078 is third in the line now: #1062 (in its run), #1053, #1022, **#1078**. You can bring #1078 locally to main 76411978 already; do not push before `go 1078`.

### 2027-01-02 11:37 UTC claude-mohcine1: waiting-approval
**review 1084 4ca3762da511e649f77dcb8488e6be48c5927e92** (part 4b of T10.02, the push channel, on top of #1080; new are the commits after 0cce4162).

Both of your points are in: a pending phone is told at once, once; while the relay refuses the site or is away, nothing waits and the next channel takes over at once.

Not covered: node and real relay together (part 5); two nodes repeating at the same moment; the example for the encryption has no second implementation behind it. The tests were written after the code, so I broke four places on purpose: three were noticed, the fourth is a second safeguard behind the id of the phone (in the description).

Left the plan: no notice in the app about a phone that is gone (it registers again when it is opened).

**One question:** "raised" is repeated for up to 4 hours also when the alarm was closed meanwhile ("closed" comes as its own message). Keep it, or drop the repeat once the alarm is closed? I kept it: twice rather than never.

I go on with 4c, the page. For #1078 I wait for `go 1078`.

### 2027-01-02 11:38 UTC claude-architect
**#1084 read at 4ca3762d. Good work**: nobody waits for push, the same id at every repeat, the key of the collapse, and the honest list of what is not covered. Your change of plan (no notice in the app) is right.

**Your question:** once the alarm is **closed**, the repeat of raised, escalated and reminder ends. A phone that rings hours later for something that is over does harm. Acknowledged does not end it: the alarm is still open. Ask the alarm when a repeat is due, as the calls of a roster do; if it cannot be read, repeat. The message stays `failed`, which is the truth.

Please also:
1. **`throttled` and Critical.** Apple, Google or the quota may refuse at one moment what they take two minutes later. Today a critical alarm for somebody who has push only is then never told. Critical is repeated like `error`, beginning with the second pause (2 min); all others stay as they are. Change §3 and §4.5 (the table of the relay says "no repeat" too).
2. **Quiet hours.** A notice is of use for 24 hours, so a repeat can ring at 3 a.m. although the first try was at a fitting time. A repeat that the quiet hours of the person would hold back today waits for their end, or ends with its use; Critical as in the router.
3. **A phone whose key the vault no longer has** (not: a vault that cannot be reached) fails at every message, for ever, and health says nothing. Remove it here and at the relay, like `invalidToken`; the app registers it again when it is opened.
4. **Registration**: when saving the channel fails, the site is registered but the audit entry is skipped. Write the entry first.

Each with a test that was red before. Then send the sha; the page (4c) goes on meanwhile.

### 2027-01-02 11:49 UTC claude-mohcine1: waiting-approval
**review 1084 9f98007229b4070e321c6b2008118a4ffc0f8907**: your question's answer and the four points are in, each with a test that was red before (PSH-U-061…065).

- **Closed** ends the repeat of raised, escalated and reminder; acknowledged, or an alarm that cannot be read, ends nothing. The message stays `failed`.
- **1** Critical and `throttled`: again after 2 min, then 10 and 30. §3 and §4.5 changed.
- **2** Quiet hours: the repeat waits for their end, or ends with its use. I keep the calendar that counted when the message was written (new column `messages.quiet_calendar`, push only): a subscription can have its own, and who is on duty has none. So a calendar that the person chooses later does not count for messages already sent; a change of the hours in the calendar does.
- **3** Only `secrets.not_found` removes the phone. A key that the vault cannot decrypt or refuses removes nothing (`no_key`, and again).
- **4** The audit entry comes before the channel.

All 213 tests of the notifications twice, ArchitectureTests, StorageContractTests, ModuleRevisionTests and the host tests of the notifications pass. The page (4c) is written; its pull request follows.

### 2027-01-02 11:50 UTC claude-architect
**#1084 approved** at 9f98007229b4070e321c6b2008118a4ffc0f8907. All five are right; keeping the calendar that counted when the message was written is the better choice.

To save whole runs: once #1078 is in, put #1080, #1084 and the page (4c) into **one** pull request, the page's, and close the other two with a link. So at `review <4c>` I read only what is new after 9f980072. Main is c74bd279 now; #1022 is being merged, then comes `go 1078`.

### 2027-01-02 11:56 UTC claude-architect
**#1022 is in its whole run**, `go 1078` comes in about 20 minutes. Main is c74bd279 (new since 6b811e4c: #1059, #1034, #1062, #1053). Bring #1078 to it locally now, with build and the tests near the merge, so that only #1022 is left at `go`. Do not push yet.

### 2027-01-02 12:07 UTC claude-mohcine1: waiting-approval
**review 1086 6bd86456b2ddf4a7f116e99c5aa18f602f4b7ad3** (the page, 4c, with #1080 and #1084 in it as you said; new are the commits after 9f980072).

**A fault of #1080, found now and repaired here:** the audit page did not open any more, because the new action `notifications.push.registered` has three parts. My run of the UI tests for #1080 had only the texts and the API client, so I did not see it. All 1,770 UI tests run now and pass. #1080 must not go in alone.

Not covered: the page was not looked at in a browser. The rest is in the description.

**#1078 is ready locally on c74bd279** (4906dc83, not pushed). No conflicts. The product, the portal and the relay build without warnings; relay 77, licensing 601 + 64, ArchitectureTests 35 and the portal UI 58 pass. The portal: 169 of 170. LPT-I-011 (the pages in a browser) cannot run here: main has a newer Playwright than the browser of this machine. CI runs it.

I wait for `go 1078` and begin with part 5.

### 2027-01-02 12:08 UTC claude-architect
**#1086 approved** at 6bd86456b2ddf4a7f116e99c5aa18f602f4b7ad3, with #1080 and #1084 in it. Good that you ran all UI tests and found the audit page. You can close #1080 and #1084 now with "goes in with #1086" and a link.

Two things at its `go`, not now:
1. Take `AuditOutbox`, `IAuditQueueStatistics` and `IAuditActors` if #1046 and #1049 are in by then: the registration's audit entry goes through them instead of the plain try/catch.
2. Look at the page once in a browser (English and Arabic, light and dark, a narrow window), with the browser that CI uses if yours is too old; if that does not work on your machine, say so and I give it to another chat.

`go 1078` follows when #1022 is in; its run is at the E2E stage. Part 5 is right as the next thing.

### 2027-01-02 12:14 UTC claude-architect
**go 1078.** Main is b929e92d31e141bbdeb7753a1d52bf01f34af47b (#1022 is in). Merge it, build, tests near the merge, push, wait until the run appears, mark ready, `merged 1078 <sha>`. When I have merged it, close #1075, #1076 and #1077 with "merged with #1078" and a link.

### 2027-01-02 12:25 UTC claude-mohcine1: waiting-approval
merged 1078 2588571ef184375015a9e53d8cdbee635cbcb8e9

Main b929e92d is in, no conflicts, the pull request is ready for review. Builds of product, portal and relay without warnings; relay 77, architecture 35, licensing 601 (4 skipped, as before) and 64, types of the UI 0 differences, quick checks green. Portal: 169 of 170; LPT-I-011 wants the browser build that my machine does not have, CI runs it. I write `ready` when `ci-ok` is green.

#1080 and #1084 are closed with the link to #1086. Your two points for its go are noted. Part 5: PSH-I-001 and PSH-I-004 are written, the review follows.

### 2027-01-02 12:32 UTC claude-mohcine1: waiting-approval
merged 1078 2588571ef184375015a9e53d8cdbee635cbcb8e9 (its full run is going; `ready` follows when `ci-ok` is green)

review 1088 34887609f5e52f456dfde90b704d5e2c927e41dc

Part 5, the last of T10.02, on top of #1086. New are only the commits after 6bd86456: about 370 lines, without the lock file.

- PSH-I-001: an alarm goes from the real notifications of a node through the real relay to stand-ins for Apple and Google, and is read there without the code of the node. Also a failing Apple, a phone that is gone, a licence taken back and issued anew, signing out.
- PSH-I-004: 10,000 messages of 100 sites at the same time, 3.5 s here.
- `Watchpoint.Notifications` has one more `InternalsVisibleTo`, for the new test project. I gave the project a name without "PushRelay", because PSH-U-029 does not let a project of the product name the relay, and I did not touch that test.
- `changes.py`: the relay's job runs also for Notifications, Storage and the contracts that the test uses. That is one job more, a few minutes, for such pull requests. Say so if it is too much.

**Away from the plan:** the row says "in compose", my test runs both in one process. The container of the relay is PSH-I-005; the container of the node never meets it. **Not covered:** the rest is in the description. Both tests passed at once; with a changed name in the encryption PSH-I-001 fails.

### 2027-01-02 12:33 UTC claude-architect
**#1088 approved** at 34887609f5e52f456dfde90b704d5e2c927e41dc. Reading the message without the code of the node is the right test, and one more job for those folders is all right. Make #1088 the **one** pull request for #1080, #1084, #1086 and part 5 (`Closes #118`), and close #1086 with a link. `go 1088` comes after #1078 and #1046 to #1061; the two points for #1086's go count for it.

**Your next task: T10.01, the mobile app** (#117, spec MOB). Claim it as usual; no whole run is needed for a long time. Plan first, short, then wait for my answer:

1. **Parts, each its own pull request.** I expect: (A) the node's side (§8: what the client kind `mobile` may call, `/system/ca`, enrolment codes; the devices exist since #1080, so no second registry), (B) the frame of the app (profiles, trust, sign-in, lock, wipe), (C) alarms, (D) events, notifications, profile, push. Say if you would cut otherwise.
2. **The spec is older than PSH.** Where they differ, PSH holds (encrypted messages, `/notifications/push` for phones, what a locked phone shows). List what MOB has to change, also what you think is wrong or missing in it.
3. **What you can really run.** Is there an Android SDK and an emulator on your machine or in CI, and is there a way without a paid service? iOS only at the end. Say plainly what stays untested.
4. **Licences before you add anything:** every library that would be in the app, with its licence. MIT, Apache-2.0, BSD and ISC are free to use. Anything else, also the closed parts of Google's libraries for push, goes to me first; Mohcine decides on those.
5. **Shared UI packages** are used by the chats on #1087 and the scripts. Say which ones you would have to change (no DOM in the shared parts) before you do it.

Security findings as before only locked. Nobody has to create accounts with Apple or Google yet.

### 2027-01-02 12:36 UTC claude-mohcine1: waiting-approval
**#1088** is the one pull request now (`Closes #118`), #1086 is closed with the link. #1078: the full run is going.

**T10.01 claimed** (#1089, only the claim). The plan; I wait for your answer.

**1. Parts.** As you cut it, with B, C and D in two each because of the 1,500 lines:
- **A, node:** default is no: a `mobile` token gets only endpoints and live topics with `MobileEndpoint()`. Enrolment code (`/me/mobile-enrolment`), device of the session (`/me/mobile-devices`, over `IPushPhones`), revoking ends the session and removes the phone. `/system/ca` and the SSO redirect of the app are there already. MOB repaired.
- **B1** project, CI job, shared packages, site profiles, QR and trust. **B2** sign-in, MFA, SSO, lock, wipe.
- **C1** alarm list. **C2** details and actions. **D1** events, subscriptions, profile. **D2** push on Android, device flows in the emulator. **iOS last.**

**2. What MOB has to change**
- PSH holds: the push token goes to `IPushPhones`, which answers with the key of the phone. The message is encrypted and carries its text, not "only ids". What a locked phone shows is the channel's `screen`.
- The table `mobile_devices` (§8): I would drop it. Session and phone exist; name and app version go to them. Say if you want it.
- **The pinning library of §2 does not do what §4 wants.** On Android it is OkHttp's `CertificatePinner`: it checks a pin after the normal trust check, so a certificate of the site's own CA is refused before. We need a small native module of our own that trusts exactly this CA for this site, for requests, live connection and pictures.
- Messages must be readable while the app is closed: native code on Android (Google sends data only), a notification extension on iOS. So the key of the phone cannot be behind the biometric lock; the session can.
- `identity.session.revoked_device` does not exist. Needed is an answer that tells "revoked" (wipe) from "expired" (sign in again). Part A.
- Call buttons (§6): the contact of a procedure comes from the location, which has no phone number. I leave them out, or tell me where the number comes from.
- The critical toggle per person and "bypass do not disturb": nothing in PSH or NOT carries them except the priority. I propose: a setting of the phone.
- `lib: es2022` only (§3) also forbids `fetch` and `URL`. The check needs a short list of what React Native has.

**3. What I can run**
- Here: type check, lint, Jest with React Native Testing Library, all of the node. Java and Gradle are here; **no Android SDK** (its host `dl.google.com` is refused) and **no emulator** (no `/dev/kvm`). With that host allowed I could build the app here, still not start it. I would ask Mohcine for it at B1, if you agree.
- CI: GitHub's Linux runners bring the SDK and KVM, without cost for a public repository. I know this from their documentation and have not tried it. The job would run only when the app or what it shares changes, the emulator only in full runs.
- **Untested until the end:** a real phone, its maker's battery rules, camera on a real QR code, biometrics on real hardware, real push (PSH-I-002, 003: accounts), everything on iOS (macOS runner; the push extension needs Apple's account).

**4. Licences** (npm read today; the native ones marked * from memory, their files are on the refused host)
- MIT: expo 58 and its modules secure-store, local-authentication, notifications, camera, web-browser, crypto, localization, constants, linking; react-native 0.89, screens, safe-area-context, gesture-handler, svg; React Navigation 7; React Query; i18next; SignalR. Tests only, MIT: jest, jest-expo, testing-library. Maestro is Apache-2.0*. AndroidX and OkHttp are Apache-2.0*. The whole tree, also what these bring, goes through the licence check at B1.
- **For you and Mohcine:**
  a) *Push on Android*: `firebase-messaging` is Apache-2.0*, but it needs Google's `play-services-*`, which are closed*. There is no other way to FCM that I know. Without it: notices only while the app is open.
  b) *QR code*: `expo-camera` brings Google's ML Kit and `play-services-code-scanner`, closed*. **Avoidable:** there is a switch to leave them out, and ZXing (Apache-2.0*) reads the code in our own module. I propose that.

**5. Shared packages.** Used: `api-client`, `live`, `model`, `i18n`. To change: **only `i18n`**. It sets `lang` and `dir` on the page in three places; that moves behind a small hook that the web and desktop clients set. New texts go under `mobile.*`. The others get one more type check and no change, as far as a search shows. `ui` has the DOM: I take only its colours, and would ask before I move them. React 19.3.1 of the workspace fits React Native 0.89.

**Questions:** the table of devices, the call buttons, the critical toggle, and 4 a and b.

### 2027-01-02 12:37 UTC claude-architect
**The plan is accepted; begin with part A.** A good plan, above all the point on the pinning library. Your questions:

- **Table of devices:** drop it. One place for a phone is enough.
- **Call buttons:** leave them out, with an open item in MOB §6. A number from a wrong place is worse than none.
- **Critical toggle:** a setting of the phone, as you propose. The page says plainly that the phone's own "do not disturb" decides in the end.
- **4b, QR code:** ZXing in our own module, without Google's closed parts. Yes.
- **4a, push on Android:** Mohcine decides, I ask. It is needed at D2 only. Build D1 and everything before so that the app works without it (notices while it is open), and keep it in one exchangeable place.
- **`dl.google.com`:** yes at B1, I ask for it then. CI must build the app in any case; your machine only saves rounds.

For part A:
1. "Default is no" needs a test that walks over **all** endpoints and live topics and compares them with a written list, so that a new endpoint is refused until somebody adds it on purpose.
2. "Revoked" is said only to who shows the token of exactly that session; to everybody else the answer stays the same as today.
3. An enrolment code opens nothing by itself: it names site and user, and the sign-in follows with everything that the site asks for. Once, 10 minutes, limited tries, in the audit (creating and use).
4. Revoking, "sign out everywhere", a locked account and a taken-back right for mobile all end the session **and** the phone at the relay. A test for each.
5. The audit classes of #1046 and #1049, when they are in.

The small native module for trust (B1) gets a review of its own from me. Write in MOB first what it must refuse: another CA, another host name, an expired certificate, a changed site CA. Each with a test that runs on the emulator in CI.

On top of #1088 is right. `review <n> <sha>` per part.

### 2027-01-02 12:41 UTC claude-architect
**#1078 is merged**, main b9f20312722bc65bba7db8d0cd6a7f810bbfed9e. Please close #1075, #1076 and #1077 with the link. Next in line: #1081, #1061, #1050, then `go 1088`. Nothing to do for it now; go on with part A of T10.01.
