/**
 * AUT-I-025 — the steps of an automation are changed in the drawing with the mouse and the keyboard, published, and the run
 * goes the way that was drawn (spec AUT §9).
 */
import { expect, test } from '@playwright/test';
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

interface Stored {
  nodes: { id: string; position?: { x: number; y: number }; later?: unknown }[];
  edges: { from: string; to: string; branch?: string }[];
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

test('AUT-I-025 a way that is drawn with the mouse is the way of the run', async () => {
  test.setTimeout(180_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const [robot, automation] = [crypto.randomUUID(), crypto.randomUUID()];
  await admin.publish('A user for the automation', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.publish('The automation', [
    {
      ref: { type: 'automations.automation', id: automation },
      operation: 'create',
      content: {
        key: 'drawn',
        name: { default: 'Drawn' },
        enabled: true,
        identity: robot,
        trigger: { kind: 'manual' },
        concurrency: { policy: 'skipIfRunning' },
        nodes: [
          { id: 'check', type: 'if', condition: 'true' },
          { id: 'first', type: 'wait', duration: 'PT1S' },
          { id: 'yes', type: 'end', message: 'As it was' },
          { id: 'no', type: 'end', message: 'As it was drawn' },
        ],
        edges: [
          { from: 'check', branch: 'then', to: 'first' },
          { from: 'first', to: 'yes' },
          { from: 'check', branch: 'else', to: 'no' },
        ],
      },
    },
  ]);

  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await newDraft(page, 'Drawn anew');
  await openSection(page, 'Automations');
  await page.getByRole('link', { name: 'Drawn', exact: true }).click();
  await page.getByRole('button', { name: 'Drawing', exact: true }).click();
  const canvas = page.getByTestId('drawing-canvas');
  const step = (id: string) => canvas.locator(`.react-flow__node[data-id="${id}"]`);
  await expect(step('no')).toBeVisible();
  await canvas.scrollIntoViewIfNeeded();

  // The last step of the yes way goes, and `first` leads to the other end instead.
  await step('yes').click();
  await expect(page.getByTestId('drawing-step')).toContainText('(yes)');
  await page.keyboard.press('Delete');
  await expect(step('yes')).toHaveCount(0);
  await step('first').locator('.react-flow__handle-bottom').dragTo(step('no').locator('.react-flow__handle-top'));
  await expect(canvas.locator('.react-flow__edge')).toHaveCount(3);

  // One step is moved with the mouse; the others stay where they are laid out.
  const box = await step('first').boundingBox();
  const [x, y] = [(box?.x ?? 0) + 30, (box?.y ?? 0) + 20];
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x - 60, y + 10, { steps: 5 });
  await page.mouse.up();
  await expect.poll(async () => (await step('first').boundingBox())?.x).toBeLessThan((box?.x ?? 0) - 40);

  // Undo and redo with the keyboard.
  await page.keyboard.press('Control+z');
  await expect.poll(async () => (await step('first').boundingBox())?.x).toBeGreaterThan((box?.x ?? 0) - 5);
  await page.keyboard.press('Control+y');
  await expect.poll(async () => (await step('first').boundingBox())?.x).toBeLessThan((box?.x ?? 0) - 40);

  // Without a mouse: a step is chosen with Enter and moved with an arrow, a way is chosen the same.
  await step('check').focus();
  await page.keyboard.press('Enter');
  await expect(page.getByTestId('drawing-step')).toContainText('(check)');
  const top = (await step('check').boundingBox())?.y ?? 0;
  await page.keyboard.press('ArrowUp');
  await expect.poll(async () => (await step('check').boundingBox())?.y).toBeLessThan(top);
  await page.keyboard.press('Control+z');
  await expect.poll(async () => (await step('check').boundingBox())?.y).toBe(top);
  await canvas.locator('.react-flow__edge').first().focus();
  await page.keyboard.press('Enter');
  await expect(page.getByRole('button', { name: 'Remove this connection' })).toBeVisible();

  const stored = page.waitForResponse((r) => r.request().method() === 'PUT' && r.url().endsWith('/entries'));
  await page.getByRole('toolbar', { name: 'Editor actions' }).getByRole('button', { name: 'Save' }).click();
  expect((await stored).ok()).toBe(true);
  await publishDraft(page, 'Drawn anew');

  const { document } = await admin.get<{ document: Stored }>(`/api/v1/automations/documents/${automation}`);
  expect(document.nodes.map((n) => [n.id, n.position !== undefined])).toEqual([
    ['check', false],
    ['first', true],
    ['no', false],
  ]);
  expect(document.edges).toEqual([
    { from: 'check', branch: 'then', to: 'first' },
    { from: 'check', branch: 'else', to: 'no' },
    { from: 'first', to: 'no' },
  ]);
  await admin.raw('POST', `/api/v1/automations/${automation}/start`, { body: { parameters: {}, clientKey: 'one' } });
  await expect
    .poll(
      async () =>
        (await admin.get<{ items: { status: string; message: string | null }[] }>('/api/v1/automation-runs')).items.map(
          (run) => `${run.status}: ${String(run.message)}`,
        ),
      { timeout: 30_000 },
    )
    .toEqual(['succeeded: As it was drawn']);
});
