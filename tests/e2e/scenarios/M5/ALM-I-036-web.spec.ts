/**
 * ALM-I-036 — A person with two tabs of the web client (UIO §9.2): an alarm comes up in both, and closed or opened in one it goes in the other.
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
  node = await startNode({ seed: 'm2-site.json' });
  browser = await launchChromium();
});

test.afterEach(async () => {
  await browser?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const card = (page: Page, door: string) => page.getByTestId('alarm-popup').filter({ hasText: door });

test('ALM-I-036 a card that is closed or opened in one tab goes in the other', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await admin.device('door-0004');
  const heldOpen = (...doors: string[]) =>
    admin.setSimulatorSettings('Simulator', {
      scenario: JSON.stringify({
        loop: false,
        steps: doors.map((device) => ({ at: 'PT1S', device, set: { 'doorPosition.position': 'heldOpen' } })),
      }),
    });
  const rules =
    await admin.get<({ id: string; key: string; display: Record<string, unknown> } & Record<string, unknown>)[]>(
      '/api/v1/alarm-rules',
    );
  const { id, version: _version, ...content } = rules.find((rule) => rule.key === 'std.ac.door.heldOpen')!;
  await admin.publish('It comes up', [
    {
      ref: { type: 'alarms.rule', id },
      operation: 'update',
      // Below the band that opens the details by itself (UIO §9).
      content: { ...content, priority: 400, display: { ...content.display, popup: true } },
    },
  ]);

  const context = await browser.newContext({ locale: 'en-US' });
  const first = await context.newPage();
  await first.goto(`${node.url}/app/web/`);
  await signInOnWeb(first, adminLogin, adminPassword);
  const second = await context.newPage();
  await second.goto(`${node.url}/app/web/`);
  for (const tab of [first, second]) {
    await expect(tab.getByTestId('alarm-console')).toBeVisible({ timeout: 30_000 });
  }

  await heldOpen('door-0002', 'door-0004');
  for (const tab of [first, second]) {
    await expect(card(tab, 'Door 0002')).toHaveCount(1, { timeout: 30_000 });
    await expect(card(tab, 'Door 0004')).toHaveCount(1, { timeout: 15_000 });
  }

  await card(first, 'Door 0002')
    .getByRole('button', { name: /^Close: / })
    .click();
  for (const tab of [first, second]) {
    await expect(card(tab, 'Door 0002')).toHaveCount(0);
    await expect(card(tab, 'Door 0004')).toHaveCount(1);
  }

  await card(second, 'Door 0004').getByRole('button', { name: 'Open the alarm' }).click();
  await expect(second.getByTestId('alarm-details')).toBeVisible();
  await expect(card(first, 'Door 0004')).toHaveCount(0);
  await expect(first.getByTestId('alarm-details')).toHaveCount(0);
});
