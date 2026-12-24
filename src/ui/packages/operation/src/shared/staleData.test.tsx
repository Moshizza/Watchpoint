import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { focusManager } from '@tanstack/react-query';
import { afterEach, describe, expect, it } from 'vitest';
import { device, liveState, loc } from '../test-support/fixtures.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';

const server = {
  id: 'srv-1',
  connectionId: 'c',
  name: null,
  displayName: 'NVR 1',
  vendorName: '',
  nativeId: 'n',
  locationId: 'loc-a',
  enabled: true,
  maintenance: false,
};
const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: [loc('loc-a', null, 'Campus')], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [server], nextCursor: null }),
  'GET /api/v1/devices/{id}': ({ params }) =>
    params['id'] === 'd2'
      ? device('d2', 'Lobby camera')
      : { ...device('d1', 'Front door', { serverId: 'srv-1' }), tags: [], attributes: {}, customFields: {} },
  'GET /api/v1/devices/{id}/state': () => ({
    lastEvents: { 'door.forced': { time: '2026-01-02T10:00:00Z', severity: 'alarm' } },
  }),
  'GET /api/v1/devices/{id}/links': () => ({
    items: [{ id: 'l1', kind: 'camera-of', fromId: 'd1', toId: 'd2' }],
    nextCursor: null,
  }),
  'GET /api/v1/devices': () => ({
    items: [device('c1', 'Child sensor', { serverId: 'srv-1', locationId: 'loc-a' })],
    nextCursor: null,
  }),
};

/** Renders the app; `fail(route, …)` makes a route fail from now on, `refetch` is what the window focus does. */
async function open(path = '/explore') {
  const failing = new Map<string, () => Response>();
  const h = await renderOperation({
    signedIn: true,
    initialEntries: [path],
    routes: Object.fromEntries(
      Object.entries(routes).map(([key, handler]) => [key, (call) => failing.get(key)?.() ?? handler(call)]),
    ),
  });
  const fail = (route: string, status: number, code: string) => {
    failing.set(route, () => problem(status, code));
  };
  const refetch = () => {
    act(() => {
      focusManager.setFocused(false);
      focusManager.setFocused(true);
    });
  };
  return { h, fail, refetch };
}

const refuse = 'common.forbidden';
const context = () => screen.getByLabelText('Selection details');
const list = () => screen.findByRole('region', { name: 'Devices' });

afterEach(() => {
  focusManager.setFocused(undefined);
});

describe('values while the live connection is lost', () => {
  it('UIO-U-100 the device list is marked stale', async () => {
    const { h } = await open();
    const devices = await list();
    await within(devices).findByText('Child sensor');
    await waitFor(() => {
      expect(h.live.subscriptions.get('devices')).toBeDefined();
    });
    act(() => {
      h.live.emitSnapshot(
        'devices',
        [
          liveState('c1', 'normal', {
            properties: {
              'door.battery': {
                value: { k: 'int', v: 5 },
                quality: 'good',
                sourceTime: null,
                receivedTime: '2026-01-02T10:00:01Z',
                lastSeen: null,
                sequence: 1,
              },
            },
          }),
        ],
        1,
      );
    });
    await within(devices).findByText('5');
    expect(within(devices).queryByTestId('stale-note')).toBeNull();

    act(() => {
      h.liveStatus.set('reconnecting');
    });

    expect(within(devices).getByTestId('stale-note')).not.toBeNull();
    expect(within(devices).getByTestId('stale-marker')).not.toBeNull();
  });

  it('UIO-U-100 the context panel is marked stale', async () => {
    const { h } = await open('/devices/d1');
    await within(context()).findByText('Front door');
    expect(within(context()).queryByTestId('stale-note')).toBeNull();

    act(() => {
      h.liveStatus.set('reconnecting');
    });

    expect(within(context()).getByTestId('stale-note')).not.toBeNull();
  });
});

describe('data a refetch may no longer show', () => {
  it('UIO-U-101 locations leave every view, the rest of the page stays', async () => {
    const { fail, refetch } = await open();
    const devices = await list();
    await within(devices).findByText('Child sensor');
    await waitFor(() => {
      expect(screen.getAllByText('Campus').length).toBeGreaterThan(1);
    });

    fail('GET /api/v1/locations', 403, refuse);
    refetch();

    await waitFor(() => {
      expect(screen.queryByText('Campus')).toBeNull();
    });
    expect(within(devices).getByText('Child sensor')).not.toBeNull();
  });

  it('UIO-U-101 servers leave every view, the rest of the page stays', async () => {
    const user = userEvent.setup();
    const { fail, refetch } = await open();
    await user.click(screen.getByRole('button', { name: 'Servers' }));
    const devices = await list();
    await within(devices).findByText('NVR 1');

    fail('GET /api/v1/servers', 403, refuse);
    refetch();

    await waitFor(() => {
      expect(screen.queryByText('NVR 1')).toBeNull();
    });
    expect(within(devices).getByText('Child sensor')).not.toBeNull();
  });

  it('UIO-U-101 device links leave the screen', async () => {
    const user = userEvent.setup();
    const { fail, refetch } = await open('/devices/d1');
    await user.click(await screen.findByRole('tab', { name: 'Links' }));
    await screen.findByRole('region', { name: 'camera-of' });

    fail('GET /api/v1/devices/{id}/links', 403, refuse);
    refetch();

    await waitFor(() => {
      expect(screen.queryByRole('region', { name: 'camera-of' })).toBeNull();
    });
    // A refusal is not "no links".
    expect(screen.queryByText('No linked devices')).toBeNull();
    expect(screen.getByRole('heading', { level: 1, name: 'Front door' })).not.toBeNull();
  });

  it('UIO-U-101 the device list leaves the screen', async () => {
    const { fail, refetch } = await open();
    const devices = await list();
    await within(devices).findByText('Child sensor');

    fail('GET /api/v1/devices', 403, refuse);
    refetch();

    await waitFor(() => {
      expect(screen.queryByText('Child sensor')).toBeNull();
    });
    expect(within(devices).getByRole('alert')).not.toBeNull();
    expect(screen.getAllByText('Campus').length).toBeGreaterThan(0);
  });

  it('UIO-U-101 last events leave the screen', async () => {
    const { h, fail, refetch } = await open('/devices/d1');
    await screen.findByRole('heading', { level: 1, name: 'Front door' });
    await waitFor(() => {
      expect(h.live.subscriptions.get('devices')).toBeDefined();
    });
    act(() => {
      h.live.emitSnapshot('devices', [liveState('d1', 'normal')], 1);
    });
    const events = await screen.findByRole('region', { name: 'Last events' });
    await within(events).findByRole('listitem');

    fail('GET /api/v1/devices/{id}/state', 403, refuse);
    refetch();

    await waitFor(() => {
      expect(within(events).queryByRole('listitem')).toBeNull();
    });
    expect(within(events).getByRole('alert')).not.toBeNull();
    expect(screen.getByRole('region', { name: 'Health' })).not.toBeNull();
  });

  it('UIO-U-102 a server fault keeps the device list, marked stale', async () => {
    const { fail, refetch } = await open();
    const devices = await list();
    await within(devices).findByText('Child sensor');

    fail('GET /api/v1/devices', 503, 'http.503');
    refetch();

    await within(devices).findByTestId('stale-note');
    expect(within(devices).getByText('Child sensor')).not.toBeNull();
  });
});
