/**
 * E-001 — First start and sign-in from the desktop app (Architecture/tests/e2e-scenarios.md §2), with
 * DSK-U-020 (the desktop shell end to end: add a profile, sign in, explorer visible; written with T1.24).
 */
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  launchDesktop,
  startNode,
  untranslatedKeys,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  // Step 1: compose stack (global set-up) and node with seed m1-basic; startNode waits for /health/ready (60 s).
  node = await startNode({ seed: 'm1-basic.json' });
  // Step 2: the shell with an empty profile store.
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-001 first start and sign-in from the desktop app (DSK-U-020)', async () => {
  const { page } = desktop;
  await expect(page).toHaveURL('app://local/profiles.html');

  // Step 3: add the Development site; the node UI is served by the node itself.
  await desktop.addSite(node.url);
  await expect(page.getByTestId('site-name')).toHaveText(/E2E Site/, { timeout: 30_000 });
  await expect
    .poll(() => desktop.app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0]?.getTitle()))
    .toContain('DEVELOPMENT');

  // Step 4: sign in → explorer, location tree HQ → Building A → Floor 0.
  await desktop.signIn(adminLogin, adminPassword);
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeHidden();
  await expect(page.getByText('Explorer', { exact: true })).toBeVisible();
  const tree = page.getByRole('tree').first();
  await expect(tree.getByRole('treeitem', { name: /HQ/ })).toBeVisible();
  await expandTo(page, ['HQ', 'Building A']);
  await expect(tree.getByRole('treeitem', { name: /Floor 0/ })).toBeVisible();

  // The node page got the node bridge only; the shell API stays on app://local pages (DSK §6).
  expect(await page.evaluate(() => typeof (window as { watchpointShell?: unknown }).watchpointShell)).toBe('undefined');
  expect(await page.evaluate(() => typeof (window as { watchpointDesktop?: unknown }).watchpointDesktop)).toBe(
    'object',
  );

  // Step 5: Arabic → mirrored layout (navigator on the right), Arabic texts, no untranslated keys.
  await page.getByRole('button', { name: 'User menu' }).click();
  await page.getByLabel('Language').selectOption('ar');
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  await expect(page.locator('html')).toHaveAttribute('lang', /^ar/);
  const box = await tree.boundingBox();
  const width = page.viewportSize()?.width ?? (await page.evaluate(() => window.innerWidth));
  expect(box, 'navigator tree visible').not.toBeNull();
  expect(box!.x + box!.width / 2, 'navigator on the right').toBeGreaterThan(width / 2);
  await expect(page.getByRole('button', { name: 'قائمة المستخدم' })).toBeVisible();
  expect(await untranslatedKeys(page)).toEqual([]);

  // Step 6: sign out → sign-in page; no refresh token left in the vault. The menu is still open from step 5.
  const userMenu = page.getByRole('button', { name: 'قائمة المستخدم' });
  if ((await userMenu.getAttribute('aria-expanded')) !== 'true') {
    await userMenu.click();
  }
  await page.getByRole('menuitem', { name: 'تسجيل الخروج' }).click();
  await expect(page.getByRole('heading', { name: 'تسجيل الدخول' })).toBeVisible();
  expect(await vaultEntries(desktop.userData)).toEqual({});
});

test('DSK-U-020 trust prompt for a site CA, then sign in', async () => {
  // Needs a node on HTTPS with its own site CA and `GET /api/v1/system/ca` (SEC §7), not implemented yet:
  // enable once the harness can start such a node (tracked in DSK §4.1).
  test.fixme(true, 'node /system/ca (SEC §7) not implemented yet');
  const { page } = desktop;
  await page.getByLabel('Node address').fill(node.url);
  await page.getByRole('button', { name: 'Add' }).click();
  await expect(page).toHaveURL('app://local/trust.html');
  await expect(page.getByTestId('fingerprint')).toHaveText(/^([0-9A-F]{4} ){15}[0-9A-F]{4}$/);
  await page.getByRole('button', { name: 'The fingerprints match: trust' }).click();
  await desktop.signIn(adminLogin, adminPassword);
  await expect(page.getByRole('tree').first()).toBeVisible();
});

/** Expands tree items by name, in order, with their expand button (NavTree). */
async function expandTo(page: Desktop['page'], names: readonly string[]): Promise<void> {
  for (const name of names) {
    const item = page.getByRole('treeitem', { name: new RegExp(name) }).first();
    if ((await item.getAttribute('aria-expanded')) === 'false') {
      await item.getByRole('button').first().click();
    }
    await expect(item).toHaveAttribute('aria-expanded', 'true');
  }
}

/** Entries of `userData/tokens.bin` (DSK §7); none when the file does not exist (no secure storage). */
async function vaultEntries(userData: string): Promise<Record<string, string>> {
  try {
    const file = JSON.parse(await readFile(join(userData, 'tokens.bin'), 'utf8')) as {
      entries: Record<string, string>;
    };
    return file.entries;
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') {
      return {};
    }
    throw error;
  }
}
