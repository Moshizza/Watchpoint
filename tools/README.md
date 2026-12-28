# tools

Developer tools and generators (`wptypes`, `wppack`, `wpsim`, scripts). Each tool documents itself in its folder.

- `next-task.py`: prints the next available task of `Architecture/tasks/` (used by agents, see `CLAUDE.md`); `--list` shows the whole dependency order.
- `tasks.py`: `check` tells whether the task and agent files are complete and fit together (CI runs it); `overview [M3]` prints the sheet as tables.
- `spec_tests.py`: the test and task rows of the specs (`table`, `next`, `next-event`, `move`, `check`); new rows go in `Architecture/specs/tests/`, see [Architecture/README.md §2](../Architecture/README.md#2-how-to-read-a-spec).
- `ci/`: helpers of the `ci` workflow (what a pull request needs, test shards, completeness check, pinned downloads, package advisories); see [Architecture/README.md §10.1](../Architecture/README.md#101-how-ciyml-is-split).
- `answer-types/`: compares the answer types written by hand in the two UIs with the generated types (`compare.mts`; it is part of `pnpm run typecheck` and fails on a difference that is not in its list) and, by hand, with the answers of a real node (`record.spec.ts`).
