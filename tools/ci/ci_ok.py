#!/usr/bin/env python3
"""Result of the required check "ci-ok" from the `needs` context (JSON in the variable NEEDS).

Every job must have succeeded. A skipped job is accepted only when the job "changes" succeeded and its output for
that job says that the pull request does not need it. So a draft, which runs the quick jobs only, is red until the
full run (unless it needs none of the other jobs, like a pull request with documentation only).
"""

import json
import os
import sys

# Job → the output of "changes" that turns it on. A job that is not listed may never be skipped.
CONDITIONS = {
    "build": "code",
    "unit": "code",
    "service": "code",
    "dotnet-windows": "code",
    "ui": "code",
    "e2e": "e2e",
    "specs": "specs",
    "portal": "portal",
    "pushrelay": "pushrelay",
}

# Jobs that a draft pull request does not run (the output "quick" of "changes").
FULL_ONLY = ("service", "dotnet-windows", "e2e")


def problems(needs):
    changes = needs["changes"]
    found = []
    waiting = []
    for job, state in sorted(needs.items()):
        result = state["result"]
        wanted = changes.get("outputs", {}).get(CONDITIONS.get(job, ""))
        if result == "success" or (result == "skipped" and changes["result"] == "success" and wanted == "false"):
            continue
        if result == "skipped" and job in FULL_ONLY and changes.get("outputs", {}).get("quick") == "true":
            waiting.append(job)
        else:
            found.append(f"{job}: {result}")
    if waiting:
        found.append(f"Draft: only the quick jobs ran, not {', '.join(waiting)}. Mark the pull request ready for review to get the full run, "
                     "or start this workflow by hand on the branch.")
    return found


def main():
    needs = json.loads(os.environ["NEEDS"])
    for job, state in sorted(needs.items()):
        print(f"{job}: {state['result']}")
    found = problems(needs)
    for problem in found:
        print(f"::error::{problem}")
    sys.exit(1 if found else 0)


if __name__ == "__main__":
    main()
