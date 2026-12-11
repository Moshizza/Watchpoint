/**
 * DSK-U-035 (spec DSK §4.2 step 5, CLU §9–§10): failover between two nodes keeps the session. The shell's
 * profile lists both nodes of a cluster; the operator signs in on the first one; when that node stops, the
 * desktop UI asks the shell to fail over (live status lost > 30 s and REST failing), the shell reloads the
 * UI on the second node, and the refresh token from the vault resumes the session there: no sign-in page.
 *
 * Written with T3.16; enabled by T9.03 (cluster placement, client node lists). Until then it is `fixme`
 * and its file name keeps it out of the "desktop" project (`-desktop.spec.ts`); T9.03 renames it and
 * removes the `fixme`.
 *
 * Harness contract assumed here (to be provided with CLU): `startCluster({ seed, nodes })` returns
 * `{ nodes: RunningNode[], stop }` with the nodes sharing one site CA and session store; `adminPassword` is
 * the seed's admin password (as in E-001).
 */
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { _electron as electron, expect, test, type ElectronApplication } from '@playwright/test';
import * as harness from '../../harness/index.ts';

const desktop = join(import.meta.dirname, '../../../../src/ui/apps/desktop');

interface Cluster {
  nodes: Array<{ url: string; stop(): Promise<void> }>;
  stop(): Promise<void>;
}
type StartCluster = (options: { seed: string; nodes: number }) => Promise<Cluster>;

test('DSK-U-035 failover between two nodes keeps the session', async () => {
  test.fixme(true, 'needs a two-node cluster in the e2e harness (CLU, T9.03)');
  const startCluster = (harness as unknown as { startCluster: StartCluster }).startCluster;
  const cluster = await startCluster({ seed: 'm1-basic.json', nodes: 2 });
  const [first, second] = cluster.nodes;
  if (first === undefined || second === undefined) {
    throw new Error('the cluster needs two nodes');
  }
  const userData = await mkdtemp(join(tmpdir(), 'wp-desktop-'));
  const profileFile = join(userData, 'profiles-policy.json');
  await writeFile(
    profileFile,
    JSON.stringify({
      profiles: [
        {
          id: '3f0c2a52-5b8e-4d6b-9a39-1f1d7d1c0035',
          name: 'Cluster',
          urls: [first.url, second.url],
          trustMode: 'system',
        },
      ],
    }),
  );
  let app: ElectronApplication | undefined;
  try {
    app = await electron.launch({
      args: [desktop, `--user-data-dir=${userData}`, `--profile-file=${profileFile}`, '--new-instance'],
      env: { ...process.env, LANG: 'en_US.UTF-8', WATCHPOINT_DEV_URL: '' },
    });
    const page = await app.firstWindow();
    await expect(page).toHaveURL(new RegExp(`^${first.url}/app/desktop/`));
    await page.getByLabel('Login').fill('admin');
    await page.getByLabel('Password', { exact: true }).fill(harness.adminPassword);
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.getByRole('tree')).toBeVisible();

    await first.stop();

    // The UI fails over after 30 s without live status; the shell reloads it on the second node.
    await expect(page).toHaveURL(new RegExp(`^${second.url}/app/desktop/`), {
      timeout: 90_000,
    });
    await expect(page.getByRole('tree')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Sign in' })).toHaveCount(0);
  } finally {
    await app?.close();
    await rm(userData, { recursive: true, force: true });
    await cluster.stop();
  }
});
