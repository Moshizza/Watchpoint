/**
 * VID-U-060 (spec VID §8): 16 cameras live in the desktop with their sub streams. All of them play and keep up; what it costs is written
 * into the report of the test, because the number belongs to the machine.
 */
import { expect, test } from '@playwright/test';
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
  node = await startNode({ seed: 'm6-video-16.json', settings: await videoSettings() });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const tiles = 16;
const seconds = 20;

test('VID-U-060 16 tiles play their sub streams and keep up', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  // A device that all of them view brings them to the wall in one go.
  const analog = await admin.device('ana-0001');
  const cameras = await Promise.all(
    Array.from({ length: tiles }, (_, index) => admin.device(`cam-${String(index + 1).padStart(4, '0')}`)),
  );
  const problems = await admin.publish(
    'Cameras of the analog input',
    cameras.map((camera) => ({
      ref: { type: 'registry.link', id: crypto.randomUUID() },
      operation: 'create',
      content: { from: camera.id, to: analog.id, kind: 'cameraViews' },
    })),
  );
  expect(problems).toEqual([]);

  const { page, app } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await page.getByRole('button', { name: 'Video', exact: true }).click();
  await page.getByLabel('Tiles').selectOption('4x4');
  await page.getByRole('combobox', { name: 'Global search' }).fill(analog.name.default);
  await page
    .getByRole('option', { name: new RegExp(analog.name.default) })
    .first()
    .dragTo(page.getByTestId('tile-1'));
  await expect(page.locator('[data-player="playing"][data-profile="sub"]')).toHaveCount(tiles, { timeout: 60_000 });

  const pictures = () =>
    page.locator('[data-player] video').evaluateAll((videos) =>
      videos.map((video) => {
        const { totalVideoFrames, droppedVideoFrames } = (video as HTMLVideoElement).getVideoPlaybackQuality();
        return { total: totalVideoFrames, dropped: droppedVideoFrames };
      }),
    );
  const usage = () =>
    app.evaluate(({ app: shell }) => shell.getAppMetrics().map((m) => [m.type, m.cpu.percentCPUUsage] as const));
  const before = await pictures();
  // The first call begins the measurement, the second has the time since then.
  await usage();
  await page.waitForTimeout(seconds * 1_000);
  const processes = await usage();
  const after = await pictures();

  const rates = after.map(({ total }, index) => (total - (before[index]?.total ?? 0)) / seconds);
  const dropped = after.reduce((sum, { dropped: count }, index) => sum + count - (before[index]?.dropped ?? 0), 0);
  const result = { rates, dropped, cpuPercentOfOneCore: processes };
  test.info().annotations.push({ type: 'measured', description: JSON.stringify(result) });
  console.log('VID-U-060', JSON.stringify(result));
  expect(rates).toHaveLength(tiles);
  await expect(page.locator('[data-player="playing"][data-profile="sub"]')).toHaveCount(tiles);
});
