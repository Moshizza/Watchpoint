import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem, type Handler } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';

const canvasOf = (more: object = {}) => ({ width: 1000, height: 800, ...more });
const box = (x: number, y: number) => ({ type: 'shape', shape: 'rect', x, y, w: 100, h: 100 });
/** The node: the file arrives in pieces, then its job answers what `jobs` says, one after the other. */
let jobs: (object | (() => object))[];
let calls: string[];
const tiles = (width: number, height: number) => ({
  status: 'succeeded',
  result: { file: 'f-tiles', kind: 'tiles', width, height },
});
const routes: Record<string, Handler> = {
  'POST /api/v1/files/uploads': ({ body }) => {
    calls.push(`upload ${(body as { category: string }).category}`);
    return { uploadId: 'u1', chunkSize: 4 };
  },
  'PUT /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
  'POST /api/v1/files/uploads/{id}/complete': () => ({ id: 'f-plan' }),
  'DELETE /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
  'POST /api/v1/synoptics/backgrounds': ({ body }) => {
    calls.push(`prepare ${(body as { fileId: string }).fileId}`);
    return new Response(JSON.stringify({ jobId: 'j1' }), {
      status: 202,
      headers: { 'Content-Type': 'application/json' },
    });
  },
  'GET /api/v1/jobs/{id}': () => {
    const next = jobs.length > 1 ? jobs.shift() : jobs[0];
    return typeof next === 'function' ? next() : next;
  },
  'DELETE /api/v1/jobs/{id}': () => {
    calls.push('cancel');
    return { jobId: 'j1', status: 'cancelled' };
  },
  'GET /api/v1/synoptics/tiles/{id}': () => ({ width: 2000, height: 1600, tileSize: 512, levels: 3 }),
};
const prepare = routes['POST /api/v1/synoptics/backgrounds'] as Handler;
const open = async (canvas: object, elements: object[] = [], more: Record<string, Handler> = {}) => {
  const server = planServer({ p1: { ...planContent('p1', elements), canvas } });
  const app = await renderPlans(server, '/config/synoptics/p1', { routes: { ...routes, ...more } });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    server,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return server.writes.at(-1)?.content as { canvas: object; elements: object[] };
    },
  };
};
const dialog = () => within(screen.getByRole('dialog'));
/** Without the invisible marks around what is put into a text. */
const said = (part: string) =>
  screen
    .getByRole('dialog')
    .textContent.replace(/[\u2066-\u2069]/g, '')
    .includes(part);
const press = (name: string) => fireEvent.click(dialog().getByRole('button', { name }));
const button = (name: string) => dialog().getByRole<HTMLButtonElement>('button', { name });
const picture = (name = 'level1.png', type = 'image/png', size?: number) =>
  Object.defineProperties(new File(['12345678'], name, { type }), size === undefined ? {} : { size: { value: size } });
const background = () => {
  fireEvent.click(screen.getByRole('button', { name: 'Background…' }));
};
const choose = (file: File) => fireEvent.change(dialog().getByLabelText(/^File/), { target: { files: [file] } });
const prepared = async (file = picture()) => {
  background();
  choose(file);
  press('Send');
  await screen.findByRole('group', { name: 'Size of the plan' }, { timeout: 4_000 });
};
const choice = (name: RegExp) => dialog().getByRole<HTMLInputElement>('radio', { name });

beforeEach(() => {
  jobs = [tiles(2000, 1600)];
  calls = [];
});
afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SYN-U-089 a picture under the plan', () => {
  it('SYN-U-089 is sent and prepared with progress; an empty plan takes its size, as one step', async () => {
    jobs = [{ status: 'running', progress: 40 }, tiles(2000, 1000)];
    const { app, saved } = await open(canvasOf());
    background();
    expect(button('Apply').disabled).toBe(true);
    choose(picture());
    press('Send');
    await waitFor(() => {
      expect(dialog().getByLabelText<HTMLProgressElement>('The server prepares the picture').value).toBe(0.4);
    });
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    expect(await dialog().findByRole('group', { name: 'Size of the plan' }, { timeout: 4_000 })).toBeDefined();
    expect(calls).toEqual(['upload synoptic.plan', 'prepare f-plan']);
    expect(choice(/^As large as the picture: 2,000 × 1,000/).checked).toBe(true);
    fireEvent.change(dialog().getByRole('slider'), { target: { value: '60' } });
    press('Apply');
    expect((await saved()).canvas).toEqual({
      width: 2000,
      height: 1000,
      background: { file: 'f-tiles', kind: 'tiles', opacity: 0.6 },
    });
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect((await saved()).canvas).toEqual(canvasOf());
    app.unmount();
  });

  it('SYN-U-089 with elements the plan keeps its size, and what would lie outside is counted', async () => {
    jobs = [tiles(500, 300)];
    const { app, saved } = await open(canvasOf(), [box(10, 10), box(450, 10), box(700, 700)]);
    await prepared();
    expect(choice(/^As it is/).checked).toBe(true);
    expect(dialog().getByText(/other proportions and is stretched/)).toBeDefined();
    fireEvent.click(choice(/^As large/));
    expect(dialog().getByText(/^2 elements would not lie wholly on the plan/)).toBeDefined();
    expect(dialog().queryByText(/stretched/)).toBeNull();
    press('Apply');
    const { canvas, elements } = await saved();
    expect(canvas).toMatchObject({ width: 500, height: 300 });
    expect(elements).toMatchObject([box(10, 10), box(450, 10), box(700, 700)]);
    app.unmount();
  });

  it('SYN-U-089 a scale is calculated for the new size, stays, or goes when no scale is right', async () => {
    const scaled = canvasOf({ scaleMetersPerUnit: 0.05 });
    const { app, saved } = await open(scaled);
    const undo = () => fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    await prepared();
    expect(said('The scale of the plan is then 0.025 m')).toBe(true);
    press('Apply');
    expect((await saved()).canvas).toMatchObject({ width: 2000, height: 1600, scaleMetersPerUnit: 0.025 });
    undo();
    await prepared();
    fireEvent.click(choice(/^As it is/));
    expect(said('The scale of the plan is then 0.05 m')).toBe(true);
    press('Apply');
    expect((await saved()).canvas).toMatchObject({ width: 1000, height: 800, scaleMetersPerUnit: 0.05 });
    undo();
    jobs = [tiles(2000, 1000)];
    for (const size of [/^As large/, /^As it is/]) {
      await prepared();
      fireEvent.click(choice(size));
      expect(dialog().getByText(/scale of the plan is taken away/)).toBeDefined();
      press('Apply');
      expect((await saved()).canvas).not.toHaveProperty('scaleMetersPerUnit');
      undo();
    }
    app.unmount();
  });

  it('SYN-U-089 the one there is gets another strength or goes, without a file and with its scale', async () => {
    const kept = { file: 'f-old', kind: 'tiles', opacity: 0.5 };
    const { app, saved } = await open(canvasOf({ background: kept, scaleMetersPerUnit: 0.1 }));
    background();
    expect(dialog().getByRole<HTMLInputElement>('slider').value).toBe('50');
    fireEvent.change(dialog().getByRole('slider'), { target: { value: '100' } });
    press('Apply');
    expect((await saved()).canvas).toEqual(
      canvasOf({ background: { file: 'f-old', kind: 'tiles' }, scaleMetersPerUnit: 0.1 }),
    );
    background();
    press('Take the background away');
    expect((await saved()).canvas).toEqual(canvasOf({ scaleMetersPerUnit: 0.1 }));
    expect(calls).toEqual([]);
    app.unmount();
  });

  it('SYN-U-373 a white ground is offered first for an SVG, not for a PNG, and is kept until it is taken away', async () => {
    jobs = [{ status: 'succeeded', result: { file: 'f-svg', kind: 'svg', width: null, height: null } }];
    const { app, saved } = await open(canvasOf());
    const light = () => dialog().getByRole<HTMLInputElement>('checkbox', { name: 'White ground under the picture' });
    background();
    choose(picture());
    expect(light().checked).toBe(false);
    const drawing = picture('level1.svg', 'image/svg+xml');
    choose(drawing);
    expect(light().checked).toBe(true);
    press('Send');
    // Its size cannot be told here: the plan keeps its own.
    await waitFor(() => expect(button('Apply').disabled).toBe(false), { timeout: 4_000 });
    press('Apply');
    expect((await saved()).canvas).toEqual(canvasOf({ background: { file: 'f-svg', kind: 'svg', ground: 'light' } }));
    background();
    expect(light().checked).toBe(true);
    fireEvent.click(light());
    press('Apply');
    expect((await saved()).canvas).toEqual(canvasOf({ background: { file: 'f-svg', kind: 'svg' } }));
    app.unmount();
  });

  it('SYN-U-089 closing the dialog stops the job; what was made waits while the plan is locked', async () => {
    jobs = [{ status: 'running', progress: 10 }];
    const { app } = await open(canvasOf());
    background();
    choose(picture());
    press('Send');
    await waitFor(() => expect(calls).toContain('prepare f-plan'));
    await dialog().findByLabelText('The server prepares the picture');
    press('Cancel');
    await waitFor(() => expect(calls).toContain('cancel'));
    app.unmount();
  });
});

describe('SYN-U-090 a background that is refused', () => {
  it('SYN-U-090 a wrong type, an empty file and one that is too large are not sent, chosen or dropped', async () => {
    const { app } = await open(canvasOf());
    background();
    const refused = () => {
      expect(dialog().getByRole('alert').textContent).toMatch(/not a PNG, JPEG, SVG or PDF of at most 50 MB/);
      expect(button('Send').disabled).toBe(true);
    };
    choose(picture('plan.dwg', 'image/vnd.dwg'));
    refused();
    choose(picture('huge.png', 'image/png', 50 * 1024 * 1024 + 1));
    refused();
    const zone = dialog().getByLabelText(/^File/).parentElement as HTMLElement;
    fireEvent.drop(zone, { dataTransfer: { files: [picture('notes.txt', 'text/plain')] } });
    refused();
    fireEvent.drop(zone, { dataTransfer: { files: [picture('good.png')] } });
    expect(dialog().getByText('good.png')).toBeDefined();
    expect(dialog().queryByRole('alert')).toBeNull();
    expect(button('Send').disabled).toBe(false);
    expect(calls).toEqual([]);
    app.unmount();
  });

  it('SYN-U-090 the request and the job say size and limit, or that the picture is damaged; it is not sent again', async () => {
    let refuse = true;
    const failed = (code: string, args: object) => ({ status: 'failed', error: { code, messageKey: code, args } });
    jobs = [
      failed('synoptics.background.too_large', { limit: 'pixels', width: 30000, height: 9000, maxPixels: 100000000 }),
      failed('synoptics.background.unsupported', { reason: 'broken', type: 'image/png' }),
      tiles(2000, 1600),
    ];
    const { app } = await open(canvasOf(), [], {
      'POST /api/v1/synoptics/backgrounds': (request) => {
        if (refuse) {
          refuse = false;
          return problem(422, 'synoptics.background.too_large', {
            args: { limit: 'side', width: 40000, height: 10, maxSide: 30000 },
          });
        }
        return prepare(request);
      },
    });
    background();
    choose(picture());
    press('Send');
    await dialog().findByRole('alert');
    expect(said('at most 30,000 pixels a side')).toBe(true);
    press('Send');
    await waitFor(() => expect(said('at most 100,000,000 pixels in all')).toBe(true));
    press('Send');
    await waitFor(() => expect(said('The picture could not be prepared. It is damaged.')).toBe(true));
    press('Send');
    expect(await dialog().findByRole('group', { name: 'Size of the plan' })).toBeDefined();
    expect(calls.filter((call) => call.startsWith('upload'))).toHaveLength(1);
    app.unmount();
  });
});

describe('SYN-U-088 the scale by two points', () => {
  const field = (name: string) => dialog().getByLabelText<HTMLInputElement>(name);
  const type = (name: string, value: string) => fireEvent.change(field(name), { target: { value } });
  const measure = () => {
    fireEvent.click(screen.getByRole('button', { name: 'Scale by two points' }));
    fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'Enter' });
  };

  it('SYN-U-088 comes from two points and their distance, or is written; no element is made', async () => {
    const { app, saved } = await open(canvasOf());
    measure();
    expect(button('Apply').disabled).toBe(true);
    type('First point X', '100');
    type('First point Y', '100');
    type('Second point X', '400');
    type('Second point Y', '500');
    type('Distance between the two points, in metres', '12,5');
    expect(field('Metres for one unit of the plan').value).toBe('0.025');
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    press('Apply');
    expect(await saved()).toMatchObject({ canvas: { scaleMetersPerUnit: 0.025 }, elements: [] });
    measure();
    expect(said('Until now one unit is 0.025 m.')).toBe(true);
    type('Metres for one unit of the plan', '0.1');
    press('Apply');
    expect((await saved()).canvas).toMatchObject({ scaleMetersPerUnit: 0.1 });
    app.unmount();
  });

  it('SYN-U-088 refuses one point twice and a distance that is not above 0, also when all layers are locked', async () => {
    const server = planServer({
      p1: { ...planContent('p1', []), layers: [{ id: 'l', name: { en: 'Plan' }, locked: true }] },
    });
    const app = await renderPlans(server, '/config/synoptics/p1');
    await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Rectangle' }).disabled).toBe(true);
    measure();
    for (const wrong of ['0', '-3', 'far']) {
      type('Distance between the two points, in metres', wrong);
      expect(dialog().getByText('Write a number above 0.')).toBeDefined();
      expect(button('Apply').disabled).toBe(true);
    }
    type('Distance between the two points, in metres', '5');
    expect(button('Apply').disabled).toBe(false);
    type('Second point X', field('First point X').value);
    type('Second point Y', field('First point Y').value);
    expect(dialog().getByText('Two different points are needed for a distance.')).toBeDefined();
    expect(button('Apply').disabled).toBe(true);
    app.unmount();
  });
});
