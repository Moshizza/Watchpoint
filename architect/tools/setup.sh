#!/bin/bash
# setup.sh: once in a new workspace, from the folder this file was copied to (never from inside a checkout)
cd "$(dirname "$0")"; set -e
[ -d repo ] || git clone -q https://github.com/Moshizza/Watchpoint repo
git -C repo fetch -q origin coordination main
[ -d coord ] || git -C repo worktree add -q --detach ../coord origin/coordination
[ -d mainb ] || git -C repo worktree add -q --detach ../mainb origin/main
[ -f lastread ] || git -C repo rev-parse origin/coordination > lastread
echo ready
