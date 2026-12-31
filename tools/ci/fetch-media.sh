#!/usr/bin/env bash
# Puts the pinned go2rtc and FFmpeg (deploy/versions.env, ADR-004) into FOLDER as the node expects them in Paths:Binaries:
# go2rtc(.exe), ffmpeg(.exe) and the licence of FFmpeg. The downloads stay in FOLDER/archives; one that is already there
# (CI cache) is used when its SHA-256 matches.
# Usage: fetch-media.sh linux-amd64|linux-arm64|windows-amd64|windows-arm64 FOLDER [gateway]
# With "gateway" only go2rtc, which is what live video needs (6 MB; FFmpeg has 100 MB).
set -euo pipefail
platform=$1
folder=$2
only=${3:-}
# A connection or a transfer that stalls (less than 10 kB/s for 20 s) is given up and tried again: curl alone waits for ever.
stalled=(--connect-timeout 15 --speed-limit 10000 --speed-time 20)
# shellcheck source=/dev/null
source <(tr -d '\r' < "$(dirname "$0")/../../deploy/versions.env")
case $platform in
  linux-amd64) gateway=go2rtc_linux_amd64 build=linux64 archive=tar.xz exe= ;;
  linux-arm64) gateway=go2rtc_linux_arm64 build=linuxarm64 archive=tar.xz exe= ;;
  windows-amd64) gateway=go2rtc_win64.zip build=win64 archive=zip exe=.exe ;;
  windows-arm64) gateway=go2rtc_win_arm64.zip build=winarm64 archive=zip exe=.exe ;;
  *) echo "Unknown platform $platform." >&2; exit 2 ;;
esac
key=$(echo "${platform//-/_}" | tr '[:lower:]' '[:upper:]')
gateway_pin=GO2RTC_SHA256_$key
ffmpeg_pin=FFMPEG_SHA256_$key
name="ffmpeg-$FFMPEG_VERSION-$build-lgpl-$FFMPEG_SERIES"
mkdir -p "$folder/archives"
cd "$folder"

# fetch FILE SHA256 URL
fetch() {
  if [ -f "archives/$1" ] && echo "$2 *archives/$1" | sha256sum --check --status; then
    echo "$1: already there, checksum ok."
    return
  fi
  curl --fail --silent --show-error --location --retry 5 --retry-all-errors "${stalled[@]}" --output "archives/$1" "$3"
  echo "$2 *archives/$1" | sha256sum --check
}

# unpack ARCHIVE INTO: Git Bash has no unzip, and its own tar does not read ZIP files; the one of Windows does.
unpack() {
  rm -rf "$2"
  mkdir -p "$2"
  case $1 in
    *.zip) if command -v unzip > /dev/null; then unzip -q "$1" -d "$2"; else /c/Windows/System32/tar.exe -xf "$1" -C "$2"; fi ;;
    *) tar -xf "$1" -C "$2" ;;
  esac
}

fetch "go2rtc-$GO2RTC_VERSION-$gateway" "${!gateway_pin}" "https://github.com/AlexxIT/go2rtc/releases/download/v$GO2RTC_VERSION/$gateway"

if [ -z "$exe" ]; then
  cp -f "archives/go2rtc-$GO2RTC_VERSION-$gateway" go2rtc
else
  unpack "archives/go2rtc-$GO2RTC_VERSION-$gateway" unpacked
  mv -f unpacked/go2rtc*.exe go2rtc.exe
  rm -rf unpacked
fi
chmod +x "go2rtc$exe"
if [ "$only" = gateway ]; then exit; fi

fetch "$name.$archive" "${!ffmpeg_pin}" "https://github.com/BtbN/FFmpeg-Builds/releases/download/$FFMPEG_TAG/$name.$archive"
unpack "archives/$name.$archive" unpacked
mv -f "unpacked/$name/bin/ffmpeg$exe" "ffmpeg$exe"
mv -f "unpacked/$name/LICENSE.txt" ffmpeg-LICENSE.txt
rm -rf unpacked
chmod +x "ffmpeg$exe"

# The licence of a build is in the program itself, whatever its archive is called. An arm64 program does not run on another machine.
if configuration=$("./ffmpeg$exe" -hide_banner -version 2> /dev/null); then
  if grep -qE -- '--enable-(gpl|nonfree)' <<< "$configuration"; then
    echo "$name is not an LGPL build." >&2
    exit 1
  fi
  echo "$name: LGPL build."
fi
