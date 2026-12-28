/**
 * SYN-E-008 — a smart symbol of the site (spec SYN §10): made in the editor of a door with its camera, put for a second door
 * whose camera is found by itself, published, seen by an operator, and changed while they look.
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
  node = await startNode({ seed: 'm6-video.json' });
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

test('SYN-E-008 a smart symbol of the site is made, put, seen and changed', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const [door1, door2, camera1, camera2] = await Promise.all(
    ['door-0001', 'door-0002', 'cam-0001', 'cam-0002'].map((id) => admin.device(id)),
  );
  const [plan, layer, link, door, camera] = Array.from({ length: 5 }, () => `e${crypto.randomUUID().slice(1)}`);
  const more = { layer, y: 100 };
  await admin.publish('A plan and the camera of the second door', [
    {
      ref: { type: 'registry.link', id: link! },
      operation: 'create',
      content: { from: camera2!.id, to: door2!.id, kind: 'cameraViews' },
    },
    {
      ref: { type: 'synoptics.document', id: plan! },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Hall' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: layer, name: { en: 'Devices' } }],
        elements: [
          { id: door, type: 'device', device: door1!.id, x: 100, ...more },
          { id: camera, type: 'device', device: camera1!.id, x: 160, ...more },
        ],
      },
    },
  ]);

  const viewer = await launchDesktop();
  desktops.push(viewer);
  await viewer.addSite(node.url);
  await viewer.signIn(adminLogin, adminPassword);
  await viewer.page.getByRole('button', { name: 'Synoptics' }).click();
  await viewer.page.getByRole('link', { name: 'Hall' }).click();
  await expect.poll(async () => (await placeOf(viewer.page, door!))?.x, { timeout: 30_000 }).toBe(100);

  const editor = await openConfiguration(node, adminLogin);
  desktops.push(editor);
  const { page } = editor;
  const openPlan = async (draft: string) => {
    await newDraft(page, draft);
    await openSection(page, 'Plans');
    await page.getByRole('link', { name: 'Hall' }).click();
    await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');
  };
  const dialog = page.getByTestId('add-dialog');
  const elements = page.getByRole('listbox', { name: /^Elements/ });
  /** The instances, by their place in the published plan. */
  const instances = async () => {
    const { document } = await admin.get<{ document: { elements: { id: string; type: string }[] } }>(
      `/api/v1/synoptics/${plan}`,
    );
    return document.elements.filter((e) => e.type === 'smartSymbolInstance').map((e) => e.id);
  };
  const saved = () => expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved');

  // Made of what is there, for every plan.
  await openPlan('Smart symbols');
  await elements.selectOption([door!, camera!]);
  await page.getByRole('button', { name: 'Make a smart symbol…' }).click();
  await dialog.getByRole('radio', { name: 'In the library of the site' }).check();
  await dialog.getByLabel('Name in English').fill('Watched door');
  await dialog.getByRole('button', { name: 'Make', exact: true }).click();
  await expect(dialog).toBeHidden();
  await expect(elements.locator('option')).toHaveCount(1);

  // Put for the second door: its camera is found by its link, and marked.
  await page.getByRole('tab', { name: 'Smart symbols' }).click();
  await page.getByRole('button', { name: /^Put .?Watched door/ }).click();
  await expect(dialog.getByText(/^Still missing/)).toBeVisible();
  await expect(dialog.getByRole('button', { name: 'Add', exact: true })).toBeDisabled();
  const slots = dialog.locator('[data-slot]');
  await slots.first().getByRole('textbox').fill('Door 0002');
  await slots.first().getByRole('button', { name: 'Door 0002', exact: true }).click();
  await expect(slots.nth(1).getByText(/^Filled by itself/)).toBeVisible();
  await expect(
    slots
      .nth(1)
      .getByRole('button', { name: /Camera 0002|Cam/ })
      .first(),
  ).toBeVisible();
  await dialog.getByRole('button', { name: 'Add', exact: true }).click();
  await saved();
  await publishDraft(page, 'Watched doors');

  // Who looks at the plan sees both, each with its own devices.
  const [first, second] = await instances();
  await expect
    .poll(async () => (await placeOf(viewer.page, `${second}/1`)) !== undefined, { timeout: 30_000 })
    .toBe(true);
  expect(await placeOf(viewer.page, `${first}/0`)).toBeDefined();
  expect(await placeOf(viewer.page, `${first}/2`)).toBeUndefined();

  // It gets a frame: made again in place of itself, and every place of it changes while they look.
  await openPlan('A frame');
  await page.getByRole('tab', { name: 'Elements' }).click();
  await elements.selectOption([first!]);
  await page.getByRole('button', { name: 'Take the smart symbol apart' }).click();
  await expect(elements.locator('option')).toHaveCount(3);
  await page.getByRole('toolbar', { name: 'Draw' }).getByRole('button', { name: 'Rectangle', exact: true }).click();
  await page.keyboard.press('Enter');
  await expect(elements.locator('option')).toHaveCount(4);
  const parts = await elements
    .locator('option')
    .evaluateAll((all, other) => all.map((o) => (o as HTMLOptionElement).value).filter((id) => id !== other), second);
  await elements.selectOption(parts);
  await page.getByRole('button', { name: 'Make a smart symbol…' }).click();
  await dialog.getByRole('radio', { name: 'In the library of the site' }).check();
  await dialog.getByRole('combobox', { name: 'In place of' }).selectOption({ label: 'Watched door' });
  await expect(dialog.getByText('published plan changes with it.')).toBeVisible();
  await dialog.getByRole('button', { name: 'Make again', exact: true }).click();
  await expect(dialog).toBeHidden();
  await saved();
  await publishDraft(page, 'With a frame');
  await expect
    .poll(async () => (await placeOf(viewer.page, `${second}/2`)) !== undefined, { timeout: 30_000 })
    .toBe(true);
});
