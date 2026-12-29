#!/bin/bash
# ends as soon as somebody else than the architect commits to the coordination branch
cd "$(dirname "$0")/coord"; git fetch -q origin coordination; a=$(git rev-parse origin/coordination); end=$((SECONDS+6900))
while [ $SECONDS -lt $end ]; do sleep 40; git fetch -q origin coordination 2>/dev/null || continue; b=$(git rev-parse origin/coordination)
 [ "$a" = "$b" ] && continue
 for c in $(git rev-list "$a..$b"); do git log -1 --format=%B $c | grep -q '^Agent: claude-architect' || { git log --format='%h %cI %s' "$a..$b"; exit 0; }; done
 a=$b
done; echo "nothing for 115 min"
