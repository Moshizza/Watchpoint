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
