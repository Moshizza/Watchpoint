#!/usr/bin/env python3
"""Which jobs of the ci workflow a pull request needs (Architecture/README.md §10.1). Writes GITHUB_OUTPUT lines.

  code   everything except the scanners; false only when every changed file is documentation
  specs  documentation-only, but it touches a specification that the architecture tests read (TST §6, ARCH-9…ARCH-11)
  e2e    the product, the harness or the build changed

Usage: changes.py EVENT_NAME. A pull request's checkout is the merge commit, so its changes are HEAD^1..HEAD. Any
other event runs everything: a push to main may replace a queued run whose changes were never tested.
"""

import re
import subprocess
import sys

# Markdown under src/, tests/, tools/ and types/ can be part of the product (connector documentation) or a test input.
DOCUMENTATION = re.compile(r"^(docs/.*|Architecture/.*\.md|\.github/[^/]*\.md|deploy/[^/]*\.md|[^/]*\.md)$")
SPECS = re.compile(r"^Architecture/specs/")
E2E = re.compile(
    r"^(src/|tests/e2e/|tests/ui/|types/|tools/wpsim/|tools/ci/|\.github/workflows/ci\.yml$"
    r"|(Directory\.(Build|Packages)\.props|global\.json|package\.json|pnpm-lock\.yaml|pnpm-workspace\.yaml|\.nvmrc|\.npmrc)$)")


def decide(event, files):
    if event != "pull_request" or not files:
        return {"code": True, "specs": False, "e2e": True}
    code = not all(DOCUMENTATION.match(f) for f in files)
    return {
        "code": code,
        "specs": not code and any(SPECS.match(f) for f in files),
        "e2e": any(E2E.match(f) for f in files),
    }


def main():
    event = sys.argv[1]
    files = []
    if event == "pull_request":
        # --no-renames: a file moved out of src/ counts as a change under src/.
        output = subprocess.run(
            ["git", "diff", "--name-only", "--no-renames", "-z", "HEAD^1", "HEAD"], check=True, capture_output=True, text=True).stdout
        files = [f for f in output.split("\0") if f]
    for name, value in decide(event, files).items():
        print(f"{name}={str(value).lower()}")


if __name__ == "__main__":
    main()
