/**
 * SYN-E-010 — the simulation of the plan editor (spec SYN §11): everything is in alarm there, nothing is written, and an operator
 * who looks at the same plan sees what is real.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  openConfiguration,
  openSection,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  node = await startNode({ seed: 'm1-basic.json' });
});

test.afterEach(async () => {
  for (const desktop of desktops) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** What is written on the drawing of a page; the last stage is the one shown. */
const texts = (page: Page) =>
  page.evaluate(() =>
    (window as unknown as { Konva: { stages: { find(s: string): { text(): string }[] }[] } }).Konva.stages
      .at(-1)
      ?.find('Text')
      .map((node) => node.text()),
  );

test('SYN-E-010 what is simulated in the editor stays there', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const [door, sensor] = await Promise.all(['door-0001', 'ana-0001'].map((id) => admin.device(id)));
  const [plan, layer] = [crypto.randomUUID(), crypto.randomUUID()];
  const element = (type: string, more: object) => ({ id: crypto.randomUUID(), type, layer, ...more });
  await admin.publish('A plan', [
    {
      ref: { type: 'synoptics.document', id: plan },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Hall' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: layer, name: { en: 'Devices' } }],
        elements: [
          element('device', { device: door!.id, x: 100, y: 100 }),
          element('value', { device: sensor!.id, property: 'measurement.value', x: 200, y: 80, w: 120, h: 40 }),
        ],
      },
    },
  ]);

  const viewer = await launchDesktop();
  desktops.push(viewer);
  await viewer.addSite(node.url);
  await viewer.signIn(adminLogin, adminPassword);
  await viewer.page.getByRole('button', { name: 'Synoptics' }).click();
  await viewer.page.getByRole('link', { name: 'Hall' }).click();
  await expect(viewer.page.getByRole('navigation', { name: 'On this plan' })).toBeVisible();

  // Without a draft: whoever may see the plan in the configuration may try it.
  const editor = await openConfiguration(node, adminLogin);
  desktops.push(editor);
  const { page } = editor;
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'Hall' }).click();
  await expect.poll(async () => (await texts(page))?.some((text) => /\d/.test(text)), { timeout: 30_000 }).toBe(true);
  const sent: string[] = [];
  page.on('request', (request) => {
    if (request.url().includes('/api/v1/synoptics') || request.url().includes('/drafts')) {
      if (request.method() !== 'GET') {
        sent.push(`${request.method()} ${request.url()}`);
      }
    }
  });
  await page.getByRole('button', { name: 'Simulation', exact: true }).click();
  await expect(page.getByText(/^SIMULATION/)).toBeVisible();
  const panel = page.getByTestId('simulation');
  await panel.getByRole('radio', { name: 'All in alarm' }).check();
  // The simulator has no device of a fire system.
  await expect(panel.getByRole('radio', { name: /^Fire/ })).toHaveCount(0);
  const list = page.getByRole('listbox', { name: /^Elements/ });
  await list.selectOption((await list.locator('option').nth(1).getAttribute('value')) ?? '');
  await panel.locator('input:not([type=radio])').first().fill('98.6');
  await expect.poll(async () => (await texts(page))?.some((text) => text.includes('98.6'))).toBe(true);
  // Nobody else hears of it.
  expect((await texts(viewer.page))?.some((text) => text.includes('98.6'))).toBe(false);
  await expect(viewer.page.getByText(/^SIMULATION/)).toHaveCount(0);
  expect(await admin.alarms(door!.id)).toEqual([]);
  expect(sent).toEqual([]);
  await page.getByRole('button', { name: 'Simulation', exact: true }).click();
  await expect(page.getByText(/^SIMULATION/)).toHaveCount(0);
  await expect.poll(async () => (await texts(page))?.some((text) => text.includes('98.6'))).toBe(false);
});
