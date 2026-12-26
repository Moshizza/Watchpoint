#!/usr/bin/env bash
# Builds the images watchpoint-portal and watchpoint-portal-signer: build.sh [tag]. Needs the .NET SDK of global.json, Node (.nvmrc), pnpm and Docker.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here" # dotnet looks for global.json, the version of the SDK, from the current folder
tag=${1:-latest}
context=$(mktemp -d)
trap 'rm -rf "$context"' EXIT
mkdir -p "$context/container/data"
for program in Watchpoint.Portal:portal Watchpoint.Portal.Signer:signer; do
  dotnet publish "$here/../${program%%:*}" --configuration Release --output "$context/${program##*:}" --verbosity quiet
done
pnpm --silent --filter "@watchpoint/portal-ui..." install --frozen-lockfile
pnpm --silent --filter @watchpoint/portal-ui run build --logLevel warn
cp -r "$here/../ui/dist" "$context/portal/wwwroot"
docker build --quiet --file "$here/Dockerfile" --target portal --tag "watchpoint-portal:$tag" "$context"
docker build --quiet --file "$here/Dockerfile" --target signer --tag "watchpoint-portal-signer:$tag" "$context"
