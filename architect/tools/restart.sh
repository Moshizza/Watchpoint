#!/bin/bash
# restart.sh PR...: a new full run on the present main without a push: first makes GitHub renew the merge commit, then closes and reopens
cd "$(dirname "$0")"; m=$(gh api repos/Moshizza/Watchpoint/commits/main --jq .sha)
for p in "$@"; do
  for i in 1 2 3 4 5 6 7 8; do gh api repos/Moshizza/Watchpoint/pulls/$p --jq .mergeable >/dev/null; b=$(gh api repos/Moshizza/Watchpoint/git/ref/pull/$p/merge --jq .object.sha 2>/dev/null); [ "$(gh api repos/Moshizza/Watchpoint/git/commits/$b --jq '.parents[0].sha' 2>/dev/null)" = "$m" ] && break; sleep 5; done
  [ "$i" = 8 ] && echo "$p: merge commit still old"; gh api -X PATCH repos/Moshizza/Watchpoint/pulls/$p -f state=closed --jq .state >/dev/null; sleep 2
  gh api -X PATCH repos/Moshizza/Watchpoint/pulls/$p -f state=open --jq '"\(.number) \(.state) \(.head.sha)"'; sleep 3
done
