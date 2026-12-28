/**
 * SYN-E-003 — an administrator changes a plan and an operator sees it (spec SYN §9.1): the door is dragged in the editor,
 * the change is saved into the draft and published, and the plan that is open at another desktop shows the door there.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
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
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  node = await startNode({ seed: 'm1-basic.json' });
});

test.afterEach(async () => {
  for (const desktop of desktops) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Where an element is on the drawing of a page, in units of the plan; the last stage is the one shown. */
const placeOf = (page: Page, id: string) =>
  page.evaluate((element) => {
    interface Shape {
      x(): number;
      y(): number;
    }
    const { stages } = (
      window as unknown as {
        Konva: { stages: (Shape & { scaleX(): number; findOne(s: string): Shape | undefined })[] };
      }
    ).Konva;
    const stage = stages.at(-1);
    const found = stage?.findOne(`#${element}`);
    return stage === undefined || found === undefined
      ? undefined
      : {
          x: Math.round(found.x()),
          y: Math.round(found.y()),
          onScreen: { x: stage.x() + found.x() * stage.scaleX(), y: stage.y() + found.y() * stage.scaleX() },
          scale: stage.scaleX(),
        };
  }, id);

test('SYN-E-003 a plan is changed, published and seen', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');
  const [id, layer, element] = [crypto.randomUUID(), crypto.randomUUID(), `d${crypto.randomUUID().slice(1)}`];
  const created = await admin.raw('POST', '/api/v1/drafts', { body: { name: 'E2E plan' } });
  const draft = ((await created.json()) as { id: string }).id;
  const written = await admin.raw('PUT', `/api/v1/drafts/${draft}/entries`, {
    headers: { 'if-match': created.headers.get('etag') ?? '' },
    body: {
      ref: { type: 'synoptics.document', id },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id,
        kind: 'plan',
        name: { en: 'E2E plan' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: layer, name: { en: 'Devices' } }],
        elements: [{ id: element, type: 'device', layer, device: door.id, x: 200, y: 200 }],
      },
    },
  });
  await admin.raw('POST', `/api/v1/drafts/${draft}/publish`, {
    headers: { 'if-match': written.headers.get('etag') ?? '' },
    body: { comment: 'SYN-E-003' },
  });

  // Somebody watches the plan.
  const viewer = await launchDesktop();
  desktops.push(viewer);
  await viewer.addSite(node.url);
  await viewer.signIn(adminLogin, adminPassword);
  await viewer.page.getByRole('button', { name: 'Synoptics' }).click();
  await viewer.page.getByRole('link', { name: 'E2E plan' }).click();
  await expect.poll(async () => (await placeOf(viewer.page, element))?.x, { timeout: 30_000 }).toBe(200);

  // The administrator drags the door 100 units to the right and 50 down.
  const editor = await openConfiguration(node, adminLogin);
  desktops.push(editor);
  const { page } = editor;
  await newDraft(page, 'Move the door');
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'E2E plan' }).click();
  await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');
  await expect.poll(async () => (await placeOf(page, element))?.x).toBe(200);
  const from = (await placeOf(page, element))!;
  const box = (await page.getByTestId('editor-canvas').locator('canvas').first().boundingBox())!;
  await page.mouse.move(box.x + from.onScreen.x, box.y + from.onScreen.y);
  await page.mouse.down();
  await page.mouse.move(box.x + from.onScreen.x + 100 * from.scale, box.y + from.onScreen.y + 50 * from.scale, {
    steps: 5,
  });
  await page.mouse.up();
  // To the unit by its numbers: a pointer is on whole pixels.
  await page.getByLabel('X', { exact: true }).fill('300');
  await page.getByLabel('Y', { exact: true }).fill('250');
  await page.getByLabel('Y', { exact: true }).press('Enter');
  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'unsaved');

  // It is saved by itself, and nobody sees it before it is published.
  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved');
  await expect(page.getByTestId('draft-bar')).toContainText('1 change');
  expect((await placeOf(viewer.page, element))?.x).toBe(200);
  await publishDraft(page, 'The door has moved');
  await expect.poll(async () => (await placeOf(viewer.page, element))?.x).toBe(300);
  expect((await placeOf(viewer.page, element))?.y).toBe(250);

  // A plan that was made in a draft and never published: deleting it takes it out of the draft, and nothing is left to publish.
  await newDraft(page, 'Only tried');
  await openSection(page, 'Plans');
  await page.getByRole('button', { name: 'New plan' }).click();
  const dialog = page.getByTestId('plan-dialog');
  await dialog.getByLabel('Name in English').fill('Cellar');
  await dialog.getByRole('button', { name: 'Create' }).click();
  await expect(page.getByRole('heading', { name: 'Cellar' })).toBeVisible();
  await expect(page.getByTestId('draft-bar')).toContainText('1 change');
  await openSection(page, 'Plans');
  await page.getByRole('button', { name: /^Delete .?Cellar/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Delete' }).click();
  await expect(page.getByRole('link', { name: /Cellar/ })).toHaveCount(0);
  await expect(page.getByTestId('draft-bar')).toContainText('No changes');
  await expect(page.getByRole('link', { name: 'E2E plan' })).toBeVisible();
});
