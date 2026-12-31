#!/usr/bin/env bash
# Puts the pinned chrome-headless-shell (deploy/versions.env) into FOLDER for the PDF tests (RPT §6.3) and unpacks it there.
# An archive that is already there (CI cache) is used when its SHA-256 matches.
# Usage: fetch-chromium.sh linux64|win64 FOLDER
set -euo pipefail
platform=$1
folder=$2
# A connection or a transfer that stalls (less than 10 kB/s for 20 s) is given up and tried again: curl alone waits for ever.
stalled=(--connect-timeout 15 --speed-limit 10000 --speed-time 20)
# shellcheck source=/dev/null
source <(tr -d '\r' < "$(dirname "$0")/../../deploy/versions.env")
pin=CHROMIUM_SHA256_$(echo "$platform" | tr '[:lower:]' '[:upper:]')
file="chrome-headless-shell-$CHROMIUM_VERSION-$platform.zip"
mkdir -p "$folder"
cd "$folder"
if ! { [ -f "$file" ] && echo "${!pin} *$file" | sha256sum --check --status; }; then
  curl --fail --silent --show-error --location --retry 5 --retry-all-errors "${stalled[@]}" --output "$file" \
    "https://storage.googleapis.com/chrome-for-testing-public/$CHROMIUM_VERSION/$platform/chrome-headless-shell-$platform.zip"
  echo "${!pin} *$file" | sha256sum --check
fi
rm -rf "chrome-headless-shell-$platform"
if [ "$platform" = win64 ]; then
  # Git Bash has no unzip, and its own tar does not read ZIP files; the one of Windows does.
  /c/Windows/System32/tar.exe -xf "$file"
else
  unzip -q "$file"
fi
