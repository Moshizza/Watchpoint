import { expect, test, type Browser } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  deadline,
  startNode,
  type RunningNode,
} from '../../e2e/harness/index.ts';
import { launchChromium, openDesktopUi } from './support.ts';

// Integration matrix §3, X-UIO-ALM-C-001 and -002: the operation UI's alarm console in a browser, on the real API and live hub
// of a node (no FakeLiveHub): the desktop UI bundle the node serves, with a stand-in for the shell's bridge (DSK §3),
// shows a simulator alarm and acknowledges it.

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

test('X-UIO-ALM-C-001 the alarm console shows a simulator alarm and acknowledges it on the real API', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const playSeed = await admin.quietSimulator('Simulator');
  const door = await admin.device('door-0001');

  const page = await openDesktopUi(browser, node.url);
  const console_ = page.getByTestId('alarm-console');
  await expect(console_).toBeVisible({ timeout: 30_000 });
  const rows = console_.getByTestId('alarm-row').filter({ hasText: 'Door 0001' });
  await expect(rows).toHaveCount(0);

  // m2-site's timeline forces door-0001 at +20 s: std.ac.door.forced, raised by ALM, pushed by the `alarms` topic.
  const zero = await playSeed();
  await expect(rows).toHaveCount(1, { timeout: deadline(zero.notAfter + 20_000, 5_000) });
  const [alarm] = (await admin.alarms(door.id)).filter((a) => a.ruleKey === 'std.ac.door.forced');
  expect(alarm, 'forced alarm of door-0001').toBeDefined();
  const row = rows.first();
  await expect(row).toHaveAttribute('data-alarm', alarm!.id);
  await expect(row).toHaveAttribute('data-state', 'active');

  // Acknowledged from the details: through the REST API, back to the row through the topic.
  const details = page.getByTestId('alarm-details');
  // A High alarm's details may open by themselves (rule display): otherwise the operator opens them from the row (UIO §8).
  await details.waitFor({ state: 'visible', timeout: 5_000 }).catch(() => undefined);
  if (!(await details.isVisible()) || (await details.getAttribute('data-alarm', { timeout: 1_000 })) !== alarm!.id) {
    await row.getByTestId('alarm-open').click();
  }
  await expect(details).toHaveAttribute('data-alarm', alarm!.id);
  await details.getByTestId('details-acknowledge').click();
  await expect(row).toHaveAttribute('data-state', 'acknowledged');
  const acknowledged = (await admin.alarm(alarm!.id)).alarm;
  expect(acknowledged.state).toBe('acknowledged');
  expect(acknowledged.acknowledgedBy).toBe((await admin.user(adminLogin)).id);
  await page.close();
});

test('X-UIO-ALM-C-002 a key that is held down is one press for a real browser too', async () => {
  const page = await openDesktopUi(browser, node.url);
  const filter = page.getByTestId('alarm-filter-open');
  await filter.focus();
  // The second one is a repetition: it would close the filters again.
  await page.keyboard.down('Enter');
  await page.keyboard.down('Enter');
  await page.keyboard.up('Enter');
  await expect(page.getByTestId('alarm-filter-category')).toBeVisible();
  await page.close();
});
