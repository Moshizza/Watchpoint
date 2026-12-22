import { chromium, expect, test, type Browser } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  deadline,
  startNode,
  unexpectedM2Errors,
  type RunningNode,
} from '../../e2e/harness/index.ts';

// Integration matrix §3, X-UIO-ALM-C-001: the operation UI's alarm console in a browser, on the real API and live hub
// of a node (no FakeLiveHub): the desktop UI bundle the node serves, with a stand-in for the shell's bridge (DSK §3),
// shows a simulator alarm and acknowledges it.

let node: RunningNode;
let browser: Browser;

test.beforeAll(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  // A Chromium of the runner (CI: the preinstalled Chrome), or the one `UI_CONTRACT_CHROMIUM` names.
  const executablePath = process.env['UI_CONTRACT_CHROMIUM'];
  browser = await chromium.launch(executablePath ? { executablePath } : process.env['CI'] ? { channel: 'chrome' } : {});
});

test.afterAll(async () => {
  try {
    await browser?.close();
    expect(node ? await unexpectedM2Errors(node) : [], 'node logged unexpected errors').toEqual([]);
  } finally {
    await node?.dispose();
  }
});

/**
 * The shell's preload bridge (apps/desktop/src/shared/bridge.ts) as a browser page has it in a test: no vault, one
 * main window, never the sound leader, no workstation certificate. Everything else the page does goes to the node.
 */
function shellBridge() {
  const none = () => Promise.resolve();
  (globalThis as Record<string, unknown>)['watchpointDesktop'] = {
    getInfo: () =>
      Promise.resolve({
        shellVersion: 'ui-contract',
        platform: 'linux',
        profileId: 'ui-contract',
        clientInstanceId: '6f0e6c3a-0d7c-4d3e-9c55-2b1f4a9e7d10',
        tokensPersistent: false,
      }),
    tokens: { load: () => Promise.resolve(undefined), save: none },
    failover: none,
    openExternal: none,
    windows: { open: none, restore: none, bringToFront: none, kind: () => 'main' },
    notify: none,
    sound: { isLeader: () => Promise.resolve(false), onLeaderChange: () => () => undefined },
    onNavigate: () => () => undefined,
    workstation: {
      status: () => Promise.resolve({ state: 'notEnrolled' }),
      enroll: () => Promise.resolve({ state: 'unavailable', error: 'unavailable' }),
      signIn: () => Promise.resolve({ status: 503 }),
    },
  };
}

test('X-UIO-ALM-C-001 the alarm console shows a simulator alarm and acknowledges it on the real API', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');

  const page = await browser.newPage();
  await page.addInitScript(shellBridge);
  await page.goto(`${node.url}/app/desktop/`);
  const heading = page.getByRole('heading', { name: 'Sign in' });
  await expect(heading).toBeVisible({ timeout: 30_000 });
  await page.getByLabel('Login').fill(adminLogin);
  await page.getByLabel('Password', { exact: true }).fill(adminPassword);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(heading).toBeHidden({ timeout: 15_000 });
  const console_ = page.getByTestId('alarm-console');
  await expect(console_).toBeVisible({ timeout: 30_000 });
  const rows = console_.getByTestId('alarm-row').filter({ hasText: 'Door 0001' });
  await expect(rows).toHaveCount(0);

  // m2-site's timeline forces door-0001 at +20 s: std.ac.door.forced, raised by ALM, pushed by the `alarms` topic.
  const zero = await admin.restartSimulator('Simulator');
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
