/**
 * VID-I-023 (spec VID §8): two cameras on the wall go back 30 s, play in step at another speed, pause and jump on the time line. The
 * audit has one record for each jump, for the time that was asked for.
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

const tile = (page: Page, number: number) => page.getByTestId(`tile-${number}`);
const recording = (page: Page, number: number) =>
  tile(page, number).locator('[data-player="playing"][data-profile="recording"]');

/** The tile plays its recording, and the pictures go on. */
async function plays(page: Page, number: number): Promise<void> {
  const video = recording(page, number).locator('video');
  await expect(video).toBeVisible({ timeout: 20_000 });
  const pictures = () => video.evaluate((v: HTMLVideoElement) => v.getVideoPlaybackQuality().totalVideoFrames);
  const before = await pictures();
  await expect.poll(pictures, { message: `pictures of tile ${number} go on` }).toBeGreaterThan(before + 5);
}

test('VID-I-023 recordings on the wall: again from 30 s ago, in step, another speed, pause, a jump on the line', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const started = async () =>
    (await admin.audit<{ details: { from: string; speed: string } }>('video.playbackStarted')).map(({ details }) => ({
      from: Date.parse(details.from),
      speed: Number(details.speed),
    }));
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  for (const [number, name] of [
    [1, 'Camera 0001'],
    [2, 'Camera 0002'],
  ] as const) {
    await page.getByRole('combobox', { name: 'Global search' }).fill(name);
    await page.getByRole('option', { name: new RegExp(name) }).dragTo(tile(page, number));
    await expect(tile(page, number).locator('[data-player="playing"]')).toBeVisible({ timeout: 20_000 });
  }

  // Step 1: again from 30 s ago.
  for (const number of [1, 2]) {
    await tile(page, number).hover();
    await tile(page, number).getByRole('button', { name: 'Again from 30 s ago' }).click();
    await plays(page, number);
  }
  const bar = page.getByTestId('playback');
  await expect(bar.getByTestId('timeline-recording').first()).toBeVisible();
  await expect.poll(async () => (await started()).length).toBe(2);
  expect(Math.abs(((await started())[0]?.from ?? 0) - (Date.now() - 30_000))).toBeLessThan(60_000);

  // Step 2: in step and twice as fast: both are asked for the same moment.
  await bar.getByRole('checkbox', { name: /in step/ }).check();
  await plays(page, 1);
  await bar.getByLabel('Speed').selectOption('2');
  await plays(page, 1);
  await plays(page, 2);
  await expect.poll(async () => (await started()).filter(({ speed }) => speed === 2).length).toBeGreaterThanOrEqual(2);
  const fast = (await started()).filter(({ speed }) => speed === 2).map(({ from }) => from);
  expect(fast.some((from, index) => fast.indexOf(from) !== index)).toBe(true);

  // Step 3: paused, the pictures stay and nobody watches at the node.
  const viewers = async () =>
    (await admin.get<{ items: { viewers: number }[] }>('/api/v1/video/gateways')).items.map((g) => g.viewers);
  await bar.getByRole('button', { name: 'Pause' }).click();
  await expect.poll(viewers).toEqual([0]);
  const drawn = await tile(page, 1)
    .getByTestId('paused-picture')
    .evaluate((canvas: HTMLCanvasElement) => {
      const { data } = canvas.getContext('2d')?.getImageData(0, 0, canvas.width, canvas.height) ?? { data: [] };
      return Array.from(data).some((value, index) => index % 4 !== 3 && value > 40);
    });
  expect(drawn).toBe(true);
  await bar.getByRole('button', { name: 'Play' }).click();
  await plays(page, 1);
  await plays(page, 2);

  // Step 4: a jump on the line, asked for when it is let go: a record for each tile, not for the way.
  const before = (await started()).length;
  const line = bar.getByRole('slider');
  const box = (await line.boundingBox()) ?? { x: 0, y: 0, width: 0, height: 0 };
  const [from, to] = await Promise.all(
    ['aria-valuemin', 'aria-valuemax'].map(async (name) => Number(await line.getAttribute(name)) * 1000),
  );
  await page.mouse.move(box.x + box.width * 0.6, box.y + 40);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width * 0.5, box.y + 40, { steps: 10 });
  expect((await started()).length).toBe(before);
  await page.mouse.up();
  await plays(page, 1);
  await plays(page, 2);
  const middle = ((from ?? 0) + (to ?? 0)) / 2;
  const jumps = async () => (await started()).filter(({ from: at }) => Math.abs(at - middle) < 10_000).length;
  await expect.poll(jumps).toBe(2);

  // Step 5: back to live, together.
  await bar.getByRole('button', { name: 'Back to live' }).click();
  await expect(bar).toHaveCount(0);
  await expect(tile(page, 1).locator('[data-player="playing"][data-profile="sub"]')).toBeVisible({ timeout: 20_000 });
});
