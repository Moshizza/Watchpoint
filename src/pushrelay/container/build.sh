#!/usr/bin/env bash
# Builds the image watchpoint-push-relay: build.sh [tag]. Needs the .NET SDK of global.json and Docker.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here" # dotnet looks for global.json, the version of the SDK, from the current folder
tag=${1:-latest}
context=$(mktemp -d)
trap 'rm -rf "$context"' EXIT
dotnet publish "$here/../Watchpoint.PushRelay" --configuration Release --output "$context/relay" --verbosity quiet
docker build --quiet --file "$here/Dockerfile" --tag "watchpoint-push-relay:$tag" "$context"
