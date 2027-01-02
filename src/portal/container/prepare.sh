#!/usr/bin/env bash
# Makes what the portal needs before its first start, in the folder "secrets": passwords of the database, the certificates with which
# portal and signer know each other, and the keys for the answers to check-ins and for the push relay. prepare.sh <folder of compose.yaml>. Never overwrites anything.
set -euo pipefail
cd "$1"
umask 077
mkdir secrets
cd secrets

owner=$(openssl rand -hex 32)
portal=$(openssl rand -hex 32)
printf '%s' "$owner" > owner-password
printf 'Host=postgres;Database=portal;Username=portal_owner;GSS Encryption Mode=Disable;Password=%s' "$owner" > owner-connection
printf 'Host=postgres;Database=portal;Username=portal_app;GSS Encryption Mode=Disable;Password=%s' "$portal" > portal-connection

for name in portal signer; do
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -days 1095 -subj "/CN=licensing-$name" -keyout "$name.key" -out "$name.crt" 2> /dev/null
done
fingerprint() { openssl x509 -in "$1" -noout -fingerprint -sha256 | sed 's/.*=//; s/://g'; }
printf 'Portal__Signer__ServerFingerprint=%s\n' "$(fingerprint signer.crt)" > portal-fingerprint.env
printf 'Signer__Clients__0=%s\n' "$(fingerprint portal.crt)" > signer-fingerprint.env

# The key that signs the answers to the check-ins of the sites. "docker compose run --rm --no-deps portal answer-key" shows its public half.
openssl rand -base64 32 > answer-key

# The key that signs the codes for the push relay. "docker compose run --rm --no-deps portal push-key" shows its public half.
openssl rand -base64 32 > push-key

# To be filled in by hand.
touch token-pin sign-in-secret mail-password

# The programs in the containers are other users than the owner of these files; the folder keeps everybody else out.
chmod 444 ./*
chmod 644 token-pin sign-in-secret mail-password
