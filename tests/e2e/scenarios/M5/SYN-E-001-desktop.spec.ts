/**
 * SYN-E-001 — an operator opens a published plan on a real node (spec SYN §7): the door with its state and its standard
 * symbol, a sparkline with its history, zoom and drag by hand, and nothing shown as normal once the system it comes from
 * is stopped.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm1-basic.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** A configuration change the way the configuration screens make it: a draft, one entry, publish. */
async function publishPlan(admin: ApiDriver, id: string, content: unknown): Promise<void> {
  const created = await admin.raw('POST', '/api/v1/drafts', { body: { name: 'E2E plan' } });
  const draft = ((await created.json()) as { id: string }).id;
  const written = await admin.raw('PUT', `/api/v1/drafts/${draft}/entries`, {
    headers: { 'if-match': created.headers.get('etag') ?? '' },
    body: { ref: { type: 'synoptics.document', id }, operation: 'create', content },
  });
  await admin.raw('POST', `/api/v1/drafts/${draft}/publish`, {
    headers: { 'if-match': written.headers.get('etag') ?? '' },
    body: { comment: 'SYN-E-001' },
  });
}

/** The position and zoom of the drawing. */
const view = (page: Page) =>
  page.evaluate(() => {
    const [stage] = (window as unknown as { Konva: { stages: { x(): number; y(): number; scaleX(): number }[] } }).Konva
      .stages;
    return { x: stage?.x() ?? 0, y: stage?.y() ?? 0, scale: stage?.scaleX() ?? 0 };
  });

test('SYN-E-001 a plan on a real node', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001');
  const analog = await admin.device('ana-0001');
  const layer = crypto.randomUUID();
  const id = crypto.randomUUID();
  const [without, withPlan] = [await admin.locationNamed('Building A'), await admin.locationNamed('Building C')];
  const zone = (name: string, location: string, x: number) => ({
    id: crypto.randomUUID(),
    type: 'zone',
    layer,
    location,
    label: { en: name },
    x,
    y: 350,
    points: [
      [0, 0],
      [100, 0],
      [100, 80],
    ],
  });
  const other = crypto.randomUUID();
  await publishPlan(admin, other, {
    schemaVersion: 1,
    id: other,
    kind: 'plan',
    name: { en: 'Plan of building C' },
    location: withPlan.id,
    canvas: { width: 800, height: 500 },
    layers: [{ id: layer, name: { en: 'Devices' } }],
    elements: [],
  });
  await publishPlan(admin, id, {
    schemaVersion: 1,
    id,
    kind: 'plan',
    name: { en: 'E2E plan' },
    canvas: { width: 800, height: 500 },
    layers: [{ id: layer, name: { en: 'Devices' } }],
    elements: [
      { id: crypto.randomUUID(), type: 'device', layer, device: door.id, x: 200, y: 200 },
      {
        id: crypto.randomUUID(),
        type: 'sparkline',
        layer,
        device: analog.id,
        property: 'measurement.value',
        label: { en: 'Temperature' },
        x: 400,
        y: 180,
        w: 240,
        h: 80,
      },
      zone('To building A', without.id, 50),
      zone('To building C', withPlan.id, 300),
    ],
  });

  // The sparkline needs something to draw: the history has a value of the analog input before the plan is opened.
  await expect
    .poll(
      async () => {
        const to = new Date();
        const answer = await admin.post<{ series: { points: unknown[] | null }[] }>('/api/v1/history/series', {
          items: [{ device: analog.id, property: 'measurement.value' }],
          from: new Date(to.getTime() - 3_600_000).toISOString(),
          to: to.toISOString(),
          bucket: 60,
        });
        return answer.series[0]?.points?.length ?? 0;
      },
      { timeout: 60_000 },
    )
    .toBeGreaterThan(0);

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await page.getByRole('button', { name: 'Synoptics' }).click();
  const symbol = page.waitForResponse((r) => r.url().includes('/api/v1/symbols/') && r.ok());
  const history = page.waitForResponse((r) => r.url().endsWith('/api/v1/history/series'));
  await page.getByRole('link', { name: 'E2E plan' }).click();

  const list = page.getByRole('navigation', { name: 'On this plan' });
  const state = list.getByRole('listitem').filter({ hasText: 'Door 0001' }).getByTestId('state-badge');
  await expect(state).toHaveAttribute('data-state', 'normal', { timeout: 30_000 });
  await symbol;
  const series = await history;
  expect(series.status()).toBe(200);
  const [line] = ((await series.json()) as { series: { device: string; points: unknown[] }[] }).series;
  expect(line?.device).toBe(analog.id);
  expect(line?.points.length).toBeGreaterThan(0);
  // The current reading stands beside the sparkline, in the list too.
  await expect(list.getByRole('listitem').filter({ hasText: 'Temperature' })).toContainText(/\d/);

  const whole = await view(page);
  // The standard symbol is painted inside its ring, in the colour of its state: not a blank picture, not the "?" that
  // stands for one that never came.
  await expect
    .poll(() =>
      page.evaluate(({ x, y, scale }) => {
        const canvas = document.querySelectorAll('canvas')[1]!;
        const ratio = canvas.width / canvas.getBoundingClientRect().width;
        const half = 10 * scale * ratio;
        const { data } = canvas
          .getContext('2d')!
          .getImageData((x + 200 * scale) * ratio - half, (y + 200 * scale) * ratio - half, 2 * half, 2 * half);
        let green = 0;
        for (let i = 0; i < data.length; i += 4) {
          green += data[i + 3]! > 100 && data[i + 1]! > data[i]! + 40 && data[i + 1]! > data[i + 2]! + 20 ? 1 : 0;
        }
        return green;
      }, whole),
    )
    .toBeGreaterThan(5);
  // A click on the door itself opens its card, with its commands.
  const drawing = await page.locator('canvas').first().boundingBox();
  await page.mouse.click(drawing!.x + whole.x + 200 * whole.scale, drawing!.y + whole.y + 200 * whole.scale);
  const card = page.getByRole('dialog', { name: 'Element details' });
  await expect(card.getByTestId('device-commands')).toBeVisible();
  await card.getByRole('button', { name: 'Close' }).click();
  await expect(card).toBeHidden();
  await page.getByRole('button', { name: 'Zoom in' }).click();
  await expect.poll(async () => (await view(page)).scale).toBeGreaterThan(whole.scale);
  const zoomed = await view(page);
  const box = await page.locator('canvas').first().boundingBox();
  expect(box).not.toBeNull();
  const at = { x: box!.x + box!.width / 2, y: box!.y + box!.height / 2 };
  await page.mouse.move(at.x, at.y);
  await page.mouse.down();
  await page.mouse.move(at.x + 120, at.y + 60, { steps: 5 });
  await page.mouse.up();
  await expect.poll(async () => (await view(page)).x).toBeGreaterThan(zoomed.x + 50);
  await page.getByRole('button', { name: 'Whole plan' }).click();
  await expect.poll(async () => (await view(page)).scale).toBeCloseTo(whole.scale, 5);

  // Nothing is shown as normal once the system it comes from is stopped.
  await admin.connectionAction((await admin.connection('Simulator')).id, 'stop');
  await expect(state).not.toHaveAttribute('data-state', 'normal', { timeout: 30_000 });

  // The zone of a place leads to the plan of that place, and one without a plan says so.
  await list.getByRole('button', { name: 'To building A' }).click();
  await expect(page.getByText('There is no plan for this place.')).toBeVisible();
  await list.getByRole('button', { name: 'To building C' }).click();
  await expect(page.getByRole('heading', { name: 'Plan of building C' })).toBeVisible();
});
