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
