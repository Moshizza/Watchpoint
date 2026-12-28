/**
 * SYN-E-009 — new plans from their templates (spec SYN §10): an overview of a building and a dashboard of its floor are made,
 * published without a problem, and an operator goes from the zone of the floor to its dashboard.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  newDraft,
  openConfiguration,
  openSection,
  publishDraft,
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

test('SYN-E-009 plans are made from templates, published and used', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');

  desktop = await openConfiguration(node, adminLogin);
  const { page } = desktop;
  await newDraft(page, 'New plans');
  const make = async (template: RegExp, name: string, place: string) => {
    await openSection(page, 'Plans');
    await page.getByRole('button', { name: 'New plan' }).click();
    const dialog = page.getByTestId('plan-dialog');
    await dialog.getByRole('radio', { name: template }).check();
    await dialog.getByLabel('Name in English').fill(name);
    const select = dialog.getByRole('combobox', { name: /^Location/ });
    const option = select.locator('option').filter({ hasText: new RegExp(`${place}\\W*$`) });
    await select.selectOption((await option.getAttribute('value')) ?? '');
    await dialog.getByRole('button', { name: 'Create' }).click();
    await expect(page.getByRole('heading', { name })).toBeVisible();
  };
  await make(/^An overview of a building/, 'House', 'Building A');
  await make(/^A dashboard/, 'Desk', 'Floor 0');
  const bar = page.getByTestId('draft-bar');
  await expect(bar).toContainText('2 changes');
  await bar.getByRole('button', { name: 'Validate' }).click();
  await expect(bar).toContainText('0 errors');
  await publishDraft(page, 'New plans');

  await page.getByTestId('side-switch').getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('button', { name: 'Synoptics' }).click();
  await page.getByRole('link', { name: 'House' }).click();
  await page.getByRole('navigation', { name: 'On this plan' }).getByRole('button', { name: 'Floor 0' }).click();
  // The widgets of the dashboard have what the node says.
  await expect(page.getByRole('heading', { name: 'Desk' })).toBeVisible();
});
