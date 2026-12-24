#!/usr/bin/env python3
"""Was exactly this content tested already? (Architecture/README.md §10.1)

A full run that is green leaves an empty artifact named after the git tree that it tested ("tested-<tree>", uploaded by the last step
of ci-ok; a run that left out a job uploads none). A push to main asks here for such a run and then skips the heavy jobs.
The artifact alone proves nothing: its run must have ended green. Any doubt or error means "no", and everything runs.
"""

import json
import os
import subprocess
import sys
import urllib.request

WORKFLOW = ".github/workflows/ci.yml"


def tree():
    return subprocess.run(["git", "rev-parse", "HEAD^{tree}"], check=True, capture_output=True, text=True).stdout.strip()


def github(path):
    """GET of the REST API below this repository."""
    request = urllib.request.Request(
        f"{os.environ['GITHUB_API_URL']}/repos/{os.environ['GITHUB_REPOSITORY']}/{path}",
        headers={"Authorization": f"Bearer {os.environ['GITHUB_TOKEN']}", "Accept": "application/vnd.github+json"})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def find(tested, get=github):
    """The address of a green full run of this tree, or None."""
    try:
        for artifact in get(f"actions/artifacts?per_page=100&name=tested-{tested}")["artifacts"]:
            run = artifact["workflow_run"]
            # Not from a fork: its pull request could change the workflow and claim any tree.
            if artifact["name"] != f"tested-{tested}" or run["repository_id"] != run["head_repository_id"]:
                continue
            run = get(f"actions/runs/{run['id']}")
            if run["status"] == "completed" and run["conclusion"] == "success" and run["path"].split("@")[0] == WORKFLOW:
                return run["html_url"]
    except (OSError, KeyError, TypeError, ValueError) as error:
        print(f"Cannot tell whether this content was tested: {error!r}. Everything runs.", file=sys.stderr)
    return None
