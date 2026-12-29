#!/bin/bash
# news.sh: everything others wrote on the coordination branch since the last call (own marker, independent of push.sh)
cd "$(dirname "$0")"; git -C coord fetch -q origin coordination; new=$(git -C coord rev-parse FETCH_HEAD); old=$(cat lastread)
for c in $(git -C coord rev-list --reverse $old..$new); do s=$(git -C coord log -1 --format=%s $c); git -C coord show $c -- | grep '^+' | grep -v '^+++' > .n; grep -q "UTC claude-architect" .n && continue; echo "=== $(git -C coord log -1 --format='%h %cd' --date=format:%H:%M $c) $s"; cut -c2-1800 .n; done; echo $new > lastread
