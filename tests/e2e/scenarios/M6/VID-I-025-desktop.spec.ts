/**
 * VID-I-025 (spec VID §10): a picture of now and one of a recording, a bookmark on the time line, and an export with a reason, a proof
 * who asks and a second person; the file is saved in the desktop, over a connection
 * that breaks twice, and is the one whose SHA-256 is shown.
 */
import { createHash } from 'node:crypto';
import { mkdtemp, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  cuttingProxy,
  launchDesktop,
  reportFailure,
  startNode,
  videoSettings,
  type CuttingProxy,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;
let proxy: CuttingProxy;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
  proxy = await cuttingProxy(node.url, { cuts: 2, bytes: 6_000 });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  await proxy?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const everything = { everything: true };

test('VID-I-025 pictures, a bookmark and an export that a second person approves', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await admin.post('/api/v1/users', { login: 'guard', displayName: 'G. Martin', password: adminPassword });
  await admin.setGrants('guard', [
    ...['operate.devices.view', 'video.live', 'video.playback'].map((permission) => ({
      permission,
      scope: everything,
    })),
    {
      permission: 'video.export',
      scope: everything,
      constraints: { requireReason: true, requireStepUp: true, requireFourEyes: true },
    },
  ]);

  const { page } = desktop;
  await desktop.addSite(proxy.url);
  await desktop.signIn('guard', adminPassword);
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  await page.getByRole('combobox', { name: 'Global search' }).fill('Camera 0001');
  const tile = page.getByTestId('tile-1');
  await page.getByRole('option', { name: /Camera 0001/ }).dragTo(tile);
  await expect(tile.locator('[data-player="playing"]')).toBeVisible({ timeout: 20_000 });

  // Step 1: a picture of now.
  const dialog = page.getByTestId('confirm-dialog');
  const picture = async () => {
    await expect(dialog.getByTestId('snapshot')).toBeVisible();
    await expect
      .poll(() => dialog.getByTestId('snapshot').evaluate((img: HTMLImageElement) => img.naturalWidth))
      .toBeGreaterThan(0);
    await dialog.getByRole('button', { name: 'Close' }).click();
    await expect(dialog).toHaveCount(0);
  };
  await tile.hover();
  await tile.getByRole('button', { name: 'Take a picture' }).click();
  await picture();

  // Step 2: a picture and a bookmark of the recording.
  await tile.hover();
  await tile.getByRole('button', { name: 'Again from 30 s ago' }).click();
  const bar = page.getByTestId('playback');
  await expect(tile.locator('[data-player="playing"][data-profile="recording"]')).toBeVisible({ timeout: 20_000 });
  await bar.getByRole('button', { name: 'Take a picture' }).click();
  await picture();
  await bar.getByRole('button', { name: 'Bookmark', exact: true }).click();
  await dialog.getByLabel('What is there to see?').fill('A lorry at the gate');
  await dialog.getByRole('button', { name: 'Set the bookmark' }).click();
  await expect(bar.getByRole('button', { name: /^Bookmark, .*A lorry at the gate/ })).toBeVisible();

  // Step 3: an export. The service says what it wants: a reason, then who asks.
  await bar.getByRole('button', { name: 'Go to a time…' }).click();
  const now = await admin.get<{ defaultTimezone: string }>('/api/v1/site');
  const local = new Date(Date.now() - 20 * 60_000).toLocaleString('sv', { timeZone: now.defaultTimezone });
  await bar.getByTestId('datetime-native-input').fill(local.slice(0, 16).replace(' ', 'T'));
  await bar.getByRole('button', { name: 'Go', exact: true }).click();
  await bar.getByRole('button', { name: 'Export' }).click();
  await dialog.getByRole('button', { name: 'Export' }).click();
  await expect(dialog.getByRole('alert')).toHaveText('You have to give a reason.');
  await dialog.getByLabel('Reason').fill('Theft at the gate');
  await dialog.getByRole('button', { name: 'Export' }).click();
  await dialog.getByTestId('step-up-secret').fill(adminPassword);
  await dialog.getByTestId('dialog-confirm').click();
  await expect(dialog).toContainText('second person');
  await dialog.getByRole('link', { name: 'Video exports' }).click();
  await expect(dialog).toHaveCount(0);

  // Step 4: a second person approves; the page follows by itself.
  const row = page.getByTestId('export');
  await expect(row).toHaveAttribute('data-state', 'awaitingApproval');
  await expect(row).toContainText('Theft at the gate');
  const { items } = await admin.get<{ items: { id: string }[] }>('/api/v1/video/exports/approvals');
  expect(items).toHaveLength(1);
  await admin.raw('POST', `/api/v1/video/exports/${items[0]?.id}/approve`);
  await expect(row).toHaveAttribute('data-state', 'ready', { timeout: 60_000 });

  // Step 5: the file is the one that was made.
  await expect(row.getByTestId('sha256')).toHaveText(/^[0-9a-f]{64}$/);
  const hash = await row.getByTestId('sha256').textContent();
  // The connection breaks twice on the way: the shell goes on where it was, and tells when the file is there. The test answers the dialog.
  const file = join(await mkdtemp(join(tmpdir(), 'wp-export-')), 'export.zip');
  await desktop.app.evaluate(({ session }, path) => {
    session.defaultSession.on('will-download', (_event, item) => {
      item.setSavePath(path);
      item.once('done', (_e, state) => Object.assign(globalThis, { ended: state }));
    });
  }, file);
  await row.getByRole('button', { name: 'Save the file' }).click();
  await expect
    .poll(() => desktop.app.evaluate(() => (globalThis as { ended?: string }).ended), { timeout: 30_000 })
    .toBe('completed');
  expect(
    createHash('sha256')
      .update(await readFile(file))
      .digest('hex'),
  ).toBe(hash);
  expect(proxy.begins).toHaveLength(3);
  expect(proxy.begins[0]).toBe(0);
  expect(proxy.begins[1]).toBeGreaterThan(0);
  expect(proxy.begins[2]).toBeGreaterThan(proxy.begins[1] ?? 0);

  for (const [action, count] of [
    ['video.snapshotTaken', 2],
    ['video.bookmarkCreated', 1],
    ['video.exportRequested', 1],
    ['video.exportApproved', 1],
  ] as const) {
    await expect.poll(async () => (await admin.audit(action)).length, { message: action }).toBe(count);
  }
});
