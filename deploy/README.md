# deploy

The development stack. Installers, container images and the Helm chart come later ([spec DEP](../Architecture/specs/DEP-deployment.md)).

## Development stack (`dev/`)

PostgreSQL + TimescaleDB and NATS for a node started from the sources ([spec HST §8, §9](../Architecture/specs/HST-host.md#8-development-stack-deploydevcomposeyml)):

```bash
docker compose -f deploy/dev/compose.yml up -d --wait
dotnet run --project src/service/Watchpoint.Host -- --config deploy/dev/watchpoint.dev.json
```

The simulated devices need the simulator package before the first start, see [README](../README.md#start-it).
Without it the node starts with the site and the user only.

The node listens on `http://localhost:5080`, keeps its data in `.watchpoint-dev/` and loads `dev/seed/sample-site.json`
at its first start. Images and the nats-server version are pinned in [`versions.env`](versions.env).

The first start writes a `Site:Id` into `dev/watchpoint.dev.json`. It belongs to the database: keep it as long as you
keep the database, and do not commit it. To start again from nothing:

```bash
docker compose -f deploy/dev/compose.yml down -v
rm -rf .watchpoint-dev
git checkout deploy/dev/watchpoint.dev.json
```
