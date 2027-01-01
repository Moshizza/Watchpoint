/**
 * The idle lock (spec UIO §4.2) with two windows of the real desktop and a real node: the time is the person's own, both windows lock
 * together, a page that is loaded again stays locked, and the password in one window opens both, in the same session.
 */
import { expect, test, type Page } from '@playwright/test';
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
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm1-basic.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const lock = (page: Page) => page.getByRole('dialog', { name: 'Session locked' });

test('UIO-I-001 two windows lock together, stay locked when they are loaded again, and open together', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const { id } = await admin.user(adminLogin);
  await admin.patch(`/api/v1/users/${id}`, {
    sessionPolicy: { maxConcurrentSessions: 0, idleLockMinutes: 1, maxSessionLengthMinutes: 600 },
  });
  const { app, page: main } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const opened = app.waitForEvent('window');
  await main.getByTestId('alarm-undock').click();
  const panel = await opened;
  await expect(panel.getByTestId('alarm-console')).toBeVisible();
  await expect(main.getByRole('tree')).toBeVisible();

  // Step 1: the clock of the main window goes on by two minutes, as after a sleep: both windows lock.
  await main.evaluate(() => {
    const now = Date.now.bind(Date);
    Date.now = () => now() + 120_000;
  });
  await expect(lock(main)).toBeVisible();
  await expect(lock(panel)).toBeVisible();
  await expect(main.getByRole('tree')).toBeHidden();
  await expect(panel.getByTestId('alarm-console')).toBeHidden();

  // Step 2: loading the page again opens nothing.
  await main.reload();
  await expect(lock(main)).toBeVisible();
  await expect(main.getByRole('tree')).toBeHidden();

  // Step 3: a wrong password is refused, the right one opens both windows; no session was added.
  const sessions = async () => (await admin.get<{ items: unknown[] }>('/api/v1/sessions')).items.length;
  const before = await sessions();
  await panel.getByLabel('Password', { exact: true }).fill('wrong-password');
  await panel.getByRole('button', { name: 'Unlock' }).click();
  await expect(panel.getByRole('alert')).toHaveText('The password was not accepted.');
  await panel.getByLabel('Password', { exact: true }).fill(adminPassword);
  await panel.getByRole('button', { name: 'Unlock' }).click();
  await expect(panel.getByTestId('alarm-console')).toBeVisible();
  await expect(main.getByRole('tree')).toBeVisible();
  await expect(lock(main)).toHaveCount(0);
  expect(await sessions()).toBe(before);
  // The answer to an unlock does not wait for the audit trail: a record is stored up to 50 ms after it (AUD §5).
  await expect
    .poll(async () => (await admin.audit<{ outcome: string }>('identity.unlock')).map((entry) => entry.outcome).sort())
    .toEqual(['failure', 'success']);
});
