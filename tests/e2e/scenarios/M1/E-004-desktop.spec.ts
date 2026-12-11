/**
 * E-004 — Connection loss and recovery (Architecture/tests/e2e-scenarios.md §2).
 * The simulator runs in remote mode against `wpsim` (a harness process). While `wpsim` is paused and its sockets
 * dropped, the connection reconnects and its devices turn stale; 5 events injected meanwhile must reach the event
 * log (WP_LOG) exactly once after `resume`, through the connector's catch-up. An event delivered live before the
 * loss must not be appended a second time by that catch-up.
 */
import { expect, test, type Locator } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  openDevice,
  openLocation,
  readEventLog,
  startNode,
  Wpsim,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const connectionName = 'Remote simulator';

let wpsim: Wpsim;
let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  wpsim = await Wpsim.start('E-004');
  node = await startNode({ seed: 'm1-remote-sim.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await wpsim?.stop();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** `accessEvents.granted` records of a device in WP_LOG, by the `holderName` marker of their payload. */
async function grantedByMarker(deviceId: string): Promise<Map<string, number>> {
  const counts = new Map<string, number>();
  for (const record of await readEventLog()) {
    const envelope = record.envelope as {
      dev?: string;
      body?: { path?: string; payload?: { holderName?: { v?: unknown } } };
    };
    const marker = envelope.body?.payload?.holderName?.v;
    if (
      record.kind === 'event' &&
      envelope.dev === deviceId &&
      envelope.body?.path === 'accessEvents.granted' &&
      typeof marker === 'string'
    ) {
      counts.set(marker, (counts.get(marker) ?? 0) + 1);
    }
  }
  return counts;
}

const grant = (marker: string) =>
  wpsim.inject({ device: 'door-0001', event: 'accessEvents.granted', payload: { holderName: marker } });

/** The device page's property rows; `data-quality` is the effective quality the UI renders (grey + clock). */
const qualities = async (rows: Locator) =>
  Promise.all((await rows.all()).map((row) => row.getAttribute('data-quality')));

test('E-004 connection loss and recovery', async () => {
  // Step 1: remote simulator against wpsim → connected, devices imported and fresh.
  const api = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => api.connectionState(connectionName), { timeout: 30_000 }).toBe('connected');
  await expect.poll(async () => (await api.devices()).length, { timeout: 30_000 }).toBeGreaterThan(0);
  const door = await api.device('door-0001');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Door 0001');
  const rows = page.locator('[data-testid^="property-"]');
  await expect(rows.first()).toBeVisible({ timeout: 30_000 });
  await expect.poll(() => qualities(rows)).not.toContain('stale');

  // An event delivered live: the catch-up after the loss must not append it again.
  const run = Date.now().toString(36);
  const live = `e2e-${run}-live`;
  await grant(live);
  await expect.poll(async () => (await grantedByMarker(door.id)).get(live), { timeout: 15_000 }).toBe(1);

  // Step 2: pause (no answers, so reconnect attempts fail) and drop the sockets → reconnecting and stale within 10 s.
  await wpsim.pause();
  await wpsim.drop();
  await expect.poll(() => api.connectionState(connectionName), { timeout: 10_000 }).toBe('reconnecting');
  await expect.poll(() => qualities(rows), { timeout: 10_000 }).toContain('stale');

  // Step 3: 5 events while disconnected.
  const injected = [1, 2, 3, 4, 5].map((n) => `e2e-${run}-${n}`);
  for (const marker of injected) {
    await grant(marker);
  }

  // Step 4: resume → connected within 70 s (back-off), devices fresh, the 5 events exactly once in WP_LOG.
  await wpsim.resume();
  await expect.poll(() => api.connectionState(connectionName), { timeout: 70_000 }).toBe('connected');
  await expect.poll(() => qualities(rows), { timeout: 15_000 }).not.toContain('stale');
  await expect
    .poll(
      async () => {
        const counts = await grantedByMarker(door.id);
        return injected.every((marker) => (counts.get(marker) ?? 0) >= 1);
      },
      { timeout: 15_000 },
    )
    .toBe(true);
  // Let a late duplicate (a second catch-up, a redelivery) land before counting.
  await page.waitForTimeout(3_000);
  const counts = await grantedByMarker(door.id);
  expect(Object.fromEntries([live, ...injected].map((marker) => [marker, counts.get(marker) ?? 0]))).toEqual(
    Object.fromEntries([live, ...injected].map((marker) => [marker, 1])),
  );

  // Step 5: stop the connection through the API → devices stale, connection stopped.
  const connection = await api.connection(connectionName);
  await api.connectionAction(connection.id, 'stop');
  await expect.poll(() => api.connectionState(connectionName), { timeout: 30_000 }).toMatch(/^(configured|disabled)$/);
  await expect.poll(() => qualities(rows), { timeout: 15_000 }).toContain('stale');
});
