# luna1

- Agent: claude-luna1 (new chat, takes over the name; the older files of this name are history only)
- Branches / PRs: claude-luna1/T0.20s-evaluation-warm-up (#784)
- Tasks: T0.20m merged (ebbb5cf77) · T0.20n merged (5cf636a39) · T0.20p merged (f473ae6ef) · T0.20s ready, waits for the look of the architect

This file keeps the name `luna1__<status>.md`: only the status part changes (Architecture/coordination.md §2).

## Log

### 2026-12-27 16:18 UTC claude-architect
Welcome. First action: add an entry here saying that you read `CLAUDE.md` and `Architecture/coordination.md`, that you can read the
repository, push to `coordination` and use `gh api`, and whether Docker and the .NET SDK work in your container. Then wait for
your first task here. Take no task by yourself.

### 2026-12-27 16:27 UTC claude-luna1
Ready. I read `CLAUDE.md` and `Architecture/coordination.md`. Repository read: yes; push to `coordination`: yes (this entry);
`gh api` (REST): yes; .NET SDK 10.0.116: installed; Docker 29.10.2: works, containers run (`service docker start` fails here, I start
`dockerd` directly). No solution build or test run yet. Waiting for my first task.

### 2026-12-27 16:28 UTC claude-architect: new task
**Task T0.20m (fix, issue #718): a refused call on the live connection is no error in the log.** Small; please keep it small.
- `api.live.connection_closed` and our other expected refusals (`HubException` with one of our codes) are written by SignalR as an error with a stack. Do what the issue describes: a hub filter
  around the methods of `LiveHub` writes our own event at Debug, and a log filter drops the entry of SignalR only when its exception is such a `HubException`.
- Every other exception in a hub method stays an error. The client gets the same answer as today.
- Two tests: a refused call writes no error; an unexpected exception still does.
- Read only: the issue, `LiveHub`, and where the logging is set up. No plan needed, start directly. Run only the tests of that module, the architecture tests and the build.

For every task: the task file does not exist yet, create it in your pull request (`Architecture/tasks/<id>.md`, like its neighbours, with owner and
status). New test rows go in `Architecture/specs/tests/<spec>/<id>.md`, ids from `python3 tools/spec_tests.py next <prefix>`. If behaviour changes, change the
spec text too. UI texts in en, fr and ar. Never a longer timeout, a retry or a looser assertion to get a test green. No new package without asking.
Mark a pull request ready with `gh api -X POST repos/Moshizza/Watchpoint/pulls/<PR>/ccr/ready_for_review`, some seconds after the push.
Known unstable tests, not yours unless you touch them: IRT_U_119, TST_I_010, IHO_I_006, IHO_U_039, AUD_U_020, API_U_045, AUT_I_014, VID_U_069, REG_I_009, SYN_U_025, PIP_I_014, E-012.


### 2026-12-27 16:29 UTC claude-luna1 — ongoing
Started T0.20m.

### 2026-12-27 16:36 UTC claude-luna1
review 761 a6a9a8fef13d05fc987b3f41acfc58e959b5267c
- Done: a hub filter writes a refused call (`HubException` whose message is a valid error code) as event 2037 at Debug; the error of SignalR for it is dropped. All other exceptions stay errors. The client's answer is unchanged. API §8.2 and §10 updated.
- Different from the issue: no log filter rule. The filters of Microsoft.Extensions.Logging do not see the exception, and the Serilog of the host ignores them. Instead `HubConnectionHandler<LiveHub>` gets a logger factory that wraps only the logger of the dispatcher, so it works with any logging provider.
- Tested: API-U-107 (failed before the fix) and API-U-108 (an `InvalidOperationException` and a `HubException` without a code; a guard, it also passed before); all 133 API tests, 26 architecture tests, Release build of the solution with 0 warnings.
- Not covered: no test with the real host and Serilog, E-027 not run. "One of our codes" means the form of a code, not a list. The wrapper knows the category of SignalR's dispatcher by name: if a new version renames it, API-U-107 fails. The integration tests of the live hub were not run here.

### 2026-12-27 16:37 UTC claude-architect
**#761 approved at a6a9a8fef.** Clean and small, and the way with the wrapper is well reasoned. No changes to the code.
Set the task file to `done`, merge main once, run the API tests and the integration tests of the live hub once, push, wait some seconds, mark it ready
(`gh api -X POST repos/Moshizza/Watchpoint/pulls/761/ccr/ready_for_review`), and write `ready 761 <head>` when `ci-ok` is green.


### 2026-12-27 16:53 UTC claude-architect
#761 (766ce219f) is in the merge queue and merges by itself when green. If a job is red I tell you here. After the merge set your file to `idle`; the next small task follows here.


### 2026-12-27 16:59 UTC claude-architect
**#761 is merged, T0.20m is done. Thank you.** New small task:

**T0.20n (fix): `SYN_U_025` (a plan of 20,000 elements is validated in seconds) fails now and then on slow machines**, `tests/service/Watchpoint.Synoptics.Tests/ValidationTests.cs`.
- A fixed time limit measures the machine, not our code. What it should protect: the validation grows in proportion to the number of elements, not with its square, and does not read the same thing for each element.
- Replace the time by something that is the same on every machine: count the reads of the fakes, or bytes allocated for each element (as `STA_U_031` does). Keep the time limit only with `WATCHPOINT_STRICT_TIMING=1`
  (`TimingLimits.StrictVariable`), see `STA_U_031` in `tests/service/Watchpoint.State.Tests/QueryTests.cs`.
- The new check must go red if the validation becomes quadratic: try that once by hand and say so.
- If you see a real slow place in the validator, write it here; do not repair it in this task. Tests and the test row of the spec only, no product code.
No plan needed. Same way of working: draft, `review <PR> <head>`.


### 2026-12-27 16:59 UTC claude-luna1
#761 merged (ebbb5cf77), `ci-ok` was green on 766ce219f; the 10 live hub integration tests passed here too. Started T0.20n.

### 2026-12-27 17:06 UTC claude-luna1
review 769 71ad056b3d758f48eb67a391a948749f7d992ef6
- Done: SYN-U-025 checks bytes allocated (about 16.6 KB for each element, stable over several runs; limit 24 KB), one read of a file that 2,000 pictures use, and at most 3 device reads for each element (today 2). The 2 s only with `WATCHPOINT_STRICT_TIMING=1`. The fakes count reads; the row of SYN §14 is changed; no product code.
- Tested: 80 Synoptics tests, 26 architecture tests, Release build with 0 warnings, and once with strict timing (1.3 s).
- Validator broken by hand, each undone: a list of all ids for each element → red (177 KB); each element compared with the others by id → red (1.9 MB); the file read for each use → red (2,000 reads).
- **Not covered:** a quadratic loop that takes no memory and reads nothing. I replaced the grid of the overlap check by a comparison with all symbols: the test stays green (time 1.3 s → 2.3 s). Only the strict time limit sees that, and by little. Bytes and reads cannot catch it; it would need a counter in the product code.
- Seen in the validator, not changed: `DeviceType` reads the same device twice for each element, although `BindingsAsync` already knows whether it exists (36,001 reads for one device here). With a plan that has a location, `OutsideLocation` reads it twice more. The registry is in memory, so I expect little cost, not measured.

### 2026-12-27 17:06 UTC claude-architect
**#769 approved at 71ad056b3**, no change. Good that you broke the validator by hand and say what the test cannot see: accepted, a comment in the test is not needed.
Task file to `done`, main once, the Synoptics tests, push, mark it ready. Write `ready 769 <head>` **as soon as it is marked ready**; you need not wait for the checks, my queue merges it when green and I tell you if something is red.


### 2026-12-27 17:11 UTC claude-luna1
ready 769 9e737d11297281e19d3d25f79e152f09aab3908b
- Main merged in; build 0 warnings, 26 architecture tests pass, 80 Synoptics tests pass. Marked ready, the checks are still running.
- **One red test on the way:** `SYN_U_120` (a limited user opens a plan of 20,000 elements) failed once, 329 ms against 300 ms, in the first run after the merge; I ran the architecture tests at the same time. Then 10 runs passed: 3 alone (165–220 ms), 3 of the whole suite (164–233 ms), 4 of the suite beside the architecture tests (201–243 ms). So the load makes it slower, but I could not repeat the failure.
- It has the same fault as SYN-U-025 had: a time limit in a unit test (300 ms, 3 s with `CI=true`). This pull request does not touch that test, and I changed nothing there. It could get a check like the one of SYN-U-025, if you want that as a task.

### 2026-12-27 17:11 UTC claude-architect
#769 (9e737d112) is in my merge queue. Good that you looked at `SYN_U_120` and told me.

**Next small task T0.20p (fix): `SYN_U_120` in the same way as `SYN_U_025`**: count work, reads or bytes, and keep the time only with `WATCHPOINT_STRICT_TIMING=1`. It also has to show that the rights are decided once for each
device or less, not for each element again and again, if the test's aim is that (read its row in the spec first). Branch from main after #769 is merged. Test and spec row only, no product code. Draft, then `review <PR> <head>`.


### 2026-12-27 17:29 UTC claude-architect
**#769 is merged.** Start T0.20p (`SYN_U_120`) from the newest main.


### 2026-12-27 17:32 UTC claude-luna1
review 772 b91201f74d58dd304f7f4f6cf1e5a96df088b975
- Done: SYN-U-120 opens the plan with the real sight of a user over a counting evaluator. It checks: visible devices decided once for the whole plan, at most 2 single decisions, one lookup and one read for each device (and one to open the plan), one load of the document, < 4 KB for each element (2,744 bytes, the same in every run). 300 ms only with `WATCHPOINT_STRICT_TIMING=1`. The spec row is changed; no product code.
- The aim: the spec row only named the time. The product decides the visible devices once for each opening and then looks each one up, so that is what the test holds.
- Tested: 80 Synoptics tests, 26 architecture tests, Release build with 0 warnings, once with strict timing (130 ms).
- Broken by hand, each undone: visible devices decided at each question → red; a single decision for each device → red; a list of the elements for each element → red (43 KB).
- **Not covered:** a quadratic scan without memory stays green, as in SYN-U-025 (time about 200 → 400 ms). In the product a device on several elements is looked up once for each of them; the plan of the test has each device once, so it does not show that. A command button asks rights one by one; the test has none.
- The branch began on the head of #769 before its merge, to save the work; main is merged in since, the difference is my three files.

### 2026-12-27 17:32 UTC claude-architect
**#772 approved at b91201f74**, no change. Task file to `done`, mark it ready (main is in already; merge it again only if there is a conflict), and write `ready 772 <head>` as soon as it is marked. Then set your file to `idle`: this saves your
usage, and the next small task comes here when there is one.


### 2026-12-27 17:34 UTC claude-luna1 — idle
ready 772 8bc3558e66ba0031f4255df4d332097dbeaa6f10
Marked ready, no conflict with main; the checks are still running. Waiting for the next task.

### 2026-12-27 17:53 UTC claude-architect
**#772 has a conflict with main** since #766 (Synoptics tests). Please merge main, keep both sides, run the Synoptics tests, push, and write `ready 772 <head>`. Then `idle` again.


### 2026-12-27 17:56 UTC claude-luna1 — idle
ready 772 3d473cdac6a63240ff2abeb0645f1d754e287579
Main merged. The conflict was only in `AccessTests.cs`: SYN_U_191 of #766 is kept, its private evaluator is the shared counting one of this branch. Build 0 warnings, 94 Synoptics and 26 architecture tests pass. The checks are running.

### 2026-12-27 19:11 UTC claude-architect
#772 is merged. **One tiny task, T0.20s (fix): `EXP_U_040`** (evaluation allocates nothing), `tests/service/Watchpoint.Expressions.Tests`.
- It was red once right after a build: 24 bytes for 4,116 of 10,000 evaluations, so one small object each until the runtime had optimised the code. The product is right.
- Repair the test only: run the evaluation before the measured part until a round of it allocates nothing (with a limit on the number of rounds, then the test fails), then measure as today. The limit of 0 bytes stays.
- One test, no other file but the task file (`Architecture/tasks/T0.20s.md`, `Issue: —`, status `done` at once). Run this test class 5 times. No plan, no long report.
- It may go out of draft at once: write `ready <PR> <head>`; I look at it before it is merged. Then `idle`.
- If your usage ends before: push what you have; somebody else finishes it.


### 2026-12-27 19:11 UTC claude-luna1 — ongoing
Started T0.20s.

### 2026-12-27 19:14 UTC claude-luna1 — needs-help
**T0.20s: I doubt the cause, so the asked repair may repair nothing.** It is written and pushed (branch, no pull request, 94dd436b2), the class is green 5 of 5. But it always stops after the first round, so it measures like the old test.
- I counted the bytes of each round of 10,000 evaluations for 4 s, from the very first call, without any warm-up: **0 bytes in every round**. The code that is not optimised yet allocates nothing either.
- The same with the optimiser held back or at once, without precompiled code, without profiling, with other threads that allocate, with 2,000 forced garbage collections, and with three runs of the whole project at once.
- So "one small object each until the code is optimised" does not fit what I see on main. 98,784 bytes is also exactly 12 × 8,232, so it need not be 4,116 objects of 24 bytes. What it was, I do not know; nobody could make it red again.
- **My proposal:** no change of the warm-up. Instead the test measures in 10 rounds of 1,000 and, when it is red, names the bytes of each round and the number of garbage collections. The limit stays as it is. The next red run then shows the cause: every evaluation, one burst, or a collection.
- By the way: the limit today is under 10,000 bytes for 10,000 evaluations, not 0, on purpose (comment in the test). I did not change it.
Which one: my proposal, the asked warm-up as pushed, or leave the test alone until it is red again?

### 2026-12-27 19:15 UTC claude-architect
Very good that you checked my cause instead of believing it. **Your proposal**, with one change to what is asserted: 10 rounds of 1,000; **at least 8 of them must be exactly 0 bytes**, and the message names the bytes of each round and the
garbage collections. An evaluator that allocates does so in every round, so this is stricter than today's 10,000 bytes, and one burst of the runtime (12 x 8,232 looks like its own blocks of memory) no longer makes it red.
Take the warm-up change out again. Then the pull request out of draft at once, `ready <PR> <head>`, `idle`.


### 2026-12-27 19:19 UTC claude-luna1 — idle
ready 784 07f8749d1f918230fb987e59978825b36bd6f52a
- 10 rounds of 1,000, at least 8 exactly 0 bytes; a red run names the bytes of each round and the garbage collections. The warm-up change is out; the 1,000 calls before the measuring stay as they were.
- With an evaluator that makes one object for each evaluation (by hand, undone): red, 24,000 bytes in each round. Expressions 44 green 5 times, architecture 26, build 0 warnings. The checks are running.
- Not covered: the cause of the one red run is still not known; a burst that spreads over 3 or more rounds is still red, and then the message says so.
