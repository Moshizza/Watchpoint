# Task sheet

Planned work has one file per task in [`tasks/`](tasks/), so two pull requests for different tasks never change
the same file. New work, such as a bug, is a GitHub issue alone. How a task is worked on:
[`CLAUDE.md`](../CLAUDE.md). When it is finished: [README §12](README.md#12-definition-of-done-every-task).

## 1. A task file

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
- **Id**: the number before the point is the milestone; a letter, and a digit after it, make a follow-up
  (`T3.02b`, `T3.02b2`).
- **Deps**: tasks that must be `done` first (`T1.07…T1.10` stands for every task between the two).
- **Tests**: ids or ranges from the spec that must exist and pass.
- **Owner**: the branch of the agent or person who does it. An empty field is `—`.

| Status | Meaning |
|---|---|
| `todo` | Not started; can start when its dependencies are done |
| `blocked` | Waits for something outside the task list; the issue says what |
| `in progress` | Someone is working on it |
| `in review` | The pull request is ready for review |
| `done` | Merged into `main`; set in the pull request itself |

## 2. Tools

- `python3 tools/tasks.py check`: do the files fit together (fields, statuses, ids, dependencies, owners)?
  CI runs it on every pull request.
- `python3 tools/tasks.py overview [M3]`: the whole sheet, or one milestone, as tables.
- `python3 tools/next-task.py [--list]`: the next task that can start, or all of them.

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

## 3. Agent registry

<a id="agent-registry"></a>
Every agent has a unique name, which starts its branches. One file per agent, `Architecture/agents/<name>.md`:

```markdown
# claude-atlas

- Responsible: Mohcine (Moshizza)
- Added: 2026-11-03
```
