/**
 * E-021 — Rights reduced while connected (Architecture/tests/e2e-scenarios.md §4).
 * `op4` watches the whole site. A configurator takes everything but Building A away: what `op4` has open follows at
 * once, the API refuses, and with the right given back Building B is there again, without signing in anew.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  m3Password,
  openConfiguration,
  openDevice,
  openLocation,
  openSection,
  prepareM3,
  reportFailure,
  showDevice,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  node = await startNode({ seed: 'm3-site.json' });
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

test('E-021 rights reduced while connected', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  await admin.grant('op4', ['operate.devices.view', 'alarms.view']);
  const buildingB = await admin.locationNamed('Building B');
  const door = await admin.device('door-0012', 30_000, buildingB.id);
  await expect.poll(async () => (await admin.alarms(door.id)).length, { timeout: 45_000 }).toBe(1);

  const configurator = await openConfiguration(node, 'config1');
  desktops.push(configurator);
  await openSection(configurator.page, 'Users');
  await configurator.page.getByRole('link', { name: 'Operator Four' }).click();
  await configurator.page.getByRole('tab', { name: 'Rights' }).click();

  // Step 1: op4 has a door of Building B, the list of Building B and the alarms open; they follow what happens.
  const operator = await launchDesktop();
  desktops.push(operator);
  await operator.addSite(node.url);
  await operator.signIn('op4', m3Password);
  const { page } = operator;
  const tree = page.getByRole('tree').first();
  const tabs = page.getByRole('tablist').first().getByRole('tab');
  await openLocation(page, ['HQ', 'Building B']);
  await openDevice(page, 'Door 0012');
  const position = page.getByRole('region', { name: 'Door position' });
  await expect(position).toContainText('Forced');
  await admin.requestCommand(door.id, 'openable.open');
  await expect(position).not.toContainText('Forced');
  await page.getByRole('button', { name: 'New tab' }).click();
  await openLocation(page, ['HQ', 'Building B']);
  const row = await showDevice(page, 'Door 0012');
  const alarms = page.getByTestId('alarm-row');
  await expect(alarms.filter({ hasText: 'Door 0012' })).toHaveCount(1);
  await expect(alarms.filter({ hasText: 'Door 0001' })).toHaveCount(1);

  // Step 2: Building A only, for the devices and then for the alarms. What is open follows within 2 s.
  await scopeTo(configurator.page, 'View devices', 'HQ › Building A');
  await expect(row).toHaveCount(0, { timeout: 2_000 });
  await scopeTo(configurator.page, 'View alarms', 'HQ › Building A');
  await expect(alarms.filter({ hasText: 'Door 0012' })).toHaveCount(0, { timeout: 2_000 });
  await expect(alarms.filter({ hasText: 'Door 0001' })).toHaveCount(1);
  await expect(tree.getByRole('treeitem', { name: /Building [BC]/ })).toHaveCount(0);
  await tabs.first().click();
  await expect(page.getByRole('heading', { name: 'Device not found' })).toBeVisible();

  // Step 3: the API does not even say that there is such a door (REG §11).
  const op4 = await ApiDriver.signIn('op4', m3Password);
  await expect(op4.get(`/api/v1/devices/${door.id}`)).rejects.toMatchObject({
    status: 404,
    code: 'registry.device.not_found',
  });

  // Step 4: given back, Building B is there again in the same session.
  await scopeTo(configurator.page, 'View devices', undefined);
  await scopeTo(configurator.page, 'View alarms', undefined);
  await expect(tree.getByRole('treeitem', { name: /Building B/ })).toBeVisible();
  await expect(page.getByRole('heading', { level: 1, name: 'Door 0012' })).toBeVisible();
  await expect(alarms.filter({ hasText: 'Door 0012' })).toHaveCount(1);
  await tabs.last().click();
  await showDevice(page, 'Door 0012');
});

/** Changes the scope of one permission of the open user: everything, or one location. Saved at once (no draft). */
async function scopeTo(page: Page, permission: string, location: string | undefined): Promise<void> {
  await page.getByRole('button', { name: new RegExp(`Edit \\W*${permission}`) }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('checkbox', { name: 'Everything' }).setChecked(location === undefined);
  if (location !== undefined) {
    await dialog.getByLabel('Locations').selectOption({ label: location });
  }
  await dialog.getByRole('button', { name: 'Apply' }).click();
  await expect(dialog).toHaveCount(0);
}
