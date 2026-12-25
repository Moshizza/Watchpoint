/**
 * E-024 — Connection wizard with discovery and import (Architecture/tests/e2e-scenarios.md §4).
 * A configurator connects one more system, looks at what it has, and takes one controller of it over through a draft.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  newDraft,
  openConfiguration,
  openDevice,
  openLocation,
  openSection,
  prepareM3,
  publishDraft,
  reportFailure,
  scrollTo,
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

test('E-024 connection wizard with discovery and import', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);

  const buildingC = await admin.locationNamed('Building C');

  // Step 1: the system and its settings; the test says what was checked.
  const configurator = await openConfiguration(node, 'config1');
  desktops.push(configurator);
  const { page } = configurator;
  await newDraft(page, 'New building system');
  await openSection(page, 'Integrations');
  await page.getByRole('link', { name: 'New connection' }).click();
  const next = () => page.getByRole('button', { name: 'Next', exact: true }).click();
  await page
    .getByTestId('connector-choices')
    .getByRole('button', { name: /Simulator/ })
    .click();
  await next();
  const settings = page.getByTestId('settings-form');
  await settings.getByLabel('Profile').selectOption('custom');
  for (const [field, value] of [
    ['Doors', '12'],
    ['Inputs', '40'],
    ['Outputs', '40'],
    ['Seed', '9'],
  ] as const) {
    await settings.getByLabel(field, { exact: true }).fill(value);
  }
  await next();
  await page.getByRole('button', { name: 'Test the connection' }).click();
  await expect(page.getByTestId('test-result')).toHaveAttribute('data-outcome', 'passed');
  for (const step of ['reachability', 'authentication', 'version']) {
    await expect(page.getByTestId(`test-${step}`)).toContainText('Passed');
  }
  await next();

  // Step 2: its place. Created and started, it is asked for its devices; nothing is imported by itself.
  const placement = page.getByTestId('wizard-placement');
  await placement.getByRole('textbox').first().fill('Simulator D');
  await placement.getByRole('combobox', { name: 'Default location' }).selectOption({ label: 'HQ › Building C' });
  await expect(placement.getByRole('checkbox', { name: 'Import new devices automatically' })).not.toBeChecked();
  await page.getByRole('button', { name: 'Create and start' }).click();
  const review = page.getByTestId('discovery-review');
  await expect(review.getByTestId('review-count')).toContainText(/of \W*118\W* selected/, { timeout: 30_000 });
  const known = new Set((await admin.devices()).map((device) => device.id));

  // Step 3: one controller with everything below it, marked with a tag, goes into a draft that is then published.
  await review.getByRole('button', { name: 'Select none' }).click();
  const controller = review.getByRole('checkbox', { name: /^Select \W*Controller 01/ });
  await scrollTo(page, review.getByTestId('data-grid'), controller, 'the controller in the list');
  await controller.check();
  await expect(review.getByTestId('review-count')).toContainText(/^\W*24\W* of \W*118\W* selected/);
  await review.getByRole('checkbox', { name: 'New', exact: true }).check();
  await review.getByRole('button', { name: 'Set the tags' }).click();
  await review.getByRole('button', { name: /^Add \W*24\W* devices to the draft/ }).click();
  await expect(review.getByTestId('draft-summary')).toContainText(/24\W* of \W*24\W* devices are in the draft/);
  expect((await admin.devices()).length).toBe(known.size);
  await publishDraft(page, 'Doors of the new system');
  const added = (await admin.devices()).filter((device) => !known.has(device.id));
  expect(added).toHaveLength(24);
  expect(new Set(added.map((device) => device.locationId))).toEqual(new Set([buildingC.id]));

  // Step 4: they are on the operation side with their states. What was left out is not.
  const door = added.find((device) => device.nativeId === 'door-0012');
  expect(door).toBeDefined();
  expect((await admin.get<{ tags: string[] }>(`/api/v1/devices/${door!.id}`)).tags).toHaveLength(1);
  const overall = async () => (await admin.state(door!.id)).overall;
  await expect.poll(overall, { timeout: 15_000 }).toBe('normal');
  const operator = await launchDesktop();
  desktops.push(operator);
  await operator.addSite(node.url);
  await operator.signIn(adminLogin, adminPassword);
  const { page: console } = operator;
  await console.getByRole('radio', { name: 'Operation' }).click();
  await openLocation(console, ['HQ', 'Building C']);
  // Simulator C has eight doors there: the ones after them came with the new system.
  await openDevice(console, 'Door 0012');
  const position = console.getByRole('region', { name: 'Door position' });
  await expect(position).toContainText('Closed');
  await expect(position.getByTestId('stale-marker')).toHaveCount(0);

  // Step 5: stopped, nobody knows how its devices are: the last values stay, marked as not current.
  await page.getByRole('link', { name: 'Finish' }).click();
  await page.getByRole('button', { name: 'Stop', exact: true }).click();
  await expect(page.getByTestId('connection-status')).toContainText('Stopped');
  await expect.poll(overall, { timeout: 15_000 }).toBe('unknown');
  await expect(console.getByRole('main')).toContainText('Server unavailable');
  await expect(position).toContainText('Closed');
  await expect(position.getByTestId('stale-marker')).toBeVisible();
});
