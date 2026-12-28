/**
 * VID-I-021 (spec VID §8): the video wall in the desktop with two cameras of the simulator and the real go2rtc. Cameras are dragged from
 * the tree and from the search; the stream follows the size of the picture; what is not shown has no viewer at the node.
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

/** The tile shows this stream, and its pictures go on. */
async function shows(page: Page, number: number, profile: 'main' | 'sub'): Promise<void> {
  const player = tile(page, number).locator(`[data-player="playing"][data-profile="${profile}"] video`);
  await expect(player).toBeVisible({ timeout: 20_000 });
  const pictures = () => player.evaluate((v: HTMLVideoElement) => v.getVideoPlaybackQuality().totalVideoFrames);
  const before = await pictures();
  await expect.poll(pictures, { message: `pictures of tile ${number} go on` }).toBeGreaterThan(before + 5);
}

test('VID-I-021 cameras are dragged into tiles, the stream follows the size, and what is not shown ends', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const viewers = async () =>
    (await admin.get<{ items: { viewers: number }[] }>('/api/v1/video/gateways')).items.map((g) => g.viewers);
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);

  // Step 1: the wall is empty; a camera from the tree and one from the search.
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  await expect(tile(page, 4)).toBeVisible();
  await page
    .getByRole('button', { name: 'Servers', exact: true })
    .or(page.getByRole('tab', { name: 'Servers' }))
    .click();
  const tree = page.getByRole('tree');
  await tree
    .getByRole('treeitem', { name: /Simulator$/ })
    .first()
    .getByRole('button')
    .click();
  await tree
    .getByRole('treeitem', { name: /office/ })
    .getByRole('button')
    .click();
  await tree.getByRole('treeitem', { name: /Camera 0001/ }).dragTo(tile(page, 1));
  await shows(page, 1, 'sub');
  await page.getByRole('combobox', { name: 'Global search' }).fill('Camera 0002');
  await page.getByRole('option', { name: /Camera 0002/ }).dragTo(tile(page, 3));
  await shows(page, 3, 'sub');
  await expect.poll(viewers).toEqual([2]);

  // Step 2: zoomed in, a tile is worth the main stream.
  const picture = tile(page, 1).locator('video');
  await picture.hover();
  for (let turn = 0; turn < 5; turn++) {
    await page.mouse.wheel(0, -100);
  }
  await expect(tile(page, 1).getByTestId('mini-map')).toBeVisible();
  await shows(page, 1, 'main');
  await tile(page, 1).getByRole('button', { name: 'Whole picture' }).click();
  await shows(page, 1, 'sub');

  // Step 3: full screen, and back.
  await tile(page, 1).getByRole('button', { name: 'Full screen' }).click();
  await shows(page, 1, 'main');
  await tile(page, 1).getByRole('button', { name: 'Leave full screen' }).click();
  await shows(page, 1, 'sub');

  // Step 4: kept as a layout; one large tile shows the first camera only.
  await page.getByRole('button', { name: 'Save as…' }).click();
  await page.getByLabel('Name of the layout').fill('Quay');
  await page.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(page.getByLabel('Layout', { exact: true })).toContainText('Quay');
  await page.getByLabel('Tiles', { exact: true }).selectOption('1');
  await expect(tile(page, 2)).toHaveCount(0);
  await expect.poll(viewers).toEqual([1]);

  // Step 5: elsewhere nothing plays; back in the layout the cameras are there again.
  await page.getByRole('button', { name: 'Synoptics' }).click();
  await expect.poll(viewers).toEqual([0]);
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  await page.getByLabel('Layout', { exact: true }).selectOption({ label: 'Quay' });
  await page.getByLabel('Tiles', { exact: true }).selectOption('2x2');
  await expect(tile(page, 3).locator('[data-player="playing"]')).toBeVisible({ timeout: 20_000 });
  await expect.poll(viewers).toEqual([2]);
});
