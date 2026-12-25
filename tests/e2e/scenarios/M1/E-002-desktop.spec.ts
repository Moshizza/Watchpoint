/**
 * E-002 — Simulator devices visible and live (Architecture/tests/e2e-scenarios.md §2).
 * Seed m1-sim-scenario: office profile, seed 42, timeline door-0001 open +10 s, closed +20 s, forced +40 s,
 * ana-0001 35.2 at +60 s. The timeline's time zero is set by restarting the connection once the device page is
 * open (a restart builds a new simulated site), so the waits do not depend on how long the UI took to open.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  locationAggregate,
  openDevice,
  openLocation,
  showDevice,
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

/** Waits until `at` (epoch ms) has passed, then gives the check `within` ms. */
function deadline(at: number, within: number): number {
  return Math.max(1_000, at + within - Date.now());
}

test('E-002 simulator devices visible and live', async () => {
  const api = await ApiDriver.signIn(adminLogin, adminPassword);

  // Step 1: the seeded simulator connection is connected.
  await expect.poll(() => api.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');

  // Step 2: Floor 0 holds the office profile's 62 devices.
  const floor0 = await api.location('/HQ/Building A/Floor 0');
  await expect
    .poll(async () => (await api.devices()).filter((d) => d.locationId === floor0.id).length, { timeout: 30_000 })
    .toBe(62);
  const byType: Record<string, number> = {};
  for (const device of (await api.devices()).filter((d) => d.locationId === floor0.id)) {
    byType[device.type.id] = (byType[device.type.id] ?? 0) + 1;
  }
  expect(byType).toEqual({
    'ac.door': 20,
    'ac.reader': 20,
    'intrusion.area': 2,
    'intrusion.zone': 10,
    'generic.binary-input': 4,
    'generic.binary-output': 4,
    'generic.analog-input': 2,
  });

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  for (const name of ['Door 0001', 'Door 0020', 'Area 002', 'Zone 002-05', 'Analog 0002']) {
    await showDevice(page, name);
  }

  // Step 3: door-0001 page, position closed.
  await openDevice(page, 'Door 0001');
  const position = page.getByTestId('property-doorPosition.position');
  const badge = page.getByRole('heading', { level: 1 }).locator('..').getByTestId('state-badge');
  await expect(position).toContainText(/closed/i);

  const zero = await api.restartSimulator('Simulator');

  // The site from before the restart may have opened the door in its last moment, and the page shows that a little later.
  // Half way to the first step only the new site speaks: its door is closed.
  await page.waitForTimeout(Math.max(0, zero.notAfter + 5_000 - Date.now()));
  await expect(position).toContainText(/closed/i, { timeout: deadline(zero.notAfter + 5_000, 3_000) });

  // Step 4: +10 s → open within 3 s of the change; state normalActive.
  await expect(position).toContainText(/open/i, { timeout: deadline(zero.notAfter + 10_000, 3_000) });
  // The embedded engine ticks every 250 ms, so a step can show up to one tick early.
  expect(Date.now(), 'not before the timeline step').toBeGreaterThanOrEqual(zero.notBefore + 10_000 - 250);
  await expect(badge).toHaveAttribute('data-state', 'normal-active');

  // Step 5: +40 s → forced, overall alarm with its cause; Floor 0 shows one alarm.
  await expect(position).toContainText(/forced/i, { timeout: deadline(zero.notAfter + 40_000, 3_000) });
  await expect(badge).toHaveAttribute('data-state', 'alarm');
  await expect(page.getByTestId('state-cause')).toBeVisible();
  await expect(locationAggregate(page, 'Floor 0')).toHaveAttribute('data-state', 'alarm');
  await expect(locationAggregate(page, 'Floor 0')).toContainText(/\b1\b/);
  const door = await api.state((await api.device('door-0001')).id);
  expect(door.overall).toBe('alarm');
  expect(door.cause).not.toBeNull();

  // Step 6: +60 s → ana-0001 35.2 °C, alarm (above 32).
  await openLocation(page, ['Floor 0']);
  await openDevice(page, 'Analog 0001');
  const value = page.getByTestId('property-measurement.value');
  await expect(value).toContainText(/35[.,]2/, { timeout: deadline(zero.notAfter + 60_000, 3_000) });
  await expect(value, 'unit from the device attribute').toContainText('°C');
  await expect(page.getByRole('heading', { level: 1 }).locator('..').getByTestId('state-badge')).toHaveAttribute(
    'data-state',
    'alarm',
  );
});
