/**
 * AUT-I-023 — automations made in the editor, published and started (spec AUT §9): by the time, by the end of a command
 * and by another system that signs its request.
 */
import { createHmac } from 'node:crypto';
import { expect, test, type Locator, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  newDraft,
  openSection,
  publishDraft,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

interface Run {
  automationName: { default: string };
  trigger: string;
  status: string;
  message: string | null;
  messageLeftOut: boolean;
}

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  node = await startNode({ seed: 'm1-basic.json' });
});

test.afterEach(async () => {
  if (desktop !== undefined) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Opens a new automation, fills in what every one needs, and gives its form of the start. */
async function newAutomation(page: Page, key: string, name: string): Promise<Locator> {
  await openSection(page, 'Automations');
  await page.getByRole('button', { name: 'New automation' }).click();
  const general = page.getByTestId('automation-general');
  await general.getByRole('textbox', { name: 'Key' }).fill(key);
  await general.getByLabel('Default name').fill(name);
  await general.getByRole('checkbox', { name: 'Switched on' }).check();
  await page.getByRole('combobox', { name: 'Script user' }).selectOption({ label: 'Night robot' });
  return page.getByTestId('automation-trigger');
}

/** Ends the run with a message that has a placeholder, chosen from the list that is offered. */
async function endWith(page: Page, text: string, typed: string, name: string): Promise<void> {
  const steps = page.getByTestId('automation-steps');
  await steps.getByTestId('add-step').getByRole('combobox').selectOption('end');
  await steps.getByTestId('add-step').getByRole('button').click();
  const message = steps.getByRole('textbox', { name: 'Message in the log of the run' });
  await message.fill(text);
  await message.press('End');
  await message.pressSequentially(`{{${typed}`);
  await steps.getByRole('option', { name, exact: true }).click();
  await expect(message).toHaveValue(`${text}{{${name}}}`);
}

async function save(page: Page): Promise<void> {
  const stored = page.waitForResponse((r) => r.request().method() === 'PUT' && r.url().endsWith('/entries'));
  await page.getByRole('toolbar', { name: 'Editor actions' }).getByRole('button', { name: 'Save' }).click();
  expect((await stored).ok()).toBe(true);
}

test('AUT-I-023 automations made in the editor start by the time, by a command and by another system', async () => {
  test.setTimeout(300_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await admin.publish('A user for the automations', [
    {
      ref: { type: 'identity.user', id: crypto.randomUUID() },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  // An automation started by a command tells about its device: its user must be allowed to see it.
  await admin.grant('night-robot', ['operate.devices.view']);
  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await newDraft(page, 'Three starts');

  // By another system, with a value it sends.
  const hook = await newAutomation(page, 'called-from-outside', 'Called from outside');
  await hook.getByRole('combobox', { name: 'Started by' }).selectOption('webhook');
  await hook.getByRole('button', { name: 'Add a value' }).click();
  await hook.getByRole('textbox', { name: 'Name' }).fill('gate');
  await expect(page.getByTestId('webhook-secret')).toContainText('once the automation is published');
  await endWith(page, 'Gate ', 'gate', 'trigger.parameters.gate');
  await save(page);

  // By the end of a command.
  const command = await newAutomation(page, 'after-a-command', 'After a command');
  await command.getByRole('combobox', { name: 'Started by' }).selectOption('commandResult');
  await command.getByRole('checkbox', { name: /doorMode\.setMode/ }).check();
  await endWith(page, 'Command ', 'outcome', 'trigger.outcome');
  await save(page);

  // By the time: the minute after the next one at the site, so that the publish is over before.
  const at = new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/Paris', hour: '2-digit', minute: '2-digit' }).format(
    new Date(Date.now() + 120_000),
  );
  const time = await newAutomation(page, 'by-the-time', 'By the time');
  await time.getByRole('combobox', { name: 'Started by' }).selectOption('schedule');
  await time.getByLabel('Time', { exact: true }).fill(at);
  await endWith(page, 'Planned ', 'time', 'trigger.time');
  await save(page);
  await publishDraft(page, 'Three starts');

  /** The list is written from the log of the runs, a moment after the run itself. */
  const run = async (name: string) =>
    (await admin.get<{ items: Run[] }>('/api/v1/automation-runs')).items
      .filter((item) => item.automationName.default === name)
      .map(({ trigger, status, message, messageLeftOut }) => ({ trigger, status, message, messageLeftOut }));
  expect(await run('After a command')).toEqual([]);

  const door = (await admin.get<{ items: { id: string }[] }>('/api/v1/devices?type=ac.door&limit=1')).items[0];
  await admin.requestCommand(door?.id ?? '', 'doorMode.setMode', { mode: 'unlocked' });
  await expect
    .poll(() => run('After a command'), { timeout: 30_000 })
    .toEqual([{ trigger: 'commandResult', status: 'succeeded', message: 'Command succeeded', messageLeftOut: false }]);

  // The secret is made in the editor, and signs the request.
  await openSection(page, 'Automations');
  await page.getByRole('link', { name: 'Called from outside' }).click();
  const panel = page.getByTestId('webhook-secret');
  await panel.getByRole('button', { name: 'Make a new secret' }).click();
  await page.getByTestId('step-up-secret').fill(adminPassword);
  await page.getByRole('button', { name: 'Verify' }).click();
  const secret = (await panel.getByRole('status').locator('code').textContent()) ?? '';
  const path = (await panel.locator('code').first().textContent()) ?? '';
  const call = (key: string) => {
    const body = JSON.stringify({ gate: 'north', more: 'than is asked for' });
    const seconds = String(Math.floor(Date.now() / 1000));
    const signature = createHmac('sha256', key).update(`${seconds}.${body}`).digest('hex');
    return fetch(`${node.url}${path}`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-watchpoint-signature': `t=${seconds},v1=${signature}` },
      body,
    });
  };
  expect((await call('something else')).status).toBe(401);
  expect((await call(secret)).status).toBe(202);
  // What another system sent could be about a person: the history says that there was a message, not which (AUT §7.6).
  await expect
    .poll(() => run('Called from outside'), { timeout: 30_000 })
    .toEqual([{ trigger: 'webhook', status: 'succeeded', message: null, messageLeftOut: true }]);

  await expect
    .poll(() => run('By the time'), { timeout: 150_000 })
    .toEqual([
      {
        trigger: 'schedule',
        status: 'succeeded',
        message: expect.stringMatching(/^Planned \d{4}-\d\d-\d\dT/) as unknown,
        messageLeftOut: false,
      },
    ]);
});
