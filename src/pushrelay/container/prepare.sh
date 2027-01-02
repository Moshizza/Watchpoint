#!/usr/bin/env bash
# Makes what the relay needs before its first start, in the folder "secrets": passwords of the database and the key that protects the phones'
# tokens. prepare.sh <folder of compose.yaml>. Never overwrites anything.
set -euo pipefail
cd "$1"
umask 077
mkdir secrets
cd secrets

owner=$(openssl rand -hex 32)
relay=$(openssl rand -hex 32)
printf '%s' "$owner" > owner-password
printf 'Host=postgres;Database=pushrelay;Username=pushrelay_owner;GSS Encryption Mode=Disable;Password=%s' "$owner" > owner-connection
printf 'Host=postgres;Database=pushrelay;Username=pushrelay_app;GSS Encryption Mode=Disable;Password=%s' "$relay" > relay-connection
openssl rand -base64 32 > token-key

# To be filled in by hand: the .p8 file of Apple and the JSON file of Google's service account. Empty: phones of that kind get nothing.
touch apple-key google-account

# The program in the container is another user than the owner of these files; the folder keeps everybody else out.
chmod 444 ./*
chmod 644 apple-key google-account
