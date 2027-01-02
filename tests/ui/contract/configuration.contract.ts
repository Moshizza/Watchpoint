import { expect, test, type Browser, type Page } from '@playwright/test';
import { adminLogin, adminPassword, ApiDriver, startNode, type RunningNode } from '../../e2e/harness/index.ts';
import { launchChromium, openDesktopUi, openSignInPage } from './support.ts';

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
  await page.getByRole('link', { name: /^Open .?HQ.?$/ }).click();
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

test('X-UIF-UIO-C-001 between the tabs and the draft bar only the page scrolls: both stay in sight, and nothing lies over it', async () => {
  const page = await openDesktopUi(browser, node.url);
  page.setDefaultTimeout(10_000);
  await page.setViewportSize({ width: 1280, height: 720 });
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill('Frame');
  await page.getByRole('button', { name: 'Create' }).click();
  await page.getByTestId('config-navigator').getByRole('link', { name: 'Devices', exact: true }).click();
  await page.getByRole('link', { name: 'Door 0002' }).first().click();
  const name = page.getByTestId('object-editor').getByLabel('Default name');
  await expect(name).toBeVisible();

  const area = page.getByTestId('page');
  const bar = page.getByTestId('draft-bar');
  const whole = { ratio: 1 };
  expect(await area.evaluate((element) => element.scrollHeight - element.clientHeight)).toBeGreaterThan(100);
  await area.evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  await expect(name).not.toBeInViewport();
  for (const part of [bar, page.getByRole('tablist', { name: 'Tabs', exact: true })]) {
    await expect(part).toBeInViewport(whole);
  }
  const [above, below] = await Promise.all([area.boundingBox(), bar.boundingBox()]);
  expect((above?.y ?? 0) + (above?.height ?? 0)).toBeLessThanOrEqual((below?.y ?? 0) + 0.5);
  await bar.getByRole('button', { name: 'Discard' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Discard' }).click();
  await expect(bar).toHaveCount(0);
  await page.close();
});

test('X-UIF-CFG-C-002 the look of the site is chosen and published, and the program changes for everybody', async () => {
  const page = await openDesktopUi(browser, node.url);
  page.setDefaultTimeout(10_000);
  const look = page.locator('html');
  await expect(look).toHaveAttribute('data-skin', 'dawn');
  const ground = () => page.getByTestId('app-shell').evaluate((element) => getComputedStyle(element).backgroundImage);
  const before = await ground();
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill('Look');
  await page.getByRole('button', { name: 'Create' }).click();
  await page.getByTestId('config-navigator').getByRole('link', { name: 'Appearance', exact: true }).click();
  const editor = page.getByTestId('object-editor');
  await editor.getByRole('radio', { name: 'Ocean' }).check();
  await expect(editor.getByTestId('skin-sample')).toHaveAttribute('data-skin', 'ocean');
  // A colour of the site's own; one that cannot be read on it is not saved, and another is offered.
  const side = (from: Page) => from.locator('html').evaluate((element) => element.style.getPropertyValue('--wp-side'));
  await editor.getByLabel('Side with the navigator', { exact: true }).fill('#f4f4f4');
  await expect(editor.getByRole('button', { name: 'Save' })).toBeDisabled();
  await expect(editor.getByTestId('refused-colours').getByRole('button')).toHaveCount(1);
  await editor.getByLabel('Side with the navigator', { exact: true }).fill('#101c2c');
  await expect(editor.getByTestId('refused-colours')).toHaveCount(0);
  await editor.getByRole('button', { name: 'Save' }).click();
  const bar = page.getByTestId('draft-bar');
  await expect(bar).toContainText('1 change');
  await expect(bar).toContainText('0 errors');
  expect(await ground(), 'nothing changes before it is published').toBe(before);

  await bar.getByRole('button', { name: 'Publish…' }).click();
  await page.getByRole('button', { name: 'Publish', exact: true }).click();
  await expect(page.getByTestId('publish-result')).toContainText('Published as version');
  // Without a reload, and sooner than the client looks by itself.
  await expect(look).toHaveAttribute('data-skin', 'ocean');
  await expect(look).toHaveAttribute('data-theme', 'dark');
  expect(await ground()).not.toBe(before);
  expect(await side(page)).toBe('#101c2c');
  // On a narrow window too, where the navigator lies over the page.
  await page.keyboard.press('Escape');
  const size = page.viewportSize() ?? { width: 1280, height: 720 };
  await page.setViewportSize({ width: 900, height: 720 });
  await page.getByRole('button', { name: 'Open or close the navigator' }).click();
  const drawer = page.getByTestId('app-shell-navigator');
  expect(await drawer.evaluate((element) => getComputedStyle(element).backgroundColor)).toBe('rgb(16, 28, 44)');
  await page.setViewportSize(size);

  // Somebody who has not signed in yet.
  const other = await openSignInPage(browser, node.url);
  await expect(other.locator('html')).toHaveAttribute('data-skin', 'ocean');
  await expect.poll(() => side(other)).toBe('#101c2c');
  await other.close();
  await page.close();
});

test('X-UIF-UIO-C-002 the first click after a search for recipients counts, with a choice and without one', async () => {
  const page = await openDesktopUi(browser, node.url);
  page.setDefaultTimeout(10_000);
  // Room for the whole form: where it scrolls, the browser itself holds in place what is looked at.
  await page.setViewportSize({ width: 1280, height: 2400 });
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await page.getByTestId('config-navigator').getByRole('link', { name: 'Licence', exact: true }).click();
  const warnings = page.getByTestId('licence-warnings');
  const recipients = warnings.getByTestId('warning-recipients');
  const search = recipients.getByRole('searchbox');
  const entry = recipients.getByRole('button', { name: /^admin/i });
  const daily = warnings.getByRole('checkbox', { name: /^Every day/ });
  // A mouse that is pressed, and let go where it was: only what has not moved in between is clicked.
  const click = async () => {
    const box = await daily.boundingBox();
    await page.mouse.move((box?.x ?? 0) + (box?.width ?? 0) / 2, (box?.y ?? 0) + (box?.height ?? 0) / 2);
    await page.mouse.down();
    await expect(entry).toHaveCount(0);
    await page.mouse.up();
  };
  const before = await daily.isChecked();

  await search.click();
  await expect(entry).toBeVisible();
  await click();
  expect(await daily.isChecked(), 'left without a choice').toBe(!before);

  await search.fill('admin');
  await entry.click();
  await expect(recipients.getByRole('button', { name: /^Remove/ })).toHaveCount(1);
  await click();
  expect(await daily.isChecked(), 'after a choice').toBe(before);
  await page.close();
});

test('X-UIF-IRT-C-001 a connection is deleted on its page with its devices, in Arabic and with little room', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const { id } = await admin.connection('Simulator');
  await expect.poll(async () => (await admin.devices()).length, { timeout: 30_000 }).toBeGreaterThan(0);

  const page = await openDesktopUi(browser, node.url);
  page.setDefaultTimeout(10_000);
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await page.getByTestId('config-navigator').getByRole('link', { name: 'Integrations', exact: true }).click();
  await page.getByRole('link', { name: 'Simulator' }).first().click();
  await page.getByRole('button', { name: 'User menu' }).click();
  await page.getByRole('dialog').getByRole('combobox').first().selectOption('ar');
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  await page.locator('button[aria-haspopup=dialog][aria-expanded=true]').click();

  await page.getByRole('button', { name: 'حذف', exact: true }).click();
  const dialog = page.getByTestId('confirm-dialog');
  await expect(dialog.getByTestId('deletion-devices')).toContainText(/\d+/);
  await page.setViewportSize({ width: 700, height: 800 });
  const box = await dialog.boundingBox();
  expect(Math.abs((box?.x ?? 0) + (box?.width ?? 0) / 2 - 350), 'the dialog is in the middle').toBeLessThan(2);

  await dialog.getByRole('checkbox').check();
  await dialog.getByTestId('dialog-confirm').click();
  // It leads back to the list, and nothing is left.
  await expect(page.getByRole('heading', { name: 'الاتصالات' })).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole('link', { name: 'Simulator' })).toHaveCount(0);
  expect((await admin.connections()).map((connection) => connection.id)).not.toContain(id);
  expect(await admin.devices()).toEqual([]);
  await page.close();
});
