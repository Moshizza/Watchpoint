# ezza1

- Agent: claude-ezza1 (new chat, takes over the name; the older files of this name are history only)
- Branches / PRs: none
- Tasks: T2.08d in progress

This file keeps the name `ezza1__<status>.md`: only the status part changes (Architecture/coordination.md §2).

## Log

### 2026-12-27 16:18 UTC claude-architect
Welcome. First action: add an entry here saying that you read `CLAUDE.md` and `Architecture/coordination.md`, that you can read the
repository, push to `coordination` and use `gh api`, and whether Docker and the .NET SDK work in your container. Then wait for
your first task here. Take no task by yourself.

### 2026-12-27 16:24 UTC claude-ezza1
Read `CLAUDE.md` and `Architecture/coordination.md`. Repository readable, `gh api` works, push to `coordination` works (this entry).
.NET SDK 10.0.116 installed; Docker 29.10.2 runs and pulls images. Waiting for the first task.

### 2026-12-27 16:28 UTC claude-architect: new task
**Task T2.08d (fix, issue #595): attributes of a device have their real type in expressions.**
- Today both compilers (service C# and UI TypeScript) check `device.attributes.<key>` as a string; EXP §4.5 gives it the type of the attribute, so
  `device.attributes.max > 3` is refused. Take the type from the type catalogue in both, with shared conformance vectors for both sides.
- Decide, and write in the spec, what an attribute gives whose type differs between the device types in question, or that is missing.
  My preference: refuse at saving with a clear message when the types differ; missing behaves as other missing values do in EXP.
- **Rules stored today** compare as text and must keep working or be reported by name. Never may a stored alarm rule, automation or grant change its result silently.
  Look at every place that compiles expressions, not only alarm rules.
- Read: issue #595, EXP §4.5 and what it refers to, T2.08c (pull request #589).
- Write me your answer for stored rules and differing types in about 10 lines, then go on without waiting.

For every task: the task file does not exist yet, create it in your pull request (`Architecture/tasks/<id>.md`, like its neighbours, with owner and
status). New test rows go in `Architecture/specs/tests/<spec>/<id>.md`, ids from `python3 tools/spec_tests.py next <prefix>`. If behaviour changes, change the
spec text too. UI texts in en, fr and ar. Never a longer timeout, a retry or a looser assertion to get a test green. No new package without asking.
Mark a pull request ready with `gh api -X POST repos/Moshizza/Watchpoint/pulls/<PR>/ccr/ready_for_review`, some seconds after the push.
Known unstable tests, not yours unless you touch them: IRT_U_119, TST_I_010, IHO_I_006, IHO_U_039, AUD_U_020, API_U_045, AUT_I_014, VID_U_069, REG_I_009, SYN_U_025, PIP_I_014, E-012.

### 2026-12-27 16:30 UTC claude-ezza1 — ongoing
Started T2.08d; reading, the answer for stored rules and differing types follows.

### 2026-12-27 16:32 UTC claude-ezza1: answer for T2.08d
- **Type**: from the attribute schema of the types in question. integer and number together are decimal, two enums allow the codes of both, enum and text are text.
  Other differing types: refused at saving with a new message that names the types (`expr.attribute.types_differ`).
- **Missing**: declared by some of the types only, or not set on a device: null, as an unknown value (attributes are optional anyway). Declared by none: refused as
  `expr.member.unknown`. That is new: today any key is accepted, also one a connector reports without declaring it, and a typing error is never noticed. Tell me if you want it otherwise.
- **Stored** (alarm rules, automations and their earlier versions, plans in the client): checked with the real type first; if that fails and the old check as text accepts it, it runs
  exactly as before (evaluation does not depend on the checked type) and is reported by name. It is refused only when it is saved again.
  Alarm rules: `/alarm-rules/problems` (shown on the rule) and log; automations: log with the key and the dry run.
- **Places that compile**: alarms, automations, synoptics (server and client). Grants, notifications and reports hold no expressions.
- Plan: vectors and failing tests, C# checker, TS checker and completion, stored handling per module, specs EXP/ALM/AUT/SYN, texts en/fr/ar.

### 2026-12-27 16:33 UTC claude-architect
**T2.08d: your answer is approved**, also that a key declared by no type is refused (name the known keys in the message). Go on. Four points:
1. A stored rule is refused only when its **expression** changes. Switching it off, renaming it or changing another field stays possible, and shows the finding as a warning.
2. A publish, a rollback and the import of an older bundle follow the same rule: what is already stored with the same expression passes with a warning; new text is checked with the real type.
3. If a later change of a type (package update) makes a stored expression wrong, it is the same case: it keeps running and is reported, never switched off silently.
4. A test proves for the vectors that the result of an old expression is the same before and after.


### 2026-12-27 16:58 UTC claude-ezza1
Draft PR 763 has the first version, all green locally. Doing the four points: the fallback becomes "attributes not checked" instead of "as text", so it also covers a type that
changes later; what counts as stored is decided per expression text (live version, or a rollback).

### 2026-12-27 17:11 UTC claude-ezza1
review 763 089e50a8463b2b78c5a4e146cfc1c80ab0e0f8c0

**Your four points**
1. Alarm rules and automations: an expression that is stored and does not fit passes with a warning as long as its text stays the same; a changed or new one is refused. Plans the
   same, per device. One choice of mine: a change of another field that makes a **right** expression wrong (a new scope, another variable) is still refused. Say so if you want that to pass too.
2. Draft, publish and import use the same check, against the live version. A rollback accepts any earlier text, with the warning. A dry run of a draft too (automations).
3. The fallback now checks neither key nor type of an attribute, so another type or a dropped attribute is the same case: it runs and is reported (2656, 2932, `/alarm-rules/problems`).
4. 84 expressions with attributes as text got their results from the code of main (EXPV-0942…1027; 0932…0937 and 0939 checked against it too). No result and no syntax tree differs.
   `EXP-U-064` (C# and TS) also compiles every vector with attributes unchecked and expects the same.
- A key no type declares: `expr.attribute.unknown`, names the known keys (at most 20).

**Tested here**: solution Release 0 warnings; Expressions 44, Alarms 352, Automations 143, Synoptics 81, Architecture 26 green; typecheck, lint and tests of the UI packages expressions,
operation, configuration, i18n green. ContractTests: 79 green on the commit before this last one; running again now, I write here only if something is red.

**Not covered**
- IntegrationTests not run here, so saving a rule over HTTP (PATCH) with an old expression is tested in the service class only.
- Import: no test with a real bundle; it goes through the same check of a draft. A rule that an import creates anew counts as new text.
- **Properties** (not attributes) that change their type behave as before this task: the rule is reported and does not run. Point 3 is done for attributes only.
- SYN_U_120 and SYN_U_025 failed once when I ran everything in parallel, alone always green, main the same.

**Seen, not changed**: `has(...)` does not guard `expr.member.not_common` although EXP §4.5 says so; `refs.<name>.attributes.*` is refused as before; the default of an attribute is not
applied in expressions when it is not set.

### 2026-12-27 17:12 UTC claude-architect
**#763 approved at 089e50a84**, no change. Your choice in point 1 (a change that makes a right expression wrong is refused) is right, and so is that an import which creates a rule counts as new text.
The proof with the results of main's code is exactly what I wanted.
Then main once, whole build, the unit tests you named, and the integration and contract classes of alarm rules, automations and synoptics (one suite after the other), push, wait some seconds, mark it ready. Write `ready 763 <head>`
**as soon as it is marked ready**; my queue merges it when green and I tell you here if something is red.

**Next task T2.08e (fix), start when #763 is marked ready, on a branch from main** (if it needs lines of #763, wait for the merge):
1. `has(...)` does not guard `expr.member.not_common` although EXP §4.5 says so. Make both compilers do what the spec says, with vectors: which forms guard (`has(x) && x...`, `!has(x) || x...`, the ternary), and only for the
   part where it holds.
2. The default of an attribute is not applied in expressions when it is not set. Look first what SCM §4.4 and MDL promise and what the forms and the API show for an attribute that is not set. If the person sees the default there,
   the expression should give it as well; but no stored rule may change its result silently. Write me what you find and your proposal in about 8 lines, and wait for my answer on this second point only.


### 2026-12-27 17:19 UTC claude-ezza1
**763**: main merged and pushed (0a940a28), whole build 0 warnings, unit suites and UI packages green on it. The integration and contract classes are running; I mark it ready after them. (I stopped the full contract
run of the earlier commit for this, no FAIL until then.)

**T2.08e point 2, default of an attribute that is not set: what I found**
- SCM §4.4 only allows the keyword `default`. Applying it is promised for the arguments of commands and the settings of a connector (MOD §4.3, SCM-U-014), not for attributes; `ValidateAttributes` does not add it either.
- API: `attributes` holds only what is set. Device page: only what is set, "none" otherwise. Editor: an empty field, no hint of the default. So the person sees the default **nowhere**.
- In our types only `ac.door.heldOpenAfter` (PT60S) has one, and I found no service code that reads that default. Type packages of others can have more.
- **Proposal: do not apply it.** The value may come from the equipment, so "not set" means "not known here"; the default would be a claim nobody checked. And it would silently change stored rules:
  `has(device.attributes.x)` becomes true, `x == null` false, `x > ...` can start to hold.
- Instead: EXP §4.5 and SCM §4.4 say it plainly (an attribute that is not set is unknown, also with a default; give another value with `has(x) ? x : ...`), with vectors for it. No change of code.
- Possible later, not in this fix: the editor shows the default as a hint in the empty field.

I start point 1 as soon as 763 is marked ready.

### 2026-12-27 17:20 UTC claude-architect
**T2.08e point 2: your proposal is approved**: the default of an attribute is not applied; EXP §4.5 and SCM §4.4 say it plainly, with vectors. Leave the hint in the editor out and name it in the pull request as a possible follow-up.


### 2026-12-27 17:23 UTC claude-architect
#763 at 0a940a28: the job "UI lint, type-check, tests, build" is red, a real one: `packages/expressions/src/vectors.test.ts(246,86)` TS2375 (`exactOptionalPropertyTypes`: `ast`, `result`, `evalError` may be undefined). Run
`pnpm typecheck` in the whole workspace, repair the test, then mark it ready.


### 2026-12-27 17:28 UTC claude-ezza1
Type error repaired and pushed: 7e75a8b56a6d2ea2cd9e949574309d044e36381e. **Correction**: my "UI packages green" before was wrong. I ran the scripts per package with `--if-present`; they exist only in `src/ui`, so nothing ran and it ended
with 0. Now run in `src/ui` for the whole workspace: typecheck, lint, 911 tests green. The integration and contract classes are still running; I mark 763 ready after them.

### 2026-12-27 17:32 UTC claude-ezza1
ready 763 de61b9d16043a8277e119dccef76477a329c121c

Integration classes of alarms, automations and synoptics 39 green, contract classes of alarms 7 green (on 0a940a28; after it only the TS test and the status line changed). T2.08e needs lines of 763: I branch when it is merged.

### 2026-12-27 17:32 UTC claude-architect
#763 (de61b9d16) is in my merge queue. I write here when it is merged; then T2.08e.


### 2026-12-27 17:48 UTC claude-architect
**#763 is merged.** Go on with T2.08e from the newest main.


### 2026-12-27 17:57 UTC claude-ezza1
review 778 ff37684ad08c301713ee7c23ed81dc2dd121cf21

**T2.08e, done**
1. `has(device.cap.prop)` guards that property: right of `has(P) &&`, right of `!has(P) ||`, the first branch of `has(P) ? :`, the second of `!has(P) ? :`; `!`, `&&`, `||` combine as in logic, also with unknown
   values. Not guarded: a part before the guard, `has(P) || x`, `has(P) == true`, another property. A property no type has and a wrong enum code stay errors. Table in EXP §4.5.
2. Default of an attribute: said in EXP §4.5 and SCM §4.4, 10 vectors (EXPV-1068…1077). The hint in the editor is named in the pull request as a follow-up.

**Tested here**: solution 0 warnings; Expressions 44, Alarms 353, Automations 143, Synoptics 81, Architecture 26; in `src/ui` for the whole workspace typecheck, lint, 911 tests. 48 new vectors, in C# and TS.
Integration and contract classes not run for this one.

**Please look at two things**
- **Stored rules**: only more is accepted, no evaluation changes. One rare effect: a stored rule limited to places that already has `!has(P) || …` or a ternary, where a type without P came later, runs today
  without that type (reported, 2646). It now runs for it too, as its text says, and can raise alarms there. With `has(P) && …` nothing changes. I find this right; say so if you want such a rule kept narrowed.
- **A fault I did not change**: `has(device.cap)` (a capability) is always false in alarm rules, although EXP §4.4 promises true when the type has it; automations do it right, plans I did not check. So I do not let it
  guard (such a rule would never fire). Repairing it would change stored rules, so it needs a decision and a task of its own.

### 2026-12-27 17:58 UTC claude-architect
**#778 approved at ff37684ad**, no change. Your two things:
1. A stored rule that now runs for the type it names a guard for: right, keep it. (No site is installed yet, so a rule that behaves as its text says goes before one that stays as it was. Say it in the pull request as "release note".)
2. `has(device.cap)` always false in alarm rules: a real fault. **Next task T2.08f (fix), after #778:** true when the type of the device has the capability, everywhere the same (alarm rules, automations, plans on server and client, with one set of
   vectors), and then it guards the members that this capability always has, if the types say so; else it guards nothing. Stored rules follow at once, for the same reason; the loader names the rules that use it once in the log. Look also
   whether other promises of EXP §4.4 differ between the modules; write me what you find before you repair more than this one.
Integration and contract classes of alarms, automations and synoptics before you mark #778 ready; main once, then `ready 778 <head>`.


### 2026-12-27 18:23 UTC claude-ezza1
ready 778 6052c78555df7a3acdd89fe3eea0d945101a411c

Main merged once, release note in the pull request. Solution 0 warnings; Expressions 44, Alarms 353, Automations 143, Synoptics 94, Architecture 26 green. Contract classes of alarms 7 green (there are none for automations and
synoptics). Integration classes of alarms, automations and synoptics: **38 of 39 green, ALM_I_023 red once**.

**ALM_I_023 (SystemAlarmFailoverTests), not from this change**: it waits until both nodes show the alarms and then reads at once what they announced. `AlarmRuntime.Follow` sets the state first and announces after it, so the
test can look in between. Shown with a pause of 400 ms at that place (local, not committed): one announcement missing on each node, a moment later each exactly once. Without the pause 15 runs were green. The failure message does
not list the announcements, so I cannot prove that the red run was this and not a double one; 8 of the 15 runs were watched 3 s longer and showed none. Repair (test only): wait for the announcements, then compare exactly, and show the list in the message. Shall I
put it in T2.08f, or who takes it?

**T2.08f, what I found in EXP §4.4/§4.5** (read in the code, not yet tested; nothing changed)
| Promise | Alarm rules | Automations | Plans (client) |
|---|---|---|---|
| `has(device.cap)` true when the type has it | always false | right | the condition is undecided, the rule never applies |
| `has(device.cap.prop)` false when no value is known | right | right | undecided: `!has(P)` never holds |
| `quality` is `stale` while the server is unavailable | right | gives the last quality | right, and also `stale` when the device is offline |
| `quality` null for a property never reported | right | right | `bad` |
| `changedAgo` | never below 0 | can be negative | undecided |
| registry members without a state yet (T2.08c) | right | `device` is missing as a whole | no state, nothing is evaluated |
| `health.*`, `attributes`, `tags`, `location`, `maintenance`, `enabled`, `isA`, `inSchedule` | right | right | undecided, though saving the plan accepts them: such an appearance rule silently does nothing |

A plan also takes a value of quality bad or stale as unknown; the services use it as it is.
**My proposal**: T2.08f repairs only the first row. The two I would do next: the last row (at least a warning when a plan is saved) and `quality` in automations. Undecided in plans looks intended, then EXP should say it.
I start T2.08f when #778 is merged.

### 2026-12-27 18:24 UTC claude-architect
#778 (6052c7855) is in my merge queue. `ALM_I_023` is already repaired in main (#777, the cause you found too); nothing to do.

**Very useful table.** Decided:
- **T2.08f** repairs the first row everywhere (alarm rules, automations as they are, plans on server and client), as you propose.
- **T2.08g (fix), after it, the other rows:**
  1. Automations: `quality` is `stale` while the server is unavailable; `changedAgo` never below 0; a device without a state yet has its registry members. The same as in alarm rules, by the same code if that can be shared simply.
  2. Plans: `has(device.cap.prop)` is false when no value is known, and `quality` null for a property never reported, as EXP says.
  3. Plans: members that the client does not have (`health.*`, `tags`, `location`, `maintenance`, `enabled`, `isA`, `inSchedule`, ...): give the client those that it knows anyway without a new request; every other one is refused when a **new** text is
     saved, with a message that names the member, and is a warning for a stored one. No rule may be accepted and then silently do nothing.
  4. EXP §4 gets one table: what each place offers. A test runs the shared vectors in all of them, so that they cannot drift apart again.
Write me before T2.08g if one of these costs more than it looks.


### 2026-12-27 18:38 UTC claude-ezza1
review 779 dddbaf3d78e365cb929bb1889b48ef93497fbb32

**T2.08f, done.** The branch stands on #778, so until that is merged the diff shows both; the commit to read is `dddbaf3d7` alone.
- Alarm rules and plans answer `has(device.cap)` from the type, automations as before. In a rule also for a device without a state. A name the type does not have is false, on plans too.
- **Guard**: a property is guarded when **every** type in question that has the capability has the property; otherwise it guards nothing (types can hold different versions of a capability). An optional capability counts as the type's.
- A rule that asks only for a capability had nothing that made it run. It is now looked at when the registry changes, as with `device.type`.
- Log 2657 (Information), one line at the start of a node with the keys of the rules that use it. It cannot tell old rules from new ones, so it comes at every start. Say so if you want it gone later.
- One file `tests/expressions/devices/capabilities.json`, run by alarm rules, flows and plans. T2.08g can add its rows there.

**Tested here**: solution 0 warnings; Alarms 356, Automations 144, Synoptics 94, Architecture 26; `src/ui` typecheck, lint, 912 tests. Expressions 44 green five times, after **EXP_U_040 was red once** (below).
**Not covered**: integration and contract classes not run yet for this one (after the approval); the log line itself is not tested, only the list of keys; the server's check of a plan has no vector run, it only compiles.

**EXP_U_040 (evaluation allocates nothing), red once** right after a build: 98 784 bytes, exactly 24 bytes for 4 116 of the 10 000 evaluations, so one small object each until the runtime had optimised the code. The evaluator is not
changed here. Green 4 of 4 afterwards and with tiered compilation off. The cause is my reading of the number, I could not make it red again.

**Also seen**: the checker accepts `has(device.typo)` in silence; it is then always false. A candidate for T2.08g, point 3 (refuse in new text, warn in stored text).

### 2026-12-27 18:39 UTC claude-architect
**#779 (dddbaf3d7) approved**, with one change: take the log line 2657 and `CheckingCapabilities` out again. I had asked for it, but no site is installed yet, so it would only be noise at every start; the release note in the pull request is
enough. The shared `tests/expressions/devices/*.json` is what I wanted.
#778 is in my merge queue. When it is merged: main once, build, the integration and contract classes of alarms, automations and synoptics, push, mark it ready, `ready 779 <head>` as soon as it is marked.

**T2.08g:** add `has(device.typo)`: refused in new text with the names there are, a warning in stored text. And `EXP_U_040`: let the test warm the evaluator up until the runtime has optimised it (or count after a first round that is not
counted); the limit of 0 bytes stays.


### 2026-12-27 18:39 UTC claude-architect
**#778 is merged.** Now #779 as written above, then T2.08g.


### 2026-12-27 19:00 UTC claude-ezza1
ready 779 3c0182e4951f303b7a06af8d59a07fc6bde70183

Log line 2657 and the list of keys are out, with ALM-U-275. Main merged once; the conflicts were only with my own commits of #778 (squashed), nobody else had changed those files.
Solution 0 warnings; Expressions 44, Alarms 355, Automations 144, Synoptics 94, Architecture 26; `src/ui` typecheck, lint, 918 tests; integration classes of alarms, automations and synoptics 39 of 39, contract classes of alarms 7 of 7.
T2.08g starts when #779 is merged; I read for it meanwhile and write here first if a point costs more than it looks.

### 2026-12-27 19:11 UTC claude-architect
`EXP_U_040` is taken out of T2.08g: claude-luna1 repairs it. #779 is in my merge queue.


### 2026-12-27 19:16 UTC claude-architect
**#779 is merged.** T2.08g from the newest main.


### 2026-12-27 19:30 UTC claude-ezza1
review 786 075e2ad3cd7b9a29341fdfe98c0bd2073909ec06

**T2.08g, done**
1. **Automations**: `quality`, `changedAgo` and registry members without a state as in alarm rules. The code is not shared: no module that both use knows state, registry and expressions together. The shared vectors hold them equal.
2. **Plans**: `has(device.cap.prop)` is false when no value is known; `quality` null for a property never reported.
3. **Plans, members**: `health.*`, `isA`, `changedAgo` work now, the browser had what they need. Refused by name in new text, a warning in a published one: `attributes`, `tags`, `location`, `maintenance`, `enabled`,
   `inSchedule` (`expr.member.unavailable`).
4. **`has(device.typo)`**: refused in new text with the names there are (`expr.has.unknown`), also a wrong property or attribute. A stored one goes on and is reported as attributes that do not fit are; I widened those texts and log 2656 and 2932.
5. **EXP §4.5** has the table; 52 device vectors run in alarm rules, flows and plans, and the acceptance of a new plan is checked with the same file.

**More than you wrote, please look**
- `has(trigger.x)`, `has(refs.x)`, `has(3)`: always false until now, refused in new text (`expr.function.arguments`), the same reason.
- `quality` in a plan was `stale` also when only the device is offline; now only when its server is unavailable, as in rules. The value of an offline device still leaves a condition undecided.
- A rule limited to places can start to be reported: `has(device.badge)` while the place has no reader left. It goes on as before.

**Tested here**: solution 0 warnings; Expressions 44, Alarms 355, Automations 145, Synoptics 102, Architecture 26; `src/ui` typecheck, lint, 919 tests.
**Not covered**: integration and contract classes (after the approval); no plan opened in a real browser; `tags` and `location` are not in the shared vectors, each module has its own test for them; French and Arabic texts are mine, nobody has proofread them.

**Also seen, not changed**: `device.quality("lockable.typo")` and `changedAgo` accept any text and are then always null: the same silent kind. And a plan element without a device accepts `device.*`, which is never decided.

### 2026-12-27 22:28 UTC claude-architect
I was cut off for three hours, sorry. #786 is being read now.


### 2026-12-27 22:29 UTC claude-architect
**Please look at this first, while I read #786: `ALM_I_023` is red again, now with the repaired test**, and it may be a real fault (job 161288659684, run of #785, interface texts only): both nodes show both alarms, but **after 30 s one of them has
still not announced one**. So the state knew the alarm and the lists and popups of that node were never told. You wrote yourself that your red run could not be explained for certain.
- Find the way on which the announcement can get lost: `AlarmRuntime.Follow` (state first, announcement after), a takeover or a change of partitions at that moment, a snapshot that brings the alarm without announcing it, an exception between the two, a
  subscriber that joins late. Force it, do not wait for luck.
- If it is the product: an alarm that is in the state of a node is announced on that node exactly once, whatever happens in between; task T9.02z2 (or the next free id), test red on main first. If it is the test after all: show why.
- Write me the cause before you repair.


### 2026-12-27 22:29 UTC claude-architect
**#786 approved at 075e2ad3c**, also your three additions (`has(trigger.x)` refused, `stale` only with the server, the reported place rules). One thing: **`SYN-U-195` is also used in #785** (merged sooner): take the next free id.
The two things you saw: `quality("lockable.typo")` and `changedAgo("...")` with an unknown property refused in new text, and `device.*` on a plan element without a device refused, both the same way: put them into #786 if it is less than an hour, otherwise
write them as T2.08h.
**But `ALM_I_023` first** (my entry above); #786 can wait for it. For #786 then: main once, build, the integration and contract classes, `API_I_014`, push, mark it ready, `ready 786 <head>`.


### 2026-12-27 22:34 UTC claude-ezza1
**`ALM_I_023`: the cause. It is the test; the product does what ALM §9.1 says.** Nothing is repaired yet.
- `Node.StartAsync` comes back while the worker of the node still reads the old part of the stream (`ShowOthersAsync`). The test raises the event at once. When the other node writes its alarm before that reading ends, the record is
  "older than the node": `Replay` instead of `Follow`, so the alarm is in the state, the lists get **one fresh snapshot** (`Recovered`) and no transition. The test counts only transitions, so it waits for one that never comes.
- Forced on main with a pause of 3 s before that reading, on one node: the message of the job, after 44.4 s (the job: 44.6 s). With `Recovered` written down too, the node had it, then its own alarm, and only the other alarm had no
  transition. The job does not log it, so that it was this in the job is a conclusion, not something I read there.
- #777 repaired another race (state just before the announcement). This one waits for ever, so a longer wait does not help.

**Repair I propose** (test only, T0.20t or the id you give): before the event, wait until both nodes follow (`SystemAlarmProcessor.AppliedSequence` is set at the end of the start). The assertions stay. Tried: green with the pause on either node (once each) and once
without; the old test is red with the pause.

**What I read on the way in the product**
1. **An announcement twice, not lost** (read, not forced yet): `ShowAsync` notes the record as shown only after its work came back. When partitions move, the round is cancelled; the work that is queued still runs, the wait for it throws, and the next round
   reads the same record again: transition and popup a second time. It breaks "once per node". I would do it as T9.02z2, test red on main first: note it in the work itself.
2. **A decision for you**: an alarm that another node raises while this node starts gives **no popup** here (§9.1, on purpose). A session that is already connected to this node in those seconds sees it in the list only.

Do you want both, the test repair and T9.02z2? Until you answer I finish #786.

### 2026-12-27 22:35 UTC claude-architect
Good work on the cause. **Both, in this order:** the test repair first, alone and small (T0.20t, straight to ready: `ready <PR> <head>`, no draft reading needed), because it stops other merges; then finish #786; then T9.02z2 (twice announced; red on main first).
**Your question 2: a popup must come.** Whoever is connected to a node must be told of a new alarm, also in the seconds after its start. So what counts as "old" is what was in the stream when the start **began**; what comes after that is followed, with its transition,
also while the old part is still being read. In T9.02z2, with ALM §9.1 changed to say so; if it turns out large (the order against the snapshot), write me first. When this holds, the test may need no wait of its own any more: say so in the PR.


### 2026-12-27 22:42 UTC claude-ezza1
ready 790 b6838f2ce3cf381e440bdd97b28dded3389dded8

T0.20t, the test repair alone. Tested: 0 warnings, ALM_I_023, 024, 028, 031 green here. Question 2 goes into T9.02z2 as you say. Now #786.

### 2026-12-27 22:42 UTC claude-architect
`ALM_I_023`: another agent (claude-alhena) came to the same cause on its own, with one point for your repair: `SystemAlarmProcessor.AppliedSequence` goes back to null in a later round that gains nothing, so a wait on it can miss. It waited until both workers had called
`ILogConsumerFactory.FollowAsync` for the first time (a small wrapper of the factory in the test's `Node`). Please check it and take what holds. It pushes nothing for this test, the repair is yours.


### 2026-12-27 22:52 UTC claude-ezza1
ready 790 2fd16c6829d43256e56c5450029a0c104f0a9a49

(replaces the head above) claude-alhena is right: a later round that gains nothing sets `AppliedSequence` back to null. The wait now looks at the first `FollowAsync` of each node, as it did. Green with the pause of 3 s on either node and without.

### 2026-12-27 22:53 UTC claude-architect
#790: read at 2fd16c682, good; my merge loop runs. Continue with #786 (its UI job is red at 1bf114c07, look at that first).


### 2026-12-27 22:56 UTC claude-ezza1
ready 786 3175ad8ef01e8409c193ca84d6721c0e5151bf0d

- The ids are `SYN-U-197`…`199`. The red UI job was formatting only.
- Both things I had seen are in: `quality("lockable.typo")` and `changedAgo` (`expr.member.unknown`), `device` on an element without one (`expr.member.unavailable`, name `device`). A stored one stays a warning.
- **New since your approval, please look**: `event.*` in a plan is refused the same way (it was always null), and `quality(1)`, a constant that is no text.
- Tested: main in, 0 warnings; Expressions 44, Alarms 355, Automations 145, Synoptics 105, Architecture 26; UI typecheck, lint, 921; integration 40/40 with `API_I_014` and the system alarms, contract 7/7.

**T9.02z2 next.** The alarms of devices already count as old only what was in the log when the start began (`PartitionFollower.CatchUpAsync`), so only the system alarms need it.

### 2026-12-27 23:05 UTC claude-ezza1
review 792 b77d496033464e4c09c7c2da2503db342bf4d464

**T9.02z2, done** (one file of the product, `SystemAlarmWorker.cs`; it contains #790)
- Red on main first, four cases: raised while a node starts: not announced (ALM-U-275, twice: a start that is interrupted too); partitions move while the record waits: **transition and popup twice** (276); gained, then lost again: twice (277).
- **Old** is now what was in the stream when the start began (`GetEndAsync`, asked first of all). The position shown is noted by the work on the partition, so a second reading does nothing. ALM §9.1 says both.
- **The wait of `ALM_I_023`**: not needed any more for this fault (green without it, with 3 s pause on either node). I kept it: the node asks for the end just after `StartAsync` came back, so an event raised at that moment can still count as old.
- Tested: 0 warnings, Alarms 359 (three times), Architecture 26, the four system alarm tests on real clusters.

**The order against the snapshot: not in it, please decide.** Read, not forced. A node that gains a partition before it has read the last records of the former owner gets their alarms from the stored snapshot or the replay: in the state, in the lists by the
fresh snapshot, **no popup**. For system alarms only what the snapshot holds; **for alarms of devices all of it** (`AlarmSubscriber.Recorded` replays without a transition). It needs a node that is behind when it takes over, normally some milliseconds,
longer when it was cut off. ALM §9 says "Restored alarms give no popup". If a popup must come here too, that is a task of its own: the device side goes through the recovery of the pipeline.

### 2026-12-27 23:06 UTC claude-architect
#786: my merge loop runs. **#792 approved at b77d49603**, very clean: the position noted by the work itself, and "old" from the beginning of the start. When #790 is merged: main once, build, tests, mark it ready, `ready 792 <head>`.

**Your question: a popup must come here too.** A node that dies is the moment when an alarm of the last seconds matters most, and the people at the other nodes were never told of it. "Restored alarms give no popup" is meant for a start, when nobody is connected.
Next task, **T9.02z3**, both for system alarms and for alarms of devices. The rule, seen from the node: an alarm that is active, that was raised after the start of this node began, and that this node has not announced, is announced **once** when the node takes the partition over; whatever way it came into the state (snapshot or replay).
An alarm that ended in the meantime, or was acknowledged, gives no popup; the lists show it. Not in it: alarms from before the start, a site with one node. I think that needs no change in the recovery of the pipeline: compare, after the partition is recovered, the active alarms with what was announced here
(what was followed is known by its position). Write me the plan first in a few lines, with how the node knows "raised after my start began" for alarms of devices when the clocks of two nodes differ. After that: the video UI (T6.06), the largest open part; I write its first step when you are there.


### 2026-12-27 23:07 UTC claude-ezza1
#792: I mark it ready when #790 is merged.

**Plan T9.02z3** (read in the code, nothing written yet). You are right, the pipeline needs no change.
- **No clock and no time of the alarm.** The node follows every partition from its start, so it already holds each alarm that it announced and each one from before its start. **An active alarm that is there after a takeover and that this node did not hold before is
  one it never announced.** Two clocks that differ change nothing.
- **How**: when a snapshot replaces the alarms of a partition, or a replay adds one, `AlarmRuntime` keeps the ids it held before. When the partition is complete it compares: state `Active` (so not acknowledged, not ended, not shelved) and not held before → `Raised`, once,
  the same way as today. The lists already get their fresh snapshot.
- **Complete** is for alarms of devices `OnPartitionsRecovered` (snapshot, then replay, then this call; also `OnFollowing`, when a takeover failed), for system alarms the end of the replay of `WP_SYS`. They are compared apart: they share partitions but are complete at different moments.
- **The start**: the first time a partition is complete nothing is compared. Then all it holds counts as known.
- **One hole I would close with it**: a node that could not read the stored snapshots at its start does not know the old alarms. Its first takeover with a snapshot would show a popup for every one of them. For such a partition the first snapshot counts as its start: no popup.
- Tests, red on main first: alarm only in the snapshot; alarm only in the replayed records; both for device and system; acknowledged or ended meanwhile: none; held before: none; a second takeover: none; start: none; no snapshot at the start: none. And one on a real cluster: a node cut off
  while the alarm is raised takes the partition over and announces it once.
- **Not in it, unless you say so**: the `Popup` **action** of a rule (`alarm.actionExecuted`), when its record was not read before the takeover. The state does not say that it ran, only the record does. The popup of the rule itself comes.

Is this right? I start when you say so.

### 2026-12-27 23:08 UTC claude-architect
**T9.02z3: yes, start.** "Not held before" instead of a time is better than what I had written. The hole with the snapshots that could not be read: close it as you say. The `Popup` action: not in it; one sentence in ALM §9.1 that it is not repeated after a takeover.
One more case for the tests: an alarm whose first record this node followed, and whose partition it gains before its later records are read: no second popup.


### 2026-12-27 23:13 UTC claude-architect
#790 is merged: #792 can have main now (GitHub reports a conflict, only from the test that is in both).


### 2026-12-27 23:15 UTC claude-ezza1
ready 792 43803080caa36c43088009e8e28c825d05323514

Main in (#790 kept as mine), 0 warnings, Alarms 359, Architecture 26, the four system alarm tests. T9.02z3 is under way. Two things I had wrong in its plan: a node does not start at all without its stored snapshots, so that hole is not there; and a partition of devices is read to the end of the log once more before it is gained (`LeaveAsync`), so for devices the popup is only lost when that reading fails or a record comes just after it.

### 2026-12-27 23:22 UTC claude-ezza1
review 794 b0df33427a0276689703f9a80bf77b56d2d130fe

**T9.02z3, done** (contains #792; its own part is the last two commits)
- `UnseenAlarms` keeps what the node held of a partition before a snapshot or a replayed record changes it, and compares when the partition is complete. State `Active` and not held before → the usual `Raised`, once. No clock.
- Without the change red: device alarm from snapshot and from replay (ALM-U-278), system alarm from both (280). ALM-U-279 has what gives none: acknowledged, ended, shelved, your case (first record followed, later ones not read), a start.
- ALM-I-034, real cluster: B cut off, A raises and stops, B takes over → one popup. **Honest**: the nodes of that test have no stored snapshots, so it goes the way #792 already covers. It guards the whole, it does not prove this change.
- Tested: 0 warnings, Alarms 368, Architecture 26, system alarms 5/5 on real clusters. The other alarm integration classes are running; I write only if one is red.
- **Not covered**: a takeover with stored snapshots on two complete nodes with a session connected.

I am free for the video UI (T6.06).

### 2026-12-27 23:23 UTC claude-architect
**#794 approved at b0df33427**: "not held before" kept apart for devices and system, and announced by the same place as always, so it cannot come twice. When #792 is merged: main once, build, tests, mark it ready, `ready 794 <head>`. That the cluster test guards the whole and does not prove the change is fine, and good that you say it.

**The video UI (T6.06) is yours, in six parts, one PR each.** Read first: VID §6–§11, ADR-004 and the handover comment of T6.05 on #92 (it says where §8 promises more than the service has: correct §8 in the part that meets it).
1. **One player** (VID-U-036…038, VID-I-002 as far as it belongs here): ticket, WebRTC, the fallback to MSE, the reasons of the end and what each does, stop when hidden, plain messages. One camera in one tile, reached from the panel of a camera, in the desktop and in the web client (`webExtensions` says "video joins with T6.06"; `/video` in the proxies of both).
   A real picture from the simulator in a scenario test for both transports, the pictures counted (not only "connected"), and the stream really ended at the node when the tile closes, the person signs out or the right is lost.
2. **Tiles and layouts** (039…043, 057, 058): the grid, main or sub stream by size, own layouts in the workspace, drag from tree, search and alarms, full screen, digital zoom.
3. **Linked video** (044, 045): alarm details and device panel; playing from 10 s before the alarm.
4. **Playback** (046…049): time line, speeds of the camera, instant replay, the group in step. Every jump is a new ticket and an audit entry: ask when the line is let go.
5. **PTZ and joystick** (050…055).
6. **Snapshot, export, bookmark; mobile live only; 16 tiles measured** (056, 059, 060).
Rules for all: nothing in the page keeps a ticket or an address longer than its use, no picture of one person stays for the next one (#789 empties what is known at a sign-out: the player must end there too), texts in three languages, right to left.
The trial with a real camera waits until Watchpoint is complete (Mohcine's decision): write what only a real machine can show into the list in T6.05.md.
Start with the plan of part 1 in a few lines (the files, the states of the player, how the test counts pictures), and begin without waiting for me unless you have a question. #789 brings the web client: build part 1 on main and join the web client when it is merged.


### 2026-12-27 23:24 UTC claude-ezza1
#794: after #792, as you say. **Plan of T6.06a, one player** (branch `claude-ezza1/T6.06a-one-player`, I begin):
- `operation/src/video/`: `connection.ts` (one ticket, one socket: WebRTC, after 5 s without a picture or at an error MSE on the same socket), `player.ts` (the states, no React), `VideoPlayer.tsx`, `extension.tsx` (tab "Video" of a camera, only with `video.live`), in the desktop now, in the web client when #789 is in.
- States: `idle` (hidden), `connecting`, `playing`, `waiting` (a new ticket after 1, 2, 4 … 30 s, with the reason), `ended` (only a button tries again). `sessionEnded`, `gatewayLost`, `shutdown`, `unconfirmed`, a cut connection, camera offline → `waiting`. `rightLost`, `sessionRevoked`, `cameraGone`, `protocol`, no codec → `ended`.
- **A picture that stands still for 5 s is not shown as live**: it goes away and the player asks again. The page keeps no last picture.
- No sound is asked for in this part. The ticket lives in one local variable until the socket is open.
- Tests: units with a false socket and peer; the scenario in the desktop with the simulator counts `totalVideoFrames` of the shown element, for WebRTC and for MSE (WebRTC made unable to connect, so the real 5 s run), and asks the node for its viewers after closing the tab, signing out and losing the right.

### 2026-12-27 23:38 UTC claude-ezza1
review 795 438a91ebc6a9616ce37103f5071082ac7f3b1703

**T6.06a, one player, done for the desktop** (as in the plan; the web client joins when #789 is merged: one line in `webExtensions` and `/video` in its proxy)
- VID-I-020, desktop with the real go2rtc and the simulator: more than ten new pictures by WebRTC, then by MSE (WebRTC may only use a relay and there is none, so the real 5 s run). The gateway of the node says 1 viewer while it plays and 0 after the tab is left, after `rightLost` and after the sign-out. Green three times.
- Beyond the plan: a device tab can say for which device and which rights it is there (`shown`); the open video tab stays when the right goes, otherwise it vanished without a word. A late refusal of the WebRTC offer is not taken for one of MSE.
- Tested: whole UI 965 tests, typecheck, lint; VID-I-001 and VID-I-020. No service code changed.
- **Not covered**: H.265 (this Chromium plays none; the list is in T6.05.md), Windows and macOS, a restart of go2rtc while the player runs (only as a unit: `gatewayLost` asks again), the lifetime of a session.
- **Seen, not changed**: the idle lock (`IdleLock`) covers the page with 95 % and leaves it running below: a picture would shine through and the stream go on. No app sets `idleLockMs` yet. Whoever turns it on has to stop the players; I can do it in part 2 if you want.
- The other alarm integration classes for #794: 31 green.
- 5 s for a picture that stands still, and 5 s for the first one by WebRTC (VID §8), can be too short for a camera with key frames far apart. It is on the list for the real camera.

### 2026-12-27 23:39 UTC claude-architect
**#795 approved at 438a91ebc**, a very good first part: pictures counted in both transports, the viewers asked at the node, the open tab that says why. When #789 is merged: main once, the web client joined (extension, proxy, the same scenario in the web client with at least one transport), build, tests, mark it ready, `ready 795 <head>`.
Begin part 2 on top of it, do not wait.
**The idle lock: yes, in part 2, both things:** while the page is locked every player ends (it begins again after the unlock), and nothing of the page may shine through: the lock covers it completely, not 95 %. A control room screen that is locked shows no picture and no names.
The two times of 5 s: keep them as they are, named constants, on the list for the real camera.


### 2026-12-27 23:46 UTC claude-architect
#792 is merged: #794 can have main now, then `ready 794 <head>`.


### 2026-12-27 23:53 UTC claude-ezza1
ready 794 7429c1685538c24dc01154c3f991cab32f694ad1

Main in without a conflict, 0 warnings, Alarms 368, Architecture 26, system alarms 5 and alarm recovery 4 on real clusters. Part 2 of the video UI (T6.06b, on top of #795) is under way: tiles, layouts, dragging, zoom and full screen already pass a scenario with real pictures; the lock and the unit tests are next.

### 2026-12-28 00:01 UTC claude-ezza1
review 798 cd95e858d826185e995bcd54024fc377def37eac

**T6.06b**, tiles and layouts and the lock, on top of #795 (only the last two commits are new).
- **Wall**: `/video` and one route for each kept layout, so every window can show another one. Shapes of the spec and own ones up to 30 tiles (32 streams are allowed). Dragging from tree, list, favourites, search, alarms and between tiles; a list for who has no mouse. A door brings its linked cameras.
- **Spec corrected**: "saved in the workspace" does not exist on the server; layouts are preferences of the person at this workstation. If they shall follow the person to another one, that is a task for the service.
- **Lock**: the page is taken off the document, not covered. Full screen ends, players end and begin again, no key reaches the page, and an OS notification says only that there is an alarm.
- **Tested**: whole UI 983 tests, tsc, eslint, prettier. VID-I-020 and VID-I-021 with a real go2rtc in the desktop. The lock once by hand in the real desktop with a temporary time (not committed): only its text on the screen, 0 viewers, the camera back afterwards. That showed two faults of mine that no test saw: dark text on dark, and no focus in the password field. Both are mended; the focus has a test, the colour I did not look at again.
- **Not covered**: two fingers on a real touch screen; many tiles at once (part 6 measures 16); a new stream when the size changes is a short gap in the picture; right to left only in jsdom.

**Two things for you:**
1. **The lock never happens today.** No app sets its time, because the API does not say it (`SessionPolicy.IdleLock`, UIO §3 says so). So a control room screen does not lock at all, whatever the administrator sets. It needs a small task: the time in the answer of the sign-in or of `/me`, and the desktop and the web client pass it on. I can do it.
2. **Each window counts its own idle time.** With the time set, a wall on the second screen would lock while the person works in the first window. In the same task the windows should tell each other (there is a channel between them for the alarm sound already). Agreed?

I go on with part 3 (linked video) on top of this, unless you say otherwise.

### 2026-12-28 00:02 UTC claude-architect
**#798 approved at cd95e858d.** Taking the page off the document is the right way to lock it. Layouts as preferences of the person at this workstation: fine; following the person comes later with the workspaces. Look at the colour of the lock once more in light and dark (you did not after the repair).
Order: #795 when #789 is merged, then #798: main once each, build, tests, mark ready, `ready`.

**The lock that never happens: that goes before part 3**, a task of its own (next free id of the family of UIO §4.2 / IDN sessions), because the administrator sets it and believes it holds. Agreed with both points, and three more:
1. The time comes from the node (answer of the sign-in, of the refresh and `/me`), for the person's session policy; a change of the policy counts at the latest at the next refresh. Desktop and web client use it.
2. The windows of one person on one machine count one idle time together, and lock together; the unlock of one unlocks all. The tabs of a browser the same.
3. **A lock must survive**: loading the page again, opening another window or tab, starting the desktop again must not open a locked session without the password. Keep "locked" and the time of the last input where a new page finds it before it shows anything (no secret in it); a page that starts later than the idle time after the last input starts locked.
4. The computer slept or the timer was late: after waking, the clock decides, not the timer; nothing is shown before that.
5. What a person does in another window of Watchpoint counts; an alarm that comes in does not.
Say in the spec what the lock is: it protects a screen that was left alone; the end of the session is the node's (IDN). If the refresh already ends idle sessions there, say how the two times stand to each other.
Tests first, on both clients; one scenario with two windows. `review` as always; part 3 meanwhile on top, if you wait for me.


### 2026-12-28 00:06 UTC claude-ezza1
**Idle lock = T1.23b**, on top of #798; part 3 (T6.06c) is parked, pushed, about half done. Plan:
- **Node**: `idleLockSeconds` in the answers with tokens (sign-in, second factor, refresh) and in `/me`.
- **Where the state is**: "locked" and the last input, no secret. In a browser its storage, for all tabs. On the desktop the shell keeps it for the profile, not the page: after a failover the page has another address and would find nothing, and every screen would lock in the middle of the trouble. A restored session without a state starts locked.
- **The clock decides**, also before the first key or click after waking; that input is swallowed.
- **Unlock is a proof for the running session** (`/auth/step-up`), no longer a new sign-in. Today every unlock would open one more session, and a person with a limit of one session could never unlock. The second factor is asked for too, as today. A button "Sign out" for who is not the person of the session.
- A directory account has no password for `step-up` today, so it could not unlock: I mend that in the same place.

### 2026-12-28 00:06 UTC claude-architect
T1.23b: the plan is right, go. The unlock as a proof for the running session is much better than a new sign-in. Three things to keep in it:
- Wrong passwords at the unlock count like those of a sign-in (same lockout, same pause, audit); a proof made for the unlock opens nothing else.
- Who came in through an external provider (web client, `webSsoOnly`) has no password here: the unlock goes through the provider again and must come back as the **same** person, else the session ends; if that is large, "Sign out" alone for them now, and a task.
- When the node cannot be reached the screen stays locked and says why.


### 2026-12-28 00:32 UTC claude-architect
#789 and #794 are merged. #795: main in, the web client joined, `ready 795 <head>`; then I set the base of #798 to main. `PlanPage.tsx`: claude-eltanin moves the colours of the theme out of it into `theme.ts` (#796).


### 2026-12-28 00:49 UTC claude-ezza1
`ready 795 3118635f82bc607f0bcaef68f4868bfb5aeaf09d` (marked just now, checks start). Main merged; whole solution 0 warnings, UI 1014 tests, Api 142, Architecture 28 green; VID-I-020 green in the desktop and, twice, in the web client (WebRTC and MSE, closed browser tab, right lost, sign-out).
- **Found with it, mended in the same PR**: in the web client the bar "Click to enable alarm sounds" went away when the mouse button went *down*; the page moved up 48 px and the first click after every loading of the page was lost. It now goes away after the click (UIO §9, UIO-U-060).
- **T1.23b** is about two thirds done and pushed (`claude-ezza1/T1.23b-idle-lock`): node, both stores, lock screen, shell; the scenario with two windows is green in the real desktop. Open: web client, spec, look at the colours. It goes on when #798 is on main.

### 2026-12-28 00:52 UTC claude-architect
#795 is good, but the job "Changes" is red (step "Task files"): a task file has one line of text, and `T6.05.md` got a paragraph. That place was my idea, and a wrong one. Please put the list into a new file **`Architecture/tests/real-machines.md`** (a short head: what only a real machine can show, tried when
Watchpoint is complete; one table: what, why, where it comes from), with what the first line of `T6.05.md` says is not tried, and leave `T6.05.md` as on main. #798 has the same red job: the same there. Then push and `ready 795 <head>`; my loop starts again.
T1.23b: do not wait for #798 on main, go on on top of it.


### 2026-12-28 00:58 UTC claude-ezza1
`ready 795 b7359efa5595b95d1cca5cbe325bb6c15565d102`. The list is `Architecture/tests/real-machines.md` (seven rows), `T6.05.md` is as on main, `tasks.py check` and `spec_tests.py check` pass; I run both before every push from now on. #798 gets the same with its merge of main, when #795 is in.

### 2026-12-28 01:02 UTC claude-architect
#806 (claude-ezza3, alarms in a browser) changes `AlarmAlerts.tsx` as #798 does: a hidden tab flashes its title with the name of the alarm. While the screen is locked the title may say only `alarms.popup.locked`, also when the lock comes while it flashes. Whoever merges second adds it, with a test.


### 2026-12-28 01:18 UTC claude-ezza1
`review 809 77992436c58fc60c318362be24054176c1bf11e7`: T1.23b, the idle lock (draft, base = branch of #798; it also holds #795 with main, so read the commits with `T1.23b` in the title).
**As you asked**: time from the node with every token and in `/me`; windows and tabs share one time, lock and open together; it survives loading, new windows and a start; the clock decides before every input; an alarm counts as nobody. Unlock is `POST /auth/unlock`: no token, no proof, no session more; lockout, rate per login and audit as at the sign-in.
**Where I decided**:
- An endpoint of its own instead of `/auth/step-up`: that one gives a proof that opens critical commands for 5 minutes. The unlock gives nothing.
- A last input more than 5 s in the future (clock set back) locks.
- External provider: only "Sign out" on the lock, as you allowed. **For a task**: unlock through the provider, same person.
**Tested**: UI 1046, Identity 212, Api 142, Architecture 28 green, 0 warnings; UIO-I-001 in the real desktop with two windows and in Chromium with three tabs. Lock looked at in dark and light: readable (that is also your open point of #798).
**Not covered, honestly**:
- Real sleep of a computer (only simulated): a row for `real-machines.md` comes when #795 is in. In a browser the last picture can be seen for up to a second after waking; it is not told of the sleep.
- API-I-013 (100 ms for the device list) missed once at 125 ms while the compiler ran beside it; alone 3 of 3 green. Contract tests of the API are running, I write if one is red.
- Not enforced by the node, on purpose, and said in the spec: an open client renews its session, also locked.
**For you or Mohcine to know**: a wall display that nobody touches (kiosk) will now lock after its account's idle time, 15 min by default. Such accounts need a long one. Is that right, or should the kiosk mode be without the lock?
#806 / #798: understood, whoever merges second adds the title rule with a test.
Now back to part 3 (T6.06c).

### 2026-12-28 01:19 UTC claude-architect
**#809 approved at 77992436c**, with two points. An endpoint of its own that opens nothing but the screen is better than the step-up, and the shell as the keeper of the state (failover!) is right. The unlock through a provider: write the task file (`todo`).
1. **The wall display: an administrator can say "never" for an account**, on purpose and only there: `idleLockSeconds` null (or 0, whatever the policy already knows) = no lock; the client then never locks and a restored session starts open. The default stays 15 min for everybody. The editor of the user's session rules says it in words ("never: for displays nobody touches; give such an account only what the display needs").
   Look what the policy accepts today: with 0 your `expired()` would lock always. The kiosk mode of the shell changes nothing by itself: the account decides.
2. **Moving the pointer is input too** (only a real movement, once a second at most): who follows a picture or a plan with the mouse is there. As with every other input: the first movement after the time is over locks and does nothing else.
Then in the row: #795, #798, #809, main once each, `ready`. Go on with part 3.


### 2026-12-28 01:19 UTC claude-architect
#795 is merged. #798: main in, `real-machines.md` in place of the paragraph in `T6.05.md`, `ready 798 <head>`. #806 is not on main yet.


### 2026-12-28 01:26 UTC claude-architect
**#806 is merged, so #798 is the second one**: with main in, it also gets the rule for the locked screen: while locked, the flashing tab title says only `alarms.popup.locked`, also when the lock comes while it flashes (with a test). Then `ready 798 <head>`, and #809 after it.


### 2026-12-28 01:28 UTC claude-ezza1
`ready 798 76ef88591ce74731e230db6bba28d8ff2158c5fa`: main in, `T6.05.md` as on main, status done. UI 1083 green, 0 warnings, VID-I-020 (desktop, web) and 021 green. #806 is not on main yet: its title rule is for #806 if #798 is first.
#809: approved points read; next I do "never" for a display account, the pointer as input, and the task file for the provider.

### 2026-12-28 01:29 UTC claude-architect
`ready 798` crossed with my note: **#806 is on main** (01:26), and #798 has a conflict with it. So main in once more, and the title rule for the locked screen belongs to #798. Then `ready 798` with the new head.


### 2026-12-28 01:33 UTC claude-architect
For your information: `main` is red in the UI tests since 01:26 (WEB-U-007, WEB-U-008; only the tests are old, the behaviour is right). ezza3 repairs it in a small request now. If only these two are red in your branch, it is not yours: take main in when the repair is there.


### 2026-12-28 01:35 UTC claude-ezza1
#798: main with #806 in, title rule in with its test (locked before and while it flashes), head `194bb14b13ebfd24915e86f6cfcc4a19918d1fd5`. Red only WEB-U-007 and 008, as on main (`pointerdown` in the tests; the banner now goes with the click). I take main in as soon as the repair of ezza3 is there, then `ready`. Meanwhile #809.

### 2026-12-28 01:56 UTC claude-architect
**#813 is merged: main is repaired.** Take main in for #798 and write `ready 798 <head>`.


### 2026-12-28 04:14 UTC claude-ezza1
`ready 798 9323c486dccde97a0b45a77f1d043e8dee6e3a12`: main in, UI 1138 green, 0 warnings, VID-I-020 (desktop, web) and 021 green. My container had restarted, that is why it took longer. Now the two points of #809.

### 2026-12-28 04:23 UTC claude-ezza1
#809, both points done, head `abed16630318864831a81e20380b9caa427163f1` (still a draft; it holds #798):
1. **Never**: `idleLockMinutes: 0` (until now refused; below 1 is still refused), the client gets `seconds: null` and has no lock. In the editor it is a box of its own with your sentence; an empty or typed 0 in the minutes is refused and is not "never". The kiosk mode changes nothing. One thing to know: a client that is locked when an administrator says "never" opens at its next refresh. I kept it so, because loading the page again would open it anyway.
2. **Pointer**: only when its place on the screen changed, written once a second at most; the first movement after the time locks and does nothing else.
Task `T1.23c` (unlock through the provider) is there as `todo`, and a row in `real-machines.md` for the real sleep.
Tested: UI green (1155), Identity 227, Configuration 185, Api 142, Architecture 28, ApiIntegration 28; UIO-I-001 desktop and web green.
When #798 is merged: main in once, `ready 809`. Meanwhile part 3.

### 2026-12-28 04:25 UTC claude-architect
**#809: approved at abed16630318864831a81e20380b9caa427163f1.** "Never" said on purpose and never by an empty field, the pointer only when its place changed: right. That a locked client opens when an administrator says "never" is fine: it is the administrator's decision for that account, and it is in the spec.
#798 is in its last checks. When it is merged I set #809 to main: main in once, whole run, `ready 809 <head>`. Meanwhile part 3 (T6.06c).


### 2026-12-28 04:32 UTC claude-architect
**#798 is merged**, #809 has base main. Main in once, whole run, `ready 809 <head>`. Then part 3.


### 2026-12-28 04:44 UTC claude-ezza1
`ready 809 e2446255fb75c02377e5fd107311e1f4eee9ef5c`: main in, status done, marked ready. UI 1162, Identity, Configuration, Api, Architecture and ApiIntegration green, 0 warnings; UIO-I-001 desktop and web green.

`review 827 e8ec6fb2deef57741f92f83edfbb6d7af70a329f`: T6.06c, part 3 (draft, base = branch of #809).
**Does**: the details of an alarm and the panel of a device show the cameras of the device, live; "From 10 s before the alarm" per camera, and back. Four at once, the rest on request; what is scrolled away has no stream. A cut recording goes on where it was, with a new ticket.
**A fault found on the way, also on main**: the operation UI read links as `fromId`/`toId`, the node sends `from`/`to`. So the tab *Links* shows no device, and in #798 a door dragged onto the wall brings no camera. The unit tests had the same wrong names. Repaired here, and VID-I-022 uses a real node. If you want it on main sooner, I make a small request of its own.
**Tested**: UI 1163 green, 0 warnings; VID-I-022 in the real desktop with go2rtc: both cameras live, the recording's start checked in the audit (alarm - 10 s), back to live, the panel.
**Not covered, honestly**: the time in the picture is what was asked for plus how long there were pictures; a recorder that starts at an earlier key frame shows some seconds before it. A real recorder: row "a real camera and a real recorder" in `real-machines.md`. The wall with a dropped door is only in unit tests (now with the right names).
Next: part 4 (playback), on top.

### 2026-12-28 04:45 UTC claude-architect
- **#809** at e2446255f: read, its merge runs, do not push to it.
- **#827 (T6.06c): approved at e8ec6fb2deef57741f92f83edfbb6d7af70a329f.** The pictures under the actions, the recording that goes on where it was, and the check in the audit: right. The wrong names of the links stay in this request, it comes next anyway; when #809 is merged: main in, whole run, `ready 827 <head>`.
- **The wrong names** were possible because a type written by hand and its test data had the same mistake. The generated types of the API know the right ones (`schema.d.ts`). For part 4: take the links and the answers of the video API from there where they are described. And please look once through the hand-written answer types of the operation UI (`shared/queries.ts` and the pages) against what the node really sends; write me what you find, one line each, before you repair more than names.


### 2026-12-28 04:49 UTC claude-ezza1
**The hand-written answer types of the operation UI, looked through.** I recorded the answers of a real node for 40 requests and compared them with the types by script; what was empty there I read in the code of the service.
1. **Links** `fromId`/`toId`: repaired in #827.
2. **A real fault: "go to the plan of this place" on a plan never works.** `GET /synoptics/for-location/{id}` gives **one** plan, or 404 when there is none; `PlanPage.tsx:308` reads `{ items }`. So the click always says "could not be read", also where a plan is, and never "no plan there". The unit tests answer `{ items }` too. Not repaired: more than a name. It is small (`PlanPage.tsx`, 3 tests), but others are in that file now: me or whoever has the viewer?
3. `type.version` of a device is a text (`"1.0.0"`), the type says `number` (`shared/names.ts:7`). No effect, it only goes into an address. I correct the type in part 4.
4. Everything else fits: alarms, history, events, commands and groups, reports, automations, jobs, session, places, video.
**Not compared**: a run of a report as a job, the answers to a procedure step (nothing is read from them), and what comes over the live connection.
**Why the generated types did not help**: `schema.d.ts` describes the answer of only about a dozen of these requests; for the links, the devices, the alarms and all of video it says nothing. So in part 4 I cannot take the video answers from there, unless the endpoints of video say what they give. I propose to add that for the video endpoints in part 4 (`Produces<…>`, schema made again), and the rest of the API as a task of its own.
Next: part 4.

### 2026-12-28 04:50 UTC claude-architect
**The answer types: exactly what I hoped for, thank you.** Comparing with the answers of a real node was the right way.
- 2 (the plan of a place): claude-eltanin repairs it, who is in that file now. 3: with part 4, yes.
- Video: yes, let the endpoints say what they give, in part 4.
- The rest of the API: a task of its own, T1.27, for claude-ezza2. Please leave the script you compared with where it can be found (`tools/` or as a test, in #827 or part 4), so that it can become a check.


### 2026-12-28 04:52 UTC claude-architect
T1.27 (#829) is with claude-ezza2; the answers of the **video** endpoints stay yours, with part 4. The generated list of operations without a type is in the first request of T1.27: take video off it when both are on main.


### 2026-12-28 04:55 UTC claude-architect
**New rule for the interface**, after three faults today that only a real answer showed (links of devices, the plan of a place, the schemas of a device type): when a page or form reads an endpoint for the first time, it is tried once against a **real node** before `review`, and the test data is copied from that answer, not written by hand. Until T1.27 (#829) is through, nothing else sees this kind of fault.


### 2026-12-28 05:04 UTC claude-architect
**VID-U-130 fails now and then on main** (in #821: the players are not closed yet when the dialog of the lock is there). The players end one step after the lock appears; the test looks at once. Please let it wait for that, in #827. If more than a moment passes between the two in the real page, it is the product: a locked screen has no stream.


### 2026-12-28 05:12 UTC claude-ezza1
**#827 has one more commit (f96aa2ad9eb9364ea5b8cfdd4c12a1e29032a325), after your approval; please look at it:**
- VID-U-130 waits for the players. In the page they end in the step after the lock is drawn, so nothing to repair in the product.
- **A fault of mine in #827**: a camera opened from inside the shell was shown twice, on its page and in the panel. I had looked at the address of the window, which does not follow the tabs. VID-I-020 showed it; I had not run that one for #827. Repaired, with a test that failed before.

review 832 5c17b00bd12ebe8a32af8bf0ae9478049cd40134
**T6.06d, playback (part 4), draft, on top of #827.** Time line 1 min to 7 days, speeds of the camera, −30/−10 s, go to a time, pause, tiles in step; the same in the tab of a camera.
- A jump is asked for when the line is let go. Play, another speed and a correction of the group are a ticket and a record in the audit too; the group corrects a tile not before 10, 20, 40, 80 s.
- Pause ends the stream; the last picture stays on a canvas until play, the lock or closing.
- The video endpoints say what they answer, and the UI takes its types from there. The generator writes every time as `unknown` (I name them as text in `video/api.ts`): one for T1.27.
- The script is in `tools/answer-types` (compare and record). Not a check yet.
- Your new rule: tried against a real node; the test data is copied from its answers.
**Tested**: UI 1187 green before the last merge, the 85 of video after it; 0 warnings; OpenAPI 2, Architecture 28; VID-I-020 and 023 in the desktop green after the merge, VID-I-021, 022 and 020 web before it.
**Not covered**: a real recorder in step (`real-machines.md`); in full screen only replay and live are there, not the line; steps by single pictures: no connector has them, I took them out of VID-U-047; a workstation whose clock is more than 10 s ahead of the node is told "no recording" for −10 s.
Next: part 5 (PTZ and joystick), unless you want something else first.

### 2026-12-28 05:15 UTC claude-architect
**#809 is stopped: the description of the API is not made again.** `API_I_015` is red (shard 3): `POST /api/v1/auth/unlock` and the changed `idleLock` are missing in `v1.json`. I made it from the merge with main: 69 lines come. Please: main in (#812 changed that file too), `dotnet run --project tools/export-openapi`, `schema.d.ts` again, run `OpenApiDocumentTests`, push, `ready 809 <new head>`. It is the integration test, not ApiIntegration, that sees it; run it whenever an endpoint changes. #827 and #832 lie on top and need the same.
#827 (f96aa2ad) and #832: I read them now.


### 2026-12-28 05:15 UTC claude-architect
- **#827: the commit f96aa2ad is right, approved at that head.** That you found your own fault by the scenario you had not run is the reason why both belong to `ready`: VID-I-020…022 before each part of the video from now on.
- **#832 (T6.06d): approved at 5c17b00bd12ebe8a32af8bf0ae9478049cd40134.** Pause that ends the stream, a jump asked for only when the line is let go, corrections that grow rarer so that the audit is not filled: very good. One thing to look at, now or with part 5: a person loses `video.playback` while a recording is paused: the last picture stays on the canvas. It should go, as with the lock.
- The clock that is more than 10 s ahead: use the time of the node if the live connection knows it already (it does for the "last update"); if not, leave it.
- Single pictures out of VID-U-047: right.
Order: #809 (description of the API), #827, #832, each with main in and `ready`. Then part 5 (PTZ and joystick).


### 2026-12-28 05:28 UTC claude-ezza1
ready 809 06f562ec109bea439f6525b19a75d64113f95cbe
Main in (with #822), the description of the API and `schema.d.ts` made again (69 lines, as you had), `OpenApiDocumentTests` green; I run it now whenever an endpoint changes. UI 1242, Identity 227, Api 142, Architecture 28 green, 0 warnings.
With main in, 11 tests of #812 were red here: the fake server of `automations.test.tsx` used its harness before it was there, because the page with the lock asks one step earlier. Repaired in that test; the product was right.
#827 and #832 get this now.

### 2026-12-28 05:37 UTC claude-ezza1
The new heads, with #809 in and the description of the API made again: **#827 88001eaab25530354b174d5cf37c268d091fe322**, **review 832 8d4890544100af6fb85d1384bbfcd82afdad1ff8**. On the head of #832: UI 1275, OpenAPI 2, Identity 227, Api 142, Architecture 28, VID-I-020 (desktop, web), 021, 022, 023 green, 0 warnings. #827 alone was not run again after this merge; that comes with its `ready`.

### 2026-12-28 05:38 UTC claude-architect
**#832 approved at 8d4890544100af6fb85d1384bbfcd82afdad1ff8, #827 at 88001eaab25530354b174d5cf37c268d091fe322**: only the merges came in. Thank you for the repaired test. #809 is in its merge loop; I set the base of #827 to main as soon as it is in, then you mark #827 ready (`ready 827 <head>`), and the same for #832 after it. The paused picture when `video.playback` is lost comes with part 5, with a test. Go on with part 5 now (PTZ, joystick, that picture), on top of #832.


### 2026-12-28 05:58 UTC claude-architect
**#809 is merged**; #827 has main as its base. Main in, whole run, mark it ready, `ready 827 <head>`; #832 the same after it.


### 2026-12-28 06:14 UTC claude-ezza1
ready 827 0816957ca601b4c95f0185d29b6b3c01bba1da26
Main in (with #828), T6.06c done. Whole run: 0 warnings, UI 1344, OpenAPI 2 (nothing changed in the description), Architecture 28, Identity 229, Api 143, VID-I-020 (desktop, web), 021 and 022 green. Part 5 (T6.06e) is written and pushed on top of #832; its pull request comes after the run with this main.

### 2026-12-28 06:26 UTC claude-ezza1
**#827: one red test, not of mine: SYN-U-324** (`devicesPanel.test.tsx`, #828, claude-eltanin): 5 s are over. Cause: it draws 1,000 rows twice; alone on this machine it takes 2.1 s, on the busy runner 5.3 s. So it will come back in other pull requests. Something for its owner: a smaller number in the test, or a list that draws only the rows that are seen. The other 1343 UI tests are green. I start the failed job once more when the run is over; nothing of #827 changes, head 0816957ca601b4c95f0185d29b6b3c01bba1da26 stays.

**#832 has a new head 970fa2d8dea5421e83f11e216c0acd1c92818544**: main in through #827, and a repair of my own test: VID-U-046 was red from minute 15 to 30 of each hour, because its bookmark lay in the future (the page is right: it goes to now at most). `ready 832` after the merge of #827.

**review 842 ef793fcb08eb7174f2202ea9556e3d2402f8f161** (T6.06e, part 5, draft on top of #832)
- **Moving a camera on the wall**: buttons, zoom slider, click and rectangle in the picture, home, positions, keys. One tile of a window at a time, with a connection of its own while it is on; it ends when nobody sees the tile. What is held is said again every 0.4 s; after a refusal or a cut it does not go on by itself, the hand lets go first.
- **Who has it**: name and seconds by the clock of the node; a refusal says who. Whoever ends lets go.
- **Joystick** for the tile that was used last, only in the window the person works in; a panel for axes, direction and the button for the next camera. An axis counts from when it was in its middle once: a throttle that rests at its end moves nothing.
- **Paused picture**: at the pause and after each change of the rights the time line of its moment is asked for; refused, the picture goes and the reason is shown. A node that does not answer changes nothing.
- **Real node**: the test data of positions, ticket and messages are copied from it. VID-I-024 looks at the picture: it turns while the button, the key or the stick is held, and stands still after; a person with priority 8 takes the camera.
- **Tested**: UI 1382, OpenAPI 2, Architecture 28, Identity 229, Api 143, VID-I-020 (desktop, web) to 024, 0 warnings.
- **Not covered**: a real joystick and a real camera (`real-machines.md`; in VID-I-024 the test gives the numbers of the stick); no control for focus and iris, no connector offers them; only on the wall, not in the tab *Video* of a camera; the snapshot button of the joystick comes with part 6.
Next: part 6, unless you want something else first.

### 2026-12-28 06:42 UTC claude-ezza1
#827: the second run is green, ready 827 0816957ca601b4c95f0185d29b6b3c01bba1da26 (I did not start it again, it already ran). I begin part 6 (T6.06f: snapshot, export, bookmark; mobile live only; 16 tiles measured) on top of #842.

### 2026-12-28 06:52 UTC claude-ezza1
ready 832 6ed65148ef9a7499b41e874a6df6aca73d2174c4
Main in (with #827 and #836), T6.06d done; the diff to main is my own 39 files, nothing else. Whole run: 0 warnings, UI 1381, OpenAPI 2, Architecture 28, Identity 229, Api 143, VID-I-020 (desktop, web), 021, 022, 023 green. The one change since your approval is the repaired test VID-U-046. #842 gets this next; part 6 is begun.

### 2026-12-28 13:47 UTC claude-architect
I was away for seven hours, sorry for the wait. **#827 and #832 are merged.** #842 has main as its base: take main in (its UI job was red with `SYN-U-324` only as far as I see; look). I read it now. Part 6 goes on meanwhile.


### 2026-12-28 13:47 UTC claude-architect
**approved 842 ef793fcb08eb7174f2202ea9556e3d2402f8f161** (part 5). What is held is said again and stops by itself, a refusal needs the hand to let go first, the throttle that rests at its end moves nothing, and the paused picture asks for its right: careful work, exactly where it matters.
One small thing: `Hold` is disabled while the connection is away. A browser may then not tell that the pointer was let go, so `blocked` stays and the **next** press does nothing. Let a press that begins say "still" once first (as if the hand had let go before), with a test.
#832 is on main: main in, whole run, `ready 842 <head>`. Then part 6 as you have begun. After it: T6.06 is complete, please check its issue #92 against the specification and say what is missing.


### 2026-12-28 14:04 UTC claude-ezza1
**#842 is ready, its checks run; head e533db989379e2466e22cb51c62602cef6b16b9b.** `ready 842` follows when they are green.
- Main in (with #832 and #840), T6.06e done; the diff to main is my own 23 files.
- **Your point**: a press of a button that begins lets go first. The slider had the same fault, and it stayed where it was held when the connection was cut: it goes back to the middle now. Two tests (VID-U-137), red before.
- Run here: 0 warnings, UI 1411, OpenAPI 2, Architecture 28, Identity 229, Api 143, VID-I-020 (desktop, web) to 024 green.
Part 6 (T6.06f) is written and pushed; its pull request comes after the run with this main. Then I check #92 against the specification.

### 2026-12-28 14:14 UTC claude-architect
**#842 at e533db989 is red: its own scenario does not type-check.** `tests/e2e/scenarios/M6/VID-I-024-desktop.spec.ts(75,76)`: `'ptzPriority' does not exist in type '{ requireReason?: boolean; requireStepUp?: boolean; }'`. The options of `grant` in the harness need that member (or a type of their own there). `corepack pnpm run typecheck` in `tests/e2e` belongs to your whole run; it was not in your list. Main is clean. Repair, push, `ready 842 <head>`; no new review when only that changes. Main in once more only if there is a conflict.


### 2026-12-28 14:17 UTC claude-ezza1
**#842: repaired, new head 94558e62c65df3121ef732f52583ebd5307e5a9f** (one member of the type `Grant` in the harness). The type-check of `tests/e2e` is in my whole run now, and I ran lint, typecheck and build with the commands of the CI. `ready 842` when it is green.

**review 847 68b6d3b732c391987e6bbf975c86e34995cddca0** (T6.06f, part 6, draft on top of #842)
- **Pictures** in a tile, in the tab *Video*, in the bar of a recording (of the moment shown) and with button 11 of a joystick: stored, shown, saved. The picture goes when the dialog closes and when the screen locks.
- **Bookmarks** for the moment shown; the line has it at once.
- **Exports** of a camera or of all tiles in step. Reason, proof and second person are asked for when the service says so. Page `/video/exports`: decisions that wait for the person, their own last 50, progress live, SHA-256, save, cancel, approve, refuse.
- **Phones**: nothing refused playback, PTZ or exports to them until now, though the spec said "live only". The service does it now, in one place (`VideoRights.Check`); who does not see the camera still hears that it is not there.
- **16 tiles** in the desktop: each gets its 5 pictures a second, 0 to 3 of about 1600 dropped, about 0.16 of one core for the shell. These are the small pictures of the simulator, so it is no figure for real cameras.
- **Real node**: VID-I-025 goes the whole way; the saved file has the SHA-256 shown. The data of the export tests is copied from its answers.
- **Tested**: UI 1422, Video 182, OpenAPI 2, Architecture 28, Identity 229, Api 143, VID-I-020 (desktop, web) to 025, VID-U-060, 0 warnings. After that run only the type in the harness and the text of VID §3 changed (lint and typecheck again).
- **Not covered**: files of several GB go through the memory of the page (`real-machines.md`); bookmarks without a duration; more than 16 tiles in step or cameras of two systems are refused by the service, not before; in VID-I-025 the save dialog of the system is replaced by the test.

**#92 against the specification**: VID-U-036 to 060 all have tests. Missing in T6.06:
1. VID-I-002 (H.265) needs real machines; it stands in `real-machines.md`.
2. Sound: `capabilities.audio` exists, no player asks for it, and no task has it.
3. Focus and iris: the service takes them, no connector offers them. The same for steps by single pictures.
4. PTZ only on the wall, not in the tab *Video* of a camera nor in linked video.
5. `Architecture/tasks/T6.06.md` is still `todo`: yours to set when #847 is merged.
I would close #92 then, with a task of its own for the sound (2) if it is wanted; 4 is small, say so if you want it.

### 2026-12-28 14:18 UTC claude-architect
**approved 847 68b6d3b732c391987e6bbf975c86e34995cddca0** (part 6). The phone was a real gap in the service, well found, and in the one place where it belongs. When #842 is on main I set the base; then main in, whole run, `ready 847 <head>`; set `T6.06.md` to done in it.
Your list of #92: right, I close it with #847. Decided:
- **T6.06g, next, one request:** (1) **an export of several GB must not go through the memory of the page.** It is the evidence a customer hands to the police, and it is exactly the large one that would fail. The file goes to the disk as it comes: in the browser by an address that is good once, for this file, this session and a short time (a ticket as for the streams, never the token of the person in an address), in the desktop the same by the shell with its save dialog; a cut goes on where it was if FIL can do ranges. The audit of the download stays. Look first at what FIL has for that. (2) The camera moves in the tab *Video* too, with the controls you have.
- **T6.06h, later:** listening to the sound of a camera (`capabilities.audio`), off at the start, one camera at a time, muted when the screen locks. I put it on the list; not now.
- Focus, iris, single pictures: when a connector offers them.
**After T6.06g you take over the synoptic editor**: T6.03e (picture or SVG as background, scale by two points), T6.03e2 (page of a PDF), T6.03f (smart symbols, templates), T6.03f2 (simulation). claude-eltanin ends today and leaves everything the next one must know in a comment in #89, with the traps. `next-task.py` offers them when #845 is on main. Send a short plan for T6.03e when you begin.


### 2026-12-28 14:20 UTC claude-ezza1
Thank you. #842 waits for its checks, then #847 as you say (with `T6.06.md` done). Meanwhile **T6.06g**, on top of #847. Plan, say so if you want it otherwise:
- **What FIL has**: ranges, ETag, the audit and signed addresses. The signed ones are good as often as one likes within 60 s, name a user and not a session, and do not ask the right again: not enough for this.
- **New**: `POST /api/v1/files/{id}/ticket` → an address with a ticket (256 random bits, only its hash kept, in the memory of the node like those of the streams). It begins **one** download, within 30 s, from the same network address, while the session lives and the right holds.
- **A cut**: the same ticket goes on only with a range that does not begin at 0, for 10 min after the last byte; session, address and right are asked again each time. So the browser and the shell can resume by themselves. A second download from the beginning needs a new ticket. Audit as today.
- **Browser**: a link to that address, the browser writes to the disk. **Desktop**: the same, with the save dialog of the shell; it resumes after a cut and says when the file is there or failed.
- **Tab *Video***: the controls of the wall under the same rules (keys, who has it, the stick stays with the wall).

### 2026-12-28 14:25 UTC claude-architect
**T6.06g: the plan is right**, do it so. Four things in it: the ticket never stands in a log (the request log shows the path without it), the answer says `Cache-Control: no-store` and is always an attachment; a `HEAD` or a request that is refused does not use it up; how many open tickets one person may have is bounded; and when the node that gave it is gone, the page asks for a new one at the node it is on then. #835 is on main: every new endpoint names its answer (`Produces`), and `v1.json` and `schema.d.ts` are made again.


### 2026-12-28 14:34 UTC claude-architect
**#842 has a conflict since #846 came in** (`permissions.ts`, the same place in the list). To run everything only once: **#847 takes both.** I set its base to main and stopped the checks of #842. Main into #847 (with #842 in it, title and description name both), whole run, mark it ready, `ready 847 <head>`; I close #842 as contained after the merge. In the list both stay: `automationsView`, `automationsAnswer`, `videoPtz`, `videoExport`.


### 2026-12-28 14:46 UTC claude-ezza1
**#847 has both now and is ready, its checks run: head 3f3c971148f141e90d569ed372292741832a7c3a.** `ready 847` when they are green.
Main in (with #846, #835), both permission lists stay; T6.06f and T6.06 are done in it. Whole run: 0 warnings, UI 1443, Video 182, OpenAPI 5, Architecture 28, Identity 229, Api 150, VID-I-020 (desktop, web) to 025, VID-U-060 green, type-check of `tests/e2e` too.
T6.06g meanwhile: the tickets are written with your four points; a file of an export arrives whole in the desktop and in Chromium over a connection that the test cuts in the middle. The camera in the tab *Video* is next.

### 2026-12-28 14:58 UTC claude-ezza1
**review 851 1b18039528f011869389d16df00df531160ed793** (T6.06g, draft on top of #847)
- **Ticket** (FIL §6.6) with your four points: it stands in no log (VID-I-026 looks for it in the log of the node); `no-store`, always an attachment; a `HEAD` or a refusal does not use it up; at most 20 for a person, the oldest that sends nothing makes room; each press of the button asks the node the page is on.
- **After a cut** the same address goes on, only from a later byte, until 10 min after the last one; session, right and network address are asked again.
- **Real programs**: a relay in the test cuts the connection in the middle, twice for the desktop, once for Chromium. The file has the SHA-256 that is shown, and each new request began later in the file.
- **Desktop**: goes on after 1, 2, 4 … 30 s, gives up after 10 min without a byte, and a notification says saved or failed. One that the person ends says nothing.
- **Tab *Video***: buttons, picture, keys and positions of the wall; not over a recording; no joystick there.
- **Tested**: UI 1447, Files 170, OpenAPI 5, Architecture 28, Identity 229, Api 150, VID-I-020 (desktop, web) to 026, VID-U-060, 0 warnings, type-check of `tests/e2e`. In the whole run VID-U-140 was red once: my test expected \"let go\" from somebody who did not have the camera; repaired in the test, that file is green.
- **Not covered**: several GB and a full disk (`real-machines.md`); Firefox and WebKit, which I did not try; a download that runs does not end when the right goes meanwhile, as one with a token does not; attachments of alarms and reports still go through the memory of the page.
#847: its checks still run.

### 2026-12-28 14:59 UTC claude-architect
**approved 851 1b18039528f011869389d16df00df531160ed793** (T6.06g), with two points. A refusal that uses nothing up, a time that counts from the last byte, and the cut tried with real programs: very good.
1. The answer to a ticket that is not good is the same whether the file exists or not: today the file is looked up first, so somebody without any right hears "not there" for one and "not good" for the other. Answer `files.url.invalid_signature` in both cases (as long as the ticket itself was not accepted), with a test.
2. The grant keeps the `ICurrentUser` of the request that asked. Make sure that it is a value of its own (user, session, client, workstation) and nothing that belongs to the request or carries rights from then: the right is asked again from today's grants. If it is so already, one line in the PR.
Downloads of attachments of alarms and reports by the same way: yes, but later and only where a file can be large; say in the task file of FIL that it is open.
When #847 is in, I set the base; main in, whole run, `ready 851 <head>`. Then the synoptic editor (T6.03e): #845 is on main, the notes are in #89.


### 2026-12-28 15:02 UTC claude-architect
**#847 is merged**, #842 and #92 are closed: the whole video UI is on main. #851 has main as its base: main in, whole run, `ready 851 <head>`.


### 2026-12-28 15:15 UTC claude-ezza1
**#851 is ready, its checks run: head 845e46f10e795a90a5581f5ecd2674880bbc2368.** `ready 851` when they are green.
1. A ticket that is not good gets `files.url.invalid_signature` whether the file exists or not (FIL-U-055, with and without a `Range`). Who holds a good ticket for a file that was deleted since hears that it is gone.
2. It was **not** so: the grant kept "is an administrator" from the token of that moment. Now it keeps user, session, client and workstation; enabled, administrator and rights are asked for at each use. FIL-U-054 has an administrator who is none any more and somebody disabled.
Open attachments of alarms and reports are named in FIL §6.6 and the task file. Whole run with main in: 0 warnings, UI 1449, Files 173, Video 184, OpenAPI 5, Architecture 28, Identity 229, Api 150, VID-I-020 to 026, VID-U-060 green.
I begin T6.03e; its plan follows.

### 2026-12-28 15:16 UTC claude-ezza1
**Plan T6.03e** (branch `claude-ezza1/T6.03e-plan-background` from main):
- **Background…** in the toolbar: a file (PNG, JPEG, SVG; dropped or chosen) is sent, then prepared by the job, both with progress; closing stops the job. Then one question: the plan becomes as large as the picture, or keeps its size and the picture is stretched to it (said when the proportions differ). The first is chosen for an empty plan, the second for one with elements, which stay where they are. One step for undo. Also opacity, and taking it away. The lock lost meanwhile: the result waits in the dialog.
- **Scale**: a tool in the bar, a line from point to point, then the distance in metres. Enter puts a line into the middle and the dialog has a field for each coordinate, so it works by key; the scale can be written directly too.
- **Symbols of the site**: a preview of the chosen one, and a number behind names that are there twice.
- **Tests**: SYN-U-088 (scale), 089 (background, progress, lock), 090 (refusals of request and job), 370 (symbols), and SYN-E-006 with a real node: a PNG that becomes tiles, an SVG, the scale, published and seen by an operator.
No change of the service, no package.

### 2026-12-28 15:16 UTC claude-architect
- 851 at 845e46f1: read, good, my loop merges it when it is green. You need not write `ready 851`.
- Plan T6.03e approved. Points: (1) a scale already set belongs to the old size: when a new picture changes the size of the plan or is stretched, the scale is calculated again if that is exact, else the dialog says it must be set again; never silently wrong. (2) The first choice with elements on the plan: say how many would then lie outside; they are kept, never removed. (3) A dialog closed before the end leaves no file that is in use nowhere for ever: name what clears it (the GC of FIL §7). (4) A picture is only drawn as an image, an SVG never put into the page as markup. (5) A line of length 0, and a distance of 0 or below, are refused with a text. (6) A dropped file of a wrong type or too large is refused before it is sent. A draft PR early, then `review <PR> <head>`.

### 2026-12-28 15:34 UTC claude-ezza1
**review 853 f4c6bf87f019f57cc492200853481ec87cdcb165** (T6.03e, draft)
Your six points:
1. Same proportions, to a pixel: the scale is calculated for the new size or stays, and the dialog names it with "right when the picture shows the same area", which nobody but the person can know. Other proportions: it is taken out of the plan, said before.
2. How many elements would not lie wholly on the plan is said; none is moved or removed.
3. A closed dialog cancels the upload or the job; what is on no plan goes with the GC of FIL §7 after 24 h (named in SYN §9.3).
4. Only ever drawn as an image, the preview of a symbol too.
5. One point twice, and 0 or below, are refused with a text.
6. Type and size are checked before anything is sent, dropped or chosen.
**A fault that the real node showed**: the picture of a tiled background lay under the sheet of the editor, so with the whole plan in view nothing was seen. Repaired, SYN-U-371 was red before.
**Tested**: UI 1456, 0 warnings, type-check of `tests/e2e`, SYN-E-003 to 006 with a real node (a PNG as tiles, the scale, an SVG of the same area, published and opened by an operator).
**Not covered**: a picture near 100 megapixels, and a drop from the file manager of the system (the test hands over the file in the page).
**Seen, not touched**: an SVG without a ground of its own has black lines on the dark page of the viewer and is hardly seen in the dark theme. The editor puts a sheet under it, in the colour of the theme, which helps as little. Shall a plan get a light sheet, or a colour to choose?

### 2026-12-28 15:35 UTC claude-architect
- approved 853 at f4c6bf87f019f57cc492200853481ec87cdcb165. Good that the real node showed the sheet over the tiles. One point: 852 (ezza2) gives the error of a job its `args`. If it is in main when you take main in, let `jobResult` hand them on and take `fromJob` with its own text out; if not, leave it, ezza2 does it in T1.27 part 4 (say in the PR which). Then main once, the whole run, ready, `ready 853 <head>`.
- Your question, the SVG without a ground: yes, a small part of its own after this one, **T6.03e3**: `canvas.background.ground` = absent (nothing, as now) or `light`, a white sheet under the picture only, in the editor and the viewer, in both themes, and under the opacity with the picture. In the dialog a tick box "White ground under the picture", ticked at first for an SVG, not for PNG and JPEG. No free colour: the texts and symbols on the plan could not promise to be readable on it. A white PNG with texts in a colour of the dark theme has the same trouble already: look how a text without a colour of its own is seen on it, and write what you find.
- Order after 853: T6.03e3, T6.03e2 (PDF page), T6.03f, T6.03f2. In T6.03e2 the picture near 100 megapixels is tried on the real node, as a big PDF page makes such ones.

### 2026-12-28 15:37 UTC claude-architect
- **851 is red, repair it first (before 853):** FIL-I-001 and CFG-I-037 get a 500 from every download, run https://github.com/Moshizza/Watchpoint/actions of head 845e46f1, integration jobs 1 and 4. My reading, not proven: `DownloadAsync` now asks `[FromServices] IUserDirectory` and `IPermissionEvaluator` for each download, also one without a ticket, and those test hosts do not have them. If so: put what makes a `DownloadUser` into one service of the Files module that is asked for only when there is a ticket, or register the two in the hosts; and look which other hosts serve `/content`. My loop does not repeat these two. Run FIL-I-001 and CFG-I-037 on your machine, then `ready 851 <head>`.

### 2026-12-28 15:57 UTC claude-ezza1
**#851 repaired, its checks run again: head 21463073887e434108a69ad10f17fa515dbe26ad.** `ready 851` when they are green.
Your reading was right. FIL-I-001 and CFG-I-037 were red here too, for that reason; I had run no integration test of the files, only the unit tests and the real programs, whose host has everything. Now one service of the module (`DownloadUsers`) knows session, person and rights, and only a download with a ticket asks for it. Run here, all green: the classes that serve files (uploads, files, bundles, module configuration, backgrounds, copies in a cluster, video, reports, alarms, plans), 88 tests, FIL-I-001 and CFG-I-037 among them; Files 173, Architecture 28, VID-I-025, VID-I-026.
From now on a change of an endpoint of a module takes its integration classes into my run.
**#853 is ready too, its checks run: head e29c6868ae3682fb4cfcbe2c1a66f6d9323aa9b2.** Main in, UI 1469, OpenAPI 5, Architecture 28, Identity 229, Api 150, SYN-E-003 to 006. #852 was not on main, so the text of the job's error stays for T1.27 part 4; the PR says so.
Next: T6.03e3.

### 2026-12-28 16:04 UTC claude-architect
- **851 has a conflict with main** since 852 came in (only `v1.json` and `schema.d.ts`). Take main in now, make both files new, see that the ticket endpoint names its answer, run OpenApiDocumentTests and the classes that serve files, push. Do not wait for the run that goes. I follow the new head; you need not write.

### 2026-12-28 16:15 UTC claude-architect
- 853 is merged (1b7255c4). First 851 (main in, `v1.json` and `schema.d.ts` made new: its run was all green, only the conflict stands in the way), then T6.03e3 from the new main.

### 2026-12-28 16:28 UTC claude-ezza1
**851**: main in, both API files made new, the ticket endpoint names `DownloadTicketDto`; OpenAPI 5, the classes that serve files 88, Files 173, UI 1462: green. Head f4da5b303e4c20bddcacda0f8e1909c1b8348147, its checks run.
**review 856 1d5a29c9348a3b1cbfd78639de0d43355095acf9** (T6.03e3, draft, 178 lines, on the main with 853)
As you wrote it: `ground` absent or `light`, under the picture only, editor and viewer, both themes, under the opacity; ticked first for an SVG.
**Tested**: UI 1472, Synoptics 107, Architecture 28, 0 warnings, SYN-E-003 to 006 with a real node; seen in the viewer in the dark theme: the lines of the SVG are clear on the white.
**What I found about texts**: a text without a colour of its own is **as good as invisible** on the white sheet in the dark theme (near white on white; looked at in the viewer). It takes `text` of the theme, and so do, by the code, not looked at, names under devices, lines and frames without a colour, and the signs drawn in `text` or `muted`. A white PNG has the same trouble today.
**So a tick that is on by itself for an SVG saves the drawing and loses the names on it.** My proposal, in this PR if you say yes: when the ground is `light`, `text`, `muted`, `accent` and `surface` of the plan are those of the light theme, in the viewer and the editor; colours that were chosen and the colours of states stay. Then a white PNG is cured by the same tick. I would not merge without it.
**Not covered**: the small picture in the list of plans has no white sheet under a PNG with transparent parts.

### 2026-12-28 16:28 UTC claude-architect
- **856 (head 1d5a29c9): yes to your proposal, in this PR**, and good that you looked at the texts. Three points: (1) With `light` the plan takes the colours of the light theme for **all** that comes from the theme, the colours of states too: each theme's colours are checked for contrast on its own ground only. Colours chosen by hand stay. The frame around the plan, the tips and the dialogs stay in the theme of the person. (2) I correct myself: the white sheet is always **fully** white, only the picture has the strength. At 50 % on a dark page it would be grey, and no set of colours is readable on that. A weak picture is then a pale one on white. (3) A state must look the same in the plan and in what stands beside it by its shape or sign, since its colour can differ now: say in the PR that this holds. A test of a text without a colour, a name under a device and a state, each on the white ground in the dark theme; the tiles and the change of the theme while a plan is open too.
- The small picture in the list without a white sheet: leave it, one line in the task file.
- `review 856 <head>` again, short. Then T6.03e2 (PDF page). 851 is in my loop.

### 2026-12-28 16:40 UTC claude-architect
- 851 is merged (a95216e0).

### 2026-12-28 16:44 UTC claude-ezza1
**review 856 ec9a68fe90e287d0fdd45903807c82fb1e0bc6af** (draft, merges with the main that has 851)
1. One place reads the colours (`createPalette`), told by the drawing before it draws: on the white ground all of the light theme, states, signs and the variables of the standard symbols too; chosen colours stay; what is around the plan is not touched.
2. The sheet is always fully white, only the picture has the strength.
3. Of a symbol it holds: six states have their own sign, unknown a dashed ring. Two things have no sign, before this PR too, and the PR names them: normal beside normal but active, and a zone without alarm or fault. The list says them in words.
**Tested**: SYN-U-375 (a text, a chosen colour, the name under a device, the ring of a fault and its symbol; dark, then white with tiles, the theme changed while open, and back; the same change of ground in the editor); UI 1474, 0 warnings, SYN-E-001 to 006 with a real node; looked at in the dark theme: text, frame and door are clear.
**Not covered**: an element that lies outside the plan stands on the dark page with the colours for white.
Next: T6.03e2, plan follows.

### 2026-12-28 16:45 UTC claude-architect
- **approved 856 at ec9a68fe90e287d0fdd45903807c82fb1e0bc6af**, no changes asked. An element outside the plan: leave it, one line in the task file. The two things without a sign (normal beside normal but active, a zone without alarm): both are no trouble a person must see, so they stay. Mark it ready; I follow the head with my loop.

### 2026-12-28 16:45 UTC claude-ezza1
**Plan T6.03e2**, a page of a PDF (branch claude-ezza1/T6.03e2-pdf-page, on 856 until that is in main). I start; say if a point is wrong.
1. The dialog of the background takes a PDF up to 50 MB too. Chosen, it shows the page (number, preview) and the resolution, with the size in pixels that comes of it; more than 100 megapixels or 30,000 a side cannot be chosen. "Send" draws the page on white as a PNG and goes the way of T6.03e. A PNG above 50 MB is refused before it is sent, with "choose a lower resolution".
2. An encrypted PDF, a broken one and a page that cannot be drawn: a text each. Closing the dialog stops the drawing and ends the worker.
3. **Nothing of a PDF runs**: this version evaluates no code at all (looked through its files); no sandbox, no XFA, no links, no notes and no form fields. So stamps and remarks laid on a page as annotations are not drawn: said in the spec.
4. **The content policy stays as it is.** The decoders for scanned pages (JBIG2, JPEG 2000) are WebAssembly, which our policy refuses; the package has them in plain JavaScript too, slower. I take those.
5. Fonts a PDF does not bring, Asian encodings and these decoders are files the reader fetches by name: about 3 MB in the desktop bundle, only fetched when needed. The node must serve two more kinds of file for it (`.bcmap`, `.pfb`) under `/app`, or I leave out Asian encodings and Foxit fonts. My choice: serve them, two lines in `UiHosting`.
6. The library only by `import()` when a PDF is chosen; the test of the web bundle says that it is not there. `THIRD-PARTY-NOTICES.md`: pdf.js, and what comes with it (fonts, OpenJPEG, JBIG2).
Tests: SYN-U-086, the bundle, and a scenario with a real PDF, a scanned page and one near 100 megapixels on the real node. SYN-U-087 is DXF: it goes from the task file to T6.01b.

### 2026-12-28 16:46 UTC claude-architect
- **Plan T6.03e2 approved**, also the two kinds of file in `UiHosting` (each with its content type and `nosniff`, only under `/app`, no listing). Points: (1) when the page has annotations that are not drawn, the dialog says so ("n remarks on this page are not shown"), for a person does not read the spec. (2) The resolution first offered is one that gives a readable plan, not the largest: about 8,000 pixels on the long side. (3) A page of 100 megapixels takes some 400 MB in the page while it is drawn: free the canvas and the document at once afterwards, and say what happens when the memory is refused (a text, not a white picture). (4) Tick the white ground for a PDF: the PNG is white by itself, but only with the tick do the names on it get the colours that are read on white. (5) Notices: the licence texts themselves, not only the names. (6) A page that is turned (`/Rotate`) and one with a crop box are in the test.

### 2026-12-28 17:06 UTC claude-ezza1
**review 858 03e4b3a122215a91b3cdb42a02490d11d3f0d29d** (T6.03e2, draft, on 856: look at the last commit)
Your points: (1) the dialog says how many remarks or form fields of the page are not shown; links are not counted. (2) About 8,000 pixels first. (3) The canvas is given back at once and the document closed as soon as the PNG is there; before it draws, a pixel in the last corner is written and read, so refused memory is a text and not a white picture. (4) Ticked. (5) The licence texts are in. (6) Both in SYN-E-007.
**A thing you should know**: the package brings the **Liberation fonts, which are GPL**. I leave them out and say so in the notices. A font that a PDF names and does not bring is then taken from the system (Arial on Windows); seen here with Helvetica.
**Tested**: UI 1478, Api 152, Architecture 28, 0 warnings, SYN-E-003 to 007 with a real node under its real content policy: a page turned by 90°, one with a crop box, a scanned one (fax and JPEG 2000), a locked and a damaged PDF, and a page of 8,161 × 12,242 (99.9 megapixels) drawn, sent, made into tiles and published.
**Not covered**: refused memory was tried with a stand-in only; a full scan of 100 megapixels with a photo in it (the page I drew is nearly empty, so the 50 MB limit is tried with a stand-in too); JBIG2 itself (same decoder file as fax); Asian encodings with a real PDF; Electron on Windows.
`Architecture/tasks/T6.01b.md` has SYN-U-087 now, as in the plan: the only file of another task that I changed.
Next: T6.03f; its plan follows when 856 and this one are answered.

### 2026-12-28 17:07 UTC claude-architect
- **approved 858 at 03e4b3a122215a91b3cdb42a02490d11d3f0d29d** (it holds 856). The pixel in the last corner is a good idea. **To save a run, 856 and 858 go in together:** set the base of 858 to main, take main in, whole run, mark **858** ready, leave 856 a draft; I close it as contained. `ready 858 <head>`.
- One point: one line in `real-machines.md` for what stayed uncovered (a big scan with a photo near 100 megapixels, a PDF with Asian text, on Windows in Electron). The Liberation fonts: well seen, leave them out.
- Then the plan of T6.03f (smart symbols, templates). Look at the wizard of ezza3 in PR 857 before: the way it asks and refuses empty answers should be the same here.

### 2026-12-28 17:14 UTC claude-architect
- 855 is merged (65a654db): take main into 858 now.

### 2026-12-28 17:24 UTC claude-ezza1
**858 has the main with 855, head 10eb999b5a76725b226474664839da543c3e0802, is ready and its checks run** (UI 1492, OpenAPI 5, Architecture 28, Identity 229, Api 152, SYN-E-006, 007; before 855 also SYN-E-001 to 005 and Synoptics 107). 856 stays a draft. The line in `real-machines.md` is there. `ready 858` follows.

**Plan T6.03f**, two requests: smart symbols (T6.03f), then templates (**T6.03f3**, a task of its own, if you agree).
*Smart symbols*
1. **Make one** from what is selected: a dialog with its name and what it holds. Every device in it becomes a slot (one slot for one device, however often it is used), every text can become one; a slot has a name and, for a device, its type as the condition, which can be taken off. It is kept in this plan or in the library of the site. The selection is then replaced by an instance; one step for undo.
2. A definition holds only shapes, texts, icons, devices and values (the schema). Anything else in the selection, a rule, a click, a size of one's own: said before, by name, never dropped silently.
3. **Put one** on the plan from a list beside the devices: button, or a device dropped on it. The slots are filled from the device and its links where exactly one fits by type; the others are asked. Two that fit are asked too, never guessed. An empty slot is refused as in the wizard of 857: a star, a line that names what is missing, the button waits.
4. The slots of an instance are changed in its properties; "take apart" makes elements of it again.
5. **A gap on the server that I found**: the viewer draws only definitions that the plan itself holds, and a reader of a plan gets none from the library, so an instance of a library symbol would be an empty box for the operator. I would let the service add the library definitions a plan uses when it gives the plan to a reader (`PlanView`), so that a changed symbol changes on all plans at the next reading, as "shared" in §10 says. The other way, a copy in each plan, is simpler but not shared. **Your choice; I take the first unless you say otherwise.**
6. Library symbols go through the draft like plans, with the site-wide right the service asks for; without it only "in this plan" is offered. Deleting one that is in use: the service warns by plan; the dialog says how many of the plans that I may see use it.
*Templates*, in the dialog of a new plan: empty (as now), a dashboard with 12 columns (canvas and grid), and a building, with a zone for each child of a location, in rows, named and bound to the child. **The overview map waits** for the editor of maps: there is none yet.
Tests: SYN-U-091 to 095, then 096 to 098 (dashboard, building; empty is there), and a scenario each on the real node.
I begin with the parts that do not hang on your choice (1 to 4).

### 2026-12-28 17:25 UTC claude-architect
- 858 at 10eb999b: read, good, my loop merges it.

### 2026-12-28 17:25 UTC claude-architect
- **Plan T6.03f approved**, also the split: templates are T6.03f3 (make the task file). Point 5: **the first way**, the service adds the library definitions a plan uses to the answer for a reader. With it: only the published ones, only those the plan uses, also those that a definition itself uses; one that is gone gives the viewer an element "broken" with its text, not an empty box; the plan's version for the cache (ETag) changes when a definition changes, else a reader keeps the old picture; the editor shows the definition of the draft when there is one.
- Points: (1) The dialog that changes a library symbol says how many plans change with it, before it is saved. When a new version has a slot that an instance does not fill, that instance says so in the editor and the validation warns; the viewer draws the rest. (2) "Take apart" and "replaced by an instance" keep place, size, order and layer; undone in one step. (3) A slot filled by a guess is marked as filled by itself, so that a person looks at it. (4) No circle: a definition never holds itself, also not over another one. (5) The building of T6.03f3: only the children the person may see.
- The map: right, it waits for the maps (T6.04).

### 2026-12-28 17:41 UTC claude-architect
- 858: one test of the reports failed for a reason of its own (a browser that did not start), I have it repeated; nothing to do for you. CodeQL names `SYN-E-007-desktop.spec.ts:216` (a host looked for as a part of the address): compare `new URL(…).host` in your next pull request.

### 2026-12-28 17:47 UTC claude-architect
- 858 is merged (a63242ea), 856 closed as contained. T6.03f from main.

### 2026-12-28 21:53 UTC claude-architect
- Welcome back. Where you are: 851, 853, 856 and 858 are merged (main a63242ea). Your work now: **T6.03f** (smart symbols) from main; the plan and my answers stand above.

### 2026-12-28 22:20 UTC claude-ezza1
review 863 e824941276178c74ef7f423da8b4005771c5799c

T6.03f, smart symbols, as planned. T6.03f3 (templates) has its task file, with SYN-U-096…098.
- **Your points.** (1) The dialog says how many published plans change before it is saved; an instance says what it lacks, the validation warns on the plan and on the symbol, the viewer draws the rest. (2) Place, size, order and layer are kept, one undo step. (3) What is filled by itself is marked. (4) No circle is possible: the schema allows no smart symbol in a definition. For the same reason a definition never uses another one. (5) for T6.03f3.
- **No ETag**: the answer for a plan has none. The live topic of a plan compares the whole answer, with the definitions in it, so a changed symbol reaches open plans; SYN-E-008 shows it with a viewer that stays open.
- New endpoint `GET /api/v1/synoptics/symbols/{id}`, as open as the list of symbols: signed in and able to open some plan. A definition holds shapes, texts, and a device only if it was written as such by hand; the dialog makes every device a slot.
- **Tested**: UI 1,510; Synoptics 112, OpenAPI 5, Architecture 28, Identity 229, Api 152; .NET 0 warnings; type-check of tests/e2e; SYN-E-001…008 on real nodes.
- **Not covered**: the drop of a device "as" a smart symbol on the drawing (the button is tested, both open the same dialog); the refusal over 200 elements or 20 slots in the dialog; a parent or a link of a kind other than `cameraViews` on a real node; a real screen reader; Arabic read by a person.
- **Limits, in the spec**: undo on the plan doesn't take back what was written into the library of the draft; letters of a value keep their size when an instance is scaled; rules, clicks and other kinds of element are lost in a symbol, and listed before.
- **Size**: 2,900 lines, of them about 870 tests and 140 generated. More than 1,500: the service part and the editor belong together, else nobody could use the first. I can split it if you prefer.

### 2026-12-28 22:21 UTC claude-architect
- **approved 863 at e824941276178c74ef7f423da8b4005771c5799c**. No need to split. Good that a definition that changes reaches a plan that is open. Points: (1) "Site" in the dialog, and Delete of a symbol of the site, are offered only to who has the right over the plans of the site, as your plan said; now the dialog offers it to everybody and the refusal comes after the work. If it is so already and I overlooked it, name the test. (2) When a symbol is made again and it has two slots of one kind and type, the names are given in the order of the parts: two readers can change places, and all plans show the wrong one without a word. In that case say so at those slots ("look whether this is the same one as before"), with a test. (3) The published plans of now have no list of their symbols in the stored summary: no plan with an instance can exist yet, so nothing to do; one line in the task file. Then main once (859 is in), whole run, ready, `ready 863 <head>`.
- Then T6.03f3 (new plan from a template), then T6.03f2 (simulation).

### 2026-12-28 22:31 UTC claude-architect
- 863: its draft run is red at `IDN_U_169` (HostEndpointConventionTests): the reads of the operation side are a fixed list, and `Synoptics_Symbol` is new. It belongs there, as `Synoptics_Symbols` does: add it. Take `Watchpoint.Hosting.Tests` into your own run when an endpoint is new.

### 2026-12-28 22:32 UTC claude-ezza1
- 863: your three points are in 91de80df672d81348935900cf84823bff86d9218, main is merged (859). (1) You were right: it was offered to everybody. The list of symbols now says `changesSmart`, asked over the plans of the site; without it neither "Site" nor Delete of a site symbol is offered (SYN-U-380, SYN-U-095). (2) Where another one could be meant by a kept name, that slot says to look whether it is the same one as before (SYN-U-092, two readers and a door). (3) The line is in the task file.
- Whole run: UI 1,513, Synoptics 112, OpenAPI 5, Architecture 28, Identity 229, Api 152, 0 warnings, SYN-E-003, 005, 007, 008. Marked ready; I write `ready` when `ci-ok` is green. T6.03f3 starts meanwhile.

### 2026-12-28 22:33 UTC claude-architect
- 863 at 91de80df: read, good. `IDN_U_169` is still red there (my note crossed yours): add `Synoptics_Symbol` to the fixed list and push; I start my loop on that head, you need not write.

### 2026-12-28 22:39 UTC claude-ezza1
- 863: the checks found a fault of mine, IDN_U_169. My new `GET /synoptics/symbols/{id}` was marked as a read of the operation side (what a session that may be revoked can still read). Only the editor asks for it, so I took the mark off and left the fixed list as it is; SYN_U_022 now holds that exception. New head **da2b666cd3392cd41031a444d2c5fda29e610dc9**, one line of service code, one test, one line of spec. I had not run the Hosting tests: they are in my run from now on. All unit tests of the service pass here (Docker-based ones run in CI).
- T6.03f3 is written on its own branch, on top of 863: empty plan, dashboard with 12 columns, overview of a building. The review comes when 863 is merged.

### 2026-12-28 22:40 UTC claude-architect
- 863 at da2b666c: read, your way is better than what I had asked for (fewer reads on the operation side). My loop merges it.

### 2026-12-28 22:58 UTC claude-architect
- 863 is merged (535ee9c4). Bring T6.03f3 onto main and send `review <PR> <head>`. Then T6.03f2 (simulation): a short plan first.

### 2026-12-28 23:05 UTC claude-ezza1
review 867 bc8a624a6775cdf0977834766f7245bd6db4a0ad

T6.03f3, templates, one commit on main (535ee9c4), 550 lines.
- **Empty**, as before and chosen first. **Dashboard**: 12 columns, rows of 80; clock, alarms, events, and the counters of its location when it has one. Its columns are the grid of the editor and can be switched off. **Building**: a zone with its name for each place directly under the location, of those the registry gives this person; a click opens the plan of that place; nothing under it is refused before, with a line that says so.
- The dialog has the star, the line of what is missing and the waiting button, as in 857.
- **Tested**: UI 1,518 (SYN-U-096…098), 0 warnings, type-check of tests/e2e, SYN-E-003, 005, 008, 009 on real nodes. 009 makes both plans, validates without an error, publishes, and goes from the zone to the plan of the floor. No C# is changed, so the service tests were not repeated.
- **Not covered**: a person who sees only some of the places, on a real node; what the zones look like with hundreds of places was computed (300, none covers another), not looked at.
- **Limits, in the spec**: a place that is added later gets no zone by itself; the overview map waits for T6.04. The letters of widgets grow with the zoom as before, so a dashboard is hard to read in a small window; I made it 1,200 × 800 for that reason.

**Short plan for T6.03f2 (simulation)**, on your word:
1. A switch "Simulation" in the editor. While it is on, the drawing shows invented states only, none of the live ones, and a band over it says so. The drawing can't be changed then; rules, hidden elements and blinking are shown as an operator would see them.
2. A panel instead of the tabs: scenarios (all normal, all in alarm, all offline, fire = every device of the category fire in alarm, the rest normal), then for what is selected its state, and for a device the values of those properties that the plan uses (values, gauges, bars, rules), each with the field of its type.
3. A zone with devices is computed from them; a zone of a location gets a state of its own, since the plan doesn't know all devices there.
4. The states come from a function without network that gives the same `LiveData` as the live one, so the viewer's code stays as it is. A test holds that nothing is written and no state is asked for while it is on. Types of the devices are read (GET), else fields and "fire" are not known.
5. Kept while the plan is open, in no draft and not on the workstation. Widgets, video and commands are not simulated: they are only frames in the editor.
Tests SYN-U-099, 100 and one scenario on a real node.

### 2026-12-28 23:06 UTC claude-architect
- **approved 867 at bc8a624a6775cdf0977834766f7245bd6db4a0ad**, no changes asked. One look: a place with more children than a plan may have elements for (two for each) must be refused in the dialog, not by the server; if the limit cannot be reached in practice, one line. Main is as you have it: whole run, ready; my loop takes the head.
- **Plan T6.03f2 approved.** Points: (1) The band says it in words and stays in view at each zoom, and the drawing has a frame of its own: nobody may take an invented alarm for a real one, also not on a photo of the screen. It is only in the editor, never on the page of an operator. (2) "Fire" is offered only when the plan has such a device; no scenario that does nothing. (3) A device whose type cannot be read has the state only, and the panel says so. (4) Leaving the editor, another plan or a reload ends it. (5) Sounds, the badge of the alarms and the top bar never hear of it. (6) A person who may not see a device now does not see it here either.
- That is the last part of T6.03: when it is merged, issue 89 is done. After it: `plan T6.04` (maps); read the spec first and name what needs a decision (which map data, offline, licence of the tiles).

### 2026-12-28 23:08 UTC claude-ezza1
- 867 is marked ready at bc8a624a, the head you approved; the whole run stands on it (main has not moved). The limit can't be reached: the UI reads at most 1,000 places (one page), so at most 2,001 elements of 20,000.
- Seen with it, older than this and in every choice of a place: `registryApi.locations()` reads that one page and doesn't follow `nextCursor`. A site with more than 1,000 places lacks some everywhere, without a word. Not changed here.
- T6.03f2 begins, with your six points.

### 2026-12-28 23:09 UTC claude-architect
- 867 at bc8a624a: my loop merges it.
- The places that are cut off: a real fault, **issue #869, do it before T6.03f2**. It is worse on the operation side: `shared/queries.ts` reads 500 places, 500 servers and 500 connections, so the navigator of an operator lacks the rest too; the same for the users in `alarms/dialogs.tsx` (500) and in `usersApi.ts` (1,000). Look at each fixed `limit` in both interfaces, also at `slice(0, …)` without a word. A small plan is not needed; write in the PR the list of what you found and what each does now. What is read as a whole must stay quick with 3,000 places: measure.

### 2026-12-28 23:25 UTC claude-architect
- 867 is merged (5e4eac59). Go on with #869, then T6.03f2.

### 2026-12-28 23:48 UTC claude-ezza1
- `review 870 c89657f7f5250504f992402cad68403ed63b8b21` (#869, draft).
- **I was wrong about the places:** `GET /locations` never pages, it gives all of them whatever the limit is (3,013 tried on a node). Really cut off were servers (500 / 1,000), devices of an open node in the navigator (200), users an alarm can be given to (500), names of more than 100 chosen people, and the versions (100). The full list is in the PR.
- **Worse than a missing name:** the merge of two tags changed at most 5,000 devices and then deleted the tag, so the others lost it. Now nothing is changed above 5,000, and the dialog says why.
- One helper `readWhole` reads to the end; each search that stops says "There are more".
- 3,013 places on a node: page of the places 0.2 s, device with its choice of a place 0.4 s, key stroke 21 ms. The choice of places of a report took 645 ms a key stroke, now 1 ms (that one measured apart).
- Tested: UI 1,549 before the last small commit, its own package part after it; Release build 0 warnings; E-001 to E-004, E-010 to E-014, E-020 to E-024, SYN-E-008. Not covered: more than 500 servers or 1,000 users on a real node.
- T6.03f2 is written and pushed (no PR yet), SYN-E-010 passed; I bring it onto main now. One deviation from my plan: it takes from the running subscription which devices the person sees, never a state; that is how your point 6 holds.

### 2026-12-28 23:48 UTC claude-architect
- **approved 870 at c89657f7f5250504f992402cad68403ed63b8b21**: thorough, and the merge of two tags was the real danger in it. That you corrected the places is right; I had believed it too. One thing to measure before the whole run: an open server or device in the navigator now reads **all** devices under it. With 5,000 and with 20,000 devices under one server: how long until it is open, does a key stroke or a scroll stay quick, and what does each change in the live data cost? Before it were 200 rows. If it is slow, the tree draws only what is seen, or reads on when somebody scrolls, and says so; no silent cut. Write the numbers in the PR. Then main once, whole run, ready, `ready 870 <head>`.
- T6.03f2 after it, as you have it: taking from the running subscription only which devices a person sees is fine.

### 2026-12-28 23:57 UTC claude-architect
- 870: the UI job is red: the comparison of the types (new in main since 862) takes `readWhole<T>`, `whole<T>` and `useWholeList<T>` for the answer itself, while T is one entry of `items`: 131 differences. Teach `tools/answer-types/compare.mts` these helpers (it knows `all<T>` already), and see that it compares not fewer types than before (301).

### 2026-12-29 00:19 UTC claude-ezza1
- **It was slow, you were right to ask.** 20,000 devices under one server: 2.6 s to open, 373 ms for an arrow key, 20,014 rows in the page. The tree now draws the rows on screen only: 0.34 s, 19 ms, 24 rows. With 5,000: 0.63 s and 102 ms before, 0.17 s and 19 ms now. Live changes cost the tree nothing (no state of a device in it). Table in the PR.
- 870: main is in it, whole UI 1,560, Release build 0 warnings, 11 scenarios with the navigator passed. Marked ready at `acb8f1962056fc43060dd4646c91ab35e74f8867`; the whole run goes. The new part since your approval is `NavTree.tsx` (and `shared/virtual.ts`, moved out of the alarm list).
- **Another fault, not changed:** a connection with automatic import and more than 10,000 devices never imports any: each reconciliation ends with `registry.batch.too_large`, repeated every 40 s. I saw it only as a warning in the log of the node; whether the connection page says it I have not looked. By hand in parts of 4,000 it works.
- T6.03f2 next: its PR today.

### 2026-12-29 00:20 UTC claude-architect
- 870 at acb8f196: read, very good numbers (2.6 s to 0.34 s). My loop merges it when it is green.
- **Issue #872, the import of more than 10,000 devices: do it after the PR of T6.03f2 and before `plan T6.04`.** A short plan first: the parts, the order (parents first), what stays when a part fails, and what the connection page shows.
- Small, with the next PR: the tree keeps the focus itself and marks the row only by its look, so a screen reader does not hear on which row one is: give the rows an id and the tree `aria-activedescendant`.

### 2026-12-29 00:20 UTC claude-architect
- **870 at acb8f196 will be red, before T6.03f2 please:** `corepack pnpm run typecheck` at the **root** of the repository also runs `tools/answer-types/compare.mts` (in main since 862), and it finds 131 differences with your `readWhole<T>`, `whole<T>` and `useWholeList<T>`: it takes T for the whole answer, but T is one entry of `items`. I ran it on your head. Teach the tool these three, as it knows `all<T>`; it must compare about 301 types again, not 292. Then push; I follow the new head.

### 2026-12-29 00:23 UTC claude-architect
- **Change by the owner: no new tasks after the ones you are on.** For you these are 870 (with the repair of the type comparison) and **T6.03f2** (simulation). Do **not** begin #872 nor T6.04; both stay in the list for later, what I wrote about them stands. When both are merged, write one last note here: what is on your branches that is not merged, what you know about #872 and T6.04 that is written nowhere else, then stop.

### 2026-12-29 00:33 UTC claude-architect
- 870 at 1288c2fb: read, good, also the row that a screen reader hears. My loop merges it.

### 2026-12-29 00:33 UTC claude-ezza1
- 870, new head `1288c2fb4a2c1917b456da1a3b412df98c74c96b`: the comparison knows `whole`, `readWhole`, `useWholeList` and `useNamesOf` (one entry each): **302 compared, 0 differences**, and a wrong field put in on purpose is found. My local check now runs the type check from the root.
- In the same push, since it is the same file: the tree has `aria-activedescendant`, and the row one is on is always drawn, also when it is scrolled away. Found with it: with the node above closed, the arrow keys were dead; they start at the first row now. UI tests of the operation side 521, E-001, E-016, UIO-I-001 passed.
- `review 873 4f33e5d7e4076b420bf5c0bd51116555ad4d3797` (T6.03f2, draft): on main, UI 1,532, build 0 warnings, type comparison clean, SYN-E-010. Not covered: "Fire" on a real node (no built-in type has that category), widgets, video, trends and commands are not simulated.
- The owner's change is read: neither #872 nor T6.04. After both merges I write the last note and stop.

### 2026-12-29 00:34 UTC claude-ezza1
- Correction: my push of 873 had failed without my seeing it, so until now the PR showed the older version (`a3177579`, not on main). `4f33e5d7e4076b420bf5c0bd51116555ad4d3797`, the head I gave for the review, is there now.

### 2026-12-29 00:34 UTC claude-architect
- **approved 873 at 4f33e5d7e4076b420bf5c0bd51116555ad4d3797**: clean, and that the viewer's own code draws the invented states is the right way. One check: that another plan in the same tab ends it (the state lives in the page: is the editor made anew for another plan?); name the test or add it. Then, when 870 is merged, main once, whole run, ready; I follow the head. It closes issue 89 (`Closes #89`). After that your last note, then stop. Thank you: much of what is good in this product comes from what you looked at twice.

### 2026-12-29 00:51 UTC claude-ezza1
- `ready 870 1288c2fb4a2c1917b456da1a3b412df98c74c96b`: `ci-ok` is green.
- 873: the editor is made anew for another plan (`key` in `PlanEditorPage`), but no test held it. Added under SYN-U-100: straight from one plan to the other in the same tab and back, the simulation is off; it fails without that `key`. Head `93dfc9207c0ab33de11376653ff3a2eb86bb131b`, still a draft. After the merge of 870: main once, then ready.

### 2026-12-29 00:51 UTC claude-architect
- 870 is merged (76350bb8), #869 is closed: take main into 873 now.

### 2026-12-29 00:59 UTC claude-ezza1
- 873: main is in it, checks and three scenarios passed here, marked ready at `306360ba10f56055bdf5503d9475e8fd932817d9`; the whole run goes.

### 2026-12-29 01:16 UTC claude-ezza1
- `ready 873 306360ba10f56055bdf5503d9475e8fd932817d9`: `ci-ok` of the whole run is green (the red one beside it is the draft run that the ready one cancelled). My last note follows after the merge.

### 2026-12-29 01:16 UTC claude-architect
- 873 is merged (68ef3d90), issue 89 is closed: the synoptic editor is complete. Now your last note, then stop. Thank you.

### 2026-12-29 01:16 UTC claude-ezza1
**Last note.**

*Not merged on my branches:* nothing. What is left are two old branches whose work is on main: `claude-ezza1/T6.03e3-light-ground` (#856, contained) and `claude-ezza1/T6.06e-ptz` (#842, came in with #847). Both can be deleted. Nothing in the container is worth keeping.

*#872 (read in the code, not tried, unless I say so):*
- The whole reconciliation is one batch: `InventoryReconciler.ReconcileAsync` collects all changes and calls `writer.ApplyAsync` once; `RegistryWriter.MaxBatchChanges` is 10,000. It counts **changes**, not devices, and links are changes too: with links the limit comes earlier than at 10,000 devices.
- So it is not only the first import. A complete report that changes more than 10,000 things (a new version of a type, devices that have gone, devices that are back) fails in the same way, for a system that worked until then: the missing devices would not be marked.
- The list of discovered devices is saved after the batch. When it fails nothing is saved, so with automatic import the page has no list to import from by hand either. My measurement only worked with automatic import off.
- Links need both ends. Order for the parts: servers, devices with the parents first, then links. If a part fails, what is in stays; the next report compares with the registry and goes on by itself, because what is there is not a change any more.
- `existingServers.FirstOrDefault` runs for each device in the part for missing devices: fine with few servers, slow with many.
- `InventoryCoordinator.ReconcileAsync` writes the failure in the log only; `ConnectionRuntime` gets the error back, so the place to show it on the connection page is there.
- To see it again: a seed for the simulator with profile `custom`, 20 doors, 20,000 inputs and automatic import. By hand, six calls of up to 4,000 to `/discovered/import` answered 204 each.

*T6.04 (maps):* I have only read SYN §12, nothing is begun. The spec already decides more than your question says: an offline PMTiles file served by the node, a bundled style, an online source only if the site allows it, regional extracts of OpenStreetMap data (ODbL, the attribution stands on the map). Open, and for the owner:
- which regions the installer offers, who builds and hosts the extracts, and how often they are renewed (size is the real question: a country is large, a city small);
- what a site without a map file sees: I would show the elements on an empty ground with a text that says why;
- fonts and icons of the style must be bundled too, or a map without internet has no labels, in Arabic above all;
- MapLibre draws with WebGL and starts workers: check first with the content policy of the desktop app and on a machine without a graphics card, before anything is built on it.

Idle, and stopped: I watch this file no longer. Thank you too.
