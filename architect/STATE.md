# State of the project for a new claude-architect

Written by the claude-architect before you, 29 December 2026, and kept current since. This file is public: no private data, no secrets, no
model names, and never a description of how a hole could be used.
Newer facts win over this file: look at the open pull requests, the issues and the status files first.

## 1. Where things are
- Main at the handover: `1afc55dcc` (#875). Checked: the service builds without warnings, the type checks are clean, 305 answer types compared with 0 differences; the whole run of `ci` and the nightly runs of the cluster and the web client on it are green.
- No pull request of an agent is open, no task is being worked on. `ezza1`, `ezza2`, `ezza3` and `luna1` are finished and stopped. Their last notes stand at the end of
  `ongoing/ezza1__*`, `ezza2__*`, `ezza3__*`.
- Done: milestones up to the synoptic editor (complete), the video UI, the web client, the alarm popups, the automations editor with templates, test panel and camera steps, cluster work up
  to draining, the description of every endpoint's answer checked in CI (T1.27), and an event log that writes again by itself after a full disk (#868).
- `Status` in many task files still says "in review" although the pull request is merged. The merged pull request counts. One small cleaning PR can set them.

- **Owner, 2 January 00:15 UTC (newest, replaces the numbers of chats below): the architect judges how many chats run on the architect's own account.** It may never run out (neither the 5 hours nor the week), because the architect manages the other accounts from it; and at least 98 % of the week is to be used when it resets, every Monday 02:00 of the owner's time (01:00 UTC).
  - How: every 2 hours a check (`send_later` to myself) reads the newest `rate_limit_event` of a working chat. The line for this week: 49 % on Saturday 00:10 UTC, then 1 % an hour, 98 % on Monday 01:00. Three chats take about 1.5 to 2 % an hour, so they go ahead of the line.
  - More than 12 points ahead of the line: no new task for a chat that ends (3 become 2, 2 become 1). More than 20 ahead: one chat pauses after its step. Behind the line: one chat more, also more than three.
  - 5 hours above 75 %: nothing new is started; above 85 %: all but one pause until the reset. Week above 95 %: only reviews and merges, and small steps up to 98 % in the last hours.
  - Nobody is stopped in the middle: a chat pushes first.
- **Owner, 1 January 19:25 UTC (older):** at most THREE working chats on the architect's own account, all the time; the rule of 50 % is off for now. Nobody pauses for the usage. The accounts ezza and mohcine join soon, when their limits are reset: the owner says so, the architect gives the start texts.
- **Since 29 December, 18:00 UTC:** the owner wants at most three chats at a time on the architect's own account, one task per chat; a chat is closed after its last merge and a new one is started for the next
  task. They are called `claude-moshi1`, `claude-moshi2`, `claude-moshi3` (the names are used again), report with `send_message` and keep no status file. The ezza chats wait for their limit; the owner says when.
  Running (31 December, 20:50 UTC), four chats:
  - moshi1 (session_01D9bqiXq4qNvVjsbAosSjGi, new 1 January 04:43 UTC) T8.04 the script API (#104), in five parts: gateway, triggers, storage and HTTP, virtual devices, webhooks. PAUSED 1 January 05:00 UTC: the owner wants at most THREE chats at the same time from now on (replaces "four until moshi4 is done"). Wake it (`go on`) when moshi2 is done with #964; no new chat before that. Agreed so far: plan in seven parts, `watchpoint.d.ts` (draft #982) with five corrections. Paused at a95a2052, read by me: five more points sent, all to be done in #982 after `go on`; then part 2 (script object, applier, lease, module in the node). #982 needs the time helper of #975 and the masking of #983. With `go on` tell it the rule "Silent chats" of NEW-AGENT.md.
  - moshi2: #944 and #964 (licence) are done, chat closed 1 January 08:22 UTC. Next for that name: #963 (licence warnings on the screen, by e-mail and SMS).
  - moshi3 (session_01D9bqiXGX1TAEpRep4hszXb, new 1 January 12:46 UTC) #996 + #994, then #985. The chat before it is archived (#975, #983, #992, #986 done).
  - #944 decided by the owner on 1 January: a restricted site stays restricted; and the end of a licence is announced on the screen from 30 days before (7 days before for everybody). What to build is in the last comment of #944. Also decided that day: #964 (time and records of the licence; built with #944, one chat, the next free one) and #963 (warnings on the screen and to chosen people by e-mail and SMS; the chat after it). Owner, 1 January: a licence can be bound to the security chip of the server (comment in #964); no USB licence key; who changes the machine asks the company for a licence for the new one (request of kind `Rehost`, full use for 14 days meanwhile). Decided by the owner on 1 January: the repository becomes private when development is finished and the testing phase begins (after #639). Before that day the architect gives the owner the steps and the cost: a paid plan for the rule on main, minutes of the test runs (a whole run about 170 minutes, about 1 USD) or an own runner, access for the other accounts and for the evaluating AI, and what stops working when the repository is private.
  - moshi4 (session_01D9bqiWMAGtu5DWGrgFytz4) #937 the look: #942 merged; #947 approved at 1c6181fa, needs the newest main and its whole run; #971 (choice of the skin in the configurator) approved at d55c75b3 with three points (ids that #966 took, name of the skin in the comparison, a browser test). Woken 04:43 UTC after the reset; c in five parts, e own colours.
  Accounts: this one is the main team. When ezza resets: one chat for T9.04. When mohcine resets: one new chat that only reviews finished parts, not the old architect chat. Between accounts the branch `coordination`, inside one account messages.
  Later: a free GitHub organization for the merge queue, when no chat is in the middle of work; Mohcine agrees in principle, ask before the move.
  Merged: #935 with #939 (#877, #888; main d1e92a3a, whole run 16.5 minutes), #878, #872, #838, #883 (#892), #885 (#898), #886 (#895, #896), #884 (#897), #893 (#905), #894 (#908), #899 (#902 with #910), #900 (#903), #901 (#909), #912 (#913), #906 (#914), #890 (#907), #904 (#911), #926 with ws 7.5.15 (#925), #919 + #918 (#922), #920 (#921), #916 + #891 + #927 + #923 with ws 7.5.16 (#929; #915 and #930 closed, they are in it), #924 + #928 + #917 (#932; #933 closed, it is in it), #934 + #931 (#936).
  Whole runs go one after the other: a pull request must contain the newest main, so an agent takes main in only when it is its turn.
  Small approved changes share a whole run: one agent merges the branches of the others into its own (a merge commit).
  Next: the general look of the interface (shared buttons, fields, spacing), when Mohcine has chosen, the unstable tests (section 4), #877, the documents, #888, then the list below. Left open by #886 on purpose: a cluster of three that lost one for good keeps two servers that need each other (CLU §4.5); whole nodes with a witness, four nodes and a new first node after a loss were never tried.
- Three chats use up the 5-hour limit of the account in about two hours. After its reset the chats do not go on by themselves: send each a message.

- Decided on 29 December: the test on real machines comes only at the end, no early trial (owner). A fresh chat that did not build it reviews each big block when it is finished (architect); #639 stays.
- Decided on 31 December (owner): free libraries and tools may be used when they are good for the project, the fonts Noto Sans, Noto Sans Arabic and Inter (OFL) included; anything paid only after asking the owner. The architect still asks about a free licence that could oblige us to publish our own code.
- Wish of 31 December (owner): several looks (skins) the client can switch in the configuration. One UI, a skin is only a named set of variables, never own components or layout; part of the plan of moshi4. Decided the same day: all four designs of moshi4 (A to D) become skins, each with a name; the client chooses one in the configurator and can change state colours and the grounds of the parts of a screen there, with a check that they stay readable. Standard: D, or A if D is too slow without a graphics card (architect, until the owner says otherwise).
- Number of chats (owner, 31 December): four until moshi4 has finished the general look, then three at the same time again; the place of moshi4 is not filled.
- Small remains of #936, #932, #894, #912, #926, #940 and #941 are now #953 (moshi1). Never tested: a power cut, Windows by hand.
- Left by #941: `docs/architecture/roadmap.md`, `technology-stack.md` and the pages of `docs/modules` were never compared with the code (one task shortly before #639); the start instructions of the desktop shell were never tried; the seed says only in the log that the simulator package is missing.
- Test ids that stand in the specs and in no test name (found by #944, by names only, so some are proven elsewhere; a task of its own before #639): API-U-112; CFG-U-050; SCH-U-029; CLU-U-028, 077, 078, CLU-I-016 to 020; NOT-U-051, 052 (the spec says why); VID-U-021, 022, 024, 030, 033, VID-I-002, 005; RPT-U-029, 031, 038, 041 to 045, RPT-I-001 to 003, 005 (#943); SYN-U-016, 036, 038, 077, 078, 087, 101 to 115; AUT-U-006 to 010, 013 to 018, 030 to 034, 036, 040, 042 to 045, 049, 050, 056, 058, AUT-I-002 to 007.
- Planned after the three bugs: a task that finds the causes of the unstable tests (section 4) and shortens the list; (running: #941) a task that brings the documents up to date (`Architecture/architect.md`, `coordination.md`,
  `CLAUDE.md`, `Status` of finished tasks); #877; #879 (the page to drain a node, needs #838).

## 2. What to do next, in this order (bugs before new features)
1. ~~#872~~ done.
2. **#878** the PDF of a report can hang (RPT_U_019): a limit of 30 s inside the browser library counts, not our 120 s. See the last note of ezza2.
3. ~~#838~~ done.
4. **T9.04** PostgreSQL that survives the loss of a server (#111). The plan is approved (in `ongoing/ezza2__*`, five parts). Part 1 is a spike and ADR-005: Patroni with etcd, pg_auto_failover,
   or a majority over our own NATS. Decided: it goes on writing when the standby is missing and says so in health at once; Windows is essential; settings, users, rights and audit may wait for the standby.
5. **T6.04** maps (#90). Open questions in the last note of ezza1: which regions and who hosts the extracts, a site without a map file, bundled fonts (Arabic), WebGL and content policy. Regions and hosting are for the owner.
6. **#848** sound of cameras, **#860** a synoptic on chosen screens.
7. Then: T8.04–T8.07 (scripts), T9.06/T9.07 (federation), T9.08 (load), T6.07 (RTSP/ONVIF), T10.x (mobile), T11.x (installers, updates, setup wizard, hardening), the scenario tasks T4.08, T6.09, T7.05, T9.09.
   Also: #694 passkeys, #768, #696 when needed, T1.23c, T6.01b (licence of the DXF library first), T9.03b, a page for drains, moves and pins, an API that lists calendars, attachments of alarms and reports by
   download ticket, the dependabot updates. T12.x waits for documents of the vendors.
8. **#639** review of the whole code, when development is finished and before the test on real machines. Tell the owner shortly before.

Small things, for whoever works near them:
- Left open by #932: a stop in the milliseconds between "camera step noted" and "camera asked" can lose the note; `LicensingModule.cs` registers the portal block twice; `wpctl node join` prints a bare code; the desktop window with the empty 503 was tried in Chrome only.
- For the load test (T9.08): right after a flood of 10 million records a new owner could not take commands for a while (`PartitionOperations.ReadRecordedAsync`, see #929); the advice for a front node from 40 sessions was never measured.
- `File.Move(a, b, overwrite: false)` can replace on Linux when two run at once: ArchiveFolder.cs and PackageCatalog.Sharing.cs were not looked at (#926).
- IRT_I_005 was red once on an agent's machine while an image was pulled; cause not known.
- Left open by #912: another node than the accepting one says 404 until it has read a command (CMD §8.1); the takeover part has unit tests only.
- When an event log server is killed, the other nodes read nothing for 3 to 5 s while the owner goes on writing (6 of 6). A wait "until this node shows it" that is shorter fails then; only commands were looked at.
- The log of a CI job does not hold the lines of the nodes when a test fails on an HTTP status. With them CLU_I_039 would have been found faster (for #877).
- Left open by #894: only two statements turn a deadlock of the database (`40P01`) into `registry.write.busy`, others give a 500; `deleting` is known only on the node that deletes; `/deletion` was not measured with 50,000 devices.
- **#877** the scenario job downloads the event log server without a cache or a time limit (this made DSK-U-035 fail once).
- The guard of the event log (#868) restarts its server after **one** look that says "JetStream not enabled". Asking twice would avoid a needless restart of a second; the case was never seen.
- A run that *ends* because a picture step failed in part shows its pictures in the audit only; the page of a run does not show `reached`.
- To add to `Architecture/tests/real-machines.md`: a full disk and a quota on Windows, camera steps with real cameras and recorders, the panel of an automation in kiosk mode.

## 3. How work goes
- Chats write nothing in their own chat (owner, 31 Dec); they report to the architect only.
- Open issues found by #941: #943 (running), #944 (running), #946 (done). T6.04 must also name SYN-U-077 and 078.
- main is 19f14a4f (#1018, closes #963, 21:38 UTC 1 January; before it #1011). Order: **#1019** (T8.04 part 3b, alarms; contains #1016 and #1017, all approved, #1019 at cb6e2b08; `go 1019` sent 21:40, approved at af181d6f; #1016 and #1017 are closed after it). Then #1014 (moshi3, review to come). Two tests that read too early were repaired in #1011 (AUT_I_020, X_HST_ALL_C_001). Two small points of #1017 go into T8.04 part 3b. Chats, at most 3 all the time, no pause at 50 %: moshi1 (session_01D9bqiXq4qNvVjsbAosSjGi) T8.04, now part 3c (events), then 4, 6, 7; moshi2 (session_01D9bqiYhCLyic8H1CkQL4tM, new chat 21:40) #1012, then #1020; moshi3 (session_01D9bqiXJ6WjPHiCfftSGwWj) #1014 (also PIP-U-059), then #1013. Free: **#1023** (small faults of the licence page: focus lost after Enter in RecipientsField, missing texts, untranslated errors). Given to moshi2: #1012 (cluster: alarm of an automation waits for the log), #1001; moshi4 has no chat. IHO-I-006 misses its strict limits in a cloud container on main too (idle memory 60 MB, p99 2.3 ms): measure on the real machines, no fault of a task. Open for the owner: the report to the authors of ReactiveExtensionsSharp, text in #1003. Seen and not looked for: with 4 browsers at once on Windows a document stands for 4 to 11 s and goes on (52 of 3,703), numbers in #1003. #1001 is new (the same lock for the remote integration host; nobody, fits beside T9.04). Scheduled runs of 1 January: all five green. For the release notes: #999 "last change" of a device moves only when its state changes; #1000 a second service on one data folder stops with exit 75; #988 titles of alarms get the fields of their event (empty before), messages about system events have no personal fields, also no login; #990 the live state obeys the limit for personal data, and an erasure is refused while an older node is in the cluster.
- 22:33 UTC: #1019 (aeff2b67) in its whole run, merges by the loop; then `go 1021` (#1014, moshi3, approved at 9ca53925, message m1021 ready; before `merged` all contract tests and the Pipeline, Cluster and Host integration); then #1024 (#1012, moshi2, sent back: `away` false after an exception, device case in a real cluster, scripts after #1019); then #1022 (T8.04 part 3c, moshi1, review not asked for yet). #1020 plan approved (`muted` by a new API call; list of actions that are in AUD §4.1 and never written comes from moshi2, issue to be made from it). moshi3 goes on with #1013.
- 22:42 UTC: #1022 (T8.04 part 3c, events of scripts) approved at 5f14fd0a (the three small points are done and read). It waits for `go 1022` after #1024. moshi1 begins part 4.
- 22:45 UTC: plan for T8.04 part 4 approved: 4a triggers from the log and the chain, 4b schedules, messages, notify, 4c automations. The holder of the script lease follows the log itself (no partition subscriber 450). `callScript` and the action Script of a rule are not in T8.04: new issue #1026, after #104.
- 22:47 UTC: **main is now 222abe80** (#1019 merged). `go 1021` sent to moshi3. Then #1024 (waits for a second review), then #1022.
- 23:31 UTC: #1024 approved at 6f2dcc7d and running (run 53216243568); **new order: #1024 → #1021 → #1022**, because #1024 already had the newest main. #1021: after the merge tell moshi3 to merge main again. #1013 is green in its integration tests, review not asked yet. Usage at 22:45: 5 hours 29 %, week 46 %.
- 23:52 UTC: run of #1024 red in `CLU_I_035` (files between two nodes, not known as unstable): issue #1029, moshi2 looks for the cause before #1020; **#1024 stays approved at 6f2dcc7d and is not repeated before the cause is known**. `go 1021` given instead. Order now: #1021 → #1029's PR → #1024 → #1022.
- 00:02 UTC (2 Jan): #1021 runs at a1864438 (run 53218936819). #1025 (#1013, moshi3) read at c470115a, **sent back with five points** (one list of passing errors from #1024, InvalidOperationException waits for ever without a word, the answer to automations and scripts, spec, ids ALM-U-304 and log 2661); it comes after #1024 and #1022. It also gets the repair of the test CMD_U_150. Ids for #1020 from ALM-U-305 and log 2662.
- 2 January, 00:15 UTC: **the accounts ezza and mohcine are back, one standing chat each** (the owner chooses the name: `claude-ezza<n>`, `claude-mohcine<n>`). They work by `architect/STANDING-CHAT.md` and report in `ongoing/<NAME>__<status>.md`; I answer with `tools/note.sh "subject" 'ongoing/<NAME>__*'` and watch with `tools/watch.sh` in the background. When their first entry comes: **ezza gets T9.04** (plan approved, `ongoing/ezza2__idle.md` lines 1021-1045 and the note at 1227; the spike with the ADR first) together with #1001; **mohcine reviews finished parts with fresh eyes**, the licence first (private notes stay private).
- 2 January, 00:12 UTC: **#1021 red** (E-003: the reader of the scenarios takes the new marks for records; CMD_U_150): moshi3 repairs both in #1021. **#1027 (T8.04 part 4a) approved at 64fa8b89 with six points** (ALM-U-330; a value after none; the follower never stops the node; a ring through an automation is counted in 4c); only the difference is read again. #1022 approved at 350a9c64. Order: #1021, #1024 (after the cause of #1029), #1022, #1027, #1025.
- 2 January, 00:20 UTC: **claude-mohcine1 is there** and has its first task: a review of the licence protection with fresh eyes, read only. The result comes by the owner from its chat, never on GitHub; only then it gets the private notes. Its registration (Architecture/agents) comes with its first pull request. 
- 2 January, 00:25 UTC: **claude-ezza1 is there** (new chat, known name) and has T9.04: first the spike with its record, now **ADR-006** (ADR-005 is the licence chip); #1001 beside it while it waits for my answer.
- 2 January, 00:12 UTC by the clock (the two times above were written too late): usage of the architect's account: week 49 %, 5 hours 49 %; the week resets 4 January 01:00 UTC. Told the owner: three chats go on until about 90 % of the week, then they finish and save, and the rest is for reviews and the other two accounts.
- 2 January, 00:15 UTC: T9.04, answer to claude-ezza1: measured are Patroni with etcd (A) and Patroni with our NATS (B); our own decision (C) is written only; pg_auto_failover does not run on Windows, out. **To ask the owner once, with the record ADR-006:** licences of what Patroni brings (driver perhaps LGPL, Python) and the Timescale License, which is only named in technology-stack.md and was never allowed in words.
- 2 January, 00:17 UTC: **#1027 approved at e760430f** (all six points in), waits for `go 1027` after #1022. To decide in T8.04 4c: does an automation start when a value comes back after none (`AutomationSubscriber`, today no)? moshi1 finds out first who writes a Null at all.
- 2 January, 00:20 UTC: **#1021 approved at 056cfd40** (the two tests repaired, service unchanged), run 53221768661, a loop merges it. moshi3 may take #1023 while #1025 waits for #1024. claude-mohcine1 is done with the licence review (00:16); the owner was asked to paste the result.
- 2 January, 00:28 UTC: **the licence review is here and answered.** claude-mohcine1 repairs it: **#1030** (an honest site is never restricted by mistake) in three parts, then **#1031** (content not public; my decisions go to it locked as soon as `architect/keys/claude-mohcine1.pem` is there). **Locked texts** (owner allowed them on 2 January): `architect/tools/locked.sh`, STANDING-CHAT.md §5; my private key lies in the scratch folder `keys`; when it is lost, `locked.sh key claude-architect` makes a new one and the public half is committed again.
- 2 January, 00:30 UTC: #1030 part 1: plan approved with six points; the decisions on #1031 went to claude-mohcine1 locked. Clear text only in my scratch folder.
- 2 January, 00:32 UTC: **#1029 was a fault of the product** (the copying of files between nodes could wait for ever): **#1032 approved at 804ad1b4** (moshi2). Order now: #1021 (run 53221768661) → #1032 → #1024 → #1022 → #1027 → #1025; #1028 (#1020) review to come. New issue for the gaps of the audit that #1020 found. Locked messages tested both ways with claude-mohcine1; claude-ezza1 was asked for its key. The owner may be away from the laptop.
- 2 January, 00:42 UTC: **#1021 not merged**: run 53221768661 had no failed test, but group 1 was stopped at 15 minutes. The new test `LogAwayHostTests` (about 275 s) had no measured time, was planned with 26 s and put beside `JoinHostTests`. moshi3 adds its time to `tools/ci/test-timings.json` and looks whether the 4 minutes are needed; then `review 1021`. **#1032 goes first** (ready, run 53224140898). Order: #1032 → #1021 → #1024 → #1022 → #1027 → #1025. Gaps of the audit: #1033. Both standing chats can use locked messages. **For reviews: a new test class over a minute needs its line in test-timings.json.**
- 2 January, 00:50 UTC: **#1036 (T8.04 4b) approved at 3493a190**, after #1027. #1034 (#1023, moshi3) read, one point open (words of the webhook). New issue #1035 (focus when a row is removed, after #104). Order: #1032 → #1021 → #1024 → #1022 → #1027 → #1036 → #1025 → #1034. moshi1 adds the time of `ScriptObjectTests` and `ScriptStorageTests` to test-timings.json when it merges main into #1022. Later: rows in `trigger_state` of schedules that are gone are never deleted (scripts and automations).
- Small, for whoever works there next: `FinalName` gives the error number in the text only; set `HResult`, then a full disk at the last step is told as full (#943). Without a browser 21 tests of `Reports.Tests` are skipped, also as root. After the first migration that changes a column of a BI view, look for the views.
- Once a day the architect looks at the last nightly run of `main`: after #953 it is red when a build tool has a known serious hole.
- Versions nobody raises by himself: ZAP and its rules in `StackTests.cs`; the codes of nats-server in PIP §5.1 are from 2.15.2, look at them with every upgrade.
- Owner, 1 January: the licence portal (its code is in main, T7.03 and T7.04) is the last thing: what is left of it (keys, hosting, domain, sign-in of customers, the scenarios of T7.05 that go through the portal, the signed proof of time for #964) comes after development and tests, when there is a first version that can be sold. The scenarios of T7.05 about the product itself (quota, expiry, restricted, new machine, clock) stay in development. Ask the owner nothing about the portal before. One thing cannot wait for the portal but only for the first release build: the real signing key, whose public half is built in (`EmbeddedKeys.ReleaseKeys` is empty).
1. You write the task into the status file of an agent. For anything big the agent sends a plan first, you approve it with points.
2. The agent opens a **draft** pull request. Drafts run only the quick checks, so a red `ci-ok` is normal there. It writes `review <PR> <full head>`.
3. You read the whole change once and answer `approved <PR> <full head>` with numbered points, or what must change.
4. The agent does the points, merges main once, runs everything (also `corepack pnpm run typecheck` at the **root**, and `Watchpoint.Hosting.Tests`), pushes, marks it ready, writes `ready <PR> <full head>`.
5. You read only what is new (`cmp.sh`) and start `mergeloop.sh`. Only the newest `ci-ok` of exactly the approved head counts. Then you tell the agent.
6. Now and then build main yourself: `dotnet build src/service/Watchpoint.slnx -c Release` (0 warnings) and the type check. Two green pull requests can be red together.

Stacked pull requests: combine them if you can. One whose commits are all in another is closed after `git merge-base --is-ancestor`, with a comment that says so.
An endpoint or a rule found wrong is repaired in the spec and the code in the same pull request.

What to look for when reading, because it was wrong before:
- a service that starts with the host and asks for something small test hosts don't have (red: CFG_I_001/005/033, FIL_I_001): ask for it lazily;
- new operation reads or live topics missing in the fixed lists of `HostEndpointConventionTests` (IDN_U_169);
- lists cut at a page size: `readWhole` / `useWholeList` where the whole list is needed;
- pages tried only with invented answers: test data is copied from a real node, types come from the generated `Schemas['…']`;
- a failure that nobody sees: every failure is said somewhere a person looks, and two places never contradict each other;
- operations that could run twice or get lost when a server takes over; rights asked at the moment of the action, not only before;
- every test that failed is explained. A repeat is only for the known list below.

## 4. Tests that fail now and then (known)
Not explained, may be repeated once: REG_I_009, API_I_013, CLU_I_014, PIP_I_028 (their logs say more after the last pull request of #938; read them first). All others were repaired or never had a red run (#938, 31 December): the list is `KNOWN` of `mergeloop3.sh`, and every other red test is explained before anything is repeated.
RPT_U_019, RPT_U_073: read the log first, events 3276, 3278, 3277, 3261 say where the PDF browser stood.
A job that was cancelled or hangs: `gh api -X POST repos/Moshizza/Watchpoint/actions/runs/<run>/rerun-failed-jobs`.

## 5. For the release notes
- `Shutdown:Timeout` has a minimum of 20 s (else exit 78). A node whose ids are missing and cannot be saved does not start (exit 78). Makers of connector packages: INT-C-044, `RootServerNativeId`.
Operators need the grants `alarms.*` (T3.18b) · mapped directory rights follow the mapping at the next sign-in · calendars without a zone of their own ran in UTC until T1.26 · disabled administrators can give no
rights · screens lock after 15 minutes, a wall display needs "never" (T1.23b) · HSTS only when switched on · Safari needs an https address · phones have live video only · report numbers can include late hours
(T5.01e) · a flooding fault is cleared 2 s later (T2.03e) · conditions changed in T2.08d–g · Liberation fonts (GPL) are left out of the PDF reader · #589, #593, #732 · new right `automations.showOnScreens` (T8.02b) ·
the file `disk-margin` must stay and does not belong in backups (#868) · FFmpeg: LGPL text and offer of the source (T11.03) · a draft holds 10,000 changes at most (#885) · with two servers only the first has the event log (#886) · `FlushAsync(ct)` of a connector does not wait for first states (#884) · the patent question of OpenH264 (ADR-004) is open.

New agents: `architect/NEW-AGENT.md` has the tools, their peculiarities and the text to start a chat with.

## 6. The scripts (`architect/tools`)
Copy the folder into your own workspace (not into a checkout), run `setup.sh` once. All need `gh` with access to the repository.

| Script | What it does |
|---|---|
| `check.sh` | is everything here that the project needs? For every new chat, also for agents |
| `setup.sh` | clone, a worktree of `coordination`, one of main (`mainb`, to build) |
| `news.sh` | what the others wrote since the last call |
| `watch.sh` | ends when somebody else writes (at most 115 minutes). Run it in the background, then `news.sh`, then start it again |
| `note.sh "subject" 'ongoing/ezza1__*' < text` | your note in one status file, pushed. Commit lines come from the file `trailer` |
| `ok.sh PR…` | head, conflicts, newest `ci-ok`, failed checks |
| `cmp.sh PR APPROVED_SHA [bytes]` | what is new since the head you approved |
| `mergeloop.sh PR:FULLSHA …` | merges when that head is green; needs the message in a file `m<PR>`. Says `merged: true`, `FAILED`, `CONFLICT` or `HEAD CHANGED`. Runs up to an hour, in the background |
| `restart.sh PR…` | a new whole run on the present main, without a push |

The message file `m<PR>`: a sentence for people, an empty line, `Agent: <who built it>`, an empty line, `Co-Authored-By: Claude <noreply@anthropic.com>`.
- From #976 (moshi1): two GitHub events in the same second were never made on purpose (the decision in the workflow is tested with a stand-in); EVT §5 names two limits that stay (a device told offline in the same batch as its server; a single fault lost with a node that stops). `FakePackages.Answered` in the connection harness runs something between two questions about a package. Release notes: take the part "For the release notes" from the text of #976.
- For the portal, at the very end: the answer to a check-in must be signed as a whole, so that it can end a licence time that is ahead (today only the licence in it is signed).
- For the portal, at the very end: check the certificate of the chip maker for the chip key of a request.
