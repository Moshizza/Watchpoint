#!/usr/bin/env python3
"""Which jobs of the ci workflow a pull request needs (Architecture/README.md §10.1). Writes GITHUB_OUTPUT lines.

  code   everything except the scanners; false only when every changed file is documentation
  specs  documentation-only, but it touches a specification that the architecture tests read (TST §6, ARCH-9…ARCH-11)
  e2e    the product, the harness or the build changed
  portal the licensing portal, what it shares with the product, or the build changed; a change of nothing but the portal needs
         none of the product's jobs (LPT §3)
  pushrelay  the same for the push relay (PSH §3)
  quick  the pull request is a draft: the jobs of ci_ok.FULL_ONLY wait until it is ready for review. The other lines still say
         what the pull request needs, so ci-ok is red as long as a needed job has not run

Usage: changes.py EVENT_NAME [DRAFT [NUMBER]], DRAFT is "true" when the pull request NUMBER was a draft at the event (still_draft). A pull request's checkout is the merge
commit, so its changes are HEAD^1..HEAD. A push to main runs everything, because it may replace a queued run whose changes
were never tested, unless a green full run of exactly this content exists (proof.py). Any other event, like the nightly
run, always runs everything.
"""

import re
import subprocess
import sys

import proof

# Markdown under src/, tests/, tools/ and types/ can be part of the product (connector documentation) or a test input.
DOCUMENTATION = re.compile(r"^(docs/.*|Architecture/.*\.md|\.github/[^/]*\.md|deploy/[^/]*\.md|[^/]*\.md)$")
SPECS = re.compile(r"^Architecture/specs/")
E2E = re.compile(
    r"^(src/|tests/e2e/|tests/ui/|types/|tools/wpsim/|tools/ci/|\.github/workflows/ci\.yml$"
    r"|(Directory\.(Build|Packages)\.props|global\.json|package\.json|pnpm-lock\.yaml|pnpm-workspace\.yaml|\.nvmrc|\.npmrc)$)")

# The licensing portal and the push relay are products of their own: only their jobs build these folders.
OWN_JOB = re.compile(r"^(src|tests)/(portal|pushrelay)/")
PORTAL = re.compile(
    r"^((src|tests)/portal/|src/service/Watchpoint\.(Licensing\.Format|Kernel|Analyzers|Analyzers\.CodeFixes)/|tools/ci/|\.github/workflows/ci\.yml$"
    # Its pages use the controls, languages, colours and lint rules of the product's interface.
    r"|src/ui/(packages/(ui|i18n|eslint-plugin-watchpoint)/|tailwind/|[^/]+$)"
    r"|(Directory\.(Build|Packages)\.props|global\.json|\.editorconfig|package\.json|pnpm-lock\.yaml|pnpm-workspace\.yaml|\.nvmrc|\.npmrc)$)")

PUSHRELAY = re.compile(
    r"^((src|tests)/pushrelay/|src/service/Watchpoint\.(Licensing\.Format|Kernel|Analyzers|Analyzers\.CodeFixes)/|tools/ci/|\.github/workflows/ci\.yml$"
    # Its tests put a node beside the relay (PSH-I-001): everything that they name of the product.
    r"|src/service/Watchpoint\.(Notifications|Storage|Storage\.Postgres|Audit\.Contracts|(Identity|Rights|Secrets)/Contracts)/"
    r"|(Directory\.(Build|Packages)\.props|global\.json|\.editorconfig)$)")


def decide(event, files, draft=False, tested=None):
    """tested: the green full run of the same content, if there is one."""
    if event == "push" and tested:
        return {"code": False, "specs": False, "e2e": False, "portal": False, "pushrelay": False, "quick": False}
    quick = draft and event == "pull_request"
    if event != "pull_request" or not files:
        return {"code": True, "specs": False, "e2e": True, "portal": True, "pushrelay": True, "quick": quick}
    product = [f for f in files if not OWN_JOB.match(f)]
    code = not all(DOCUMENTATION.match(f) for f in product)
    return {
        "code": code,
        "specs": not code and any(SPECS.match(f) for f in files),
        "e2e": any(E2E.match(f) for f in product),
        "portal": any(PORTAL.match(f) for f in files),
        "pushrelay": any(PUSHRELAY.match(f) for f in files),
        "quick": quick,
    }


def still_draft(draft, number, get=proof.github):
    """Is the pull request still the draft that it was when the event was made?

    Of two runs of a pull request the later one cancels the earlier one. When a push and "ready for review" come in the same second, the later one can
    be that of the push, which was made as a draft: it must be a full run then, or none is left. Without an answer it stays quick, and ci-ok red.
    """
    if not draft or not number:
        return draft
    try:
        return get(f"pulls/{number}")["draft"] is not False
    except (OSError, KeyError, TypeError, ValueError) as error:
        print(f"Cannot tell whether the pull request is still a draft: {error!r}. The quick jobs run.", file=sys.stderr)
        return True


def main():
    event = sys.argv[1]
    draft = still_draft(sys.argv[2:3] == ["true"], "".join(sys.argv[3:4]))
    files = []
    if event == "pull_request":
        # --no-renames: a file moved out of src/ counts as a change under src/.
        output = subprocess.run(
            ["git", "diff", "--name-only", "--no-renames", "-z", "HEAD^1", "HEAD"], check=True, capture_output=True, text=True).stdout
        files = [f for f in output.split("\0") if f]
    tested = proof.find(proof.tree()) if event == "push" else None
    if tested:
        print(f"::notice::Exactly this content was tested in {tested}: the heavy jobs are skipped.", file=sys.stderr)
    for name, value in decide(event, files, draft, tested).items():
        print(f"{name}={str(value).lower()}")


if __name__ == "__main__":
    main()
