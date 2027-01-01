#!/usr/bin/env python3
"""Known security holes in the npm packages (Architecture/README.md §10.2). Runs `pnpm audit` and lists every advisory.

Fails for severity "high" or "critical" in a package that ships: a runtime dependency of a workspace package, or one of
SHIPPED_DEV_PACKAGES. Everything else is a warning, and so is a registry that cannot be asked. The nightly run fails for a tool too:
nobody reads the warnings of a green job. One advisory can be accepted until a date in audit-exceptions.json.

Usage: audit.py [--tools-fail]
"""

import datetime
import json
import os
import pathlib
import subprocess
import sys

EXCEPTIONS = pathlib.Path(__file__).parent / "audit-exceptions.json"
LONGEST_EXCEPTION = datetime.timedelta(days=90)
FAILING = ("high", "critical")
# Declared as development dependencies, but part of the product.
SHIPPED_DEV_PACKAGES = ("electron",)
# Workspace packages that are tools themselves (test helpers, lint rules), as `pnpm audit` writes their folder.
TOOL_WORKSPACES = ("src__ui__packages__testing", "src__ui__packages__eslint-plugin-watchpoint")
ORDER = ("critical", "high", "moderate", "low", "info")


def audit(*arguments):
    """The report of `pnpm audit`, or None with the reason when there is none. pnpm ends with 1 when it found something."""
    command = ["pnpm", "audit", "--json", *arguments]
    # One short retry: an unreachable registry must not hold the job for minutes.
    environment = os.environ | {"npm_config_fetch_retries": "1", "npm_config_fetch_timeout": "20000",
                                "npm_config_fetch_retry_mintimeout": "1000", "npm_config_fetch_retry_maxtimeout": "2000"}
    try:
        output = subprocess.run(command, capture_output=True, text=True, timeout=60, env=environment).stdout
        report = json.loads(output)
        report["advisories"], report["metadata"]
    except (OSError, subprocess.TimeoutExpired, ValueError, KeyError, TypeError) as error:
        return None, f"{type(error).__name__}: {error}"
    return report, None


def paths(advisory):
    return {path for finding in advisory["findings"] for path in finding["paths"]}


def shipped(everything, runtime):
    """The GitHub ids of the advisories that reach the product."""
    ids = {a["github_advisory_id"] for a in runtime["advisories"].values()
           if any(path.split(">")[0] not in TOOL_WORKSPACES for path in paths(a))}
    return ids | {a["github_advisory_id"] for a in everything["advisories"].values() if a["module_name"] in SHIPPED_DEV_PACKAGES}


def accepted(exceptions, today):
    """The ids accepted today, and what is wrong with the other entries."""
    ids, problems = set(), []
    for entry in exceptions:
        until = datetime.date.fromisoformat(entry["until"])
        if not entry["reason"].strip():
            problems.append(f"{entry['id']}: the exception has no reason")
        elif until < today:
            problems.append(f"{entry['id']}: the exception ended on {until}")
        elif until > today + LONGEST_EXCEPTION:
            problems.append(f"{entry['id']}: an exception lasts {LONGEST_EXCEPTION.days} days at most")
        else:
            ids.add(entry["id"])
    return ids, problems


def judge(everything, runtime, exceptions, today, tools_fail=False):
    """Lines to print, and whether the check fails."""
    ids, problems = accepted(exceptions, today)
    ships = shipped(everything, runtime)
    lines = [f"::warning::{problem}" for problem in problems]
    failed = False
    advisories = sorted(everything["advisories"].values(), key=lambda a: (ORDER.index(a["severity"]), a["module_name"]))
    for advisory in advisories:
        key = advisory["github_advisory_id"]
        text = (f"{advisory['severity']} {advisory['module_name']} {advisory['vulnerable_versions']} "
                f"(fixed in {advisory['patched_versions']}) {key}, {'ships' if key in ships else 'tool'}")
        if key in ids:
            lines.append(f"accepted: {text}")
        elif (key in ships or tools_fail) and advisory["severity"] in FAILING:
            lines.append(f"::error::{text}")
            failed = True
        else:
            lines.append(f"::warning::{text}")
    lines += [f"::warning::{key}: nothing to accept, remove the exception" for key in sorted(ids - {
        a["github_advisory_id"] for a in advisories})]
    if not advisories:
        lines.append("No known vulnerabilities.")
    return lines, failed


def main(arguments):
    everything, problem = audit()
    runtime = None
    if everything is not None:
        runtime, problem = audit("--prod")
    if runtime is None:
        print(f"::warning::The packages were not checked, the registry gave no report ({problem}).")
        return 0
    exceptions = json.loads(EXCEPTIONS.read_text(encoding="utf-8"))
    lines, failed = judge(everything, runtime, exceptions, datetime.date.today(), "--tools-fail" in arguments)
    print("\n".join(lines))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
