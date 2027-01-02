#!/bin/bash
# post.sh <NAME> <STATUS> < text: an agent on another account writes a dated entry into its own file on the branch coordination and sets the status.
# STATUS: idle | ongoing | needs-help | blocked | waiting-approval. The file is made when it is not there. Example:
#   git show origin/coordination:architect/tools/post.sh | bash -s claude-ezza1 idle <<< ...   does not work (two inputs): save the script first, see STANDING-CHAT.md.
set -u
N=${1:?name}; S=${2:?status}; T=$(cat); U=${WP_REPO:-https://github.com/Moshizza/Watchpoint}; D=${WP_COORD:-$HOME/.wp-coordination}
[[ $N =~ ^claude-[a-z]+[0-9]*$ ]] || { echo "NOT A NAME: $N"; exit 1; }
case "$S" in idle|ongoing|needs-help|blocked|waiting-approval) ;; *) echo "NOT A STATUS: $S"; exit 1;; esac
[ -n "$T" ] || { echo "EMPTY TEXT"; exit 1; }
[ -d "$D/.git" ] || git clone -q --single-branch --depth 50 -b coordination "$U" "$D" || { echo "NO ACCESS"; exit 1; }
cd "$D" || exit 1
for i in 1 2 3 4; do
  git fetch -q origin coordination && git checkout -qf --detach FETCH_HEAD || { sleep $((i*4)); continue; }
  f=$(ls "ongoing/${N}__"*.md 2>/dev/null | head -1); to="ongoing/${N}__$S.md"
  if [ -z "$f" ]; then printf '# %s\n\n- Agent: %s\n\n## Log\n' "$N" "$N" > "$to"; elif [ "$f" != "$to" ]; then git mv "$f" "$to"; fi
  printf '\n### %s UTC %s: %s\n%s\n' "$(date -u +'%Y-%m-%d %H:%M')" "$N" "$S" "$T" >> "$to"
  git add -A ongoing
  git -c user.name=Claude -c user.email=noreply@anthropic.com commit -qm "coordination: $N is $S

Agent: $N
Co-Authored-By: Claude <noreply@anthropic.com>"
  git push -q origin HEAD:coordination && { echo "written: $to"; exit 0; }
  sleep $((i*4))
done; echo "NOT PUSHED"; exit 1
