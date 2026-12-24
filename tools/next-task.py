#!/usr/bin/env python3
"""Print the next available task of Architecture/tasks/ (CLAUDE.md §1).

A task is available when its status is `todo`, all its dependencies are `done`, and nobody
has started it yet (no remote branch named `*/<task-id>-*` or `<task-id>-*`).
Tasks are considered in dependency order, then by id.

Usage (from the repository root, after `git fetch origin`):
    python3 tools/next-task.py            # next available task (exit 1 if none)
    python3 tools/next-task.py --list     # whole order with status and availability
    python3 tools/next-task.py --offline  # do not query remote branches
    python3 tools/next-task.py --local    # the files of the working copy instead of origin/main
"""
from __future__ import annotations

import argparse
import re
import subprocess
import sys

import tasks

BUILD_ORDER = tasks.ROOT / "Architecture" / "build-order.md"


def started_in(refs: str) -> set[str]:
    """The task ids of the branches in the output of `git ls-remote --heads`."""
    return set(re.findall(rf"refs/heads/(?:[^/\s]+/)?({tasks.TID})-", refs))


def started_task_ids(offline: bool) -> set[str]:
    if offline:
        return set()
    try:
        return started_in(subprocess.run(["git", "ls-remote", "--heads", "origin"], cwd=tasks.ROOT, check=True,
                                         capture_output=True, text=True, timeout=60).stdout)
    except (subprocess.SubprocessError, OSError) as e:
        sys.exit(f"Cannot list remote branches ({e}); retry or use --offline.")


def available(ordered: list[dict], started: set[str]) -> list[dict]:
    done = {t["id"] for t in ordered if t["status"] == "done"}
    return [t for t in ordered if t["status"] == "todo" and t["id"] not in started and done.issuperset(t["dep_ids"])]


def spec_file(spec: str) -> str:
    sid = spec.split()[0]
    if sid.startswith("tests/"):
        return f"Architecture/{sid}.md"
    for line in BUILD_ORDER.read_text(encoding="utf-8").splitlines():
        m = re.match(rf"\| {re.escape(sid)} \|[^|]*\| \[(specs/[^\]]+)\]", line)
        if m:
            return "Architecture/" + m.group(1)
    return "(see Architecture/build-order.md)"


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--list", action="store_true")
    ap.add_argument("--offline", action="store_true")
    ap.add_argument("--local", action="store_true")
    a = ap.parse_args()

    try:
        files = tasks.files_of(None if a.local else "origin/main")
    except subprocess.CalledProcessError as e:
        sys.exit(f"Cannot read the tasks of origin/main ({e.stderr.decode().strip()}); run git fetch origin, or use --local.")
    sheet, _, problems = tasks.read(files)
    ordered = tasks.in_order(sheet)
    if problems or len(ordered) < len(sheet):
        sys.exit("The task files are broken: run python3 tools/tasks.py check.")
    started = started_task_ids(a.offline)
    free = available(ordered, started)

    if a.list:
        for i, t in enumerate(ordered, 1):
            flag = "AVAILABLE" if t in free else ("started" if t["id"] in started and t["status"] == "todo" else "")
            print(f"{i:3} {t['id']:8} {t['status']:24} {flag:9} {t['title']}")
        return

    if not free:
        print("No task is available (all remaining tasks are started, blocked, or waiting for dependencies).")
        sys.exit(1)
    nxt = free[0]
    print(f"Next task: {nxt['id']} — {nxt['title']}")
    print(f"File:      {tasks.TASKS}/{nxt['id']}.md")
    print(f"Spec:      {nxt['spec']} — {spec_file(nxt['spec'])}")
    print(f"Depends:   {nxt['deps']}")
    print(f"Tests:     {nxt['tests']}")
    print(f"Issue:     {nxt['issue']}" if nxt["issue"] != tasks.NONE else "Issue:     none (claim with the fallback of tasks.md §1.2)")


if __name__ == "__main__":
    main()
