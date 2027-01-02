#!/usr/bin/env python3
"""The test and task rows of the specs: new rows go in one file per spec and task, so pull requests do not conflict.

The "Tests" and "Tasks" tables of Architecture/specs/*.md are frozen: a row may be edited there, never added. A new row
goes in Architecture/specs/tests/<spec file name>/<task-id>.md, under "## Tests" or "## Tasks", in a table with the
columns of the spec's own table (Architecture/README.md §2). <spec> below is the file name or its start (HLT, C-MQTT).

  spec_tests.py table <spec>         the Tests and Tasks tables of a spec, old and new rows, on stdout
  spec_tests.py next <prefix>        the next free test id (next HLT-U), looking at every branch of origin
  spec_tests.py next-event <spec>    the next free log event id of a spec, looking at every branch of origin
  spec_tests.py move [--task T1.02]  moves the rows this branch added to the frozen tables into its own files
  spec_tests.py check                run by CI: no row added to a frozen table, no test id defined twice, every id of a
                                     finished task in a test, or its row says why not (Architecture/README.md §2)

Standard library only.
"""

import argparse
import datetime
import os
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
SPECS = "Architecture/specs"
NEW = f"{SPECS}/tests"
# Branches opened before the freeze may still add rows: a warning until this day, an error from it on.
ERROR_FROM = datetime.date(2026, 12, 28)
PREFIX = r"[A-Z][A-Z0-9]*(?:-[A-Z0-9]+)*"
TID = r"T\d+\.\d\d(?:[a-z]\d?)?"
TASKS = "Architecture/tasks"
# The files that hold tests: what lies in a folder of tests, what is named like a test, and the tools that CI runs.
TEST_FILE = re.compile(r"^(?:tests|tools|\.github)/|/tests/|[./_](?:test|spec|pictures|browser)\.\w+$|\.Testing/")
REASON = re.compile(r"\b(?:withdrawn|is free|are free|free number|not built)\b|real-machines\.md", re.IGNORECASE)


def rows(text):
    """(section, header lines, line, key) of every table row under a "Tests" or "Tasks" heading; section says which."""
    section, header, lines = None, None, text.split("\n")
    for number, line in enumerate(lines):
        if line.startswith("## "):
            title = line.lower()
            section = "Tasks" if re.search(r"\btasks\b", title) else "Tests" if re.search(r"\btests\b", title) else None
            header = None
        elif not line.startswith("|"):
            header = None
        elif header is None:
            following = lines[number + 1] if number + 1 < len(lines) else ""
            if section and re.match(r"\|[ :|-]*-", following):
                header = (line, following)
        elif line != header[1]:
            key = line.split("|")[1].strip()
            if header[0].split("|")[1].strip() in ("Id", "Task"):
                yield section, header, line, key


def ids(key):
    """The test ids a first cell defines: "HLT-U-013", "HLT-U-001…012", "A-U-001, A-U-002"."""
    found = []
    for prefix, first, last in re.findall(rf"\b({PREFIX})-(\d{{3}})(?:\s*(?:…|\.\.\.|–)\s*(?:{PREFIX}-)?(\d{{3}}))?", key):
        found += [f"{prefix}-{number:03}" for number in range(int(first), int(last or first) + 1)]
    return found


def read(path):
    return path.read_text(encoding="utf-8")


def specs():
    return sorted((ROOT / SPECS).glob("*.md"))


def new_files(stem="*"):
    return sorted((ROOT / NEW).glob(f"{stem}/*.md"))


def spec_named(name):
    found = [p for p in specs() if p.stem == name or p.stem.startswith(f"{name}-")]
    if len(found) != 1:
        sys.exit(f"{name}: {', '.join(p.stem for p in found) or 'no spec has this name'}")
    return found[0]


def git(*arguments, check=True):
    result = subprocess.run(["git", *arguments], cwd=ROOT, capture_output=True, encoding="utf-8")
    if check and result.returncode:
        sys.exit(f"git {' '.join(arguments[:2])}: {result.stderr.strip()}")
    return result.stdout if result.returncode == 0 else None


def base_commit():
    """What the frozen tables are compared with: main, as far as the checkout knows it."""
    if os.environ.get("GITHUB_EVENT_NAME") == "pull_request":
        return "HEAD^1"  # the merge commit of a pull request: its first parent is the base branch
    found = git("merge-base", "HEAD", "origin/main", check=False)
    return found.strip() if found else None


def added(path, text, base):
    """The rows of a spec whose first cell is in no row of the same section at the base."""
    before = git("show", f"{base}:{path}", check=False)
    if before is None:
        return []  # a new spec writes its own tables
    known = {(section, key) for section, _, _, key in rows(before)}
    return [row for row in rows(text) if (row[0], row[3]) not in known]


def problems(base):
    """(rows added to frozen tables, other problems)."""
    frozen, defined = [], {}
    for path in [*specs(), *new_files()]:
        name = path.relative_to(ROOT).as_posix()
        for section, _, _, key in rows(read(path)):
            if section == "Tests":
                for one in ids(key):
                    defined.setdefault(one, []).append(name)
        if base and path.parent == ROOT / SPECS:
            frozen += [f"{name}: the table is frozen, put row {row[3]} in {NEW}/{path.stem}/<task-id>.md "
                       f"(tools/spec_tests.py move does it)" for row in added(name, read(path), base)]
    other = [f"{one} is defined {len(where)} times: {', '.join(sorted(set(where)))}"
             for one, where in sorted(defined.items()) if len(where) > 1]
    other += [f"{p.relative_to(ROOT).as_posix()}: no spec is named {p.parent.name}"
              for p in new_files() if not (ROOT / SPECS / f"{p.parent.name}.md").exists()]
    other += [f"{p.relative_to(ROOT).as_posix()}: no row under \"## Tests\" or \"## Tasks\" with an Id or Task column"
              for p in new_files() if not list(rows(read(p)))]
    return frozen, other


def tested():
    """The ids that a test names, in its name (A_U_001_, "A-U-001 …") or in a comment on the line that proves it."""
    files = [name for name in git("ls-files", "--cached", "--others", "--exclude-standard").split("\n")
             if TEST_FILE.search(name) and not name.endswith((".md", ".json", ".png"))]
    found = set()
    for name in files:
        path = ROOT / name
        if path.is_file():
            text = path.read_text(encoding="utf-8", errors="ignore")
            found.update(f"{prefix.replace('_', '-')}-{number}" for prefix, number in
                         re.findall(r"(?<![A-Za-z0-9])((?:[A-Z][A-Z0-9]*[-_])+[A-Z])[-_](\d{3})(?!\d)", text))
    return found


def task_files():
    """Status and test ids of every task with a file."""
    found = {}
    for path in (ROOT / TASKS).glob("T*.md"):
        fields = dict(re.findall(r"(?m)^- (Status|Tests):\s*(.*)$", read(path)))
        found[path.stem] = (fields.get("Status", ""), ids(fields.get("Tests", "")))
    return found


def explained(one, line, named, unfinished):
    """Whether the row of an id that no test names says why: another id that has a test, a task that is not finished, or a word
    of REASON. A row of several ids names the one it means by its number: "033: …", "027…030 are free", "from 013: …"."""
    _, key, text = line.split("|", 2)
    if len(ids(key)) > 1:
        plain = re.sub(rf"\b{PREFIX}-\d{{3}}", "", text)
        meant = set()
        for since, first, last in re.findall(r"(from )?(?<![\w-])(\d{3})(?:\s*…\s*(\d{3}))?(?!\w)", plain):
            meant.update(range(int(first), 1000 if since else int(last or first) + 1))
        if int(one[-3:]) not in meant:
            return False
    others = (set(ids(text)) - {one}) & named
    return bool(others or REASON.search(text) or set(re.findall(rf"\b{TID}", text)) & unfinished)


def untested(texts, tasks, named):
    """The ids of finished tasks that no test names and whose row does not say why. What a task has to prove is in its file; the
    table of the spec counts for an id that is in no file. An id of several tasks waits for the last of them."""
    defined, in_file, in_spec = {}, {}, {}
    for task, (_, listed) in tasks.items():
        for one in listed:
            in_file.setdefault(one, set()).add(task)
    for name, text in texts:
        for section, _, line, key in rows(text):
            if section == "Tests":
                defined.update((one, (name, line)) for one in ids(key))
            else:
                for one in ids(line.split("|", 2)[2]):
                    in_spec.setdefault(one, set()).add(key)
    unfinished = {task for task, (status, _) in tasks.items() if status != "done"}
    found = []
    for one, (name, line) in sorted(defined.items()):
        owners = in_file.get(one) or in_spec.get(one, set())
        # A task without a file is an issue: its tests come with its rows.
        if one not in named and owners and not owners & unfinished and not explained(one, line, named, unfinished):
            found.append(f"{one} has no test, and {', '.join(sorted(owners))} is finished ({name}): write it, or say in the "
                         f"row which test proves it or why there is none (Architecture/README.md §2)")
    return found


def check(today):
    base = base_commit()
    if base is None:
        print("note: origin/main is not there, the frozen tables are not checked")
    frozen, errors = problems(base)
    if today >= ERROR_FROM:
        errors = frozen + errors
    else:
        for message in frozen:
            print(f"::warning::{message} (an error from {ERROR_FROM})")
    errors += untested([(p.relative_to(ROOT).as_posix(), read(p)) for p in [*specs(), *new_files()]], task_files(), tested())
    for message in errors:
        print(f"::error::{message}")
    return 1 if errors else 0


def table(name):
    path = spec_named(name)
    found = {}
    for source in [path, *new_files(path.stem)]:
        for section, header, line, _ in rows(read(source)):
            columns = tuple(c.strip() for c in header[0].split("|"))
            found.setdefault((section, columns), [*header]).append(line)
    for section, columns in sorted(found, key=lambda k: k[0] != "Tests"):
        print(f"## {section}\n\n" + "\n".join(found[section, columns]) + "\n")


def move(task, base):
    """Takes the rows the branch added (committed or not, also in the middle of a merge of main) out of the specs."""
    if base is None:
        sys.exit("origin/main is not there: git fetch origin")
    if task is None:
        match = re.search(rf"/({TID})-", git("rev-parse", "--abbrev-ref", "HEAD"))
        task = match[1] if match else sys.exit("the branch name has no task id: give --task")
    count = 0
    for path in specs():
        name = path.relative_to(ROOT).as_posix()
        text = read(path)
        moved = {}
        for source in (git("show", f"HEAD:{name}", check=False), text):
            for section, header, line, key in added(name, source or "", base):
                moved[section, key] = (header, line)
        if not moved:
            continue
        target = ROOT / NEW / path.stem / f"{task}.md"
        content = read(target) if target.exists() else f"# {path.stem} · {task}\n"
        for (section, _), (header, line) in moved.items():
            if line not in content.split("\n"):
                content = insert(content, section, header, line)
                count += 1
        gone = {line for _, line in moved.values()}
        path.write_text("\n".join(x for x in text.split("\n") if x not in gone), encoding="utf-8")
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")
        print(f"{name} -> {target.relative_to(ROOT).as_posix()}")
    print(f"{count} row(s) moved")


def insert(content, section, header, line):
    """Adds a row to the file's table of this section and columns, or starts the table."""
    lines = content.rstrip("\n").split("\n")
    last = None
    for found_section, found_header, found_line, _ in rows(content):
        if found_section == section and found_header == header:
            last = found_line
    if last:
        lines.insert(len(lines) - lines[::-1].index(last), line)
    else:
        lines += ["", f"## {section}", "", *header, line]
    return "\n".join(lines) + "\n"


def everywhere(pattern, paths, fetch):
    """What the pattern finds in the working copy and in every branch of origin (an open pull request has one)."""
    if fetch:
        git("fetch", "-q", "--prune", "origin")
    refs = git("for-each-ref", "--format=%(refname)", "refs/remotes/origin").split()
    texts = [git("grep", "-h", "-I", "--untracked", "-E", pattern, "--", *paths, check=False) or ""]
    if refs:
        texts.append(git("grep", "-h", "-I", "-E", pattern, *refs, "--", *paths, check=False) or "")
    return "\n".join(texts)


def next_test(prefix, fetch):
    if not re.fullmatch(PREFIX, prefix):
        sys.exit(f"{prefix}: a prefix is like HLT-U")
    text = everywhere(f"{prefix}-[0-9]{{3}}", [SPECS, "Architecture/tasks"], fetch)
    used = [int(one[-3:]) for match in re.finditer(rf"(?<![A-Z0-9-]){prefix}-\d{{3}}(?:\s*(?:…|\.\.\.|–)\s*(?:{prefix}-)?\d{{3}})?", text)
            for one in ids(match[0])]
    print(f"{prefix}-{max(used, default=0) + 1:03}")


def next_event(name, fetch):
    path = spec_named(name)
    declared = re.search(r"[Ee]vent ids:?\s*(\d+)\s*[–-]\s*(\d+)", read(path))
    if not declared:
        sys.exit(f"{path.stem} declares no range of event ids")
    low, high = int(declared[1]), int(declared[2])
    text = everywhere(r"^\|\s*[0-9]{3,4}|EventId = [0-9]|LoggerMessage\([0-9]", [SPECS, "src"], fetch)
    used = set()
    for first, last in re.findall(r"(?m)^\|\s*(\d{3,4})(?:\s*[–-]\s*(\d{3,4}))?(?:\s*\([^)|]*\))?\s*\|", text):
        used.update(range(int(first), int(last or first) + 1))
    used.update(int(n) for n in re.findall(r"(?:EventId = |LoggerMessage\()(\d+)", text))
    number = max((n for n in used if low <= n <= high), default=low - 1) + 1
    if number > high:
        sys.exit(f"{path.stem}: the range {low}–{high} is used to its end, look for a gap in its table")
    print(number)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check")
    commands.add_parser("table").add_argument("spec")
    for name, argument in (("next", "prefix"), ("next-event", "spec")):
        one = commands.add_parser(name)
        one.add_argument(argument)
        one.add_argument("--no-fetch", action="store_true")
    commands.add_parser("move").add_argument("--task")
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    if args.command == "check":
        return check(datetime.date.today())
    if args.command == "table":
        table(args.spec)
    elif args.command == "next":
        next_test(args.prefix, not args.no_fetch)
    elif args.command == "next-event":
        next_event(args.spec, not args.no_fetch)
    else:
        move(args.task, base_commit())
    return 0


if __name__ == "__main__":
    sys.exit(main())
