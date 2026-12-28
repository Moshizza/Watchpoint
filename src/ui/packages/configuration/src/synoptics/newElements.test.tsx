import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { problem, type Handler } from '@watchpoint/operation/testing';
import { lockRenewMs, lockWaitMs } from '../forms/useSoftLock.ts';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { planType } from './planStore.ts';

const addresses = {
  items: ['https://maps.example/site'],
  links: ['https://maps.example/site', 'http://intranet.example'],
};

const elements = () => screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
const drawing = () => screen.getByTestId('editor-canvas');
const open = async (more: Record<string, Handler> = {}, listed: object | Response = addresses) => {
  const server = planServer({ p1: planContent('p1', []), p2: planContent('p2', [], 'Roof') });
  server.addresses = listed;
  const app = await renderPlans(server, '/config/synoptics/p1', { routes: more });
  await elements();
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    /** What is on the plan once it is saved. */
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return (server.writes.at(-1)?.content as { elements: Record<string, unknown>[] }).elements;
    },
  };
};
/** Puts a new one into the middle by key, and gives its dialog. */
const put = (tool: string) => {
  fireEvent.click(screen.getByRole('button', { name: tool }));
  fireEvent.keyDown(drawing(), { key: 'Enter' });
  return within(screen.getByRole('dialog'));
};
const type = (field: HTMLElement, value: string) => fireEvent.change(field, { target: { value } });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('elements that need more than a place', () => {
  it('SYN-U-060 puts a link to another plan, with its text, and never one to the plan itself', async () => {
    const { app, saved } = await open();
    const dialog = put('Link');
    const add = dialog.getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    const plans = dialog.getByLabelText<HTMLSelectElement>('Plan');
    await waitFor(() => expect([...plans.options].map((o) => o.textContent)).toContain('Roof'));
    expect([...plans.options].map((o) => o.value)).not.toContain('p1');
    type(plans, 'p2');
    type(dialog.getByLabelText('Text in English'), 'To the roof');
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    fireEvent.click(add);
    expect(await saved()).toEqual([
      expect.objectContaining({
        type: 'link',
        layer: 'l',
        target: { synoptic: 'p2' },
        text: { en: 'To the roof' },
        w: 120,
        h: 80,
      }),
    ]);
    app.unmount();
  });

  it('SYN-U-292 a link goes only to an address the server lists, and says so before it is added', async () => {
    const { app, saved } = await open();
    const dialog = put('Link');
    type(dialog.getByLabelText('Leads to'), 'url');
    const [address, add] = [dialog.getByLabelText('Address'), dialog.getByRole('button', { name: 'Add' })];
    for (const wrong of ['https://elsewhere.example/', 'javascript:alert(1)', 'http://user@intranet.example/']) {
      type(address, wrong);
      await waitFor(() => expect(dialog.queryByText(/not on the list/)).not.toBeNull());
      expect(add).toHaveProperty('disabled', true);
    }
    type(address, ' http://intranet.example/doors ');
    expect(dialog.queryByText(/not on the list/)).toBeNull();
    fireEvent.click(add);
    expect(await saved()).toEqual([expect.objectContaining({ target: { url: 'http://intranet.example/doors' } })]);
    app.unmount();
  });

  it('SYN-U-297 when the list of addresses cannot be read, the form is checked here and the rest by the server', async () => {
    const { app, saved } = await open({}, problem(503, 'common.unavailable'));
    const dialog = put('Link');
    type(dialog.getByLabelText('Leads to'), 'url');
    const add = dialog.getByRole('button', { name: 'Add' });
    type(dialog.getByLabelText('Address'), 'javascript:alert(1)');
    await waitFor(() => expect(dialog.queryByText(/not on the list/)).not.toBeNull());
    expect(add).toHaveProperty('disabled', true);
    type(dialog.getByLabelText('Address'), 'https://maps.example/');
    fireEvent.click(add);
    expect(await saved()).toEqual([expect.objectContaining({ target: { url: 'https://maps.example/' } })]);
    app.unmount();
  });

  it('SYN-U-293 a widget asks for what it needs, and only a listed https page is shown', async () => {
    const { app, saved } = await open({
      'GET /api/v1/locations': () => ({
        items: [{ id: 'loc-1', parentId: null, name: { default: 'Hall', translations: {} }, kind: 'room' }],
        nextCursor: null,
      }),
    });
    let dialog = put('Widget');
    // A clock needs nothing.
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    dialog = put('Widget');
    type(dialog.getByLabelText('Kind'), 'stateCounters');
    const add = dialog.getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    const place = dialog.getByLabelText<HTMLSelectElement>('Location');
    await waitFor(() => expect(place.options.length).toBeGreaterThan(1));
    const location = place.options[1]?.value ?? '';
    type(place, location);
    fireEvent.click(add);
    dialog = put('Widget');
    type(dialog.getByLabelText('Kind'), 'alarmList');
    // Without a place it lists all.
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    dialog = put('Widget');
    type(dialog.getByLabelText('Kind'), 'webPage');
    // Listed for links, but not to be shown inside.
    type(dialog.getByLabelText('Address'), 'http://intranet.example/');
    await waitFor(() => expect(dialog.queryByText(/not on the list/)).not.toBeNull());
    type(dialog.getByLabelText('Address'), 'https://maps.example/site/a');
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    const what = (await saved()).map(({ type: kind, widget, location: at, filter, url }) =>
      Object.fromEntries(
        Object.entries({ type: kind, widget, location: at, filter, url }).filter(([, value]) => value !== undefined),
      ),
    );
    expect(what).toEqual([
      { type: 'widget', widget: 'clock' },
      { type: 'widget', widget: 'stateCounters', location },
      { type: 'widget', widget: 'alarmList' },
      { type: 'widget', widget: 'webPage', url: 'https://maps.example/site/a' },
    ]);
    app.unmount();
  });

  const upload = (more: Record<string, Handler> = {}): Record<string, Handler> => ({
    'POST /api/v1/files/uploads': () => ({ uploadId: 'u1', chunkSize: 1_000, fileId: null }),
    'PUT /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
    'POST /api/v1/files/uploads/{id}/complete': () => ({ id: 'f1' }),
    'DELETE /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
    ...more,
  });
  const picture = (name = 'map.png', kind = 'image/png') => new File(['picture'], name, { type: kind });
  const choose = (field: HTMLElement, file: File) => fireEvent.change(field, { target: { files: [file] } });

  it('SYN-U-294 sends the picture to the files of plans and keeps its proportions', async () => {
    const close = vi.fn();
    vi.stubGlobal('createImageBitmap', () => Promise.resolve({ width: 400, height: 100, close }));
    const { app, saved } = await open(upload());
    const dialog = put('Image');
    choose(dialog.getByLabelText(/^Picture/), picture());
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    const sent = app.server.requests.find((r) => r.url.pathname === '/api/v1/files/uploads');
    expect(sent?.body).toMatchObject({ name: 'map.png', category: 'synoptic.plan', contentType: 'image/png' });
    // In the box that was drawn, as wide as it is, not pulled out of shape.
    expect(await saved()).toEqual([expect.objectContaining({ type: 'image', file: 'f1', w: 120, h: 30 })]);
    expect(close).toHaveBeenCalled();
    app.unmount();
  });

  it('SYN-U-304 a drawing in SVG keeps its proportions too, looked at as a picture only', async () => {
    const sources: string[] = [];
    vi.stubGlobal(
      'Image',
      class {
        src = '';
        naturalWidth = 50;
        naturalHeight = 100;
        decode() {
          sources.push(this.src);
          return Promise.resolve();
        }
      },
    );
    const { app, saved } = await open(upload());
    const dialog = put('Image');
    choose(dialog.getByLabelText(/^Picture/), new File(['<svg/>'], 'floor.svg', { type: 'image/svg+xml' }));
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await saved()).toEqual([expect.objectContaining({ file: 'f1', w: 40, h: 80 })]);
    expect(sources).toContain('data:image/svg+xml;charset=utf-8,%3Csvg%2F%3E');
    app.unmount();
  });

  it('SYN-U-295 a picture that is refused is said and can be tried again; what is no picture is not sent', async () => {
    let refused = true;
    const { app, saved } = await open(
      upload({
        'POST /api/v1/files/uploads/{id}/complete': () =>
          refused ? problem(422, 'files.content.rejected') : { id: 'f2' },
      }),
    );
    const dialog = put('Image');
    const field = dialog.getByLabelText(/^Picture/);
    choose(field, picture('notes.txt', 'text/plain'));
    expect(dialog.getByRole('alert')).toBeDefined();
    expect(dialog.getByRole('button', { name: 'Add' })).toHaveProperty('disabled', true);
    choose(field, picture());
    expect(dialog.queryByRole('alert')).toBeNull();
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    expect(await dialog.findByRole('alert')).toBeDefined();
    refused = false;
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await saved()).toEqual([expect.objectContaining({ file: 'f2' })]);
    app.unmount();
  });

  it('SYN-U-303 a picture that arrives while the lock is lost waits in the dialog and is not sent again', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let held = true;
      let finish: (answer: Response) => void = () => undefined;
      const lock = { id: 'lock-1', ref: { type: planType, id: 'p1' }, user: 'user-1', userName: 'Me' };
      const { app, saved } = await open(
        upload({
          'PUT /api/v1/files/uploads/{id}': () => new Promise<Response>((resolve) => (finish = resolve)),
          'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
            held
              ? lock
              : params['objectId'] === 'renew'
                ? problem(404, 'config.lock.not_found')
                : problem(503, 'common.unavailable'),
          // A lock that is lost is looked up before it is asked for again.
          'GET /api/v1/config/locks/{type}/{objectId}': () => (held ? lock : new Response(null, { status: 204 })),
        }),
      );
      const dialog = put('Image');
      choose(dialog.getByLabelText(/^Picture/), picture());
      const add = dialog.getByRole('button', { name: 'Add' });
      fireEvent.click(add);
      await dialog.findByRole('progressbar');
      const editable = () => screen.getByTestId('plan-editor').dataset['editable'];
      held = false;
      await act(() => vi.advanceTimersByTimeAsync(lockRenewMs));
      await waitFor(() => expect(editable()).toBe('false'));
      finish(new Response(null, { status: 204 }));
      await waitFor(() => expect(dialog.queryByRole('progressbar')).toBeNull());
      expect(dialog.getByText(/cannot be changed now/)).toBeDefined();
      expect(add).toHaveProperty('disabled', true);
      held = true;
      await act(() => vi.advanceTimersByTimeAsync(lockWaitMs * 2));
      await waitFor(() => expect(editable()).toBe('true'));
      expect(dialog.queryByText(/cannot be changed now/)).toBeNull();
      fireEvent.click(add);
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      expect(await saved()).toEqual([expect.objectContaining({ type: 'image', file: 'f1' })]);
      expect(app.server.requests.filter((r) => r.url.pathname === '/api/v1/files/uploads')).toHaveLength(1);
      app.unmount();
    } finally {
      vi.useRealTimers();
    }
  });

  it('SYN-U-296 closing the dialog stops the sending, and nothing comes onto the plan', async () => {
    let finish: (answer: Response) => void = () => undefined;
    const { app } = await open(
      upload({
        'PUT /api/v1/files/uploads/{id}': () => new Promise<Response>((resolve) => (finish = resolve)),
      }),
    );
    const dialog = put('Image');
    choose(dialog.getByLabelText(/^Picture/), picture());
    fireEvent.click(dialog.getByRole('button', { name: 'Add' }));
    await dialog.findByRole('progressbar');
    fireEvent.click(dialog.getByRole('button', { name: 'Cancel' }));
    finish(new Response(null, { status: 204 }));
    await waitFor(() => expect(app.server.requests.map((r) => r.method)).toContain('DELETE'));
    expect(app.server.requests.some((r) => r.url.pathname.endsWith('/complete'))).toBe(false);
    expect((await elements()).options).toHaveLength(0);
    app.unmount();
  });
});
