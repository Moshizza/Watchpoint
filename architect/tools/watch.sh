#!/bin/bash
# ends as soon as somebody else than the architect writes something that wants an answer on the coordination branch.
# A short entry with the status "ongoing" and a new public key are not worth waking up for: they are read the next time.
cd "$(dirname "$0")/coord" 2>/dev/null || cd "$(dirname "$0")/../.."; git fetch -q origin coordination; a=$(git rev-parse origin/coordination); end=$((SECONDS+6900))
while [ $SECONDS -lt $end ]; do sleep 40; git fetch -q origin coordination 2>/dev/null || continue; b=$(git rev-parse origin/coordination)
 [ "$a" = "$b" ] && continue
 for c in $(git rev-list "$a..$b"); do
  git log -1 --format=%B "$c" | grep -q '^Agent: claude-architect' && continue
  s=$(git log -1 --format=%s "$c"); case "$s" in *"is ongoing"|*"public key"*) [ "$(git show -M --format= "$c" -- ongoing | grep '^+[^+]' | wc -c)" -lt 700 ] && continue;; esac
  git log --format='%h %cI %s' "$a..$b"; exit 0; done
 a=$b
done; echo "nothing for 115 min"
