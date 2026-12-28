/**
 * SYN-E-006 — a picture and an SVG become the background of a plan, and two points give its scale (spec SYN §9.3): the files are
 * sent and prepared by the node, a second picture recalculates the scale, and an operator sees what was published.
 */
import { expect, test, type Page } from '@playwright/test';
import { deflateSync, crc32 } from 'node:zlib';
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

/** A PNG with a line every 100 pixels, so that a picture that is drawn in the wrong place is seen. */
function png(width: number, height: number): Buffer {
  const chunk = (type: string, data: Buffer) => {
    const body = Buffer.concat([Buffer.from(type, 'latin1'), data]);
    const frame = Buffer.alloc(8);
    frame.writeUInt32BE(data.length, 0);
    frame.writeUInt32BE(crc32(body), 4);
    return Buffer.concat([frame.subarray(0, 4), body, frame.subarray(4)]);
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0);
  head.writeUInt32BE(height, 4);
  // Eight bits of grey.
  head[8] = 8;
  const rows = Buffer.alloc((width + 1) * height, 230);
  for (let y = 0; y < height; y++) {
    rows[y * (width + 1)] = 0;
    for (let x = 0; x < width; x++) {
      if (x % 100 < 3 || y % 100 < 3) {
        rows[y * (width + 1) + 1 + x] = 60;
      }
    }
  }
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk('IHDR', head),
    chunk('IDAT', deflateSync(rows)),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

interface Canvas {
  width: number;
  height: number;
  scaleMetersPerUnit?: number;
  background?: { file: string; kind: string; opacity?: number };
}

/** Sends a file in the dialog and waits for what the node made of it. */
async function prepare(page: Page, file: { name: string; mimeType: string; buffer: Buffer }) {
  await page.getByRole('button', { name: 'Background…' }).click();
  const dialog = page.getByTestId('add-dialog');
  await dialog.getByLabel(/^Picture/).setInputFiles(file);
  await dialog.getByRole('button', { name: 'Send' }).click();
  await expect(dialog.getByRole('group', { name: 'Size of the plan' })).toBeVisible({ timeout: 30_000 });
  return {
    dialog,
    async apply() {
      await dialog.getByRole('button', { name: 'Apply' }).click();
      await expect(dialog).toBeHidden();
    },
  };
}

test('SYN-E-006 a picture becomes the background of a plan, with its scale', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const [plan, layer] = [crypto.randomUUID(), crypto.randomUUID()];
  await admin.publish('An empty plan', [
    {
      ref: { type: 'synoptics.document', id: plan },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Level 1' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: layer, name: { en: 'Devices' } }],
        elements: [],
      },
    },
  ]);
  const published = async () =>
    (await admin.get<{ document: { canvas: Canvas } }>(`/api/v1/synoptics/${plan}`)).document.canvas;

  desktop = await openConfiguration(node, adminLogin);
  const { page } = desktop;
  await newDraft(page, 'Background');
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'Level 1' }).click();
  await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');

  // What only looks like a picture is said, and the dialog goes on with another file.
  await page.getByRole('button', { name: 'Background…' }).click();
  const broken = page.getByTestId('add-dialog');
  await broken
    .getByLabel(/^Picture/)
    .setInputFiles({ name: 'cut.png', mimeType: 'image/png', buffer: png(600, 400).subarray(0, 300) });
  await broken.getByRole('button', { name: 'Send' }).click();
  await expect(broken.getByRole('alert')).toBeVisible({ timeout: 30_000 });
  await broken.getByRole('button', { name: 'Cancel' }).click();

  const tile = page.waitForResponse((r) => /\/synoptics\/tiles\/[^/]+\/\d+\/\d+\/\d+\.png/.test(r.url()));
  const first = await prepare(page, { name: 'level1.png', mimeType: 'image/png', buffer: png(1600, 1000) });
  await expect(first.dialog.getByRole('radio', { name: /^As large as the picture/ })).toBeChecked();
  await first.apply();
  expect((await tile).status()).toBe(200);

  // Two points 1,000 units apart are 50 m.
  await page.getByRole('button', { name: 'Scale by two points' }).click();
  await page.keyboard.press('Enter');
  const scale = page.getByTestId('add-dialog');
  for (const [name, value] of [
    ['First point X', '100'],
    ['First point Y', '200'],
    ['Second point X', '1100'],
    ['Second point Y', '200'],
    ['Distance between the two points, in metres', '50'],
  ] as const) {
    await scale.getByLabel(name).fill(value);
  }
  await expect(scale.getByLabel('Metres for one unit of the plan')).toHaveValue('0.05');
  await scale.getByRole('button', { name: 'Apply' }).click();
  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved', { timeout: 20_000 });
  await publishDraft(page, 'Background');
  const tiled = await published();
  expect(tiled).toMatchObject({ width: 1600, height: 1000, scaleMetersPerUnit: 0.05, background: { kind: 'tiles' } });

  // The same area as an SVG of half the size: twice the metres for a unit.
  await newDraft(page, 'As a drawing');
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'Level 1' }).click();
  await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');
  const drawn = await prepare(page, {
    name: 'level1.svg',
    mimeType: 'image/svg+xml',
    buffer: Buffer.from(
      '<svg xmlns="http://www.w3.org/2000/svg" width="800" height="500"><script>alert(1)</script><rect x="50" y="50" width="700" height="400" fill="none" stroke="black"/></svg>',
    ),
  });
  await expect(drawn.dialog.getByText(/^The scale of the plan is then/)).toContainText('0.1');
  await expect(drawn.dialog.getByLabel('White ground under the picture')).toBeChecked();
  await drawn.apply();
  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved', { timeout: 20_000 });
  await publishDraft(page, 'As a drawing');
  const vector = await published();
  expect(vector).toMatchObject({
    width: 800,
    height: 500,
    scaleMetersPerUnit: 0.1,
    background: { kind: 'svg', ground: 'light' },
  });

  await page.getByTestId('side-switch').getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('button', { name: 'Synoptics' }).click();
  const file = page.waitForResponse((r) => r.url().includes(`/files/${vector.background?.file ?? ''}/content`));
  await page.getByRole('link', { name: 'Level 1' }).click();
  expect((await file).status()).toBe(200);
});
