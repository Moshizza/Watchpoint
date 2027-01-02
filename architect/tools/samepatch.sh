#!/bin/bash
# samepatch.sh PR APPROVED BELOW : is the patch on main the approved one (APPROVED minus the PR below it)?
cd "$(dirname "$0")/repo"; git fetch -q origin main "+refs/pull/$1/head:refs/remotes/pr/$1"
B=$(git merge-base "$3" "$2")
git diff "$B" "$2" | grep '^[-+]' | grep -v '^+++\|^---' | sort > ../sp1
git diff origin/main "pr/$1" | grep '^[-+]' | grep -v '^+++\|^---' | sort > ../sp2
git merge-base --is-ancestor origin/main "pr/$1" && echo "has newest main"
echo "approved $(wc -l < ../sp1) lines, now $(wc -l < ../sp2)"; diff ../sp1 ../sp2 | cut -c1-260 | head -${4:-40}
H=$(git rev-parse "pr/$1"); echo "$H"; gh api "repos/Moshizza/Watchpoint/actions/runs?head_sha=$H&per_page=20" -q '.workflow_runs[]|select(.name=="ci")|"\(.id) \(.status) \(.conclusion) \(.created_at)"'
