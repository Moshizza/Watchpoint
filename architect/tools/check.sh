#!/bin/bash
# check.sh: is everything here that Watchpoint needs? Run it in every new chat, the architect's and the agents'. Changes nothing.
R=Moshizza/Watchpoint; bad=0
t(){ if eval "$2" >/dev/null 2>&1; then echo "ok       $1"; else echo "MISSING  $1  -> $3"; bad=1; fi; }
t "GitHub: read and push"      "[ \"\$(gh api repos/$R --jq .permissions.push)\" = true ]" "the person gives this account access to $R (GitHub app)"
t "GitHub: branch coordination" "git ls-remote --exit-code https://github.com/$R coordination" "same"
t "gh, git, jq, python3"       "command -v gh && command -v git && command -v jq && command -v python3" "package manager"
t ".NET SDK 10"                "dotnet --list-sdks | grep -q '^10\\.'" "package manager (dotnet-sdk-10.0)"
t "Node 24"                    "ls /opt/node24/bin/node || node -v | grep -q '^v24'" "nvm install 24"
t "Docker (program)"           "command -v dockerd" "package manager (docker.io)"
t "Browser for Playwright"     "ls -d /opt/pw-browsers || ls -d ~/.cache/ms-playwright" "needed only for scenarios"
n(){ local c; c=$(curl -s -o /dev/null -m 15 -w '%{http_code}' "$2"); if [ "$c" != 000 ] && [ "$c" != 403 ]; then echo "ok       network: $1"; else echo "MISSING  network: $1  -> the person allows the host in the settings of the environment"; bad=1; fi; }
n "nuget (packages .NET)" https://api.nuget.org/v3/index.json
n "npm (packages of the interface)" https://registry.npmjs.org/konva
n "Docker Hub (images of the tests)" https://registry-1.docker.io/v2/
n "ghcr.io (images of the tests)" https://ghcr.io/v2/
n "pkg-containers.githubusercontent.com" https://pkg-containers.githubusercontent.com/
[ $bad = 0 ] && echo "everything is here"; exit $bad
