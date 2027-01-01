import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { BulkCommands } from './BulkCommands.tsx';
import { CommandJournal } from './CommandJournal.tsx';
import { commonBatchableCommands } from './hooks.ts';
import type { CommandGroupItem, CommandState } from './model.ts';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { device } from '../test-support/fixtures.ts';
import { available, commandItem, fakeServer, json, problem, renderOperation } from './test-utils.tsx';

afterEach(cleanup);

function group(id: string, counters: Partial<CommandGroupItem> = {}): CommandGroupItem {
  return {
    id,
    command: 'openable.open',
    issuerUser: 'user-1',
    requestedAt: '2026-12-09T10:00:00Z',
    total: 2,
    succeeded: 0,
    failed: 0,
    timedOut: 0,
    verified: 0,
    unverified: 0,
    rejected: 0,
    pending: 2,
    retryOf: null,
    completedAt: null,
    ...counters,
  };
}

const devices = [
  { id: 'd1', name: 'Door 1' },
  { id: 'd2', name: 'Door 2' },
];

describe('bulk commands', () => {
  it('UIO-U-082 bulk command availability = intersection of batchable commands', async () => {
    expect(
      commonBatchableCommands([
        [available('openable.open'), available('openable.release'), available('lockable.lock', { batchable: false })],
        [available('openable.open'), available('lockable.lock', { batchable: false })],
      ]).map((a) => a.command),
    ).toEqual(['openable.open']);
    expect(commonBatchableCommands([])).toEqual([]);

    const server = fakeServer();
    server.on('GET /api/v1/devices/d1/commands', () =>
      json([
        available('openable.open'),
        available('openable.release'),
        available('lockable.lock', { batchable: false }),
      ]),
    );
    server.on('GET /api/v1/devices/d2/commands', () =>
      json([available('openable.open'), available('lockable.lock', { batchable: false })]),
    );
    await renderOperation(<BulkCommands devices={devices} />, { server });
    await waitFor(() => expect(screen.getAllByTestId('bulk-command-button')).toHaveLength(1));
    expect(screen.getByTestId('bulk-command-button').textContent).toBe('Open');
  });

  it('UIO-U-082 no common command', async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices/d1/commands', () => json([available('openable.open')]));
    server.on('GET /api/v1/devices/d2/commands', () => json([available('armable.disarm')]));
    await renderOperation(<BulkCommands devices={devices} />, { server });
    expect(await screen.findByText('No command is available on all selected devices.')).toBeTruthy();
  });

  it('UIO-U-083 bulk progress panel and retry failed', async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices/:id/commands', () => json([available('openable.open')]));
    server.on('POST /api/v1/commands', () => json({ id: 'g1', isGroup: true, state: 'queued', targetCount: 2 }, 202));
    const children: Record<string, { deviceId: string; commandId: string; state: CommandState }[]> = {
      g1: [
        { deviceId: 'd1', commandId: 'c1', state: 'queued' },
        { deviceId: 'd2', commandId: 'c2', state: 'queued' },
      ],
      g2: [{ deviceId: 'd2', commandId: 'c3', state: 'queued' }],
    };
    server.on('GET /api/v1/command-groups/:id', (r) => {
      const id = r.path.split('/').pop() ?? '';
      return json({ id, command: 'openable.open', children: children[id] ?? [] });
    });
    server.on('POST /api/v1/command-groups/:id/retry', () =>
      json({ id: 'g2', isGroup: true, state: 'queued', targetCount: 1 }, 202),
    );
    const view = await renderOperation(<BulkCommands devices={devices} />, { server });
    fireEvent.click(await screen.findByTestId('bulk-command-button'));
    await waitFor(() => expect(server.calls('POST', '/api/v1/commands')).toHaveLength(1));
    expect(server.calls('POST', '/api/v1/commands')[0]?.body).toMatchObject({
      target: { deviceIds: ['d1', 'd2'] },
      command: 'openable.open',
    });

    await screen.findByTestId('bulk-progress');
    expect(view.live.subscriptions.get('commandGroups')?.filter).toEqual({ ids: ['g1'] });
    act(() => view.live.emitSnapshot('commandGroups', [group('g1')], 1));
    expect(screen.getByTestId('bulk-progress-text').textContent).toBe('0 of 2 done');
    expect(screen.queryByTestId('bulk-retry')).toBeNull();

    // Both end: one succeeds, one fails; the children are fetched again and shown per device.
    children['g1'] = [
      { deviceId: 'd1', commandId: 'c1', state: 'succeeded' },
      { deviceId: 'd2', commandId: 'c2', state: 'failed' },
    ];
    act(() =>
      view.live.emitDelta(
        'commandGroups',
        group('g1', { succeeded: 1, failed: 1, pending: 0, completedAt: '2026-12-09T10:00:05Z' }),
        2,
      ),
    );
    await waitFor(() => expect(screen.getByTestId('bulk-progress-text').textContent).toBe('2 of 2 done'));
    await waitFor(() =>
      expect(screen.getAllByTestId('bulk-row').map((r) => [r.textContent?.replace(/[⁨⁩]/g, '')])).toEqual([
        ['Door 1Succeeded ✓'],
        ['Door 2Failed ✗'],
      ]),
    );

    fireEvent.click(screen.getByTestId('bulk-retry'));
    await waitFor(() => expect(server.calls('POST', '/api/v1/command-groups/g1/retry')).toHaveLength(1));
    // The panel now follows the retry group.
    await waitFor(() => expect(view.live.subscriptions.get('commandGroups')?.filter).toEqual({ ids: ['g2'] }));
  });
});

describe('command journal', () => {
  it('UIO-U-084 command journal own commands live', async () => {
    const view = await renderOperation(
      <CommandJournal canViewAll={false} deviceName={(id) => (id === 'dev-1' ? 'Door 1' : undefined)} />,
    );
    expect(view.live.subscriptions.get('commands')?.filter).toEqual({ mine: true });
    expect(screen.queryByRole('radio', { name: 'All commands' })).toBeNull();
    act(() =>
      view.live.emitSnapshot(
        'commands',
        [
          commandItem({
            id: 'a',
            requestedAt: '2026-12-09T10:00:00Z',
            completedAt: '2026-12-09T10:01:05Z',
            state: 'succeeded',
            arguments: { duration: { k: 'i32', v: 5 } },
            reason: 'Visitor',
          }),
          commandItem({ id: 'b', requestedAt: '2026-12-09T10:02:00Z', state: 'queued' }),
        ],
        1,
      ),
    );
    // Newest first; a delta adds a row live.
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toEqual(['b', 'a']);
    const first = screen.getAllByTestId('journal-row')[1];
    expect(first?.textContent).toContain('Door 1');
    expect(first?.textContent).toContain('Open');
    expect(first?.textContent).toContain('duration=5');
    expect(first?.textContent).toContain('Visitor');
    expect(first?.textContent).toContain('1 min 5 s');
    act(() => view.live.emitDelta('commands', commandItem({ id: 'c', requestedAt: '2026-12-09T10:03:00Z' }), 2));
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toEqual(['c', 'b', 'a']);

    // Filters: status and text.
    fireEvent.change(screen.getByTestId('journal-filter-state'), { target: { value: 'succeeded' } });
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toEqual(['a']);
    fireEvent.change(screen.getByTestId('journal-filter-state'), { target: { value: '' } });
    fireEvent.change(screen.getByTestId('journal-filter-text'), { target: { value: 'visitor' } });
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toEqual(['a']);
  });

  it('UIO-U-110 command journal shows devices by name', async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices', () => json({ items: [device('dev-1', 'Door 1')], nextCursor: null }));
    const view = await renderOperation(<CommandJournal canViewAll={false} />, { server });
    act(() =>
      view.live.emitSnapshot(
        'commands',
        [commandItem({ id: 'a', deviceId: 'dev-1' }), commandItem({ id: 'b', deviceId: 'dev-gone' })],
        1,
      ),
    );
    await waitFor(() => expect(screen.getByText('Door 1')).toBeTruthy());
    // A device the caller cannot read has no name, and its id says nothing to them.
    expect(screen.getByText('Unknown device')).toBeTruthy();
    expect(screen.queryByText('dev-gone')).toBeNull();
    fireEvent.change(screen.getByTestId('journal-filter-text'), { target: { value: 'door 1' } });
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toEqual(['a']);
  });

  it('UIO-U-111 device names are read in blocks, only for devices not known yet', async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices', ({ url }) =>
      json({ items: url.searchParams.getAll('id').map((id) => device(id, `Name of ${id}`)), nextCursor: null }),
    );
    const view = await renderOperation(<CommandJournal canViewAll={false} />, { server });
    const commands = (from: number, to: number) =>
      Array.from({ length: to - from }, (_, i) =>
        commandItem({ id: `c${String(from + i)}`, deviceId: `dev-${String(from + i)}` }),
      );
    act(() => view.live.emitSnapshot('commands', commands(0, 250), 1));
    await waitFor(() => expect(screen.getByText('Name of dev-249')).toBeTruthy());
    const asked = () => server.calls('GET', '/api/v1/devices').map((r) => r.url.searchParams.getAll('id').length);
    expect(asked()).toEqual([100, 100, 50]);

    act(() => view.live.emitDelta('commands', commandItem({ id: 'new', deviceId: 'dev-250' }), 2));
    await waitFor(() => expect(screen.getByText('Name of dev-250')).toBeTruthy());
    expect(asked()).toEqual([100, 100, 50, 1]);
  });

  it('UIO-U-118 a command without a known issuer or device shows a neutral text, never the id', async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices', () => json({ items: [], nextCursor: null }));
    const view = await renderOperation(<CommandJournal canViewAll={false} />, { server });
    act(() => view.live.emitSnapshot('commands', [commandItem({ deviceId: 'dev-gone', issuerUser: 'u-gone' })], 1));
    const row = await screen.findByTestId('journal-row');
    expect(row.textContent).toContain('Unknown device');
    expect(row.textContent).toContain('Unknown user');
    expect(row.textContent).not.toMatch(/dev-gone|u-gone/);
    expect(server.requests.filter((r) => r.url.pathname.startsWith('/api/v1/users'))).toEqual([]);
  });

  it('UIO-U-085 command journal all commands with permission', async () => {
    const view = await renderOperation(<CommandJournal canViewAll />);
    act(() => view.live.emitSnapshot('commands', [commandItem({ id: 'own' })], 1));
    fireEvent.click(screen.getByRole('radio', { name: 'All commands' }));
    await waitFor(() => expect(view.live.subscriptions.get('commands')?.filter).toEqual({ all: true }));
    act(() =>
      view.live.emitSnapshot(
        'commands',
        [
          commandItem({ id: 'other', issuerUser: 'u-9', issuerUserName: 'Sara' }),
          commandItem({ id: 'own2', issuerUser: 'user-1' }),
        ],
        1,
      ),
    );
    await waitFor(() => expect(screen.getAllByTestId('journal-row')).toHaveLength(2));
    expect(screen.getAllByTestId('journal-row').map((r) => r.dataset['command'])).toContain('other');
    expect(screen.getByText('Sara')).toBeTruthy();
  });

  it('UIO-U-085 the all-commands view is gated by the caller permissions', async () => {
    function Gated() {
      const permissions = usePermissions();
      return permissions.ready ? (
        <CommandJournal canViewAll={permissions.has(operationPermissions.commandsViewAll)} />
      ) : null;
    }
    const server = fakeServer();
    server.on('GET /api/v1/me/permissions', () => json({ permissions: ['operate.events.view'] }));
    await renderOperation(<Gated />, { server });
    await waitFor(() => expect(screen.getByTestId('journal-filter-text')).toBeTruthy());
    expect(screen.queryByRole('radio', { name: 'All commands' })).toBeNull();

    const allowed = fakeServer();
    allowed.on('GET /api/v1/me/permissions', () => json({ permissions: [operationPermissions.commandsViewAll] }));
    cleanup();
    await renderOperation(<Gated />, { server: allowed });
    await waitFor(() => expect(screen.getByRole('radio', { name: 'All commands' })).toBeTruthy());
  });
});

describe('command data that may not be current', () => {
  it('UIO-U-114 the command journal is marked stale', async () => {
    const view = await renderOperation(<CommandJournal canViewAll={false} deviceName={() => 'Door'} />);
    act(() => view.live.emitSnapshot('commands', [commandItem()], 1));
    expect(screen.queryByTestId('stale-note')).toBeNull();

    act(() => view.liveStatus.set('reconnecting'));

    expect(screen.getByTestId('stale-note')).not.toBeNull();
    expect(screen.getAllByTestId('journal-row')).toHaveLength(1);
  });

  const openBulk = async () => {
    const server = fakeServer();
    server.on('GET /api/v1/devices/:id/commands', () => json([available('openable.open')]));
    server.on('POST /api/v1/commands', () => json({ id: 'g1', isGroup: true, state: 'queued', targetCount: 1 }, 202));
    server.on('GET /api/v1/command-groups/:id', () =>
      json({ id: 'g1', command: 'openable.open', children: [{ deviceId: 'd1', commandId: 'c1', state: 'queued' }] }),
    );
    const view = await renderOperation(<BulkCommands devices={devices} />, { server });
    fireEvent.click(await screen.findByTestId('bulk-command-button'));
    await screen.findByTestId('bulk-row');
    return { server, view, refetch: () => act(() => view.queryClient.invalidateQueries()) };
  };

  it('UIO-U-148 a device whose command nobody confirmed yet is shown as such', async () => {
    const { server, refetch } = await openBulk();
    expect(screen.queryByTestId('bulk-unconfirmed')).toBeNull();

    server.on('GET /api/v1/command-groups/:id', () =>
      json({ id: 'g1', command: 'openable.open', children: [{ deviceId: 'd1', commandId: null, state: 'requested' }] }),
    );
    await refetch();

    const row = within(await screen.findByTestId('bulk-row'));
    expect((await row.findByTestId('bulk-unconfirmed')).textContent).toBe('Not confirmed yet');
  });

  it('UIO-U-114 the progress of a bulk command is marked stale', async () => {
    const { view } = await openBulk();
    expect(screen.queryByTestId('stale-note')).toBeNull();

    act(() => view.liveStatus.set('reconnecting'));

    expect(within(screen.getByTestId('bulk-progress')).getByTestId('stale-note')).not.toBeNull();
  });

  it('UIO-U-112 refused bulk commands and results leave the screen', async () => {
    const { server, refetch } = await openBulk();

    server.on('GET /api/v1/devices/:id/commands', () => problem(403, 'common.forbidden'));
    server.on('GET /api/v1/command-groups/:id', () => problem(403, 'common.forbidden'));
    await refetch();

    await waitFor(() => expect(screen.queryByTestId('bulk-row')).toBeNull());
    expect(screen.queryByTestId('bulk-command-button')).toBeNull();
    expect(screen.getAllByRole('alert')).toHaveLength(2);
    expect(screen.queryByText('No command is available on all selected devices.')).toBeNull();
  });

  it('UIO-U-118 a server fault keeps the bulk commands and results, marked stale', async () => {
    const { server, refetch } = await openBulk();

    server.on('GET /api/v1/devices/:id/commands', () => problem(503, 'http.503'));
    server.on('GET /api/v1/command-groups/:id', () => problem(503, 'http.503'));
    await refetch();

    await waitFor(() => expect(screen.getAllByTestId('stale-note')).toHaveLength(2));
    expect(screen.getByTestId('bulk-row')).not.toBeNull();
    expect(screen.getByTestId('bulk-command-button')).not.toBeNull();
  });
});
