#!/usr/bin/env python3
"""Result of the required check "ci-ok" from the `needs` context (JSON in the variable NEEDS).

Every job must have succeeded. A skipped job is accepted only when the job "changes" succeeded and its output for
that job says that the pull request does not need it.
"""

import json
import os
import sys

# Job → the output of "changes" that turns it on. A job that is not listed may never be skipped.
CONDITIONS = {
    "build": "code",
    "unit": "code",
    "integration": "code",
    "contract": "code",
    "dotnet-windows": "code",
    "ui": "code",
    "e2e": "e2e",
    "specs": "specs",
}


def problems(needs):
    changes = needs["changes"]
    found = []
    for job, state in sorted(needs.items()):
        result = state["result"]
        wanted = changes.get("outputs", {}).get(CONDITIONS.get(job, ""))
        if result == "success" or (result == "skipped" and changes["result"] == "success" and wanted == "false"):
            continue
        found.append(f"{job}: {result}")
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
