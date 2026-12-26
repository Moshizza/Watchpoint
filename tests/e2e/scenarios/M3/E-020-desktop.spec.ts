/**
 * E-020 — Template rights copied to a group (Architecture/tests/e2e-scenarios.md §4).
 * `tpl-operator-a` may operate Building A, doors only with a reason. A configurator copies its rights to the group
 * "Night shift"; `op1` of that group then sees and operates Building A alone, until the copy is undone.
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
  sendCommandFromPage,
  startNode,
  type Command,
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

interface Grants {
  grants: { permission: string }[];
}

test('E-020 template rights copied to a group', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const { template } = await prepareM3(admin);
  const [buildingA, buildingB] = [await admin.locationNamed('Building A'), await admin.locationNamed('Building B')];
  const door = await admin.device('door-0002', 30_000, buildingA.id);
  const otherDoor = await admin.device('door-0012', 30_000, buildingB.id);
  const shift = await Promise.all(['op1', 'op2', 'op3'].map((login) => admin.user(login)));
  const grantsOf = async (id: string) => (await admin.get<Grants>(`/api/v1/users/${id}/grants`)).grants.length;

  // Step 1: from the template to the group, replacing, places as they are. Nothing is written yet.
  const configurator = await openConfiguration(node, 'config1');
  desktops.push(configurator);
  const { page } = configurator;
  await openSection(page, 'Rights copy');
  const wizard = page.getByTestId('rights-copy-wizard');
  const next = () => wizard.getByRole('button', { name: 'Next', exact: true }).click();
  await wizard.getByLabel('Source user').selectOption(template);
  await next();
  await wizard.getByRole('checkbox', { name: /Night shift\W* \(3 members\)/ }).check();
  await expect(wizard.getByTestId('target-count')).toHaveText('No user and 1 group (3 members)');
  await next();
  await wizard.getByRole('radio', { name: 'Replace' }).check();
  await next();
  await expect(wizard.getByTestId('scope-translation')).toContainText('Building A');
  await wizard.getByRole('button', { name: 'Preview', exact: true }).click();
  const preview = wizard.getByTestId('copy-preview');
  await expect(preview.getByTestId('preview-totals')).toHaveText(
    /^3 users change: \W*12\W* added, \W*0\W* removed, \W*0\W* changed\.$/,
  );
  await expect(preview.getByTestId('warnings')).toHaveCount(0);
  await expect(preview.locator('[data-testid^="target-"]')).toHaveCount(3);
  for (const user of shift) {
    await expect(preview.getByTestId(`target-${user.id}`)).toContainText(
      /4\W* added, \W*0\W* removed, \W*0\W* changed/,
    );
    expect(await grantsOf(user.id)).toBe(0);
  }

  // Step 2: applied with a reason. The operation is in the history, the three follow the template.
  await next();
  await wizard.getByLabel('Reason').fill('Night shift watches Building A');
  await wizard.getByRole('button', { name: 'Apply the copy' }).click();
  await expect(page.getByTestId('copy-result')).toContainText('The rights of 3 users were copied.');
  await openSection(page, 'Users');
  for (const user of shift) {
    await expect(page.getByTestId(`drift-${user.id}`)).toHaveAttribute('data-status', 'InSync');
    await expect(page.getByTestId(`drift-${user.id}`)).toContainText('In sync');
  }

  // Step 3: op1 sees Building A and nothing else.
  const operator = await launchDesktop();
  desktops.push(operator);
  await operator.addSite(node.url);
  await operator.signIn('op1', m3Password);
  const { page: console } = operator;
  const tree = console.getByRole('tree').first();
  await openLocation(console, ['HQ', 'Building A']);
  await expect(tree.getByRole('treeitem', { name: /Building [BC]/ })).toHaveCount(0);
  await expectSearch(console, 'Door 0002', /Door 0002/);
  await expectSearch(console, 'Door 0012', 'No results');

  // Step 4: a door of Building A opens, with a reason only.
  await openDevice(console, 'Door 0002');
  await console.getByRole('tab', { name: 'Commands' }).click();
  const open = console.getByTestId('command-openable.open');
  await expect(open.getByTestId('command-button')).toBeEnabled({ timeout: 15_000 });
  await sendCommandFromPage(console, open, { confirm: false });
  const dialog = console.getByTestId('confirm-dialog');
  await expect(dialog).toContainText('Reason');
  await expect(dialog.getByTestId('dialog-confirm')).toBeDisabled();
  await dialog.getByTestId('command-reason').fill('Delivery');
  await dialog.getByTestId('dialog-confirm').click();
  await expect(open.getByTestId('command-status').last()).toHaveAttribute('data-state', 'verified', {
    timeout: 10_000,
  });
  const [command] = (
    await admin.get<{ items: (Command & { reason: string | null })[] }>(`/api/v1/commands?device=${door.id}`)
  ).items;
  expect(command).toMatchObject({ command: 'openable.open', state: 'verified', reason: 'Delivery' });

  // Step 5: the interface alone does not protect Building B.
  const op1 = await ApiDriver.signIn('op1', m3Password);
  await expect(op1.requestCommand(otherDoor.id, 'openable.open', {}, { reason: 'Delivery' })).rejects.toMatchObject({
    status: 403,
    code: 'common.forbidden',
  });

  // Step 6: a forced door in Building B alarms op4, not op1.
  const op4 = await ApiDriver.signIn('op4', m3Password);
  await expect.poll(async () => (await op4.alarms(otherDoor.id)).length, { timeout: 15_000 }).toBe(1);
  const rows = console.getByTestId('alarm-row');
  await expect(rows.filter({ hasText: 'Door 0001' })).toHaveCount(1);
  await expect(rows.filter({ hasText: 'Door 0012' })).toHaveCount(0);
  expect(await op1.alarms(otherDoor.id)).toEqual([]);

  // Step 7: undone. The three have nothing left, and the open session of op1 follows.
  await openSection(page, 'Rights copy');
  await page.getByRole('tab', { name: 'History' }).click();
  const operation = page.getByTestId('rights-copy-history').locator('tr[data-testid^="operation-"]').first();
  await expect(operation).toContainText('Night shift watches Building A');
  await operation.getByRole('button', { name: 'Undo' }).click();
  await expect(page.getByTestId('rights-copy-history').getByTestId('undone')).toHaveCount(1);
  for (const user of shift) {
    expect(await grantsOf(user.id)).toBe(0);
  }
  await expect(tree.getByRole('treeitem')).toHaveCount(0);
});

/** Types into the search field of the bar and says what it finds. */
async function expectSearch(page: Page, text: string, found: string | RegExp): Promise<void> {
  const field = page.getByPlaceholder(/^Search devices and locations/);
  await field.fill(text);
  await expect(page.locator('#global-search-results')).toContainText(found);
  await field.press('Escape');
}
