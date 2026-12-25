import { expect, test, type Browser } from '@playwright/test';
import { adminLogin, adminPassword, ApiDriver, startNode, type RunningNode } from '../../e2e/harness/index.ts';
import { launchChromium, openDesktopUi } from './support.ts';

// Integration matrix §3, X-UIF-CFG-C-001: the draft flow of the configuration side in a browser, on the real API: the
// desktop UI bundle with the headers the node serves it with. An editor that needs what the page's
// Content-Security-Policy forbids fails here; jsdom, where the component tests run, has no such policy.

let node: RunningNode;
let browser: Browser;

test.beforeAll(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  browser = await launchChromium();
});

test.afterAll(async () => {
  try {
    await browser?.close();
    expect((await node?.unexpectedErrors()) ?? [], 'node logged unexpected errors').toEqual([]);
  } finally {
    await node?.dispose();
  }
});

test('X-UIF-CFG-C-001 a draft is created, a device edited in it, compared and published', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');
  const nameNow = async () => (await admin.api.request('GET', `/api/v1/devices/${door.id}`)) as { displayName: string };

  const page = await openDesktopUi(browser, node.url);
  page.setDefaultTimeout(10_000);
  const failures: string[] = [];
  page.on('pageerror', (error) => failures.push(error.message));
  page.on('response', (response) => {
    if (response.status() >= 400) {
      failures.push(`${response.status()} ${response.request().method()} ${new URL(response.url()).pathname}`);
    }
  });
  await page.getByRole('radio', { name: 'Configuration' }).click();

  // Without a draft: a location is read through its module, and the editor takes a soft lock (CFG §9).
  const navigator = page.getByTestId('config-navigator');
  await navigator.getByRole('link', { name: 'Locations', exact: true }).click();
  const locked = page.waitForResponse((response) => response.url().includes('/config/locks/registry.location/'));
  await page.getByTestId('locations-tree').getByRole('button', { name: 'HQ', exact: true }).click();
  await page.locator('a[href*="/config/locations/"]').first().click();
  expect((await locked).ok(), 'soft lock of the location').toBe(true);
  await expect(page.getByTestId('object-editor').getByLabel('Default name')).not.toHaveValue('');

  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill('Contract');
  await page.getByRole('button', { name: 'Create' }).click();
  const bar = page.getByTestId('draft-bar');
  await expect(bar).toContainText('No changes');

  await navigator.getByRole('link', { name: 'Devices', exact: true }).click();
  await page.getByRole('link', { name: 'Door 0001' }).first().click();
  const editor = page.getByTestId('object-editor');
  const name = editor.getByLabel('Default name');
  await name.fill('Contract door');
  await editor.getByRole('button', { name: 'Save' }).click();
  await expect(bar).toContainText('1 change');
  expect((await nameNow()).displayName).not.toBe('Contract door');

  await bar.getByRole('button', { name: 'Diff' }).click();
  await expect(page.getByTestId('diff-entry')).toHaveCount(1);
  await expect(page.getByTestId('field-diff')).toContainText('Contract door');

  await bar.getByRole('button', { name: 'Publish…' }).click();
  await page.getByRole('button', { name: 'Publish', exact: true }).click();
  await expect(page.getByTestId('publish-result')).toContainText('Published as version');
  await expect.poll(async () => (await nameNow()).displayName).toBe('Contract door');
  expect(failures).toEqual([]);
  await page.close();
});
