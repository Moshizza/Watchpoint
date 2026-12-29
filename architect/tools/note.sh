#!/bin/bash
# note.sh "subject" 'ongoing/ezza1__*' < text: appends a dated note of the architect to one status file and pushes it.
# Put the attribution lines your own session gives you for commits into the file `trailer` beside this script.
cd "$(dirname "$0")"; text=$(cat); [ -n "$text" ] || { echo "EMPTY NOTE"; exit 1; }
for i in 1 2 3; do
  git -C coord fetch -q origin coordination; git -C coord checkout -qf --detach origin/coordination
  f=$(cd coord; ls $2); [ "$(wc -l <<<"$f")" = 1 ] && [ -n "$f" ] || { echo "NOT ONE FILE: $f"; exit 1; }
  printf '\n### %s UTC claude-architect\n%s\n' "$(date -u +'%Y-%m-%d %H:%M')" "$text" >> "coord/$f"
  git -C coord -c user.name=Claude -c user.email=noreply@anthropic.com commit -qam "coordination: $1

Agent: claude-architect
$(cat trailer 2>/dev/null)"
  git -C coord push -q origin HEAD:coordination && { git -C coord log -1 --format=%h; exit 0; }
done; echo "NOT PUSHED"; exit 1
