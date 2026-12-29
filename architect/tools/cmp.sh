#!/bin/bash
# cmp.sh PR APPROVED [bytes]: non-merge commits since the approved head that are not on main, with their diff
cd "$(dirname "$0")/repo"; git fetch -q origin main "+refs/pull/$1/head:refs/remotes/pr/$1"; h=refs/remotes/pr/$1
git merge-base --is-ancestor $2 $h || echo "REWRITTEN: $2 is not an ancestor"
echo "== $1 $(git rev-parse $h)"; for c in $(git rev-list --reverse --no-merges $2..$h --not origin/main); do git show $c -- . ':!*locales*' ':!*.lock' ':!*openapi*' ':!*schema.d.ts' | grep -vE '^(index|diff|Co-Auth|Claude-S)' ; done | head -c ${3:-15000}
for m in $(git rev-list --merges $2..$h --not origin/main); do x=$(git show --cc --format=%h $m | tail -n +2 | grep -cE '^[ +-][+-]|^[+-]'); echo "merge $m own lines: $x"; done
