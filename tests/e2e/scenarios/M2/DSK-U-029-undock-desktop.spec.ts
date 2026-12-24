/**
 * DSK-U-029 (spec DSK §9, UIO §7): undock the alarm console into a second shell window — the panel window opens on
 * the same node and profile, shows the console without the shell's chrome, shares the session, and closing it leaves
 * the main window alone.
 */
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  launchDesktop,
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
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const windowCount = () => desktop.app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().length);

test('DSK-U-029 undock the alarm console into a second window', async () => {
  const { app, page: main } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await expect(main.getByTestId('alarm-console')).toBeVisible();

  const opened = app.waitForEvent('window');
  await main.getByTestId('alarm-undock').click();
  const panel = await opened;

  // Same node and profile, panel kind, console route in the fragment (DSK §9).
  await expect(panel).toHaveURL(new RegExp(`^${node.url}/app/desktop/\\?profile=[0-9a-f-]+&window=panel#/alarms$`));
  // The session is shared through the vault: no sign-in page; the console alone, no shell chrome.
  await expect(panel.getByTestId('panel-frame')).toBeVisible();
  await expect(panel.getByTestId('alarm-console')).toBeVisible();
  await expect(panel.getByRole('tree')).toHaveCount(0);
  await expect(panel.getByTestId('alarm-undock')).toHaveCount(0);
  expect(await windowCount()).toBe(2);

  // The layout is saved per profile and user, so the panel comes back at the next start.
  await expect
    .poll(async () => JSON.parse(await readFile(join(desktop.userData, 'windows.json'), 'utf8')))
    .toMatchObject({
      version: 1,
      layouts: expect.any(Object) as unknown,
    });

  // Closing the panel leaves the main window open and signed in.
  await panel.close();
  await expect.poll(windowCount).toBe(1);
  await expect(main.getByRole('tree')).toBeVisible();
});
