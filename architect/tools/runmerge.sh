#!/bin/bash
# runmerge.sh RUN PR:SHA: waits for the run and merges when it is green. Repeats failed jobs, at most twice, only when every one of them failed while
# fetching or storing files of the run (no test ran or failed). Anything else: lists it and ends.
cd "$(dirname "$0")"; r=$1; R=repos/Moshizza/Watchpoint/actions/runs/$r; n=0; end=$((SECONDS+3500))
while [ $SECONDS -lt $end ]; do
  s=$(gh api $R -q '.status+" "+(.conclusion//"")' 2>/dev/null)
  case "$s" in
    "completed success") exec bash mergeloop3.sh "$2";;
    completed*)
      bad=$(gh api "$R/jobs?per_page=100" -q '.jobs[]|select(.conclusion=="failure" or .conclusion=="cancelled")|select(.name!="ci-ok")|"\(.id) \(.name): \(.conclusion) "+([.steps[]|select(.conclusion=="failure" or .conclusion=="cancelled")|.name]|join(","))')
      echo "$(date -u +%H:%M) $s"; echo "$bad"
      if [ -n "$bad" ] && [ $n -lt 2 ] && ! grep -qvE ': failure (Download output|Upload )[^,]*(,(Download output|Upload )[^,]*)*$' <<<"${bad//, second try/}"; then
        n=$((n+1)); gh api -X POST $R/rerun-failed-jobs >/dev/null && echo "repeated ($n)"; sleep 60; continue; fi
      exit 1;;
  esac; sleep 45
done; echo "time over: $s"
