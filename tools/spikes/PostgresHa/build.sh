#!/bin/bash
# Builds the image of a machine. $1: an empty folder for the packages. Alpine packages are not used: everything comes from PyPI and the three images.
set -eu
cd "$(dirname "$0")"; here=$PWD; out=$(realpath "$1"); mkdir -p "$out/wheels" "$out/own"
. ../../../deploy/versions.env
cp Dockerfile machine.sh sitecustomize.py "$out"; cp requirements.txt "$out/wheels"; [ -f nats.py ] && cp nats.py "$out"
[ -d "$out/venv" ] || python3 -m venv "$out/venv"
"$out/venv/bin/pip" wheel -q --use-pep517 --no-deps 'python-etcd>=0.4.3,<0.5' 'ydiff>=1.2,<1.5,!=1.4.0,!=1.4.1' -w "$out/own"
"$out/venv/bin/pip" download -q --only-binary=:all: --find-links "$out/own" --platform musllinux_1_2_x86_64 --platform musllinux_1_1_x86_64 --platform any \
  --python-version 3.12 --implementation cp --abi cp312 --abi abi3 --abi none -r requirements.txt -d "$out/wheels"
printf 'venv\nown\n' > "$out/.dockerignore"
docker build -q -t "${WPHA_IMAGE:-wpha:1}" --build-arg TIMESCALEDB_IMAGE="$TIMESCALEDB_IMAGE" --build-arg NATS_IMAGE="$NATS_IMAGE" "$out"
