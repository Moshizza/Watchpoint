/**
 * E-013 — Arm area refused with open zones (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site; the timeline is replaced (C-SIM §6.5): zone-001-01 active from +1 s, zone-001-02 activated at +60 s.
 * The operator arms area-001 from its device page; the simulator's exit delay is 30 s (C-SIM §6.4), so the area is
 * fully armed before +60 s when the first arming is sent within the first seconds.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  deadline,
  grantOperator,
  launchDesktop,
  openDevice,
  openLocation,
  operatorLogin,
  operatorPassword,
  recordTones,
  sendCommandFromPage,
  startNode,
  toneFrequencies,
  tonesSince,
  type Command,
  type Desktop,
  type RunningNode,
  reportFailure,
  unexpectedM2Errors,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  desktop = await launchDesktop();
  await recordTones(desktop.app);
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = node ? await unexpectedM2Errors(node) : [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const timeline = {
  steps: [
    { at: 'PT1S', device: 'zone-001-01', set: { 'zoneInput.state': 'active' } },
    { at: 'PT1S', device: 'zone-001-01', event: 'zoneInput.activated' },
    { at: 'PT60S', device: 'zone-001-02', set: { 'zoneInput.state': 'active' } },
    { at: 'PT60S', device: 'zone-001-02', event: 'zoneInput.activated' },
  ],
};

/** Opens a device's Commands tab from Floor 0 of the explorer. */
async function commandsOf(page: Page, name: string) {
  await openLocation(page, ['Floor 0']);
  await openDevice(page, name);
  await page.getByRole('tab', { name: 'Commands' }).click();
}

test('E-013 arm area refused with open zones', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const area = await admin.device('area-001');
  const zone = await admin.device('zone-001-01');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await commandsOf(page, 'Area 001');
  const arm = page.getByTestId('command-armable.arm');
  await expect(arm.getByTestId('command-button')).toBeVisible();

  const zero = await admin.setSimulatorSettings('Simulator', { failures: [], scenario: JSON.stringify(timeline) });
  await expect.poll(() => admin.property(zone.id, 'zoneInput.state'), { timeout: 10_000 }).toBe('active');

  // Step 1: zone-001-01 active, arm area-001 → Failed InvalidState listing the zone.
  await sendCommandFromPage(page, arm, { confirm: true });
  const refused = arm.getByTestId('command-status').last();
  await expect(refused).toHaveAttribute('data-state', 'failed', { timeout: 15_000 });
  // The simulator's errors.zonesOpen with one zone (plural `one`) and its name.
  await expect
    .poll(async () => (await refused.textContent())?.replace(/[\u2068\u2069]/g, ''), { timeout: 5_000 })
    .toContain('Open zone: Zone 001-01');
  const [failed] = (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${area.id}`)).items;
  expect(failed).toMatchObject({ command: 'armable.arm', state: 'failed' });
  expect(failed!.failure).toMatchObject({ category: 'invalidState' });

  // Step 2: bypass zone-001-01, arm again → Arming → (exit delay) → Full; armed event in the journal.
  await commandsOf(page, 'Zone 001-01');
  const bypass = page.getByTestId('command-bypassable.bypass');
  await sendCommandFromPage(page, bypass, { confirm: true });
  await expect(bypass.getByTestId('command-status').last()).toHaveAttribute('data-state', /succeeded|verified/, {
    timeout: 15_000,
  });
  await commandsOf(page, 'Area 001');
  await expect(arm.getByTestId('command-button')).toBeEnabled({ timeout: 15_000 });
  await sendCommandFromPage(page, arm, { confirm: true });
  await expect(arm.getByTestId('command-status').last()).toHaveAttribute('data-state', /succeeded|verified/, {
    timeout: 15_000,
  });
  const armState = () => admin.property(area.id, 'armable.armState');
  await expect.poll(armState, { timeout: 10_000 }).toBe('arming');
  await expect.poll(armState, { timeout: 45_000 }).toBe('full');
  expect(Date.now(), 'armed before zone-001-02 is activated').toBeLessThan(zero.notBefore + 60_000);
  await expect
    .poll(async () => (await admin.events(area.id, new Date(zero.notBefore), new Date())).map((event) => event.kind), {
      timeout: 15_000,
    })
    .toContain('armable.armed');
  await page.getByRole('tab', { name: 'Events' }).click();
  await expect(page.getByTestId('event-journal').getByTestId('event-row').first()).toBeVisible();

  // Step 3: +60 s zone-001-02 activated while armed → Critical alarm std.intrusion.zone.alarm, looping sound.
  const zone2 = await admin.device('zone-001-02');
  // The alarm first through the API (a failure then tells the engine from the console apart), then its row.
  await expect
    .poll(async () => (await admin.alarms(zone2.id)).map((a) => a.ruleKey), {
      timeout: deadline(zero.notAfter + 60_000, 5_000),
    })
    .toContain('std.intrusion.zone.alarm');
  const [alarm] = (await admin.alarms(zone2.id)).filter((a) => a.ruleKey === 'std.intrusion.zone.alarm');
  expect(alarm).toMatchObject({ band: 'critical', priority: 50, state: 'active' });
  // Critical sorts first in the console (the list is virtualised: only rows in view exist).
  const row = page.getByTestId('alarm-console').locator(`[data-alarm="${alarm!.id}"]`);
  await expect(row).toHaveCount(1, { timeout: 5_000 });
  await expect(row).toContainText('Zone 001-02');
  await expect(row.getByTestId('alarm-band')).toHaveText('Critical');
  // Looping: the critical two-tone pattern starts again (every ~1.5 s) while unacknowledged.
  const raisedAt = Date.parse(alarm!.raisedAt);
  await expect
    .poll(
      async () =>
        (await tonesSince(page, raisedAt - 1_000)).filter((tone) => tone.frequency === toneFrequencies.critical[0])
          .length,
      { timeout: 10_000 },
    )
    .toBeGreaterThanOrEqual(6);
});
