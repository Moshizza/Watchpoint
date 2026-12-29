# dup.sh PRs…: test ids that two open PRs, or a PR and main, define
cd "$(dirname "$0")/repo"; git fetch -q origin main
ids(){ git grep -h -E '^\| [A-Z]+(-[A-Z]+)*-[A-Z]+-[0-9]{3}' $1 -- Architecture/specs | grep -oE '^\| [A-Z-]+-[0-9]{3}' | sed 's/| //' | sort; }
ids origin/main > ../.idm
for p in "$@"; do git fetch -q -f origin "refs/pull/$p/head:refs/remotes/pr/$p"; t=$(git merge-tree --write-tree origin/main pr/$p | head -1); ids $t > ../.idp; uniq -d ../.idp | sed "s/\$/ twice with main: $p/"; comm -13 <(sort -u ../.idm) <(sort -u ../.idp) | sed "s/\$/ $p/"; done | awk '/twice/{print;next}{c[$1]++;w[$1]=w[$1]" "$2}END{for(i in c)if(c[i]>1)print i,"in",w[i]}'
