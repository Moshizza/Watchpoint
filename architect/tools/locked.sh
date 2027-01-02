#!/bin/bash
# locked.sh: texts that nobody but one chat may read, on this public branch (the owner allowed it on 2 January 2027). Everybody sees that there is one, not what it says.
#   locked.sh key <ME>            makes my key once and prints the public half: it goes into architect/keys/<ME>.pem
#   locked.sh lock <TO> < text    prints the locked block for <TO>
#   locked.sh open <ME> < entry   prints every locked block for me that is in the input, in clear. Never commit that.
# The private half stays in ~/.wp-keys of the machine; when it is lost: a new key, and the other one locks the text again.
set -euo pipefail
W=${1:?key, lock or open}; N=${2:?name}; K=${WP_KEYS:-$HOME/.wp-keys}; [[ $N =~ ^claude-[a-z]+[0-9]*$ ]] || { echo "NOT A NAME: $N" >&2; exit 1; }
umask 077
case "$W" in
  key) mkdir -p "$K"; [ -f "$K/$N.key" ] || openssl req -x509 -newkey rsa:4096 -nodes -sha256 -days 3650 -subj "/CN=$N" -keyout "$K/$N.key" -out "$K/$N.pem" 2>/dev/null; cat "$K/$N.pem";;
  lock) P=$(mktemp); trap 'rm -f "$P"' EXIT; U=https://github.com/Moshizza/Watchpoint; D=${WP_COORD:-$HOME/.wp-coordination}
    [ -d "$D/.git" ] || git clone -q --single-branch --depth 50 -b coordination "$U" "$D"
    git -C "$D" fetch -q origin coordination; git -C "$D" show "FETCH_HEAD:architect/keys/$N.pem" > "$P"
    openssl cms -encrypt -binary -aes-256-gcm -outform PEM -recip "$P" -keyopt rsa_padding_mode:oaep -keyopt rsa_oaep_md:sha256;;
  open) T=$(mktemp -d); trap 'rm -rf "$T"' EXIT; awk -v d="$T" '/^-----BEGIN CMS-----/{n++; on=1} on{print > (d "/" n)} /^-----END CMS-----/{on=0}'; ok=1
    for f in "$T"/*; do [ -f "$f" ] || continue; openssl cms -decrypt -binary -inform PEM -in "$f" -inkey "$K/$N.key" -recip "$K/$N.pem" 2>/dev/null && ok=0 || echo "(a block that is not for $N)" >&2; done; exit $ok;;
  *) echo "key, lock or open" >&2; exit 1;;
esac
