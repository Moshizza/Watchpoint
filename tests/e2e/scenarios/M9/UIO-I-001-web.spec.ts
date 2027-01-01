/**
 * The idle lock (spec UIO §4.2.1) in the web client with a real node: the tabs of one browser lock together, a tab that is loaded again
 * or opened later stays locked, and the password in one tab opens all, in the same session.
 */
import { expect, test, type Browser, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchChromium,
  signInOnWeb,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let browser: Browser;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm1-basic.json' });
  browser = await launchChromium();
});

test.afterEach(async () => {
  await browser?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const lock = (page: Page) => page.getByRole('dialog', { name: 'Session locked' });

test('UIO-I-001 the tabs of a browser lock together, stay locked when they are loaded again, and open together', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const { id } = await admin.user(adminLogin);
  await admin.patch(`/api/v1/users/${id}`, {
    sessionPolicy: { maxConcurrentSessions: 0, idleLockMinutes: 1, maxSessionLengthMinutes: 600 },
  });
  const context = await browser.newContext({ locale: 'en-US' });
  const first = await context.newPage();
  await first.goto(`${node.url}/app/web/`);
  await signInOnWeb(first, adminLogin, adminPassword);
  const second = await context.newPage();
  await second.goto(`${node.url}/app/web/`);
  for (const tab of [first, second]) {
    await expect(tab.getByRole('tree')).toBeVisible();
  }

  // Step 1: the clock of one tab goes on by two minutes, as after a sleep: both lock.
  await first.evaluate(() => {
    const now = Date.now.bind(Date);
    Date.now = () => now() + 120_000;
  });
  for (const tab of [first, second]) {
    await expect(lock(tab)).toBeVisible();
    await expect(tab.getByRole('tree')).toBeHidden();
  }

  // Step 2: neither loading the page again nor another tab opens anything.
  await first.reload();
  const third = await context.newPage();
  await third.goto(`${node.url}/app/web/alarms`);
  for (const tab of [first, third]) {
    await expect(lock(tab)).toBeVisible();
    await expect(tab.getByRole('tree')).toBeHidden();
  }

  // Step 3: the password in one tab opens all; no session was added.
  const sessions = async () => (await admin.get<{ items: unknown[] }>('/api/v1/sessions')).items.length;
  const before = await sessions();
  await third.getByLabel('Password', { exact: true }).fill(adminPassword);
  await third.getByRole('button', { name: 'Unlock' }).click();
  for (const tab of [first, second, third]) {
    await expect(lock(tab)).toHaveCount(0);
    await expect(tab.getByRole('tree')).toBeVisible();
  }
  expect(await sessions()).toBe(before);
});
