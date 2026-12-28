/**
 * SYN-E-004 — an automation is started from its button on a plan (spec SYN §7.3): it asks first, the node decides, and
 * the card says that it runs, that it was not started because it runs already, or that it is switched off.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  node = await startNode({ seed: 'm1-basic.json' });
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

test('SYN-E-004 an automation is started from a plan', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const [robot, night, off, plan, layer] = Array.from({ length: 5 }, () => crypto.randomUUID()) as [
    string,
    string,
    string,
    string,
    string,
  ];
  await admin.publish('A user for the automations', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  const automation = (key: string, name: string, enabled: boolean) => ({
    key,
    name: { default: name },
    enabled,
    identity: robot,
    trigger: { kind: 'manual' },
    concurrency: { policy: 'skipIfRunning' },
    // Longer than the scenario: the second start comes while it runs.
    nodes: [{ id: 'hold', type: 'wait', duration: 'PT10M' }],
    edges: [],
  });
  const button = (id: string, text: string, x: number) => ({
    id: crypto.randomUUID(),
    type: 'automationButton',
    layer,
    automation: id,
    text: { en: text },
    x,
    y: 100,
  });
  await admin.publish('Two automations', [
    {
      ref: { type: 'automations.automation', id: night },
      operation: 'create',
      content: automation('night-mode', 'Night mode', true),
    },
    {
      ref: { type: 'automations.automation', id: off },
      operation: 'create',
      content: automation('old-mode', 'Old mode', false),
    },
  ]);
  await admin.publish('A plan with their buttons', [
    {
      ref: { type: 'synoptics.document', id: plan },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Desk' },
        canvas: { width: 600, height: 300 },
        layers: [{ id: layer, name: { en: 'Buttons' } }],
        elements: [button(night, 'Night', 50), button(off, 'Old', 300)],
      },
    },
  ]);

  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  await page.getByRole('button', { name: 'Synoptics' }).click();
  await page.getByRole('link', { name: 'Desk' }).click();
  const card = page.getByRole('dialog', { name: 'Element details' });
  const start = card.getByRole('button', { name: 'Start' });
  /** The list is written from the log of the runs, a moment after the run itself. */
  const runs = async () =>
    (await admin.get<{ items: { status: string }[] }>('/api/v1/automation-runs')).items.map((run) => run.status);

  // It asks, and nothing starts before the answer.
  await page.getByRole('button', { name: 'Night', exact: true }).click();
  await expect(card.getByRole('heading')).toContainText('Night mode');
  await expect(start).toBeEnabled();
  expect(await runs()).toEqual([]);
  await start.dblclick();
  await expect(card.getByRole('status')).toHaveText('Started.');
  await expect.poll(runs).toEqual(['running']);

  // Once more while it runs: the engine does not start it, and the card says why.
  await card.getByRole('button', { name: 'Close' }).click();
  await page.getByRole('button', { name: 'Night', exact: true }).click();
  await start.click();
  await expect(card.getByRole('status')).toContainText('It was not started.');
  await expect(card.getByRole('status')).toContainText('running already');
  // One of each: the double click before was one start.
  await expect.poll(runs).toEqual(['skipped', 'running']);

  await card.getByRole('button', { name: 'Close' }).click();
  await page.getByRole('button', { name: 'Old', exact: true }).click();
  await expect(card.getByRole('status')).toHaveText('This automation is switched off.');
  await expect(start).toHaveCount(0);
});
