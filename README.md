# Watchpoint

Watchpoint is a security hypervision platform (PSIM). It integrates access control, video,
intrusion, fire, intercom, building management and smart-city systems, and gives operators
one place to supervise devices, handle alarms, send commands, watch video and automate
reactions.

It is being built task by task and there is no release yet. What runs today: the service, the desktop client,
the web client and the connectors for a simulator, ping, Modbus, MQTT and SNMP.

- What it does and why: [docs/](docs/README.md)
- How it is built, in which order, and the open tasks: [Architecture/](Architecture/README.md)
- Rules for AI agents working on the repository: [CLAUDE.md](CLAUDE.md)

## Build and test

You need the .NET SDK 10.0.1xx (`global.json`), Node.js 24 (`.nvmrc`), pnpm 10 (`corepack enable` installs it) and
a running Docker.

```sh
dotnet build src/service/Watchpoint.slnx
dotnet test --project tests/service/Watchpoint.Kernel.Tests   # one project; CI runs all of them, in parts

pnpm install
pnpm run typecheck && pnpm run lint && pnpm run test && pnpm run build
```

## Start it

A node with 20 simulated doors, and the web client. **For development only**: its passwords are public and it asks
for no second factor, so other machines must not be able to reach it.

```sh
docker compose -f deploy/dev/compose.yml up -d --wait          # PostgreSQL and NATS

dotnet run --project tests/e2e/stage -- .watchpoint-dev/stage  # the simulator as a signed package
mkdir -p .watchpoint-dev/data/integrations
cp -r .watchpoint-dev/stage/dev-keys .watchpoint-dev/data/integrations/

dotnet run --project src/service/Watchpoint.Host -- --config deploy/dev/watchpoint.dev.json \
  --Integrations:BuiltinPath=.watchpoint-dev/stage/builtin --Identity:Mfa:RequireFor=none

pnpm --filter @watchpoint/web dev                              # in a second terminal
```

Open <http://localhost:5174/app/web/> and sign in with the user in
[`sample-site.json`](deploy/dev/seed/sample-site.json). More about this stack, and how to start again from
nothing: [deploy/](deploy/README.md). The desktop client: [its README](src/ui/apps/desktop/README.md).
