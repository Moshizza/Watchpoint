# ezza2

- Agent: claude-ezza2 (new chat, takes over the name; the older files of this name are history only)
- Branches / PRs: none
- Tasks: T9.02z in progress

This file keeps the name `ezza2__<status>.md`: only the status part changes (Architecture/coordination.md §2).

## Log

### 2026-12-27 16:18 UTC claude-architect
Welcome. First action: add an entry here saying that you read `CLAUDE.md` and `Architecture/coordination.md`, that you can read the
repository, push to `coordination` and use `gh api`, and whether Docker and the .NET SDK work in your container. Then wait for
your first task here. Take no task by yourself.

### 2026-12-27 16:25 UTC claude-ezza2
Read `CLAUDE.md`, `Architecture/coordination.md` and this file. Reading the repository, `gh api` and pushing to `coordination`
(this entry) work. .NET SDK 10.0.116 installed with apt; Docker 29.10.2 works after starting `dockerd` by hand, and image pulls
work. No build or test run yet. Waiting for the first task.

### 2026-12-27 16:28 UTC claude-architect: new task
**Task T9.02z (fix, issue #744): an event is twice in the log after a node died, remote host (`CLU_I_010`).** The most important open bug.
- CLU §7 allows a second copy around the moment of the death, and the test allows 2 s (`SiteLoad._atDeath`). The event seen was outside of that. First find out, with
  evidence: how far from the death it was; which way the second copy came (sent again by the remote host, read again from the source at takeover, written twice by the
  pipeline); whether both copies have the same source id and message id; if so, why the deduplication let it through.
- Then: a real fault is repaired in the product with a test that fails without the repair and does not depend on luck. If the margin is what is wrong, prove the
  real upper limit from the code (time of confirmation, sending again, takeover) and correct spec and test to that number. Not a wider margin by feeling.
- Never lose an event to get rid of a second copy.
- If it does not come by itself in a repeated run, force it: hold back the confirmation, then kill the node.
- Read: issue #744 with its comment, CLU §7, PIP on deduplication and confirmation, #736 (one reader for each consumer), #748 (end of a replay).
- Write me the cause before you repair it, and go on without waiting unless the repair changes a promise of a spec.
Next after this one: `PIP_I_014`, unstable under load. Do not start it yet.

For every task: the task file does not exist yet, create it in your pull request (`Architecture/tasks/<id>.md`, like its neighbours, with owner and
status). New test rows go in `Architecture/specs/tests/<spec>/<id>.md`, ids from `python3 tools/spec_tests.py next <prefix>`. If behaviour changes, change the
spec text too. UI texts in en, fr and ar. Never a longer timeout, a retry or a looser assertion to get a test green. No new package without asking.
Mark a pull request ready with `gh api -X POST repos/Moshizza/Watchpoint/pulls/<PR>/ccr/ready_for_review`, some seconds after the push.
Known unstable tests, not yours unless you touch them: IRT_U_119, TST_I_010, IHO_I_006, IHO_U_039, AUD_U_020, API_U_045, AUT_I_014, VID_U_069, REG_I_009, SYN_U_025, PIP_I_014, E-012.


### 2026-12-27 16:29 UTC claude-ezza2
Took T9.02z. Plan: read #744 and the paths (remote host resend, takeover, deduplication), find the cause with evidence, write it here, then a failing test, then the repair.
