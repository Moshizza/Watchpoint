#!/bin/bash
# mergeloop.sh PR:FULLSHA ...: merges each PR when ci-ok of exactly that head is green; repeats the failed job (at most 4 times) when its only failed test is a known unstable one
cd "$(dirname "$0")"; KNOWN='REG_I_009|API_I_013|CLU_I_014|PIP_I_028|IMAGE_PULL'
declare -A S N; for a in "$@"; do S[${a%%:*}]=${a##*:}; done; end=$((SECONDS+3400))
while [ ${#S[@]} -gt 0 ] && [ $SECONDS -lt $end ]; do
  for n in "${!S[@]}"; do
    l=$(bash ok.sh $n 2>&1 | grep "^#$n ")
    case "$l" in
      "#$n ${S[$n]} "*"ci-ok: completed success running: 0"*)
        d=$(bash dup.sh $n 2>&1 | grep -v "^$"); if [ -n "$d" ]; then echo "$n DUPLICATE IDS: $d"; unset "S[$n]"; continue; fi
        t=$(gh api repos/Moshizza/Watchpoint/pulls/$n --jq .title); echo "$(date -u +%H:%M) $(bash merge.sh $n ${S[$n]} "$t" 2>&1 | tail -1)"; unset "S[$n]";;
      "#$n ${S[$n]} dirty"*) echo "$n CONFLICT"; unset "S[$n]";;
      "#$n ${S[$n]} "*"ci-ok: completed failure running: 0 failed: "?*)
        bad=""; run=""; for j in $(grep -oE '[0-9]{12,}' <<<"${l##*failed: }"); do
          run=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j -q .run_id)
          f=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j/logs 2>/dev/null | sed 's/\x1b\[[0-9;]*m//g' | grep -aoE '(^|Z )failed (Watchpoint[^ ]*|[A-Z_]+_[A-Z]_[0-9]+)' | sed -E 's/^(Z )?failed //' | grep -oE '[A-Z_]+_[A-Z]_[0-9]+[A-Za-z0-9_]*$|[^.]+$')
          if [ -z "$f" ]; then f=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j/logs 2>/dev/null | sed 's/\x1b\[[0-9;]*m//g' | grep -aoE '^\S+ +[0-9]+\) .*› (E-[0-9]+)' | grep -oE 'E-[0-9]+' | sort -u); fi
          if [ -z "$f" ]; then f=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j/logs 2>/dev/null | sed 's/\x1b\[[0-9;]*m//g' | grep -aE 'src/ui test: +× ' | grep -oE '× [A-Z]+-[A-Z]-[0-9]+' | sed 's/× //; s/-/_/g' | sort -u); fi
          if [ -n "$f" ]; then g=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j/logs 2>/dev/null | sed 's/\x1b\[[0-9;]*m//g' | grep -acE '(XunitException|failed).*DockerImageNotFoundException|^[^ ]* +Docker.DotNet.DockerImageNotFoundException'); [ "$g" -ge "$(wc -l <<<"$f")" ] && f=IMAGE_PULL; fi
          if [ -z "$f" ]; then st=$(gh api repos/Moshizza/Watchpoint/actions/jobs/$j --jq '[.steps[]|select(.conclusion=="failure")|.name]|join(",")'); [ -n "$st" ] && [ -z "$(tr ',' '\n' <<<"$st" | grep -v '^Upload ')" ] && f=IMAGE_PULL; fi
          [ -z "$f" ] && bad="$bad job$j"; bad="$bad $(grep -vE "^($KNOWN)" <<<"$f" | tr '\n' ' ')"; done
        if [ -z "${bad// }" ] && [ "${N[$n]:-0}" -lt 4 ]; then N[$n]=$(( ${N[$n]:-0}+1 )); gh api -X POST repos/Moshizza/Watchpoint/actions/runs/$run/rerun-failed-jobs >/dev/null && echo "$(date -u +%H:%M) $n repeated (${N[$n]})"; sleep 45
        else echo "$n FAILED:$bad $l"; unset "S[$n]"; fi;;
      "#$n ${S[$n]} "*) ;;
      "#$n "*) echo "$n HEAD CHANGED: $l"; unset "S[$n]";;
    esac
  done; [ ${#S[@]} -gt 0 ] && sleep 40
done; echo "left: ${!S[*]}"
