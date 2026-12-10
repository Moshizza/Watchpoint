/**
 * E-003 — Restart and crash persistence (Architecture/tests/e2e-scenarios.md §2).
 * Steps 1–3: graceful stop and start with the desktop open. Steps 4–5: SIGKILL during simulator stress activity;
 * the ground truth is the event log (WP_LOG): every property whose last acknowledged observation is older than 2 s
 * before the kill must be recovered with that value. To read the recovered state before a running connection
 * overwrites it, the harness disables the connection in the database while the node is down.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  lastPropertyValues,
  launchDesktop,
  openDevice,
  openLocation,
  readEventLog,
  sql,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm1-sim-scenario.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-003 restart and crash persistence', async () => {
  let api = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => api.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await api.device('door-0001');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Door 0001');
  const position = page.getByTestId('property-doorPosition.position');

  // Step 1: run until the door is forced (+40 s of the timeline).
  const zero = await api.restartSimulator('Simulator');
  await expect(position).toContainText(/forced/i, { timeout: Math.max(1_000, zero.notAfter + 45_000 - Date.now()) });
  const forcedEvents = async () =>
    (await api.events(door.id, new Date(zero.notBefore - 60_000), new Date(Date.now() + 60_000))).filter((e) =>
      e.kind.endsWith('doorPosition.forced'),
    );
  await expect.poll(async () => (await forcedEvents()).length, { timeout: 15_000 }).toBe(1);

  // Step 2: graceful stop → the UI shows the connection banner within 5 s.
  const stopping = node.stop();
  const banner = page.getByTestId('connection-banner');
  await expect(banner).toBeVisible({ timeout: 5_000 });
  expect(await stopping, 'graceful stop exit code').toBe(0);

  // Step 3: start → the UI reconnects by itself within 30 s; the door still shows forced or a later scenario
  // value (the embedded simulator regenerates its site, C-SIM §6.6); the forced event is not duplicated.
  await node.start();
  await expect(banner).toBeHidden({ timeout: 30_000 });
  await expect(position).toContainText(/forced|closed|open/i, { timeout: 30_000 });
  api = await ApiDriver.signIn(adminLogin, adminPassword);
  const events = await forcedEvents();
  expect(events, 'forced event once (the new timeline reaches +40 s only later)').toHaveLength(1);
  const all = await api.events(door.id, new Date(zero.notBefore - 60_000), new Date(Date.now() + 60_000));
  expect(new Set(all.map((e) => e.id)).size, 'no duplicate journal entries').toBe(all.length);
  // The stop reported the root server Unknown; once reconnected the devices are current again, not stale.
  await expect.poll(async () => (await api.state(door.id)).serverUnavailable, { timeout: 30_000 }).toBe(false);
  await expect(page.getByTestId('property-doorPosition.position')).toHaveAttribute('data-quality', 'good');

  // Step 4: stress activity, then SIGKILL.
  const simulator = await api.connection('Simulator');
  await api.patch(`/api/v1/connections/${simulator.id}`, {
    settings: { profile: 'office', seed: 42, activity: 'stress' },
  });
  await expect.poll(() => api.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const logBefore = (await readEventLog()).length;
  await expect.poll(async () => (await readEventLog()).length - logBefore, { timeout: 30_000 }).toBeGreaterThan(200);
  const killedAt = Date.now();
  await node.kill();

  // Ground truth: the log, as the node acknowledged it.
  const truth = lastPropertyValues(await readEventLog(), killedAt - 2_000);
  expect(truth.size, 'observations before the kill').toBeGreaterThan(50);
  await sql(node.database, `update wp_integrations.connections set enabled = false where id = '${simulator.id}'`);

  // Step 5: start → states equal the last acknowledged observations.
  await node.start();
  api = await ApiDriver.signIn(adminLogin, adminPassword);
  const ids = [...new Set([...truth.keys()].map((key) => key.split('/')[0]!))];
  const states = await api.states(ids);
  const mismatches: string[] = [];
  for (const [key, expected] of truth) {
    const [id, path] = key.split('/') as [string, string];
    const property = states.find((s) => s.id === id)?.properties[path];
    if (!sameValue(property?.value, expected.value)) {
      mismatches.push(
        `${key}: expected ${JSON.stringify(expected.value)} (${expected.src}), got ${JSON.stringify(property?.value)}`,
      );
    }
  }
  expect(mismatches, 'recovered states differ from the acknowledged log').toEqual([]);
});

/** Both sides carry typed values (`{ k: "dec", v: "21.3" }`); decimals compare as numbers. */
function sameValue(typed: unknown, expected: unknown): boolean {
  const actual = typed !== null && typeof typed === 'object' && 'v' in typed ? (typed as { v: unknown }).v : typed;
  if (actual === expected) {
    return true;
  }
  if (actual === undefined || actual === null || expected === null) {
    return false;
  }
  const a = Number(actual);
  const e = Number(expected);
  return (!Number.isNaN(a) && !Number.isNaN(e) && a === e) || JSON.stringify(actual) === JSON.stringify(expected);
}
