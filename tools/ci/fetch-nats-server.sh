#!/usr/bin/env bash
# Puts the pinned nats-server release archive (deploy/versions.env) where the supervisor and cluster tests look for it
# (tests/service/Watchpoint.IntegrationTests/Host/NatsServerBinary.cs). An archive that is already there (CI cache) is used
# when its SHA-256 matches; the tests check it again.
# Usage: fetch-nats-server.sh linux-amd64.tar.gz|windows-amd64.zip FOLDER
set -euo pipefail
asset=$1
folder=$2
# A connection or a transfer that stalls (less than 10 kB/s for 20 s) is given up and tried again: curl alone waits for ever.
stalled=(--connect-timeout 15 --speed-limit 10000 --speed-time 20)
# shellcheck source=/dev/null
source <(tr -d '\r' < "$(dirname "$0")/../../deploy/versions.env")
name=${asset%%.*}
pin=NATS_SERVER_SHA256_$(echo "${name//-/_}" | tr '[:lower:]' '[:upper:]')
file="nats-server-v$NATS_SERVER_VERSION-$asset"
mkdir -p "$folder"
cd "$folder"
if [ -f "$file" ] && echo "${!pin} *$file" | sha256sum --check --status; then
  echo "$file: already there, checksum ok."
  exit 0
fi
curl --fail --silent --show-error --location --retry 5 --retry-all-errors "${stalled[@]}" --output "$file" \
  "https://github.com/nats-io/nats-server/releases/download/v$NATS_SERVER_VERSION/$file"
echo "${!pin} *$file" | sha256sum --check
