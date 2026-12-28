/**
 * DSK-U-035 (spec DSK §4.2 step 5, CLU §9–§10): failover between two nodes keeps the session. The shell's
 * profile lists both nodes of a cluster; the operator signs in on the first one; when that node stops, the
 * desktop UI asks the shell to fail over (live status lost > 30 s and REST failing), the shell reloads the
 * UI on the second node, and the refresh token from the vault resumes the session there: no sign-in page.
 * A third node, which the desktop does not know, keeps the majority: with two and no witness the one that is left
 * stops its work (CLU §5), and the desktop would arrive at a node that does nothing.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startCluster,
  type Desktop,
  type RunningCluster,
} from '../../harness/index.ts';

let cluster: RunningCluster | undefined;
let desktop: Desktop | undefined;

test.afterEach(async () => {
  if (desktop && cluster) {
    await reportFailure(desktop, ...cluster.nodes);
  }
  await desktop?.close();
  const errors = await Promise.all((cluster?.nodes ?? []).map((node) => node.unexpectedErrors()));
  await cluster?.stop();
  expect(errors.flat(), 'the nodes logged unexpected errors').toEqual([]);
});

test('DSK-U-035 failover between two nodes keeps the session', async () => {
  cluster = await startCluster({ seed: 'm1-basic.json', nodes: 3 });
  const [first, second] = cluster.nodes;
  if (first === undefined || second === undefined) {
    throw new Error('the cluster has too few nodes');
  }
  desktop = await launchDesktop({
    profiles: [
      {
        id: '3f0c2a52-5b8e-4d6b-9a39-1f1d7d1c0035',
        name: 'Cluster',
        urls: [first.url, second.url],
        trustMode: 'pinnedCa',
        caFingerprintSha256: cluster.ca.fingerprintSha256,
        caCertificatePem: cluster.ca.pem,
      },
    ],
  });
  const { page } = desktop;
  await expect(page).toHaveURL(new RegExp(`^${first.url}/app/desktop/`));
  await desktop.signIn(adminLogin, adminPassword);
  await expect(page.getByRole('tree')).toBeVisible();

  await first.stop();

  // The UI fails over after 30 s without live status; the shell reloads it on the second node.
  await expect(page).toHaveURL(new RegExp(`^${second.url}/app/desktop/`), { timeout: 90_000 });
  await expect(page.getByRole('tree')).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toHaveCount(0);

  // It is a node that works: the two that are left do all the work of the first one (CLU §5), wherever it was.
  const admin = await ApiDriver.signIn(adminLogin, adminPassword, second.url);
  await expect
    .poll(async () => {
      const { members, leases } = await admin.get<{
        members: { id: string; state: string }[];
        leases: { byNode: { node: string; partitions: number; connections: number }[] };
      }>('/api/v1/cluster');
      const working = members.filter((m) => m.state === 'active').map((m) => m.id);
      const owned = leases.byNode.filter((n) => working.includes(n.node));
      return {
        working: working.length,
        partitions: owned.reduce((sum, n) => sum + n.partitions, 0),
        connections: owned.reduce((sum, n) => sum + n.connections, 0),
        simulator: (await admin.connection('Simulator')).status.state,
      };
    })
    .toEqual({ working: 2, partitions: 64, connections: 1, simulator: 'connected' });
});
