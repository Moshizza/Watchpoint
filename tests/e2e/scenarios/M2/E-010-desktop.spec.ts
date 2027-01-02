/**
 * E-010 — Forced door alarm, full lifecycle (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site: office profile, seed 42, timeline door-0001 forced at +20 s, closed again at +60 s; default alarm
 * rule templates installed by the import (ALM §4.4). The operator signs in on the desktop shell; the timeline's time
 * zero is set by restarting the connection once the console is open (a restart builds a new simulated site), so the
 * waits do not depend on how long sign-in took.
 */
import { hostname } from 'node:os';
import { expect, test } from '@playwright/test';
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
  startNode,
  toneFrequencies,
  tonesSince,
  type Desktop,
  type RunningNode,
  reportFailure,
} from '../../harness/index.ts';

/** A picture of one pixel. */
const photo = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
  'base64',
);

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
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-010 forced door alarm, full lifecycle', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const playSeed = await admin.quietSimulator('Simulator');
  await grantOperator(admin);
  const operator = await admin.user(operatorLogin);
  const door = await admin.device('door-0001');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  const console_ = page.getByTestId('alarm-console');
  await expect(console_).toBeVisible({ timeout: 30_000 });
  const rows = console_.getByTestId('alarm-row').filter({ hasText: 'Door 0001' });
  await expect(rows).toHaveCount(0);

  const zero = await playSeed();

  // Step 1: +20 s → alarm std.ac.door.forced (High) in the console within 2 s, High sound, details pop up.
  await expect(rows).toHaveCount(1, { timeout: deadline(zero.notAfter + 20_000, 2_000) });
  // The embedded engine ticks every 250 ms, so a step can show up to one tick early.
  expect(Date.now(), 'not before the timeline step').toBeGreaterThanOrEqual(zero.notBefore + 20_000 - 250);
  const [alarm] = (await admin.alarms(door.id)).filter((a) => a.ruleKey === 'std.ac.door.forced');
  expect(alarm, 'forced alarm of door-0001').toBeDefined();
  const id = alarm!.id;
  expect(alarm).toMatchObject({ state: 'active', band: 'high', priority: 200 });
  const row = rows.first();
  await expect(row).toHaveAttribute('data-alarm', id);
  await expect(row.getByTestId('alarm-band')).toHaveText('High');
  await expect
    .poll(async () => (await tonesSince(page, zero.notBefore)).map((tone) => tone.frequency), { timeout: 5_000 })
    .toContain(toneFrequencies.high[0]);
  const details = page.getByTestId('alarm-details');
  await expect(details).toHaveAttribute('data-alarm', id);
  await expect(details.getByTestId('details-band')).toHaveText(/high/i);

  // Step 2: the operator acknowledges → Acknowledged by the operator (acknowledging does not take ownership,
  // ALM §7), sound stops.
  await details.getByTestId('details-acknowledge').click();
  const acknowledgedAt = Date.now();
  await expect(row).toHaveAttribute('data-state', 'acknowledged');
  const acknowledged = (await admin.alarm(id)).alarm;
  expect(acknowledged.state).toBe('acknowledged');
  expect(acknowledged.acknowledgedBy).toBe(operator.id);
  await expect(details.getByTestId('details-acknowledged')).toBeVisible();
  // A High tone is one pattern (three beeps, < 1 s); nothing plays once acknowledged (one bounded settle wait).
  await page.waitForTimeout(3_000);
  expect(await tonesSince(page, acknowledgedAt + 1_000), 'no tone after acknowledgement').toEqual([]);
  // A colleague comments: the operator reads their name too.
  await admin.comment(id, 'Seen');
  // The operator adds a photo to a comment of their own (ALM §7.5).
  await details
    .getByTestId('comment-file-picker')
    .setInputFiles({ name: 'door.png', mimeType: 'image/png', buffer: photo });
  await details.getByTestId('comment-text').fill('Photo of the door');
  await details.getByTestId('comment-send').click();
  await expect(details.getByTestId('timeline-file-name')).toHaveText('door.png');

  // Step 3: +60 s the door closes → Resolved, then auto-closed (no report required by the template).
  await expect
    .poll(async () => (await admin.alarm(id)).alarm.state, { timeout: deadline(zero.notAfter + 60_000, 10_000) })
    .toBe('closed');
  await expect(rows).toHaveCount(0);

  // Step 4: the alarm history — raised, acknowledged (by, workstation), resolved, closed, in time order.
  const { timeline } = await admin.alarm(id);
  const kinds = timeline.map((entry) => entry.kind);
  expect(kinds).toEqual([
    'alarm.raised',
    'alarm.acknowledged',
    'alarm.commented',
    'alarm.commented',
    'alarm.resolved',
    'alarm.closed',
  ]);
  const times = timeline.map((entry) => Date.parse(entry.time));
  expect(
    [...times].sort((a, b) => a - b),
    'times in order',
  ).toEqual(times);
  expect(times[0]!, 'raised at the timeline step').toBeGreaterThanOrEqual(zero.notBefore + 20_000 - 250);
  expect(times[4]!, 'resolved at the door close').toBeGreaterThanOrEqual(zero.notBefore + 60_000 - 250);
  expect(timeline[1]!.actorUser).toBe(operator.id);

  // The same history in the details the pop-up opened (UIO §8), kept after the alarm closed.
  await expect(details.getByTestId('details-state')).toHaveText(/closed/i);
  const entries = details.getByTestId('timeline-entry');
  await expect(entries).toHaveCount(6);
  for (const [index, kind] of kinds.entries()) {
    await expect(entries.nth(index)).toHaveAttribute('data-kind', kind);
  }
  // Who acted, by name, also a colleague and the computer of this desktop, which is not enrolled (an enrolled one: ALM-I-025).
  await expect(entries.nth(1)).toContainText('Operator');
  await expect(entries.nth(1)).toContainText(hostname());
  await expect(entries.nth(1)).toContainText('(not verified)');
  await expect(entries.nth(1)).not.toContainText(operator.id);
  await expect(entries.nth(2)).toContainText((await admin.user(adminLogin)).displayName);
  // The photo of the closed alarm is still shown to whoever sees the alarm.
  await expect(entries.nth(3)).toContainText('Photo of the door');
  await entries.nth(3).getByTestId('timeline-file-show').click();
  const picture = entries.nth(3).getByTestId('timeline-file-picture');
  await expect.poll(() => picture.evaluate((image) => (image as HTMLImageElement).naturalWidth)).toBe(1);
  // From the device page → Alarms: the closed alarm is in the device's history, and opens with its timeline.
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Door 0001');
  await page.getByRole('tab', { name: 'Alarms' }).click();
  const past = page.getByTestId('device-alarms').locator(`[data-testid="past-alarm-row"][data-alarm="${id}"]`);
  await expect(past).toBeVisible();
  await past.getByTestId('past-alarm-open').click();
  await expect(page.getByTestId('alarm-details')).toHaveAttribute('data-alarm', id);
});
