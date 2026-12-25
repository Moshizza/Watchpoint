import 'vitest-canvas-mock';
import { act, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { synopticsExtension } from './extension.tsx';

const document = (name: string) => ({
  schemaVersion: 1,
  id: 'p1',
  kind: 'plan',
  name: { en: name },
  canvas: { width: 100, height: 100 },
  layers: [{ id: 'l', name: {} }],
  elements: [
    { id: 'e', type: 'device', layer: 'l', device: 'd1', label: { en: 'Front door' } },
    { id: 'b', type: 'commandButton', layer: 'l', device: 'd1', command: 'lock.unlock', text: { en: 'Unlock' } },
  ],
});

let reads = 0;
const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/synoptics': () => ({ items: [{ id: 'p1', name: { en: 'Ground floor' } }], nextCursor: null }),
  'GET /api/v1/synoptics/{id}': () => {
    reads += 1;
    return { version: reads, document: document(`Ground floor ${String(reads)}`) };
  },
};

const open = (path: string, extra: Record<string, Handler> = {}) =>
  renderOperation({
    routes: { ...routes, ...extra },
    signedIn: true,
    initialEntries: [path],
    extensions: [synopticsExtension],
  });

const item = (view: string, removed = false) => ['p1', 1, view, removed];

describe('plan pages', () => {
  it('SYN-U-151 opens a plan the topic announces, reads it again after a change and closes it on a removal', async () => {
    reads = 0;
    const app = await open('/synoptics/p1');
    const decode = (raw: unknown[]) => ({ id: raw[0], version: raw[1], view: raw[2], removed: raw[3] });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [decode(item('a'))], 1));
    expect(await screen.findByRole('heading', { name: 'Ground floor 1' })).toBeDefined();
    const list = screen.getByRole('navigation', { name: 'On this plan' });
    expect(within(list).getByRole('link', { name: /Front door.*\(state unknown\)/ })).toBeDefined();

    // A button that commands a device is not the device: no link, no state.
    expect(within(list).getAllByRole('link')).toHaveLength(1);
    expect(within(list).getByText('Unlock')).toBeDefined();

    act(() => app.live.emitDelta('synoptics', decode(item('b')), 2));
    expect(await screen.findByRole('heading', { name: 'Ground floor 2' })).toBeDefined();

    act(() => app.live.emitDelta('synoptics', decode(item('b', true)), 3));
    expect(await screen.findByText('This plan is not available')).toBeDefined();
    expect(screen.queryByText(/Ground floor/)).toBeNull();
  });

  it('SYN-U-152 shows nothing of the plan between a resync and the new reading', async () => {
    reads = 0;
    const app = await open('/synoptics/p1');
    const snapshot = { id: 'p1', version: 1, view: 'a', removed: false };
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [snapshot], 1));
    await screen.findByRole('heading', { name: 'Ground floor 1' });

    act(() => app.live.emitResync('synoptics', 'rightsChanged'));
    expect(screen.queryByText(/Ground floor|Front door/)).toBeNull();
    expect(screen.getByText('Loading the plan…')).toBeDefined();

    act(() => app.live.emitSnapshot('synoptics', [snapshot], 2));
    expect(await screen.findByRole('heading', { name: 'Ground floor 2' })).toBeDefined();
  });

  it('SYN-U-153 lists the plans the server gives and reads the list again when the topic speaks', async () => {
    let rows = [{ id: 'p1', name: { en: 'Ground floor' } }];
    const app = await open('/synoptics', { 'GET /api/v1/synoptics': () => ({ items: rows, nextCursor: null }) });
    expect(await screen.findByRole('link', { name: 'Ground floor' })).toBeDefined();

    rows = [];
    act(() => app.live.emitResync('synoptics', 'rightsChanged'));
    expect(await screen.findByText('No plan to show')).toBeDefined();
  });

  it('SYN-U-156 offers the plans in the navigator, as a screen and not as a journal', async () => {
    const app = await open('/explore', {
      'GET /api/v1/me/permissions': () => ({ permissions: ['operate.devices.view'] }),
    });
    const navigator = await screen.findByRole('navigation', { name: 'Navigator' });
    expect(await within(navigator).findByRole('button', { name: 'Synoptics' })).toBeDefined();
    expect(within(navigator).queryByRole('group', { name: 'Journals' })).toBeNull();
    app.unmount();
  });

  it('SYN-U-155 closes a plan the server does not give', async () => {
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => problem(404, 'synoptics.document.not_found'),
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    expect(await screen.findByText('This plan is not available')).toBeDefined();
  });
});
