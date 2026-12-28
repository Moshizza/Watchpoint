/**
 * VID-I-022 (spec VID §8): two cameras view an analog input. Its alarm opens in the desktop and shows both live; one plays its recording
 * from 10 s before the alarm and goes back to live. The panel of the device shows them too.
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

test('VID-I-022 an alarm shows the cameras of its device, live and from 10 s before it', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const analog = await admin.device('ana-0001');
  const cameras = [await admin.device('cam-0001'), await admin.device('cam-0002')];
  const problems = await admin.publish(
    'Cameras of the analog input',
    cameras.map((camera) => ({
      ref: { type: 'registry.link', id: crypto.randomUUID() },
      operation: 'create',
      content: { from: camera.id, to: analog.id, kind: 'cameraViews' },
    })),
  );
  expect(problems).toEqual([]);
  await admin.raw('POST', '/api/v1/alarm-rules', {
    body: {
      id: crypto.randomUUID(),
      key: 'e2e.linked.video',
      name: { default: 'Analog high', translations: {} },
      enabled: true,
      scope: { devices: [analog.id], types: ['generic.analog-input'], system: false },
      trigger: { type: 'state', condition: 'device.measurement.value > 30' },
      priority: 150,
      startDelay: 'PT0S',
      endDelay: 'PT0S',
      lifecycle: {
        acknowledgeRequired: true,
        reportRequired: false,
        autoCloseWhenResolvedAndAcknowledged: true,
        allowCloseWhileActive: false,
        repeat: 'counter',
        maxShelve: null,
      },
      actions: [],
      escalation: [],
      version: 0,
    },
  });
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await expect(page.getByTestId('alarm-console')).toBeVisible({ timeout: 30_000 });

  // Step 1: the alarm opens by itself; its cameras play, each when it is on the screen.
  const steps = [{ at: 'PT2S', device: 'ana-0001', set: { 'measurement.value': 35 } }];
  await admin.setSimulatorSettings('Simulator', { failures: [], scenario: JSON.stringify({ steps }) });
  const linked = page.getByTestId('linked-video');
  const first = linked.getByRole('listitem').filter({ hasText: 'Camera 0001' });
  const second = linked.getByRole('listitem').filter({ hasText: 'Camera 0002' });
  const playing = '[data-player="playing"]';
  for (const camera of [second, first]) {
    await camera.scrollIntoViewIfNeeded({ timeout: 40_000 });
    await expect(camera.locator(playing)).toBeVisible({ timeout: 20_000 });
  }
  const [alarm] = await admin.alarms(analog.id);
  const raisedAt = Date.parse(alarm?.raisedAt ?? '');

  // Step 2: one plays its recording from 10 s before the alarm; the other stays live.
  await first.getByRole('button', { name: /From 10 s before the alarm: .*Camera 0001/ }).click();
  const recording = linked.locator('[data-player="playing"][data-profile="recording"]');
  await expect(recording).toHaveCount(1, { timeout: 20_000 });
  const pictures = () =>
    recording.locator('video').evaluate((v: HTMLVideoElement) => v.getVideoPlaybackQuality().totalVideoFrames);
  const before = await pictures();
  await expect.poll(pictures).toBeGreaterThan(before + 5);
  await expect(recording.locator('figcaption')).toContainText('Recording, ');
  await expect(second.locator('[data-profile="recording"]')).toHaveCount(0);

  // Step 3: back to live.
  await first.getByRole('button', { name: /Back to live: .*Camera 0001/ }).click();
  await expect(recording).toHaveCount(0);
  await expect(first.locator(playing)).toBeVisible({ timeout: 20_000 });

  // The audit says what was seen: from 10 s before the alarm.
  const seen = () => admin.audit<{ details: { from: string; to: string } }>('video.playbackViewed');
  await expect.poll(async () => (await seen()).some(({ details }) => details.to > details.from)).toBe(true);
  expect(Math.min(...(await seen()).map(({ details }) => Date.parse(details.from)))).toBe(raisedAt - 10_000);

  // Step 4: the panel of the device shows them too, with nothing to go back to.
  await page.getByRole('button', { name: 'Close details' }).click();
  await page.getByRole('grid').getByRole('link', { name: 'Analog 0001' }).click();
  const panel = page.getByTestId('app-shell-context-panel').getByTestId('linked-video');
  await expect(panel.locator(playing).first()).toBeVisible({ timeout: 20_000 });
  await expect(panel.getByRole('button', { name: /10 s before/ })).toHaveCount(0);
});
