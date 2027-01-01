import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem, type Handler } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { device } from '../test-support/registry.tsx';

const library = {
  types: ['ac.door', 'acme.turnstile'],
  site: [{ file: 'f-logo', name: 'logo.svg', contentType: 'image/svg+xml' }],
  smart: [],
};
const open = async (
  elements: object[] = [],
  more: Record<string, Handler> = {},
  symbols: object | Response = library,
) => {
  const server = planServer({ p1: planContent('p1', elements) });
  server.library = symbols;
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices/{id}': () => device('d1', 'Door 1'),
      'GET /api/v1/types/{id}/versions/{version}': () => cameraType,
      ...more,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return (server.writes.at(-1)?.content as { elements: Record<string, unknown>[] }).elements;
    },
  };
};
const dialog = () => within(screen.getByRole('dialog'));
const put = (tool: string) => {
  fireEvent.click(screen.getByRole('button', { name: tool }));
  fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'Enter' });
};
const select = async (id: string) => {
  const list = await screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === id;
  });
  fireEvent.change(list);
};
const change = async (id: string) => {
  await select(id);
  fireEvent.click(within(screen.getByTestId('properties')).getByRole('button', { name: 'Change…' }));
};
const press = (name: string) => fireEvent.click(dialog().getByRole('button', { name }));

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('symbols and icons', () => {
  it('SYN-U-084 gives a device another symbol of the library, or that of its type again; one that is gone stays', async () => {
    const { app, saved } = await open([
      { type: 'device', device: 'd1' },
      { type: 'device', device: 'd1', symbol: 'ac.door' },
      { type: 'device', device: 'd1', symbol: 'old.symbol' },
    ]);
    const symbol = () => dialog().getByLabelText<HTMLSelectElement>('Symbol');
    await change('e0');
    await waitFor(() => expect([...symbol().options].map((o) => o.value)).toEqual(['', 'ac.door', 'acme.turnstile']));
    expect(symbol().value).toBe('');
    fireEvent.change(symbol(), { target: { value: 'acme.turnstile' } });
    press('Apply');
    await change('e1');
    fireEvent.change(symbol(), { target: { value: '' } });
    press('Apply');
    await change('e2');
    expect(symbol().value).toBe('old.symbol');
    press('Apply');
    expect(await saved()).toEqual([
      { id: 'e0', layer: 'l', type: 'device', device: 'd1', symbol: 'acme.turnstile' },
      { id: 'e1', layer: 'l', type: 'device', device: 'd1' },
      { id: 'e2', layer: 'l', type: 'device', device: 'd1', symbol: 'old.symbol' },
    ]);
    app.unmount();
  });

  it('SYN-U-363 puts an icon, changes it, and gives a rule of a device one; one it does not know stays', async () => {
    const { app, saved } = await open([
      { type: 'device', device: 'd1', appearance: [{ when: { state: ['alarm'] }, icon: 'some-other' }] },
      { type: 'value', device: 'd1', property: 'occupancy.count' },
    ]);
    put('Icon');
    const add = dialog().getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    fireEvent.click(dialog().getByRole('radio', { name: 'Fire' }));
    fireEvent.click(add);
    await select('e0');
    const rules = within(screen.getByTestId('rules'));
    const edit = rules.getByRole('button', { name: /^Change rule 1/ });
    // The type of the device is read first.
    await waitFor(() => expect(edit).toHaveProperty('disabled', false));
    fireEvent.click(edit);
    expect(dialog().getByText(/some-other/)).toBeDefined();
    press('Apply');
    fireEvent.click(rules.getByRole('button', { name: 'New rule…' }));
    fireEvent.click(dialog().getByRole('radio', { name: 'Open door' }));
    press('Apply');
    // Only a device has a symbol whose place it takes.
    await select('e1');
    const another = within(screen.getByTestId('rules')).getByRole('button', { name: 'New rule…' });
    await waitFor(() => expect(another).toHaveProperty('disabled', false));
    fireEvent.click(another);
    expect(dialog().queryByRole('radio')).toBeNull();
    press('Cancel');
    const [first, , icon] = await saved();
    expect(first?.['appearance']).toEqual([
      { when: { state: ['alarm'] }, icon: 'some-other' },
      { when: { state: ['alarm'] }, icon: 'door-open' },
    ]);
    expect(icon).toMatchObject({ type: 'icon', icon: 'flame' });
    app.unmount();
  });

  it('SYN-U-085 puts a symbol of the site as a picture, and keeps one that is sent for every plan', async () => {
    // One that can be drawn, for the plan shows it.
    const bitmap = () =>
      Object.assign(document.createElement('canvas'), { width: 100, height: 100, close: () => undefined });
    vi.stubGlobal('createImageBitmap', () => Promise.resolve(bitmap()));
    const sent: { category?: string }[] = [];
    const { app, saved } = await open([], {
      'GET /api/v1/files/{id}/content': () => new Response('png', { headers: { 'Content-Type': 'image/png' } }),
      'POST /api/v1/files/uploads': ({ body }) => {
        sent.push(body as { category?: string });
        return { uploadId: 'u1', chunkSize: 1024 };
      },
      'PUT /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
      'POST /api/v1/files/uploads/{id}/complete': () => ({ id: 'f-new' }),
    });
    put('Image');
    const known = await dialog().findByLabelText<HTMLSelectElement>('Symbol of the site');
    expect([...known.options].map((o) => o.textContent)).toEqual(['None', 'logo.svg']);
    fireEvent.change(known, { target: { value: 'f-logo' } });
    press('Add');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    put('Image');
    const field = dialog().getByLabelText(/^Picture/);
    const keep = dialog().getByLabelText('Keep it as a symbol of the site, for every plan');
    fireEvent.click(keep);
    // It is no library for ever, which is said where it is chosen.
    expect(document.getElementById(keep.getAttribute('aria-describedby') ?? '')?.textContent).toMatch(
      /as long as a plan/,
    );
    // A symbol is smaller than a picture of a plan may be, and no photograph.
    fireEvent.change(field, { target: { files: [new File(['x'], 'photo.jpg', { type: 'image/jpeg' })] } });
    expect(dialog().getByRole('alert').textContent).toMatch(/at most 1 MB/);
    expect(dialog().getByRole('button', { name: 'Add' })).toHaveProperty('disabled', true);
    fireEvent.change(field, { target: { files: [new File(['x'], 'pump.png', { type: 'image/png' })] } });
    press('Add');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent).toEqual([expect.objectContaining({ name: 'pump.png', category: 'synoptic.symbol' })]);
    expect(await saved()).toEqual([
      expect.objectContaining({ type: 'image', file: 'f-logo', w: 80, h: 80 }),
      expect.objectContaining({ type: 'image', file: 'f-new', w: 80, h: 80 }),
    ]);
    app.unmount();
  });

  it('SYN-U-370 shows the chosen symbol of the site, and tells two of one name apart', async () => {
    const urls = { createObjectURL: vi.fn(() => 'blob:seen'), revokeObjectURL: vi.fn() };
    Object.assign(URL, urls);
    const site = ['f-1', 'f-2', 'f-3'].map((file, i) => ({
      file,
      name: i === 2 ? 'gate.svg' : 'pump.svg',
      contentType: 'image/svg+xml',
    }));
    const { app } = await open(
      [],
      {
        'GET /api/v1/files/{id}/content': ({ params }) =>
          params['id'] === 'f-3'
            ? problem(404, 'files.file.not_found')
            : new Response('<svg/>', { headers: { 'Content-Type': 'image/svg+xml' } }),
      },
      { ...library, site },
    );
    put('Image');
    const known = await dialog().findByLabelText<HTMLSelectElement>(/^Symbol of the site/);
    const plain = [...known.options].map((o) => o.textContent.replace(/[\u2066-\u2069]/g, ''));
    expect(plain).toEqual(['None', 'pump.svg (1)', 'pump.svg (2)', 'gate.svg']);
    fireEvent.change(known, { target: { value: 'f-2' } });
    // As a picture, never as part of the page.
    expect((await dialog().findByRole('img', { name: 'What this symbol looks like' })).getAttribute('src')).toBe(
      'blob:seen',
    );
    expect(screen.getByRole('dialog').querySelector('svg:not([aria-hidden])')).toBeNull();
    fireEvent.change(known, { target: { value: 'f-3' } });
    expect(await dialog().findByText('The symbol could not be shown.')).toBeDefined();
    expect(urls.revokeObjectURL).toHaveBeenCalledWith('blob:seen');
    press('Cancel');
    app.unmount();
  });

  it('SYN-U-364 without the library a device keeps its symbol, and a picture can still be sent', async () => {
    const { app } = await open(
      [{ type: 'device', device: 'd1', symbol: 'ac.door' }],
      {},
      problem(503, 'common.unavailable'),
    );
    await change('e0');
    expect(await dialog().findByText(/symbols could not be read/)).toBeDefined();
    expect(dialog().getByLabelText('Symbol')).toHaveProperty('value', 'ac.door');
    press('Apply');
    put('Image');
    expect(await dialog().findByText(/symbols could not be read/)).toBeDefined();
    expect(dialog().getByLabelText(/^Picture/)).toBeDefined();
    press('Cancel');
    app.unmount();
  });
});
