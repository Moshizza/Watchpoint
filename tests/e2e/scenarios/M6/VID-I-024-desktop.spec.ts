/**
 * VID-I-024 (spec VID §9): a camera on the wall is moved with the buttons, the keys, a joystick and to its saved positions; its picture
 * shows it and stands still when the hand lets go. Somebody with a higher priority takes it, and the person is told who.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  videoSettings,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const tile = (page: Page) => page.getByTestId('tile-1');

/** A line of the picture: the simulated world has coloured stripes, so it is another one when the camera turns or zooms. */
const line = (page: Page) =>
  tile(page)
    .locator('video')
    .evaluate((video: HTMLVideoElement) => {
      const canvas = document.createElement('canvas');
      canvas.width = 160;
      canvas.height = 90;
      const context = canvas.getContext('2d');
      context?.drawImage(video, 0, 0, 160, 90);
      // The upper right: without the texts and without who walks through.
      return Array.from(context?.getImageData(80, 12, 80, 1).data ?? []);
    });
const apart = (a: number[], b: number[]) =>
  a.reduce((sum, value, index) => sum + Math.abs(value - (b[index] ?? 0)), 0) / Math.max(a.length, 1);
const differs = 8;

const turned = (page: Page, from: number[]) =>
  expect.poll(async () => apart(from, await line(page)), { timeout: 10_000 }).toBeGreaterThan(differs);
/** The picture stays the same for 1 s. */
const standsStill = (page: Page) =>
  expect
    .poll(
      async () => {
        const before = await line(page);
        await page.waitForTimeout(1_000);
        return apart(before, await line(page));
      },
      { timeout: 15_000 },
    )
    .toBeLessThan(2);

test('VID-I-024 a camera is moved by hand, by key, by joystick and to its positions; a higher priority takes it', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const camera = await admin.device('cam-0001');
  await admin.post('/api/v1/users', { login: 'chief', displayName: 'S. Benali', password: adminPassword });
  await admin.setGrants('chief', [
    { permission: 'operate.devices.view', scope: { everything: true } },
    { permission: 'video.ptz', scope: { everything: true }, constraints: { ptzPriority: 8 } },
  ]);

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  await page.getByRole('combobox', { name: 'Global search' }).fill('Camera 0001');
  await page.getByRole('option', { name: /Camera 0001/ }).dragTo(tile(page));
  await expect(tile(page).locator('[data-player="playing"]')).toBeVisible({ timeout: 20_000 });

  // Step 1: the button turns the camera as long as it is held.
  const home = await line(page);
  await tile(page).hover();
  await tile(page).getByRole('button', { name: 'Move the camera' }).click();
  const right = tile(page).getByRole('button', { name: 'Right' });
  await expect(right).toBeEnabled();
  await right.hover();
  await page.mouse.down();
  await turned(page, home);
  await expect(tile(page).getByText('You control this camera')).toBeVisible();
  await page.mouse.up();
  await standsStill(page);

  // Step 2: home, and a saved position.
  await tile(page).getByRole('button', { name: 'Home position' }).click();
  await expect.poll(async () => apart(home, await line(page)), { timeout: 10_000 }).toBeLessThan(2);
  await tile(page).getByRole('button', { name: 'Positions' }).click();
  await tile(page).getByRole('button', { name: /^2\. / }).click();
  await turned(page, home);
  await tile(page).getByRole('button', { name: 'Home position' }).click();
  await expect.poll(async () => apart(home, await line(page)), { timeout: 10_000 }).toBeLessThan(2);

  // Step 3: a click at the side of the picture brings that place to its middle.
  const box = await tile(page).boundingBox();
  await page.mouse.click((box?.x ?? 0) + (box?.width ?? 0) * 0.6, (box?.y ?? 0) + (box?.height ?? 0) * 0.45);
  await turned(page, home);
  await standsStill(page);

  // Step 4: the keys, for the tile that has them.
  let before = await line(page);
  await page.keyboard.down('ArrowRight');
  await turned(page, before);
  await page.keyboard.up('ArrowRight');
  await standsStill(page);

  // Step 5: a joystick. Only the device is not real: the browser has the same numbers of a real one.
  await page.evaluate(() => {
    const pad = {
      index: 0,
      id: 'E2E stick',
      axes: [0, 0, 0],
      buttons: Array.from({ length: 12 }, () => ({ pressed: false })),
    };
    Object.assign(window, { stick: pad });
    navigator.getGamepads = () => [pad as unknown as Gamepad];
    window.dispatchEvent(new Event('gamepadconnected'));
  });
  const push = (pan: number) =>
    page.evaluate((value) => {
      (window as unknown as { stick: { axes: number[] } }).stick.axes[0] = value;
    }, pan);
  await expect(page.getByRole('button', { name: 'Joystick' })).toBeVisible();
  // An axis counts from when it was seen in its middle.
  await page.waitForTimeout(300);
  before = await line(page);
  await push(-0.8);
  await turned(page, before);
  await push(0.05);
  await standsStill(page);

  // Step 6: who has a higher priority takes it, and the hand is told.
  const chief = await ApiDriver.signIn('chief', adminPassword);
  const path = `/api/v1/video/cameras/${camera.id}/ptz`;
  await chief.post(path, { action: 'home' });
  await expect(tile(page).getByText(/^Controlled by .?S\. Benali.?, \d+ s$/)).toBeVisible();
  before = await line(page);
  await right.hover();
  await page.mouse.down();
  await expect(tile(page).getByRole('alert')).toContainText('S. Benali');
  await page.mouse.up();
  await standsStill(page);
  await chief.post(path, { action: 'release' });
  await expect(tile(page).getByText(/^Controlled by/)).toHaveCount(0);

  // One record for each who took it, none for each move.
  const taken = await admin.audit('video.ptzTaken');
  expect(taken).toHaveLength(2);
  await tile(page).getByRole('button', { name: 'Move the camera' }).click();
  await expect(right).toHaveCount(0);
});
