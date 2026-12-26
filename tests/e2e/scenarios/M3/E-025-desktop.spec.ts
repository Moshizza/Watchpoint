/**
 * E-025 — Site maintenance mode (Architecture/tests/e2e-scenarios.md §4).
 * A configurator starts a maintenance of the whole site: operators are signed out and told why, the system goes on
 * working, and the operator's desktop is ready again by itself when it ends.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  m3Password,
  openConfiguration,
  openSection,
  prepareM3,
  reportFailure,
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

const reason = 'New firmware for the controllers';

/** The full page of an operator during the maintenance: who, why, until when. */
async function expectMessage(page: Page) {
  const message = page.getByTestId('maintenance-message');
  await expect(message.getByRole('heading', { name: 'Maintenance in progress' })).toBeVisible({ timeout: 15_000 });
  await expect(message).toContainText(/Started by \W*Configurator One/);
  await expect(message).toContainText(reason);
  // A time for people, not the text of the interface.
  await expect(message).toContainText(/Expected end: \W*\d{1,2}\/\d{1,2}\/\d{2}, \d{1,2}:\d{2}\W*[AP]M/);
}

test('E-025 site maintenance mode', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  const door = await admin.device('door-0001', 30_000, (await admin.locationNamed('Building A')).id);

  // Step 1: an operator at a desktop and on the web (web app: with T6.08); a configurator looks at what it would do.
  const operator = await launchDesktop();
  desktops.push(operator);
  await operator.addSite(node.url);
  await operator.signIn('op4', m3Password);
  const onWeb = await ApiDriver.signIn('op4', m3Password, node.url, 'web');
  await onWeb.get('/api/v1/locations');
  // The impact is about who is signed in.
  await ApiDriver.signIn('config2', m3Password);

  const configurator = await openConfiguration(node, 'config1');
  desktops.push(configurator);
  const { page } = configurator;
  await page.getByRole('button', { name: 'Maintenance', exact: true }).click();
  const dialog = page.getByTestId('maintenance-dialog');
  await expect(dialog.getByRole('radio', { name: 'Whole site' })).toBeChecked();
  await expect(dialog.getByRole('checkbox', { name: 'End automatically at the expected end' })).toBeChecked();
  await expect(dialog.getByLabel('Notifications')).toHaveValue('continue');
  await dialog.getByLabel('Reason').fill(reason);
  await dialog.getByRole('button', { name: 'Show impact' }).click();
  await expect(dialog.getByTestId('impact-sessions')).toContainText('2');
  await expect(dialog.getByTestId('impact-locked-out')).toContainText('Operator Four');
  const keeping = dialog.getByTestId('impact-keeping-access');
  await expect(keeping).toContainText('Configurator One');
  await expect(keeping).toContainText('Configurator Two');

  // Step 2: the start needs the confirmation. The operator is told, on the web the session is over; who started it goes on.
  const start = dialog.getByRole('button', { name: 'Start maintenance' });
  await expect(start).toBeDisabled();
  await dialog.getByRole('checkbox', { name: /I understand that/ }).check();
  await start.click();
  await expect(dialog).toHaveCount(0);
  const banner = page.getByTestId('maintenance-banner');
  await expect(banner).toContainText(reason);
  await expectMessage(operator.page);
  await expect(onWeb.get('/api/v1/locations')).rejects.toMatchObject({ status: 401 });

  // Step 3: no way in, neither on the web (web app: with T6.08) nor at the desktop.
  await expect(ApiDriver.signIn('op4', m3Password, node.url, 'web')).rejects.toMatchObject({
    code: 'maintenance.active',
    args: { startedBy: 'Configurator One', reason },
  });
  await operator.page.getByRole('button', { name: 'Sign in with another account' }).click();
  await operator.page.getByLabel('Login').fill('op4');
  await operator.page.getByLabel('Password', { exact: true }).fill(m3Password);
  await operator.page.getByRole('button', { name: 'Sign in' }).click();
  await expectMessage(operator.page);

  // Step 4: the site is still watched: a door forced now raises its alarm.
  const before = (await admin.alarms(door.id)).map((alarm) => alarm.count);
  await admin.restartSimulator('Simulator A');
  await expect
    .poll(async () => (await admin.alarms(door.id)).map((alarm) => alarm.count), { timeout: 20_000 })
    .not.toEqual(before);

  // Step 5: ended by hand (reminder and automatic end need a clock of their own: MNT tests). The operator's desktop
  // notices it without a click.
  await banner.getByRole('button', { name: 'End maintenance' }).click();
  await page
    .getByRole('alertdialog')
    .or(page.getByRole('dialog'))
    .getByRole('button', { name: 'End maintenance' })
    .click();
  await expect(banner).toHaveCount(0);
  await expect(operator.page.getByLabel('Login')).toBeVisible({ timeout: 45_000 });
  await operator.signIn('op4', m3Password);
  await expect(operator.page.getByRole('button', { name: 'User menu' })).toContainText('Operator Four');

  // Step 6: both are in the audit.
  const auditor = await openConfiguration(node, adminLogin);
  desktops.push(auditor);
  await openSection(auditor.page, 'Audit');
  for (const action of ['Maintenance started', 'Maintenance ended']) {
    await expect(auditor.page.getByTestId('audit-grid').getByRole('button', { name: action, exact: true })).toHaveCount(
      1,
    );
  }
});
