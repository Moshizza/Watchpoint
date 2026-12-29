# merge.sh PR SHA "title": merges only when the newest ci-ok of that exact head is success
H=$(gh api repos/Moshizza/Watchpoint/pulls/$1 --jq .head.sha); [ "$H" = "$2" ] || { echo "$1 head moved: $H"; exit; }
OK=$(gh api "repos/Moshizza/Watchpoint/commits/$H/check-runs?per_page=100" --jq '[.check_runs[]|select(.name=="ci-ok")]|sort_by(.started_at)|last|"\(.status) \(.conclusion)"')
[ "$OK" = "completed success" ] || { echo "$1 not green: $OK"; exit; }
D=$(bash "$(dirname "$0")/dup.sh" $1 2>&1 | grep -v "^$"); [ -z "$D" ] || { echo "$1 DUPLICATE IDS, not merged: $D"; exit; }
git -C "$(dirname "$0")/repo" fetch -q origin main; L=$(cd "$(dirname "$0")" && python3 lock.py $1 2>&1); [ -z "$L" ] || { echo "$1 LOCK FILES DO NOT FIT MAIN, not merged: $L"; exit; }
echo "$1 merged: $(gh api -X PUT repos/Moshizza/Watchpoint/pulls/$1/merge -f merge_method=squash -f sha=$H -f commit_title="$3 (#$1)" -F commit_message=@m$1 --jq .merged)"
