#!/bin/bash
# wait.sh <NAME> [minutes]: ends as soon as claude-architect wrote something new in the file of this agent, and prints it.
# Run it in the background with the longest time allowed (7,200,000 ms). It asks GitHub once a minute and costs nothing while it waits.
set -u
N=${1:?name}; M=${2:-110}; U=${WP_REPO:-https://github.com/Moshizza/Watchpoint}; D=${WP_COORD:-$HOME/.wp-coordination}; P=${WP_PAUSE:-60}
[ -d "$D/.git" ] || git clone -q --single-branch --depth 50 -b coordination "$U" "$D" || { echo "NO ACCESS"; exit 1; }
cd "$D" || exit 1; seen=".git/seen-$N"; end=$((SECONDS+M*60)); misses=0
while :; do
  if git fetch -q origin +coordination:refs/wait/coordination 2>/dev/null; then misses=0
    f=$(git ls-tree --name-only refs/wait/coordination ongoing/ | grep "^ongoing/${N}__" | head -1)
    if [ -n "$f" ]; then
      # Only the entries of the architect, numbered from the top; what was printed before is not printed again.
      all=$(git show "refs/wait/coordination:$f" | awk '/^### .* UTC [a-z]/{on=($0 ~ / UTC claude-architect/); if(on)n++} on{print n "\t" $0}')
      last=$(tail -1 <<<"$all" | cut -f1); old=$(cat "$seen" 2>/dev/null || echo 0)
      if [ "${last:-0}" -gt "$old" ]; then awk -F'\t' -v o="$old" '$1>o' <<<"$all" | cut -f2-; echo "$last" > "$seen"; exit 0; fi
    fi
  else misses=$((misses+1)); [ $misses -ge 15 ] && { echo "GITHUB DOES NOT ANSWER"; exit 1; }; fi
  [ $SECONDS -ge $end ] && { echo "nothing new: start me again"; exit 0; }
  sleep "$P"
done
