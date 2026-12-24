#!/usr/bin/env python3
"""The task sheet: one file per task in Architecture/tasks/, one per agent in Architecture/agents/ (Architecture/tasks.md).

  tasks.py check                 every file is complete and they fit together (run by CI)
  tasks.py overview [MILESTONE]  the whole sheet, or one milestone (M3), as Markdown tables on stdout; never committed

Standard library only.
"""

import argparse
import io
import pathlib
import re
import subprocess
import sys
import tarfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
TASKS = "Architecture/tasks"
AGENTS = "Architecture/agents"
TID = r"T\d+\.\d\d(?:[a-z]\d?)?"  # T1.07, T1.07c, T3.02b2
TASK_FIELDS = ("Spec", "Deps", "Tests", "Issue", "Owner", "Status")
AGENT_FIELDS = ("Responsible", "Added")
STATUS = re.compile(r"todo|blocked( \(.+\))?|in progress( \(\d{4}-\d\d-\d\d\))?|in review|done")
NONE = "—"
ISSUES = "https://github.com/Moshizza/Watchpoint/issues/"

# Merged before branches were named <agent>/<task-id>-<slug>; their owner is the branch that was used.
EARLY = {"T1.08", "T1.11c", "T1.14", "T1.17", "T1.18", "T2.08", "T4.06"}


class Broken(Exception):
    """A file that is not in the format."""


def parse(name, text, fields):
    """The title and the fields of a file: `# <name>`, a line of text (tasks only), then one `- <Field>: <value>` per field, in order."""
    lines = [line.rstrip() for line in text.splitlines() if line.strip()]
    if not lines or lines[0] != f"# {name}":
        raise Broken(f'the first line must be "# {name}", like the file name')
    matches = [(line, re.fullmatch(r"- (\w+):(?: (.*))?", line)) for line in lines[1:]]
    title = [line for line, match in matches if not match]
    values = [(match[1], match[2] or "") for _, match in matches if match]
    if [field for field, _ in values] != list(fields):
        raise Broken(f"the fields must be {', '.join(fields)}, each once and in this order (write {NONE} for an empty one)")
    if len(title) != (1 if fields is TASK_FIELDS else 0):
        raise Broken("one line of text says what the task is" if fields is TASK_FIELDS else "only the fields are allowed")
    return {"title": title[0] if title else None, **{field.lower(): value.strip() for field, value in values}}


def key(tid):
    """T1.07 < T1.07b < T1.07c < T1.10 < T10.01"""
    milestone, number, suffix = re.fullmatch(r"T(\d+)\.(\d\d)(.*)", tid).groups()
    return int(milestone), int(number), suffix


def files_of(ref):
    """Path → text of the task and agent files, of a commit or (None) of the working copy."""
    if ref is None:
        return {path.relative_to(ROOT).as_posix(): path.read_text(encoding="utf-8")
                for folder in (TASKS, AGENTS) for path in sorted((ROOT / folder).iterdir()) if path.is_file()}
    data = subprocess.run(["git", "archive", "--format=tar", ref, TASKS, AGENTS], cwd=ROOT, check=True, capture_output=True).stdout
    with tarfile.open(fileobj=io.BytesIO(data)) as tar:
        return {m.name: tar.extractfile(m).read().decode("utf-8") for m in tar.getmembers() if m.isfile()}


def read(files):
    """(tasks in id order, agents by name, problems)"""
    tasks, agents, problems = [], {}, []
    for path, text in sorted(files.items()):
        folder, name = path.rsplit("/", 1)
        stem = name.removesuffix(".md")
        try:
            if not name.endswith(".md"):
                raise Broken("only .md files belong here")
            if folder == TASKS:
                if not re.fullmatch(TID, stem):
                    raise Broken("the file name must be a task id, like T4.06c.md")
                tasks.append({"id": stem, **parse(stem, text, TASK_FIELDS)})
            else:
                agents[stem] = parse(stem, text, AGENT_FIELDS)
        except Broken as error:
            problems.append(f"{path}: {error}.")
    tasks.sort(key=lambda t: key(t["id"]))
    ids = [t["id"] for t in tasks]
    for task in tasks:
        task["dep_ids"] = dep_ids(task["deps"], ids)
    return tasks, agents, problems


def dep_ids(deps, ids):
    """The tasks named in a Deps field; T1.07…T1.10 stands for every task between the two."""
    found = []
    for first, last in re.findall(rf"({TID})(?:…({TID}))?", deps):
        found += [i for i in ids if key(first) <= key(i) <= key(last)] if last else [first]
    return found


def in_order(tasks):
    """Dependencies first, then by id; the tasks of a cycle are left out."""
    left, placed, ordered = list(tasks), set(), []
    known = {t["id"] for t in tasks}
    while task := next((t for t in left if all(d in placed or d not in known for d in t["dep_ids"])), None):
        left.remove(task)
        placed.add(task["id"])
        ordered.append(task)
    return ordered


def check(files):
    tasks, agents, problems = read(files)
    ids = {t["id"] for t in tasks}
    for task in tasks:
        say = lambda text, tid=task["id"]: problems.append(f"{TASKS}/{tid}.md: {text}.")  # noqa: E731
        for field in ("title", "spec", "deps", "tests", "issue", "owner", "status"):
            if not task[field]:
                say(f"{field} is empty (write {NONE} if there is none)")
        for missing in sorted(set(task["dep_ids"]) | set(re.findall(TID, task["deps"])) - ids):
            if missing not in ids:
                say(f"dependency {missing} does not exist")
        if task["deps"] != NONE and re.sub(rf"{TID}|[…,\s]", "", task["deps"]):
            say(f"Deps must be task ids, separated by commas, or {NONE}")
        if not re.fullmatch(rf"{NONE}|#\d+(, #\d+)*", task["issue"]):
            say(f"Issue must be like #367, or {NONE}")
        if not STATUS.fullmatch(task["status"]):
            say(f'"{task["status"]}" is not a status (Architecture/tasks.md §1.3)')
        started = not task["status"].startswith(("todo", "blocked"))
        if started and task["owner"] == NONE:
            say(f'a task that is "{task["status"]}" has an owner')
        if task["status"] == "todo" and task["owner"] != NONE:
            say("a task with an owner is not todo")
        if task["owner"] != NONE and task["id"] not in EARLY and task["owner"].split("/")[0] not in agents:
            say(f"the owner {task['owner']} is not a branch of anybody in {AGENTS}/")
    if len(ordered := in_order(tasks)) < len(tasks):
        problems.append(f"Dependency cycle: {', '.join(t['id'] for t in tasks if t not in ordered)}.")
    for name, agent in agents.items():
        if not agent["responsible"] or not re.fullmatch(r"\d{4}-\d\d-\d\d", agent["added"]):
            problems.append(f"{AGENTS}/{name}.md: Responsible is a name and Added a date (2026-12-24).")
    return problems


def row(task):
    issue = re.sub(r"#(\d+)", rf"[#\1]({ISSUES}\1)", task["issue"])
    return "| " + " | ".join((task["id"], task["title"], task["spec"], task["deps"], task["tests"], issue, task["owner"], task["status"])) + " |"


def overview(tasks, milestone):
    last = None
    for task in tasks:
        name = "M" + str(key(task["id"])[0])
        if milestone in (None, name):
            if name != last:
                print(f"\n### {name}\n\n| ID | Task | Spec | Deps | Tests | Issue | Owner | Status |\n|---|---|---|---|---|---|---|---|")
                last = name
            print(row(task))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check")
    commands.add_parser("overview").add_argument("milestone", nargs="?")
    args = parser.parse_args()
    files = files_of(None)
    if args.command == "overview":
        overview(read(files)[0], args.milestone)
        return
    problems = check(files)
    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        sys.exit(1)
    print(f"{sum(p.startswith(TASKS + '/') for p in files)} tasks and {sum(p.startswith(AGENTS + '/') for p in files)} agents: complete and consistent.")


if __name__ == "__main__":
    main()
