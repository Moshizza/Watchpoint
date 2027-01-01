import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { device, liveState, loc } from '../test-support/fixtures.ts';
import { renderOperation } from '../test-support/harness.tsx';

const tree = {
  'GET /api/v1/locations': () => ({
    items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B')],
    nextCursor: null,
  }),
};
const lastQuery = (h: Awaited<ReturnType<typeof renderOperation>>) =>
  h.server.requests.filter((r) => r.url.pathname === '/api/v1/devices').at(-1)?.url.searchParams;

describe('device list', () => {
  it('UIO-U-017 columns, and live state only for rendered rows', async () => {
    const many = Array.from({ length: 60 }, (_, i) =>
      device(`d${String(i).padStart(2, '0')}`, `Door ${String(i).padStart(2, '0')}`),
    );
    const h = await renderOperation({
      signedIn: true,
      typesBundle: { types: { door: { sensor: { name: 'Door sensor' } } } },
      routes: {
        ...tree,
        'GET /api/v1/devices': () => ({ items: many, nextCursor: null }),
        'GET /api/v1/servers': () => ({
          items: [
            {
              id: 'srv-1',
              connectionId: 'c',
              name: null,
              displayName: 'NVR 1',
              vendorName: '',
              nativeId: 'n',
              locationId: 'loc-a',
              enabled: true,
              maintenance: false,
            },
          ],
          nextCursor: null,
        }),
      },
    });
    const grid = await screen.findByRole('grid');
    expect(
      within(grid)
        .getAllByRole('columnheader')
        .map((c) => c.textContent),
    ).toEqual(['Favourite', 'State', 'Name', 'Type', 'Location', 'Server', 'Value', 'Last change']);
    await within(grid).findByText('Door 00');
    expect(within(grid).getAllByText('Door sensor').length).toBeGreaterThan(0);
    const location = within(grid).getAllByText('Campus / Building B')[0] as HTMLElement;
    expect(location.getAttribute('title')).toBe('Campus / Building B');
    expect(within(grid).getAllByText('NVR 1').length).toBeGreaterThan(0);

    const subscribed = () => (h.live.subscriptions.get('devices')?.filter as { ids?: string[] } | undefined)?.ids ?? [];
    await waitFor(() => {
      expect(subscribed().length).toBeGreaterThan(0);
    });
    // 60 devices are loaded, but only the rows the grid renders are subscribed.
    expect(subscribed().length).toBeLessThan(60);
    expect(subscribed()).toContain('d00');
    act(() => {
      h.live.emitSnapshot('devices', [liveState('d00', 'alarm')], 1);
    });
    await waitFor(() => {
      expect(within(grid).getAllByText('Alarm').length).toBeGreaterThan(0);
    });
  });

  it('UIO-U-138 the time since the last change goes on, and is never ahead', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true, now: new Date('2026-01-02T10:00:00Z') });
    try {
      const h = await renderOperation({
        signedIn: true,
        routes: { ...tree, 'GET /api/v1/devices': () => ({ items: [device('d1', 'Door one')], nextCursor: null }) },
      });
      await screen.findByText('Door one');
      await waitFor(() => expect(h.live.subscriptions.has('devices')).toBe(true));
      const changed = (updatedAt: string, sequence: number) => {
        act(() => h.live.emitSnapshot('devices', [{ ...liveState('d1', 'normal'), updatedAt }], sequence));
      };
      // The clock of the server may be a little ahead of this one.
      changed('2026-01-02T10:00:30Z', 1);
      expect(await screen.findByText('now')).not.toBeNull();
      act(() => void vi.advanceTimersByTime(5.5 * 60_000));
      expect(await screen.findByText('5 minutes ago')).not.toBeNull();
      changed('2026-01-02T10:06:00Z', 2);
      expect(await screen.findByText('now')).not.toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-018 filters map to API query parameters', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      initialEntries: ['/explore/locations/loc-a'],
      routes: { ...tree, 'GET /api/v1/devices': () => ({ items: [device('d1', 'Door one')], nextCursor: null }) },
    });
    await screen.findByText('Door one');
    expect(lastQuery(h)?.get('location')).toBe('loc-a');
    await user.type(screen.getByLabelText('Text'), 'door');
    await user.click(screen.getByRole('button', { name: 'Filter' }));
    await user.type(screen.getByLabelText('Category'), 'access');
    await user.type(screen.getByLabelText('Tag'), 'vip');
    await user.click(screen.getByLabelText('In maintenance'));
    await user.click(screen.getByLabelText('Disabled'));
    // UIO-U-183: the button says how many are set.
    expect(screen.getByText('Filter').textContent).toContain('4');
    await waitFor(() => {
      const q = lastQuery(h);
      expect(q?.get('text')).toBe('door');
      expect(q?.get('category')).toBe('access');
      expect(q?.get('tag')).toBe('vip');
      expect(q?.get('maintenance')).toBe('true');
      expect(q?.get('enabled')).toBe('false');
      expect(q?.get('location')).toBe('loc-a');
    });
  });

  it('UIO-U-186 a click on a row shows the device at the side, the arrows only move, a control in the row keeps its click', async () => {
    const user = userEvent.setup();
    await renderOperation({
      signedIn: true,
      routes: {
        ...tree,
        'GET /api/v1/devices': () => ({
          items: [device('d1', 'Door one'), device('d2', 'Door two')],
          nextCursor: null,
        }),
        'GET /api/v1/devices/d1': () => device('d1', 'Door one'),
        'GET /api/v1/devices/d2': () => device('d2', 'Door two'),
      },
    });
    const side = within(await screen.findByTestId('app-shell-context-panel'));
    const cell = await screen.findByRole('row', { name: /Door two/ });
    await user.click(screen.getByRole('button', { name: /Add .*Door one.* to favourites/ }));
    expect(side.queryByRole('heading')).toBeNull();

    await user.click(within(cell).getAllByRole('cell').at(-1) as HTMLElement);
    expect(await side.findByRole('heading', { name: 'Door two' })).toBeTruthy();
    expect(screen.getAllByRole('row', { selected: true })).toHaveLength(1);
    await user.click(
      within(screen.getByRole('row', { name: /Door one/ }))
        .getAllByRole('cell')
        .at(-1) as HTMLElement,
    );
    expect(await side.findByRole('heading', { name: 'Door one' })).toBeTruthy();
    expect(screen.getAllByRole('row', { selected: true })).toHaveLength(1);
    screen.getByTestId('data-grid').focus();
    await user.keyboard('{ArrowDown}');
    expect(side.getByRole('heading', { name: 'Door one' })).toBeTruthy();
  });

  it('UIO-U-019 infinite scroll with cursors', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      routes: {
        ...tree,
        'GET /api/v1/devices': ({ url }) =>
          url.searchParams.get('cursor') === 'c2'
            ? { items: [device('d2', 'Door two')], nextCursor: null }
            : { items: [device('d1', 'Door one')], nextCursor: 'c2' },
      },
    });
    await screen.findByText('Door one');
    await user.click(screen.getByText('Load more'));
    expect(await screen.findByText('Door two')).not.toBeNull();
    expect(screen.getByText('Door one')).not.toBeNull();
    expect(lastQuery(h)?.get('cursor')).toBe('c2');
    expect(screen.queryByText('Load more')).toBeNull();
  });

  it('UIO-U-020 sort maps to the sort parameter', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      routes: { ...tree, 'GET /api/v1/devices': () => ({ items: [device('d1', 'Door one')], nextCursor: null }) },
    });
    await screen.findByText('Door one');
    const header = screen.getByRole('columnheader', { name: 'Name' });
    await user.click(header);
    await waitFor(() => {
      expect(lastQuery(h)?.get('sort')).toBe('name');
    });
    await user.click(header);
    await waitFor(() => {
      expect(lastQuery(h)?.get('sort')).toBe('-name');
    });
    await user.click(screen.getByRole('columnheader', { name: 'Type' }));
    await waitFor(() => {
      expect(lastQuery(h)?.get('sort')).toBe('type');
    });
  });

  it('UIO-U-021 favourites add and remove, persisted', async () => {
    const user = userEvent.setup();
    const routes = { ...tree, 'GET /api/v1/devices': () => ({ items: [device('d1', 'Door one')], nextCursor: null }) };
    const h = await renderOperation({ signedIn: true, routes });
    await screen.findByText('Door one');
    await user.click(screen.getByRole('button', { name: /Add .*Door one.* to favourites/ }));
    expect(JSON.parse(h.storage.data.get('wp.user-1.favourites') ?? '[]')).toEqual([{ id: 'd1', label: 'Door one' }]);
    await user.click(screen.getByRole('radio', { name: 'Favourites' }));
    expect(within(screen.getByRole('list', { name: 'Favourites' })).getByText('Door one')).not.toBeNull();
    h.unmount();

    // A new session of the same user still has it; removing clears it.
    const again = await renderOperation({ signedIn: true, routes, storage: Object.fromEntries(h.storage.data) });
    await within(await screen.findByRole('grid')).findByText('Door one');
    const star = screen.getByRole('button', { name: /Remove .*Door one.* from favourites/ });
    expect(star.getAttribute('aria-pressed')).toBe('true');
    await user.click(star);
    expect(JSON.parse(again.storage.data.get('wp.user-1.favourites') ?? 'null')).toEqual([]);
  });
});
