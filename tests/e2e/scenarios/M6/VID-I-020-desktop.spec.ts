/**
 * VID-I-020 (spec VID §8): the player on the page of a camera, against the real go2rtc and the simulator. It shows pictures by WebRTC,
 * and by MSE when WebRTC does not get through; the node has no viewer any more when the tab is closed, the right is lost or the person
 * signs out. Pictures are counted: "connected" does not say that any are shown.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  openDevice,
  openLocation,
  reportFailure,
  startNode,
  videoSettings,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const viewer = { login: 'viewer', password: 'E2e-Camera-Quay-7!' };
const rights = ['operate.devices.view', 'video.live'];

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

const picture = (page: Page) => page.locator('[data-player="playing"] video');
const pictures = (page: Page) =>
  picture(page).evaluate((video: HTMLVideoElement) => video.getVideoPlaybackQuality().totalVideoFrames);

/** Ten more pictures than now, over the way that is expected. */
async function showsPictures(page: Page, transport: 'webrtc' | 'mse'): Promise<void> {
  await expect(picture(page)).toHaveAttribute('data-transport', transport, { timeout: 20_000 });
  const before = await pictures(page);
  await expect.poll(() => pictures(page), { message: 'pictures go on' }).toBeGreaterThan(before + 10);
  expect(await picture(page).evaluate((video: HTMLVideoElement) => video.videoWidth)).toBe(320);
}

test('VID-I-020 the player shows a camera by WebRTC and by MSE, and its stream ends with it', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await admin.post('/api/v1/users', { ...viewer, displayName: viewer.login });
  await admin.grant(viewer.login, rights);
  const viewers = async () =>
    (await admin.get<{ items: { viewers: number }[] }>('/api/v1/video/gateways')).items.map((g) => g.viewers);
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(viewer.login, viewer.password);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Camera 0001');

  // Step 1: WebRTC.
  const video = page.getByRole('tab', { name: 'Video', exact: true });
  await video.click();
  await showsPictures(page, 'webrtc');
  await expect.poll(viewers).toEqual([1]);

  // Step 2: another tab: the player is gone, and so is the viewer at the node.
  await page.getByRole('tab', { name: 'Overview' }).click();
  await expect.poll(viewers).toEqual([0]);

  // Step 3: WebRTC finds no way (it may only use a relay, and there is none): MSE after its 5 s.
  await page.evaluate(() => {
    const Real = window.RTCPeerConnection;
    window.RTCPeerConnection = class extends Real {
      constructor() {
        super({ iceTransportPolicy: 'relay' });
      }
    };
  });
  await video.click();
  await showsPictures(page, 'mse');
  await expect.poll(viewers).toEqual([1]);

  // Step 4: the right goes: no picture, and no viewer. The tab stays and says why.
  await admin.grant(viewer.login, ['operate.devices.view']);
  await expect(picture(page)).toHaveCount(0);
  await expect(page.getByText('You may not watch this camera any more.')).toBeVisible();
  await expect.poll(viewers).toEqual([0]);

  // Step 5: the right is back; the person signs out while the camera plays.
  await admin.grant(viewer.login, rights);
  await page.getByRole('button', { name: 'Try again' }).click();
  await showsPictures(page, 'mse');
  await page.getByRole('button', { name: 'User menu' }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await expect(page.locator('video')).toHaveCount(0);
  await expect.poll(viewers).toEqual([0]);
});
