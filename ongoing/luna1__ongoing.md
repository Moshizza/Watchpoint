# luna1

- Agent: claude-luna1 (new chat, takes over the name; the older files of this name are history only)
- Branches / PRs: claude-luna1/T0.20m-live-refusal-log
- Tasks: T0.20m in progress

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
