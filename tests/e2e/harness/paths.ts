import { join, resolve } from 'node:path';

/** Folders of the end-to-end harness (Architecture/tests/e2e-scenarios.md §1). */
export const e2eRoot = resolve(import.meta.dirname, '..');
export const repoRoot = resolve(e2eRoot, '../..');
/** Git-ignored: staged packages, built UI root, node data folders and logs. */
export const workDir = join(e2eRoot, '.work');
/** The data folder of every node, with its `node.log`. */
export const nodesDir = join(workDir, 'nodes');
export const stageDir = join(workDir, 'stage');
/** The pinned nats-server of `deploy/versions.env`, for nodes that run their own event log server (cluster.ts). */
export const natsDir = join(workDir, 'nats');
export const uiRootDir = join(workDir, 'ui');
export const composeFile = join(e2eRoot, 'compose', 'e2e.yml');
export const seedsDir = join(e2eRoot, 'fixtures', 'seeds');

const release = (project: string, assembly: string) =>
  join(repoRoot, project, 'bin', 'Release', 'net10.0', `${assembly}.dll`);

export const hostDll = release('src/service/Watchpoint.Host', 'Watchpoint.Host');
export const ctlDll = release('src/service/Watchpoint.Ctl', 'wpctl');
export const stageDll = release('tests/e2e/stage', 'Watchpoint.E2e.Stage');
export const wpsimDll = release('tools/wpsim', 'Watchpoint.Wpsim');
export const desktopUiDist = join(repoRoot, 'src/ui/apps/desktop-ui/dist');
export const webDist = join(repoRoot, 'src/ui/apps/web/dist');
export const desktopShell = join(repoRoot, 'src/ui/apps/desktop');
