# @watchpoint/desktop — Electron shell

Hardened shell around the operation UI served by the node (spec
[DSK](../../../../Architecture/specs/DSK-desktop-shell.md)): site profiles, certificate pinning, token
vault, preload bridge. The UI itself is `@watchpoint/desktop-ui`, served by the node at `/app/desktop/`.

## One-time setup

The workspace does not download the Electron binary on install (`onlyBuiltDependencies` is empty), so
unit tests and builds work without it. To run the shell, fetch it once:

```bash
node node_modules/electron/install.js
```

(from `src/ui/apps/desktop`).

## Run in development

1. Start a node in Development (`http://localhost:5080`) with the desktop UI bundle in its `ui/desktop/`
   folder (`pnpm --filter @watchpoint/desktop-ui build`, then point `Api:UiRoot` at a folder holding
   `desktop/` = that `dist/`), **or** serve the bundle with Vite, which proxies `/api` and `/hub` to the
   node: `pnpm --filter @watchpoint/desktop-ui dev` (port 5173; `WATCHPOINT_NODE_URL` overrides the node).
2. Start the shell: `WATCHPOINT_DEV_URL=http://localhost:5080 pnpm --filter @watchpoint/desktop dev`
   (or `http://localhost:5173` for the Vite server). The variable can also go in `apps/desktop/.env`.
   Unpackaged builds accept `http://` to loopback only, and show a development flag in the title bar.

## Build and package

- `pnpm --filter @watchpoint/desktop build`: `out/main` (ESM), `out/preload/preload.cjs` (CommonJS, the
  sandboxed preload cannot load ES modules) and `out/renderer` (the `app://local` pages).
- `pnpm --filter @watchpoint/desktop package:dir`: unpacked app in `dist/` for manual testing. Signed
  installers belong to DEP.

## Command-line flags

| Flag                     | Effect                                                                                    |
| ------------------------ | ----------------------------------------------------------------------------------------- |
| `--profile-file=<path>`  | Extra read-only profiles, before the machine-wide policy file (DSK §4.1)                  |
| `--user-data-dir=<path>` | Separate profile store, vault and logs (end-to-end tests, kiosk screens)                  |
| `--new-instance`         | Skip the single-instance lock (kiosk multi-screen)                                        |
| `--devtools`             | DevTools in a packaged build, only if the machine policy file has `"allowDevTools": true` |

## Layout

`src/main` (Electron-free modules, unit-tested with fakes; `main.ts` and `windows/` are the only files that
import Electron), `src/preload`, `src/local` (profiles, trust, offline and about pages, en/fr/ar),
`src/shared` (bridge contracts). The end-to-end scenario is `tests/e2e/scenarios/M1/E-001-desktop.spec.ts`
(run by the T1.25 harness).
