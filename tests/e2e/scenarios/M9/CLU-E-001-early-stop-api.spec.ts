/**
 * CLU-E-001 (spec CLU §4.4, §5): the first node stops before the event log has its copies on the others. The two that are left
 * have no event log and do no work; when the first one is back, all three work again without anybody doing anything.
 */
import { expect, test } from '@playwright/test';
import { adminLogin, adminPassword, ApiDriver, startCluster, type RunningCluster } from '../../harness/index.ts';

interface ClusterAnswer {
  members: { id: string; state: string }[];
  leases: { byNode: { node: string; partitions: number }[] } | null;
}

let cluster: RunningCluster | undefined;

// Errors in the logs are not looked at: nodes without an event log have reason to log some.
test.afterEach(async () => {
  await cluster?.stop();
});

test('CLU-E-001 a first node that stopped before the copies were complete comes back, and the cluster works again', async () => {
  test.setTimeout(240_000);
  cluster = await startCluster({ seed: 'm1-basic.json', nodes: 3, oneCopy: true });
  const [first, second] = cluster.nodes;
  if (first === undefined || second === undefined) {
    throw new Error('the cluster has too few nodes');
  }
  const admin = await ApiDriver.signIn(adminLogin, adminPassword, second.url);
  const working = async () => {
    const { members, leases } = await admin.get<ClusterAnswer>('/api/v1/cluster');
    const active = members.filter((m) => m.state === 'active').map((m) => m.id);
    const partitions = (leases?.byNode ?? [])
      .filter((n) => active.includes(n.node))
      .reduce((sum, n) => sum + n.partitions, 0);
    return { active: active.length, partitions };
  };
  const copies = async () => {
    const { items } = await admin.get<{ items: { id: string; status: string }[] }>('/api/v1/health');
    return items.find((item) => item.id === 'cluster.copies')?.status;
  };
  await expect.poll(working, { timeout: 30_000 }).toEqual({ active: 3, partitions: 64 });
  await expect.poll(copies, { message: 'health warns before', timeout: 30_000 }).toBe('warning');

  await first.stop();
  await expect
    .poll(working, { message: 'nobody works without the event log', timeout: 60_000 })
    .toEqual({ active: 0, partitions: 0 });

  await first.start();
  await expect.poll(working, { message: 'all work again', timeout: 60_000 }).toEqual({ active: 3, partitions: 64 });
  await expect.poll(copies, { timeout: 30_000 }).toBe('warning');
});
