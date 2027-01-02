# The licensing portal

> For the person at the company who runs the portal. It is a product of its own and never installed at a customer's site.
> Everything is in `src/portal/container`: two images (portal, signer), a `compose.yaml` and an example for the proxy.

## Before the first start

You need one Linux machine with Docker (Compose 2.24 or later), a name with a TLS certificate, a mail server that offers encryption, the
company's sign-in provider (OpenID Connect, with a second factor), and an HSM or hardware token that can do Ed25519
(list: licensing portal specification §7).

1. Build the images with `build.sh <tag>` (needs the .NET SDK, Node, pnpm and Docker, in the versions of the repository), and copy `compose.yaml` into a folder on the machine that only the administrator may read.
2. Run `prepare.sh <that folder>`. It makes the folder `secrets` with the passwords of the database, the certificates with which portal and
   signer know each other (valid for three years), and the key with which the portal signs its answers to check-ins (`answer-key`) and its codes for the push relay (`push-key`).
3. Write into `secrets` what only you know: `token-pin`, `sign-in-secret` (the client secret of the provider) and `mail-password`.
   No secret belongs in a setting or on a command line.
4. Copy `portal.example.env` to `portal.env` and `signer.example.env` to `signer.env`, and fill them in.
5. Put the PKCS#11 library of the token's maker, with its settings, into a folder. In a file `.env` beside `compose.yaml` write
   `TAG=<tag>` and `TOKEN_LIBRARY_FOLDER=<that folder>`. A token on USB is given to the signer with `devices:`, one on the network with a network
   of its own, both in a `compose.override.yaml`. The signer runs as user 1654 and has no other way out.
6. Set up the proxy (`nginx.example.conf`). It runs on the same machine, ends TLS and **replaces** `X-Forwarded-For`. The portal listens only on
   127.0.0.1:8080.

### The signing key

Make the key **in** the token, with the maker's tool: Ed25519, the label is the key id (for example `lic-2027-1`), not readable in plain. Make an
encrypted copy into a second token at once and keep it offline: when the only token breaks, the key is gone. The public half goes into a
release of Watchpoint. Only after sites have that release name the key in `Portal__Signer__KeyId`.

The answers to check-ins have another key, `secrets/answer-key`, which makes no licence. This shows its public half:

```bash
docker compose run --rm --no-deps portal answer-key
```

It goes into a release too, under the id in `Portal__CheckIn__KeyId`. Until sites have that release, no online licence can check in with them;
so this comes before the first online licence is issued. The portal says at its start when the product does not know the key.

A third key, `secrets/push-key`, signs the codes with which sites register for messages to phones. Nobody gets a code until
`Portal__PushRelay__KeyId` is set. This shows its public half, which goes into the settings of the push relay under the same id:

```bash
docker compose run --rm --no-deps portal push-key
```

The signer can use a key file instead (`make-key`), but only for trying things out: in production it refuses to start with one.

### Start

```bash
docker compose up --detach --wait
```

`migrate` creates the database and ends; the portal starts after it. The person whose id at the provider is in
`Portal__StaffSignIn__FirstAdministrator` signs in first and gives the others their roles.

## Every day

- `docker compose ps` shows whether the parts are healthy. The logs are JSON lines without names or addresses.
- With `Portal__Telemetry__Endpoint` the portal sends metrics and traces to a collector: requests by status, time in review, answers of the
  signer, e-mails that were not sent. The signer sends nothing: its network has no way out, so watch its log.
- Look at once at: **6051** (the signer was asked to sign another content under a number that it signed before: after a restore expected, else
  somebody may have taken over the portal), **6052** (too many signatures in an hour), **6047** (the portal got a licence that the product
  would refuse) and **6053** (below). When **6054** or **6055** comes again and again, the push relay does not know which licences were taken back: its address or the key in its settings is wrong, or it is older than the portal.

## Copies

Three things, every day, encrypted, on another machine. Without the last two the first is worth less.

```bash
docker compose exec -T postgres pg_dump --username=portal_owner --format=custom portal > portal.dump
```

```bash
docker compose cp portal:/data/. - > keys.tar
```

```bash
docker compose cp signer:/data/signatures.jsonl - > signatures.tar
```

- `keys.tar` protects second factors and cookies. Without it everybody with an app needs a new second factor. Keep it apart from the database.
- `signatures.tar` is the memory of the signer. **It belongs to the token**: keep a copy with the second token too.
- Keep a copy of the folder `secrets` and of the settings in a safe place.

### Putting a copy back

On a new machine, or with empty volumes, with the folder `secrets` in its place:

```bash
docker compose create
```

```bash
docker compose cp --archive - signer:/data < signatures.tar
```

```bash
docker compose cp --archive - portal:/data < keys.tar
```

```bash
docker compose up --detach --wait postgres
```

```bash
docker compose run --rm migrate
```

```bash
docker compose exec -T postgres pg_restore --username=portal_owner --dbname=portal --clean --if-exists --exit-on-error < portal.dump
```

```bash
docker compose up --detach --wait
```

What happened after the copy is lost: sites send their requests again. The signer still knows the numbers it signed meanwhile. It refuses
them once (6051), the portal takes the next version, and the second try works.

### The signature file is lost (6053)

The signer writes 6053 when it starts without its file. That is right at the first start only. Otherwise:

1. Stop the signer: `docker compose stop signer`. Requests wait; nothing is lost.
2. Put the newest copy back as above and start the signer.
3. Is there no copy, then the signer has forgotten what it signed, and only the portal's database prevents that a number is given twice. So:
   take a copy of the database **now**, never put an older one back, and start the signer. Then look in the portal's audit for licences that
   nobody approved.

## Changes

- **New version**: build, write the new `TAG` into `.env`, take the copies, `docker compose up --detach --wait`. The push relay is updated before
  the portal. A folder `secrets` from before the push relay needs its key once: `openssl rand -base64 32 > secrets/push-key`, readable like the
  others.
- **New signing key**: make it in the token, bring its public half into a release, wait until sites have the release, change
  `Portal__Signer__KeyId`, start again. Old licences stay valid.
- **New key for the answers to check-ins**: write the output of `openssl rand -base64 32` into a new file, bring its public half into a release beside
  the old one, wait until the sites have the release, and only then change `secrets/answer-key` and `Portal__CheckIn__KeyId` together.
- **New certificates between portal and signer** (before three years are over): run `prepare.sh` for an empty folder and take from its
  `secrets` only `portal.crt`, `portal.key`, `signer.crt`, `signer.key` and the two `*-fingerprint.env`; then
  `docker compose up --detach --force-recreate portal signer`.
- **Somebody may have the key**: stop the signer and tell the licensing team. A key is taken back with a release of Watchpoint only.
