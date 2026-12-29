/**
 * AUT-I-028 — the steps with cameras (spec AUT §7.9, §9, §10): one is added in the editor and tested, the automation is published and
 * started, the camera comes up on the screen, and the picture is opened at the run.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  newDraft,
  openSection,
  publishDraft,
  reportFailure,
  startNode,
  videoSettings,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
});

test.afterEach(async () => {
  if (desktop !== undefined) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('AUT-I-028 an automation takes a picture and shows a camera, from the editor to the run', async () => {
  test.setTimeout(240_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const cameras = () => admin.get<{ items: { id: string }[] }>('/api/v1/devices?type=video.camera&limit=10');
  await expect.poll(async () => (await cameras()).items.length, { timeout: 30_000 }).toBe(2);
  const [robot, automation] = [crypto.randomUUID(), crypto.randomUUID()];
  await admin.publish('A user for the automation', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'film-robot', displayName: 'Film robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.grant('film-robot', ['operate.devices.view', 'video.live', 'automations.showOnScreens']);
  await admin.publish('The automation', [
    {
      ref: { type: 'automations.automation', id: automation },
      operation: 'create',
      content: {
        key: 'film',
        name: { default: 'Film it' },
        enabled: true,
        identity: robot,
        trigger: { kind: 'manual' },
        concurrency: { policy: 'parallel' },
        nodes: [
          { id: 'shot', type: 'snapshot', cameras: (await cameras()).items.map((camera) => camera.id) },
          { id: 'done', type: 'end', message: '{{steps.shot.taken}} pictures' },
        ],
        edges: [{ from: 'shot', to: 'done' }],
      },
    },
  ]);

  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;

  // Step 1: a step more, with a camera by name.
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await newDraft(page, 'Show it too');
  await openSection(page, 'Automations');
  await page.getByRole('link', { name: 'Film it', exact: true }).click();
  await page.getByTestId('add-step').getByRole('combobox').selectOption({ label: 'Show cameras on screens' });
  await page.getByTestId('add-step').getByRole('button').click();
  const form = page.getByTestId('step-showOnScreens').getByTestId('step-form');
  if (!(await form.isVisible())) {
    await page.getByTestId('step-showOnScreens').locator('button[aria-expanded="false"]').first().click();
  }
  await form.getByLabel('Cameras (at most 4)').fill('Camera 0001');
  await form.getByRole('button', { name: /Camera 0001/ }).click();
  const people = form.getByTestId('step-show-to');
  await people.getByRole('searchbox').fill('admin');
  await people.getByRole('button', { name: /admin/ }).first().click();
  await expect(people).not.toContainText('Choose who sees them.');
  await form.getByLabel('Text beside the cameras').fill('Look at the gate');

  // Step 2: the test says what would happen, and does nothing.
  const panel = page.getByTestId('automation-test');
  await panel.getByRole('button', { name: 'Test', exact: true }).click();
  const result = page.getByTestId('test-result');
  await expect(result).toContainText('Would take a picture with 2 cameras');
  await expect(result).toContainText(/Would show 1 camera \(.*Camera 0001.*\) for .?5 min.* with “.*Look at the gate/);
  expect((await admin.get<{ items: unknown[] }>('/api/v1/automation-runs')).items).toEqual([]);

  // Step 3: published and started.
  await page.getByRole('toolbar', { name: 'Editor actions' }).getByRole('button', { name: 'Save' }).click();
  await publishDraft(page, 'Shows it');
  await page.getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('navigation', { name: 'Navigator' }).getByRole('button', { name: 'Automations' }).click();
  const card = page.getByTestId('automation-start');
  await card.getByRole('button', { name: /^Start/ }).click();
  await card.getByRole('button', { name: 'Start', exact: true }).click();
  const newest = page.getByTestId('automation-run').first();
  await expect(newest).toContainText('2 pictures', { timeout: 30_000 });

  // Step 4: the camera comes up beside the work, plays, and is closed with the keyboard.
  const shown = page.getByTestId('automation-screen');
  await expect(shown).toContainText('Look at the gate');
  await expect(shown.locator('[data-player="playing"]')).toHaveCount(1, { timeout: 30_000 });
  const closing = shown.getByRole('button', { name: /^Close what the automation/ });
  await expect(closing).not.toBeFocused();
  await page.screenshot({ path: '/tmp/claude-0/s/511316919197/scratchpad/panel.png' }); // CAPTURE
  await closing.focus();
  await page.keyboard.press('Enter');
  await expect(shown).toHaveCount(0);

  // Step 5: the pictures at the run.
  await newest.getByRole('link').click();
  const shot = page.getByTestId('run-step').first();
  await expect(shot.getByTestId('timeline-file-name')).toHaveCount(2);
  await shot.getByTestId('timeline-file-show').first().click();
  const picture = shot.getByTestId('timeline-file-picture');
  await expect.poll(() => picture.evaluate((img: HTMLImageElement) => img.naturalWidth)).toBeGreaterThan(0);

  // What the service says of what is shown now, to those it is for.
  const { items } = await admin.get<{ items: { id: string }[] }>('/api/v1/automation-runs');
  const detail = await admin.get<{ steps: { number: number; step: string }[] }>(
    `/api/v1/automation-runs/${items[0]?.id}`,
  );
  const number = detail.steps.find((step) => step.step === 'showOnScreens')?.number;
  const screen = await admin.get<{ text: string; cameras: { name: string }[]; hidden: number }>(
    `/api/v1/automation-screens/${items[0]?.id}/${number}`,
  );
  (await import('node:fs')).writeFileSync('/tmp/claude-0/s/511316919197/scratchpad/cap-screen.json', JSON.stringify(screen)); // CAPTURE
  expect(screen).toMatchObject({ text: 'Look at the gate', cameras: [{ name: 'Camera 0001' }], hidden: 0 });
});
