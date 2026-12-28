/**
 * SYN-E-005 — what the plan editor offers comes from the node and works on the plan (spec SYN §9.1): a gauge of a reading, a
 * button with a command of the door and its parameter, and a button that starts an automation are made in the editor,
 * published, and used by an operator.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  newDraft,
  openConfiguration,
  openSection,
  publishDraft,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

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

/** Puts an element of a tool into the middle by key, and gives the dialog that asks what it needs. */
async function put(page: Page, tool: string) {
  await page.getByRole('toolbar', { name: 'Draw' }).getByRole('button', { name: tool, exact: true }).click();
  await page.keyboard.press('Enter');
  const dialog = page.getByTestId('add-dialog');
  await expect(dialog).toBeVisible();
  return {
    dialog,
    async device(name: string, label = 'Device') {
      await dialog.getByLabel(label, { exact: true }).fill(name);
      await dialog.getByRole('button', { name, exact: true }).click();
    },
    async add() {
      await dialog.getByRole('button', { name: 'Add', exact: true }).click();
      await expect(dialog).toBeHidden();
    },
  };
}

test('SYN-E-005 buttons and data of devices are made in the editor and used on the plan', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');
  const analog = await admin.device('ana-0001');
  const { displayName: sensor } = await admin.get<{ displayName: string }>(`/api/v1/devices/${analog.id}`);
  const [robot, automation, plan, layer] = Array.from({ length: 4 }, () => crypto.randomUUID()) as [
    string,
    string,
    string,
    string,
  ];
  await admin.publish('A user for the automation', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.publish('An automation and an empty plan', [
    {
      ref: { type: 'automations.automation', id: automation },
      operation: 'create',
      content: {
        key: 'night-mode',
        name: { default: 'Night mode' },
        identity: robot,
        trigger: { kind: 'manual' },
        concurrency: { policy: 'parallel' },
        nodes: [{ id: 'hold', type: 'wait', duration: 'PT10M' }],
        edges: [],
      },
    },
    {
      ref: { type: 'synoptics.document', id: plan },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Desk' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: layer, name: { en: 'Devices' } }],
        elements: [{ id: crypto.randomUUID(), type: 'device', layer, device: door.id, x: 100, y: 100 }],
      },
    },
  ]);

  desktop = await openConfiguration(node, adminLogin);
  const { page } = desktop;
  await newDraft(page, 'Buttons');
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'Desk' }).click();
  await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');

  // The properties, commands and automations are those the node has.
  const gauge = await put(page, 'Device data');
  await gauge.dialog.getByLabel('Shown as').selectOption('gauge');
  await gauge.device(sensor);
  await gauge.dialog.getByLabel('Property').selectOption('measurement.value');
  await gauge.add();

  const command = await put(page, 'Command button');
  await command.device('Door 0001');
  await command.dialog.getByRole('combobox', { name: 'Command' }).selectOption('doorMode.setMode');
  // Nothing is chosen until somebody chooses.
  await expect(command.dialog.getByRole('button', { name: 'Add', exact: true })).toBeDisabled();
  await command.dialog.locator('#field-mode').selectOption('unlocked');
  await command.dialog.getByLabel('Text in English').fill('Unlock the door');
  await command.dialog.getByLabel('Question before it, in English').fill('Is the hall empty?');
  await command.add();

  const start = await put(page, 'Automation button');
  await start.dialog.getByRole('combobox', { name: 'Automation' }).selectOption({ label: 'Night mode' });
  await start.dialog.getByLabel('Text in English').fill('Night');
  await start.add();

  // Only cameras are offered where a camera is meant.
  const view = await put(page, 'Camera view');
  const answer = page.waitForResponse((r) => r.url().includes('capability=video') && r.url().includes('Door'));
  await view.dialog.getByLabel('Camera', { exact: true }).fill('Door 0001');
  expect(((await (await answer).json()) as { items: unknown[] }).items).toEqual([]);
  await view.dialog.getByRole('button', { name: 'Cancel' }).click();

  // A device with another symbol of the library, and an icon.
  const icon = await put(page, 'Icon');
  await icon.dialog.getByTitle('Fire', { exact: true }).click();
  await icon.add();
  // A symbol that is sent for every plan, and put a second time as one the site has.
  const sent = await put(page, 'Image');
  await sent.dialog.getByLabel('Keep it as a symbol of the site, for every plan').check();
  await sent.dialog.getByLabel(/^Picture/).setInputFiles({
    name: 'pump.svg',
    mimeType: 'image/svg+xml',
    buffer: Buffer.from(
      '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40"><script>alert(1)</script><circle cx="20" cy="20" r="18"/></svg>',
    ),
  });
  await sent.add();
  const known = await put(page, 'Image');
  await known.dialog.getByRole('combobox', { name: 'Symbol of the site' }).selectOption({ label: 'pump.svg' });
  await known.add();
  await page.getByRole('listbox', { name: /^Elements/ }).selectOption({ label: 'Device · Door 0001' });
  await page.getByTestId('properties').getByRole('button', { name: 'Change…' }).click();
  const dialog = page.getByTestId('add-dialog');
  await dialog.getByRole('combobox', { name: 'Symbol' }).selectOption('ac.reader');
  await dialog.getByRole('button', { name: 'Apply' }).click();

  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved');
  await publishDraft(page, 'Buttons');

  // An operator uses them.
  await page.getByTestId('side-switch').getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('button', { name: 'Synoptics' }).click();
  const symbol = page.waitForResponse((r) => r.url().includes('/api/v1/symbols/ac.reader/'));
  const picture = page.waitForResponse(
    (r) => r.request().method() === 'GET' && /\/api\/v1\/files\/[^/]+\/content/.test(r.url()),
  );
  await page.getByRole('link', { name: 'Desk' }).click();
  expect((await symbol).status()).toBe(200);
  expect((await picture).status()).toBe(200);
  const drawing = await (await admin.raw('GET', new URL((await picture).url()).pathname)).text();
  expect(drawing).toContain('<circle');
  expect(drawing).not.toContain('alert');
  const list = page.getByRole('navigation', { name: 'On this plan' });
  await expect(list.getByRole('listitem').filter({ hasText: sensor })).toContainText(/\d/, {
    timeout: 30_000,
  });
  const card = page.getByRole('dialog', { name: 'Element details' });
  await list.getByRole('button', { name: 'Unlock the door' }).click();
  await card.getByTestId('command-button').click();
  // The time was left empty in the editor, so it is asked for; the mode is said.
  await expect(card.getByText('Mode: Unlocked')).toBeVisible();
  await expect(card.locator('#field-mode')).toHaveCount(0);
  await expect(card.locator('#field-until')).toBeVisible();
  await card.getByTestId('command-parameters-send').click();
  await expect(page.getByTestId('confirm-dialog')).toContainText('Is the hall empty?');
  await expect(page.getByTestId('confirm-dialog')).toContainText('Mode: Unlocked');
  await page.getByTestId('dialog-confirm').click();
  await expect.poll(() => admin.property(door.id, 'doorMode.mode'), { timeout: 30_000 }).toBe('unlocked');
  await page.keyboard.press('Escape');
  await expect(card).toBeHidden();
  await list.getByRole('button', { name: 'Night', exact: true }).click();
  await card.getByRole('button', { name: 'Start' }).click();
  await expect(card.getByRole('status')).toHaveText('Started.');
});
