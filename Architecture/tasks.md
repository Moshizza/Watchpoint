# Task Sheet

Every unit of work for Watchpoint is a task with a file in [`tasks/`](tasks/). Tasks are sized for **1 to 5 days**
of work by one person. Each task names the spec sections to implement and the tests that
must pass (see [README §12 — definition of done](README.md#12-definition-of-done-every-task)).

## 1. How to take a task

### 1.1 With GitHub issues (normal way)

Each task has a GitHub issue (field **Issue**) once its milestone is opened.

1. Pick a task whose status is `todo` and whose dependencies are all `done`.
2. Open its issue and claim it: people **assign themselves** (right panel → Assignees);
   agents comment `Taken by <agent-name> (<branch>)` ([CLAUDE.md §2](../CLAUDE.md)). If someone
   is already assigned, has commented, or has a branch `*/<task-id>-*`, pick another task.
3. Create the branch `<owner>/<task-id>-<short-slug>` from `main`, where `<owner>` is your
   agent name from the [agent registry](#agent-registry) (e.g.
   `claude-atlas/T1.07-registry-core`) or your GitHub username if you work without an agent
   (e.g. `moshizza/T1.07-registry-core`). Never work on `main`.
4. In your first commit on that branch, set the task's **Owner** to that exact branch name and
   **Status** to `in progress`; push it and open a **draft** pull request. Agents also comment
   on the issue (they cannot be assigned on GitHub). The issue assignment or comment is the
   source of truth while the task is in progress.
5. Open a pull request titled `<task-id> <title>` with `Closes #<issue>` in the
   description, and the list of test ids implemented.
6. After approval and green CI, squash-merge. The issue closes automatically. Set the task
   **Status** to `done` in the same pull request.

### 1.2 Without GitHub issues (fallback)

If issues are not available (or a task has no issue yet):

1. Edit the task's file on `main`: put your branch name in **Owner**, today's date in the status
   (`in progress (2026-11-03)`), and push that single change **before** starting work.
2. If your push is rejected because `main` moved, pull, check the file again: if someone else
   claimed it first, it is theirs.

### 1.3 Statuses

| Status | Meaning |
|---|---|
| `todo` | Not started; available when dependencies are done |
| `blocked` | Waiting for something outside the task list (say what in the issue) |
| `in progress` | Someone is working on it |
| `in review` | Pull request open |
| `done` | Merged into `main` |

A task with no visible activity (commits or comments) for **7 days** may be released by the
project lead (owner removed, status back to `todo`) after asking the owner.

### 1.4 GitHub Project board (set up once by the project owner)

1. GitHub → your profile or the repository → **Projects → New project → Board**, name it
   "Watchpoint".
2. Columns (Status field): `Todo`, `In progress`, `In review`, `Done`.
3. Add custom fields: **Milestone** (single select M0…M12), **Spec** (text), **Task id**
   (text).
4. Project settings → **Workflows**: enable "Item added → Todo", "Item reopened → Todo",
   "Pull request merged → Done", "Item closed → Done".
5. Repository → Issues → filter `label:task` → select all → "Projects" → add to
   "Watchpoint".
6. Labels used on issues: `task`, `milestone:M0`…`milestone:M12`, `spec:<ID>`, `spike`,
   `e2e`, `docs-mismatch`.

### 1.5 Agent registry

<a id="agent-registry"></a>
Every AI agent working on the project has a unique name, used as its branch prefix and in the
**Owner** field. Rules for agents: [`CLAUDE.md`](../CLAUDE.md) (non-Claude agents: also [`AGENTS.md`](../AGENTS.md)).

One file per agent, `Architecture/agents/<agent-name>.md`:

```markdown
# claude-atlas

- Responsible: Mohcine (Moshizza)
- Added: 2026-11-03
```

Owners of merged tasks keep the branch name actually used. Early Jules sessions pushed
branches without an agent prefix (`jules-<session>-<hash>`: T1.08, T1.14, T1.17, T1.18, T2.08,
T4.06); they count as Jules agents of Mohcine. New work always uses a registered
`<agent>/<task-id>-<slug>` branch.

## 2. Tasks

One file per task, `Architecture/tasks/<task-id>.md`, so that two pull requests for different tasks never change the same file:

```markdown
# T1.07

Registry core: devices, connections, areas

- Spec: REG §4–§7
- Deps: T1.04, T1.05
- Tests: REG-U-001…REG-U-030
- Issue: #21
- Owner: —
- Status: todo
```

- **Line of text**: what the task is, in one line; a bug fix starts with `(fix)`.
- **Deps**: tasks that must be `done` first (`T1.07…T1.10` stands for every task between the two). **Tests**: test ids (or ranges) from
  the spec that must exist and pass. An empty field is `—`.
- **Ids**: the number before the point is the milestone; a letter, and a digit after it, make a follow-up (`T3.02b`, `T3.02b2`).
- `python3 tools/tasks.py check` tells whether the files are complete and fit together: fields, statuses, unique ids, dependencies that
  exist and have no cycle, owners that are registered. CI runs it on every pull request.
- `python3 tools/tasks.py overview [M3]` prints the whole sheet, or one milestone, as tables. It is not committed.
- `python3 tools/next-task.py` prints the next available task, `--list` all of them, dependencies first and then by id.

| Milestone | |
|---|---|
| M0 | Foundations |
| M1 | First device on screen |
| M2 | Act and react |
| M3 | Configure safely, many users |
| M4 | Real protocols |
| M5 | History, reports, notifications |
| M6 | Synoptics, video, web |
| M7 | Licensing |
| M8 | Automate |
| M9 | Cluster, health, federation |
| M10 | Mobile |
| M11 | Fit any IT, ship it |
| M12 | Vendor integrations (specs completed when vendor documentation is available) |

## 3. Documentation tasks (done by the documentation author)

| ID | Task | Status |
|---|---|---|
| D.01 | Architecture README, build order, task sheet | done |
| D.02 | M0 specs (K, TST, SCM) | done |
| D.03 | M1 specs | done |
| D.04 | Cross-module tests (integration matrix, e2e scenarios, performance, security) | done for M1–M11 (M12 with vendor specs) |
| D.05 | M2–M11 specs | done |
| D.06 | M12 specs | blocked (vendor docs) |
