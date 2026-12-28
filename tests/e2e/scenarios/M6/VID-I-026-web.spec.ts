/**
 * VID-I-026 (spec VID §10, FIL §6.6) in the web client: Chromium writes the file of an export to the disk by itself, from an address that
 * is good once, over a connection that breaks in the middle.
 */
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { expect, test, type Browser } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  cuttingProxy,
  launchChromium,
  signInOnWeb,
  startNode,
  videoSettings,
  type CuttingProxy,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let browser: Browser;
let proxy: CuttingProxy;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
  proxy = await cuttingProxy(node.url, { cuts: 1, bytes: 6_000 });
  browser = await launchChromium();
});

test.afterEach(async () => {
  await browser?.close();
  await proxy?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('VID-I-026 the browser saves the file of an export, also over a cut', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const camera = await admin.device('cam-0001');
  const minute = 60_000;
  const from = Math.floor(Date.now() / minute) * minute - 20 * minute;
  await admin.post('/api/v1/video/exports', {
    cameras: [camera.id],
    from: new Date(from).toISOString(),
    to: new Date(from + 5 * minute).toISOString(),
    format: 'application/zip',
  });

  const context = await browser.newContext({ locale: 'en-US', acceptDownloads: true });
  const page = await context.newPage();
  await page.goto(proxy.url);
  await signInOnWeb(page, adminLogin, adminPassword);
  await page.getByRole('button', { name: 'Video exports' }).click();
  const row = page.getByTestId('export');
  await expect(row).toHaveAttribute('data-state', 'ready', { timeout: 60_000 });
  const began = page.waitForEvent('download');
  await row.getByRole('button', { name: 'Save the file' }).click();
  const download = await began;
  expect(download.suggestedFilename()).toMatch(/^Camera 0001 .*\.zip$/);
  const saved = await readFile(await download.path());
  expect(createHash('sha256').update(saved).digest('hex')).toBe(await row.getByTestId('sha256').textContent());
  expect(proxy.begins).toHaveLength(2);
  expect(proxy.begins[1]).toBeGreaterThan(0);
  // The page did not leave, and the address is used up.
  await expect(row).toBeVisible();
  expect((await fetch(download.url().replace(proxy.url, node.url))).status).toBe(403);
  const ticket = new URL(download.url()).searchParams.get('ticket') ?? '';
  expect(ticket).toHaveLength(43);
  expect(await readFile(node.logFile, 'utf8')).not.toContain(ticket);

  // The camera is moved in its own tab as on the wall.
  await page.goto(page.url().replace('/video/exports', `/devices/${camera.id}`));
  await page.getByRole('tab', { name: 'Video' }).click();
  await expect(page.locator('[data-player="playing"]')).toBeVisible({ timeout: 20_000 });
  await page.getByRole('button', { name: 'Move the camera' }).click();
  await expect(page.locator('[data-ptz="ready"]')).toBeVisible();
  await page.keyboard.down('ArrowLeft');
  await expect(page.getByText('You control this camera')).toBeVisible();
  await page.keyboard.up('ArrowLeft');
});
