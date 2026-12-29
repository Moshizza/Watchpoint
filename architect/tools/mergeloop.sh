#!/bin/bash
# mergeloop.sh PR:FULLSHA ...: merges each PR when ci-ok of exactly that head is green; repeats the failed job (at most 4 times) when its only failed test is a known unstable one
cd "$(dirname "$0")"; KNOWN='VID_U_130|SYN_U_324|UIO_U_151|IHO_I_014|E-022|IRT_I_022|AUT_U_163|PIP_I_034|CLU_I_014|E-023|PIP_I_035|EVT_I_007|HIS_I_003|ALM_I_023|LPT_I_008|CMD_U_135|X_ALM_VID_C_001|PIP_I_024|PIP_I_033|VID_U_035|VID_U_006|VID_U_069|ALM_U_223|PIP_I_014|E-043|CLU_I_027|PIP_I_022|API_U_045|IMAGE_PULL|E-012|AUT_U_131|IRT_U_099|AUT_U_131|E-041|AUT_I_014|PIP_I_030|IRT_U_122|IRT_U_101|IRT_U_062|IRT_U_036|IRT_U_115|IRT_U_047|HST_U_039|TST_I_010|PIP_U_058|HIS_I_023|IRT_U_031|IRT_U_042|IHO_U_051|CMD_U_033|STA_U_031|IHO_I_006|IHO_U_039|CMD_I_005|SYN_U_025|API_U_095'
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
