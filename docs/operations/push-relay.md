# The push relay

> For the person at the company who runs the push relay. It is a product of its own and never installed at a customer's site.
> Everything is in `src/pushrelay/container`: one image, a `compose.yaml` and an example for the proxy.

The relay hands the messages of the sites over to Apple and Google. It cannot read them and knows no name of a site or person
(push relay specification §2).

## Before the first start

You need one Linux machine with Docker (Compose 2.24 or later), a name with a TLS certificate, and the licensing portal. For phones of Apple
a key for push notifications from the Apple Developer Program (`.p8`), for phones of Google a service account of the Firebase project that
may send messages.

1. Build the image with `build.sh <tag>` (needs the .NET SDK in the version of the repository, and Docker), and copy `compose.yaml` into a folder on
   the machine that only the administrator may read.
2. Run `prepare.sh <that folder>`. It makes the folder `secrets` with the passwords of the database and the key that protects the phones' tokens
   (`token-key`).
3. Write into `secrets` the text of the two files: `apple-key` (the `.p8` file) and `google-account` (the JSON file). An empty one means that
   phones of this kind get nothing.
4. Copy `relay.example.env` to `relay.env` and fill it in. The public half of the portal's key comes from the portal (`push-key`,
   [The licensing portal](licensing-portal.md#the-signing-key)).
5. In a file `.env` beside `compose.yaml` write `TAG=<tag>`.
6. Set up the proxy (`nginx.example.conf`). It runs on the same machine, ends TLS and **replaces** `X-Forwarded-For`. The relay listens only on
   127.0.0.1:8081.

```bash
docker compose up --detach --wait
```

## Every day

- `docker compose ps` shows whether the parts are healthy. The logs are JSON lines without tokens and without anything of a message.
- With `PushRelay__TelemetryEndpoint` the relay sends metrics to a collector: messages by result, and how long Apple and Google take.
- Look at **6121**: messages that were not sent, with the reason. `apns.InvalidProviderToken` and `fcm.noToken` mean that the key or the account is not
  right any more; `apns.BadDeviceToken` for every phone means the wrong address of Apple. **6111** means that a proxy is not in
  `PushRelay__KnownProxies`.

What a site sent, and its switch:

```bash
docker compose run --rm --no-deps relay site <site id>
```

```bash
docker compose run --rm --no-deps relay site <site id> off
```

With `on` at the end it may send again. The id is in the log. The health of the site says that it was switched off.

## Copies

Every day, encrypted, on another machine:

```bash
docker compose exec -T postgres pg_dump --username=pushrelay_owner --format=custom pushrelay > pushrelay.dump
```

Keep the folder `secrets` and `relay.env` in a safe place, apart from it. Putting a copy back, with empty volumes and the folder `secrets` in its place:

```bash
docker compose up --detach --wait postgres
```

```bash
docker compose run --rm migrate
```

```bash
docker compose exec -T postgres pg_restore --username=pushrelay_owner --dbname=pushrelay --clean --if-exists --exit-on-error < pushrelay.dump
```

```bash
docker compose up --detach --wait
```

Phones that were removed after the copy are in it again. No site sends to them, and they go after 90 days. So a copy of this database is not
kept longer than **30 days**.

Phones that registered after the copy are registered again by their sites. A site that registered after it needs a new code from the portal.
A licence that was taken back after the copy is not known any more: ask for it in the portal and switch its sites off.

## Changes

- **New version**: build, write the new `TAG` into `.env`, take the copy, `docker compose up --detach --wait`. The relay is updated before the portal
  and before the sites.
- **New key of Apple or Google** (once a year): write it into `secrets`, with the new `PushRelay__Apns__KeyId`, then
  `docker compose up --detach --force-recreate relay`.
- **New key of the portal**: add its public half beside the old one, start again, then change the portal. Take the old one out after 7 days.
- **Somebody may have the `token-key`**: write a new one. Every site registers its phones again, at the latest with its next message.
