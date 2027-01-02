import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { device, loc } from '../test-support/fixtures.ts';
import { renderOperation } from '../test-support/harness.tsx';

const tree = {
  'GET /api/v1/locations': () => ({
    items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B'), loc('loc-c', 'loc-b', 'Room C')],
    nextCursor: null,
  }),
};
const emptyPage = { items: [], nextCursor: null };
const devicesRoute = {
  'GET /api/v1/devices': () => ({ items: [device('d1', 'Door one'), device('d2', 'Door two')], nextCursor: null }),
};

const devicesRequests = (h: Awaited<ReturnType<typeof renderOperation>>) =>
  h.server.requests.filter((r) => r.url.pathname === '/api/v1/devices').map((r) => r.url.searchParams);

describe('navigator', () => {
  it('UIO-U-013 location tree renders the whole tree lazily', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({ signedIn: true, routes: { ...tree, ...devicesRoute } });
    const nav = await screen.findByRole('tree', { name: 'Locations' });
    await within(nav).findByText('Campus');
    expect(
      within(nav)
        .getAllByRole('treeitem')
        .map((i) => i.textContent),
    ).toEqual(['Campus']);
    // One request loaded the whole tree.
    expect(h.server.requests.filter((r) => r.url.pathname === '/api/v1/locations')).toHaveLength(1);
    await user.click(within(nav).getByRole('button', { name: 'Expand' }));
    expect(
      within(nav)
        .getAllByRole('treeitem')
        .map((i) => i.textContent),
    ).toEqual(['Campus', 'Building B']);
    await user.click(within(nav).getAllByRole('button', { name: 'Expand' })[0] as HTMLElement);
    expect(within(nav).getAllByRole('treeitem')).toHaveLength(3);
    expect(h.server.requests.filter((r) => r.url.pathname === '/api/v1/locations')).toHaveLength(1);
  });

  it('UIO-U-014 aggregated state comes from the aggregates topic for visible nodes only', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({ signedIn: true, routes: { ...tree, ...devicesRoute } });
    const nav = await screen.findByRole('tree', { name: 'Locations' });
    const scopes = () =>
      ((h.live.subscriptions.get('aggregates')?.filter as { scopes?: { id: string }[] } | undefined)?.scopes ?? []).map(
        (s) => s.id,
      );
    await waitFor(() => {
      expect(scopes()).toEqual(['loc-a']);
    });
    act(() => {
      h.live.emitSnapshot(
        'aggregates',
        [{ kind: 'location', scopeId: 'loc-a', total: 3, byState: { alarm: 1, normal: 2 } }],
        1,
      );
    });
    await waitFor(() => {
      expect(within(nav).getByTestId('aggregate').getAttribute('data-state')).toBe('alarm');
    });
    expect(within(nav).getByTestId('aggregate').textContent).toContain('1');
    // A part of the place is not seen: it does not look well.
    act(() => {
      h.live.emitSnapshot(
        'aggregates',
        [{ kind: 'location', scopeId: 'loc-a', total: 3, byState: { unknown: 1, normal: 2 } }],
        2,
      );
    });
    await waitFor(() => {
      expect(within(nav).getByTestId('aggregate').getAttribute('data-state')).toBe('unknown');
    });
    await user.click(within(nav).getByRole('button', { name: 'Expand' }));
    await waitFor(() => {
      expect(scopes()).toEqual(['loc-a', 'loc-b']);
    });
    expect(scopes()).not.toContain('loc-c');
  });

  it('UIO-U-015 server tree: connection, servers, device roots, lazy children', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      routes: {
        ...tree,
        'GET /api/v1/servers': () => ({
          items: [
            {
              id: 'srv-1',
              type: { id: 'generic.server', version: '1.0.0' },
              connectionId: 'conn-1',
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
        'GET /api/v1/connections': () => ({ items: [{ id: 'conn-1', name: 'ONVIF site' }], nextCursor: null }),
        'GET /api/v1/devices': ({ url }) => {
          const q = url.searchParams;
          if (q.get('parent') === 'cam-1') {
            return { items: [device('ch-1', 'Channel 1')], nextCursor: null };
          }
          return q.get('roots') === 'true' ? { items: [device('cam-1', 'Camera 1')], nextCursor: null } : emptyPage;
        },
      },
    });
    await user.click(await screen.findByRole('radio', { name: 'Servers' }));
    const nav = await screen.findByRole('tree', { name: 'Servers' });
    await waitFor(() => {
      expect(within(nav).getByText('ONVIF site')).not.toBeNull();
    });
    await user.click(within(nav).getByRole('button', { name: 'Expand' }));
    expect(within(nav).getByText('NVR 1')).not.toBeNull();
    await user.click(within(nav).getAllByRole('button', { name: 'Expand' })[0] as HTMLElement);
    expect(await within(nav).findByText('Camera 1')).not.toBeNull();
    expect(devicesRequests(h).some((q) => q.get('server') === 'srv-1' && q.get('roots') === 'true')).toBe(true);
    await user.click(within(nav).getAllByRole('button', { name: 'Expand' })[0] as HTMLElement);
    expect(await within(nav).findByText('Channel 1')).not.toBeNull();
    expect(devicesRequests(h).some((q) => q.get('parent') === 'cam-1')).toBe(true);
  });

  it('UIO-U-214 the servers of scripts stand together and not under a connection', async () => {
    const user = userEvent.setup();
    const server = (id: string, type: string, connectionId: string) => ({
      id,
      type: { id: type, version: '1.0.0' },
      connectionId,
      name: null,
      displayName: id,
      vendorName: '',
      nativeId: 'n',
      locationId: 'loc-a',
      enabled: true,
      maintenance: false,
    });
    await renderOperation({
      signedIn: true,
      routes: {
        ...tree,
        'GET /api/v1/servers': () => ({
          items: [
            server('counter', 'virtual.server', 'script-1'),
            server('NVR 1', 'generic.server', 'conn-1'),
            server('weather', 'virtual.server', 'script-2'),
          ],
          nextCursor: null,
        }),
        'GET /api/v1/connections': () => ({ items: [{ id: 'conn-1', name: 'ONVIF site' }], nextCursor: null }),
      },
    });
    await user.click(await screen.findByRole('radio', { name: 'Servers' }));
    const nav = await screen.findByRole('tree', { name: 'Servers' });
    const scripts = (await within(nav).findByText('Scripts')).closest('[role="treeitem"]') as HTMLElement;
    expect(within(nav).getAllByRole('treeitem')).toHaveLength(2);
    await user.click(within(scripts).getByRole('button', { name: 'Expand' }));
    expect(within(nav).getByText('counter')).not.toBeNull();
    expect(within(nav).getByText('weather')).not.toBeNull();
    expect(within(nav).queryByText('NVR 1')).toBeNull();
  });

  it('UIO-U-016 selecting a node shows the device list for that scope', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({ signedIn: true, routes: { ...tree, ...devicesRoute } });
    const nav = await screen.findByRole('tree', { name: 'Locations' });
    await user.click(await within(nav).findByText('Campus'));
    await waitFor(() => {
      expect(devicesRequests(h).some((q) => q.get('location') === 'loc-a')).toBe(true);
    });
    expect(await screen.findByText('Door one')).not.toBeNull();
    expect(screen.getAllByRole('tab')[0]?.textContent).toBe('Campus');
  });
});
