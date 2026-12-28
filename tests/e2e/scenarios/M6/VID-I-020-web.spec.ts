/**
 * VID-I-020 (spec VID §8, WEB §5) in the web client: the finished bundle as the node serves it, in the browser of the run, against the real go2rtc and
 * the simulator. The player shows pictures by WebRTC and by MSE under the page's policy, and the node has no viewer any more when the
 * tab of the browser is closed, the right is lost or the person signs out.
 */
import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchWebBrowser,
  signInOnWeb,
  startNode,
  videoSettings,
  type RunningNode,
} from '../../harness/index.ts';

const viewer = { login: 'viewer', password: 'E2e-Camera-Quay-7!' };
const rights = ['operate.devices.view', 'video.live'];

let node: RunningNode;
let browser: Browser;
let context: BrowserContext;
let problems: string[];

test.beforeEach(async () => {
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
  browser = await launchWebBrowser();
  context = await browser.newContext({ locale: 'en-US', ignoreHTTPSErrors: true });
  problems = [];
  // What the page's policy (CSP) refuses is an error on the console, and nothing else says it.
  context.on('console', (message) => {
    if (message.type() === 'error' && message.text().includes('Content Security Policy')) {
      problems.push(message.text());
    }
  });
  context.on('weberror', (error) => problems.push(String(error.error())));
});

test.afterEach(async () => {
  await browser?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const picture = (page: Page) => page.locator('[data-player="playing"] video');
const pictures = (page: Page) =>
  picture(page).evaluate((video: HTMLVideoElement) => video.getVideoPlaybackQuality().totalVideoFrames);

/** What the player is at, what it says, and whether this browser can take H.264 at all: a failure then names its cause. */
const player = (page: Page) =>
  page.evaluate(() => {
    const figure = document.querySelector<HTMLElement>('[data-player]');
    return {
      state: figure?.dataset['player'],
      transport: figure?.querySelector('video')?.dataset['transport'],
      says: figure?.textContent,
      h264: {
        webrtc: RTCRtpReceiver.getCapabilities('video')?.codecs.some((codec) => codec.mimeType === 'video/H264'),
        mse: 'MediaSource' in window && MediaSource.isTypeSupported('video/mp4; codecs="avc1.42E01E"'),
      },
    };
  });

/** Ten more pictures than now, over the way that is expected. */
async function showsPictures(page: Page, transport: 'webrtc' | 'mse'): Promise<void> {
  await expect
    .poll(
      async () => {
        const now = await player(page);
        return now.state === 'playing' ? now.transport : JSON.stringify(now);
      },
      { message: 'the player shows pictures', timeout: 20_000 },
    )
    .toBe(transport);
  const before = await pictures(page);
  await expect.poll(() => pictures(page), { message: 'pictures go on' }).toBeGreaterThan(before + 10);
  expect(await picture(page).evaluate((video: HTMLVideoElement) => video.videoWidth)).toBe(320);
}

test('VID-I-020 the player in the web client: WebRTC, MSE, and its stream ends with it', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await admin.post('/api/v1/users', { ...viewer, displayName: viewer.login });
  await admin.grant(viewer.login, rights);
  const camera = await admin.device('cam-0001');
  const viewers = async () =>
    (await admin.get<{ items: { viewers: number }[] }>('/api/v1/video/gateways')).items.map((g) => g.viewers);
  const open = async () => {
    const page = await context.newPage();
    await page.goto(`${node.webUrl}/app/web/devices/${camera.id}`);
    return page;
  };
  const openVideo = async (page: Page) => {
    await expect(page.locator('header [data-status="connected"]')).toBeVisible();
    await page.getByRole('tab', { name: 'Video', exact: true }).click();
  };

  // Step 1: WebRTC; the tab of the browser is closed.
  let page = await open();
  await signInOnWeb(page, viewer.login, viewer.password);
  await openVideo(page);
  // The Firefox of Playwright comes without the part for H.264 by WebRTC, which a real Firefox loads after its start: there the player must
  // find the other way by itself. A browser that has it, and every other one, shows the pictures by WebRTC.
  const without = process.env['E2E_BROWSER'] === 'firefox' && (await player(page)).h264.webrtc !== true;
  await showsPictures(page, without ? 'mse' : 'webrtc');
  await expect.poll(viewers).toEqual([1]);
  await page.close();
  await expect.poll(viewers).toEqual([0]);

  // Step 2: WebRTC finds no way (it may only use a relay, and there is none): MSE after its 5 s.
  page = await open();
  await page.evaluate(() => {
    const Real = window.RTCPeerConnection;
    window.RTCPeerConnection = class extends Real {
      constructor() {
        super({ iceTransportPolicy: 'relay' });
      }
    };
  });
  await openVideo(page);
  await showsPictures(page, 'mse');
  await expect.poll(viewers).toEqual([1]);

  // Step 3: the right goes: no picture, and no viewer.
  await admin.grant(viewer.login, ['operate.devices.view']);
  await expect(picture(page)).toHaveCount(0);
  await expect(page.getByText('You may not watch this camera any more.')).toBeVisible();
  await expect.poll(viewers).toEqual([0]);

  // Step 4: the right is back; the person signs out while the camera plays.
  await admin.grant(viewer.login, rights);
  await page.getByRole('button', { name: 'Try again' }).click();
  await showsPictures(page, 'mse');
  await page.getByRole('button', { name: 'User menu' }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await expect(page.locator('video')).toHaveCount(0);
  await expect.poll(viewers).toEqual([0]);
  expect(problems).toEqual([]);
});
