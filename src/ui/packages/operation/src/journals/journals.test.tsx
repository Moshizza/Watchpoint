import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { device, loc } from '../test-support/fixtures.ts';
import { renderOperation, type Handler } from '../test-support/harness.tsx';
import { journalsExtension } from './extension.tsx';

const journalEvent = {
  id: 'e-1',
  sequence: 1,
  kind: 'openable.forced',
  category: 'device',
  severity: 'warning',
  sourceTime: null,
  receivedTime: '2026-12-09T11:00:00.000Z',
  source: {
    entityId: 'd1',
    isServer: false,
    displayName: 'Front door',
    typeId: 'door.sensor',
    locationId: 'loc-b',
    locationNames: ['Campus', 'Building B'],
    serverId: 'srv-1',
    tagKeys: [],
  },
  origin: 'connection',
  originId: null,
  payload: {},
  title: { key: 'capabilities.openable.events.forced.title', args: {} },
  masked: false,
  personalDataFields: [],
};

const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({
    items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B')],
    nextCursor: null,
  }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices/{id}': ({ params }) => device(params['id'] ?? '', 'Front door'),
  'GET /api/v1/devices/{id}/state': () => ({ lastEvents: {} }),
  'GET /api/v1/devices/{id}/links': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/me/permissions': () => ({ permissions: ['operate.events.view'] }),
  'GET /api/v1/devices/{id}/commands': () => [
    {
      command: 'openable.open',
      risk: 'normal',
      batchable: true,
      requiresReason: false,
      stepUp: false,
      parameters: null,
    },
  ],
  'GET /api/v1/events': () => ({ items: [journalEvent], nextCursor: null }),
};

const open = (path: string) =>
  renderOperation({ signedIn: true, extensions: [journalsExtension], initialEntries: [path], routes });

describe('shell integration', () => {
  it('UIO-U-109 the navigator opens the journals, each entry with its permission', async () => {
    const user = userEvent.setup();
    const allowed = (permissions: string[]) =>
      renderOperation({
        signedIn: true,
        extensions: [journalsExtension],
        initialEntries: ['/'],
        routes: { ...routes, 'GET /api/v1/me/permissions': () => ({ permissions }) },
      });

    const events = await allowed(['operate.events.view']);
    const journals = await screen.findByRole('group', { name: 'Journals' });
    expect(within(journals).queryByRole('button', { name: 'Commands' })).toBeNull();
    await user.click(within(journals).getByRole('button', { name: 'Events' }));
    expect(await screen.findByTestId('event-journal')).toBeTruthy();
    events.unmount();

    const commands = await allowed(['commands.openable.open']);
    const section = await screen.findByRole('group', { name: 'Journals' });
    expect(within(section).queryByRole('button', { name: 'Events' })).toBeNull();
    await user.click(within(section).getByRole('button', { name: 'Commands' }));
    expect(await screen.findByTestId('command-journal')).toBeTruthy();
    commands.unmount();

    const none = await allowed([]);
    await screen.findByRole('navigation', { name: 'Navigator' });
    await waitFor(() =>
      expect(none.server.requests.some((r) => r.url.pathname === '/api/v1/me/permissions')).toBe(true),
    );
    expect(screen.queryByRole('group', { name: 'Journals' })).toBeNull();
  });

  it('UIO-U-095 device page events and commands tabs filtered by device', async () => {
    const user = userEvent.setup();
    const h = await open('/devices/d1');
    await screen.findByRole('heading', { name: 'Front door', level: 1 });

    await user.click(screen.getByRole('tab', { name: 'Events' }));
    await waitFor(() => expect(h.live.subscriptions.get('events')?.filter).toEqual({ entity: ['d1'] }));
    act(() => h.live.emitSnapshot('events', [journalEvent], 1));
    expect(await screen.findAllByTestId('event-row')).toHaveLength(1);
    // The device filter is fixed by the tab.
    expect(screen.queryByTestId('event-filter-entity')).toBeNull();

    await user.click(screen.getByRole('radio', { name: 'History' }));
    await waitFor(() => {
      const query = h.server.requests.find((r) => r.method === 'GET' && r.url.pathname === '/api/v1/events');
      expect(query?.url.searchParams.get('entity')).toBe('d1');
    });

    await user.click(screen.getByRole('tab', { name: 'Commands' }));
    const commands = await screen.findByTestId('device-commands');
    expect(within(commands).getAllByRole('button').length).toBeGreaterThan(0);
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/devices/d1/commands')).toBe(true);
  });

  it('UIO-U-086 the event journal is a shell route', async () => {
    const h = await open('/events');
    expect(await screen.findByTestId('event-journal')).toBeTruthy();
    await waitFor(() => expect(h.live.subscriptions.get('events')?.filter).toEqual({}));
  });

  it('UIO-U-084 the command journal is a shell route fed by my commands', async () => {
    const h = await open('/commands');
    expect(await screen.findByTestId('journal-filter-text')).toBeTruthy();
    await waitFor(() => expect(h.live.subscriptions.get('commands')?.filter).toEqual({ mine: true }));
    // Without commands.viewAll the "all commands" view is not offered.
    await waitFor(() => expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/me/permissions')).toBe(true));
    expect(screen.queryByRole('radio', { name: 'All commands' })).toBeNull();
  });
});
