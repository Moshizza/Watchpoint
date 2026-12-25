import { focusManager } from '@tanstack/react-query';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { device, loc } from '../test-support/fixtures.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { alarmsExtension } from './extension.tsx';
import type { HistoryAlarm } from './model.ts';
import { alarm } from './test-utils.ts';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[⁨⁩]/g, '');
const day = 24 * 60 * 60 * 1000;

function past(id: string, overrides: Partial<HistoryAlarm> = {}): HistoryAlarm {
  return {
    id,
    raisedAt: '2026-12-01T10:00:00.000Z',
    ruleId: 'rule-1',
    ruleKey: 'door-forced',
    ruleName: { default: 'Door forced', translations: { fr: 'Porte forcée' } },
    device: 'd1',
    sourceName: 'Front door',
    state: 'closed',
    priority: 150,
    band: 'high',
    count: 1,
    lastOccurrenceAt: '2026-12-01T10:00:00.000Z',
    acknowledgedAt: '2026-12-01T10:01:00.000Z',
    acknowledgedBy: 'user-1',
    acknowledgedByName: 'Sara',
    resolvedAt: '2026-12-01T10:02:00.000Z',
    closedAt: '2026-12-01T10:03:00.000Z',
    escalationLevel: 0,
    ...overrides,
  };
}

/** The *Alarms* tab of device d1; `history` answers `GET /history/alarms`. */
async function openTab(history: Handler, routes: Record<string, Handler> = {}) {
  let answer = history;
  const h = await renderOperation({
    signedIn: true,
    extensions: [alarmsExtension],
    initialEntries: ['/devices/d1'],
    routes: {
      'GET /api/v1/locations': () => ({ items: [loc('loc-a', null, 'Campus')], nextCursor: null }),
      'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices/{id}': () => ({
        ...device('d1', 'Front door'),
        tags: [],
        attributes: {},
        customFields: {},
      }),
      'GET /api/v1/site': () => ({ id: 's', defaultTimezone: 'UTC', version: 1 }),
      'GET /api/v1/alarms/{id}': () => problem(404, 'alarms.not_found'),
      'GET /api/v1/history/alarms': (call) => answer(call),
      ...routes,
    },
  });
  fireEvent.click(await screen.findByRole('tab', { name: 'Alarms' }));
  const section = await screen.findByRole('region', { name: 'History (last 30 days)' });
  await waitFor(() => expect(h.live.subscriptions.get('alarms')).toBeDefined());
  const snapshot = (items: Parameters<typeof h.live.emitSnapshot>[1]) =>
    act(() => h.live.emitSnapshot('alarms', items, 1));
  return {
    h,
    section,
    snapshot,
    now: (next: Handler) => {
      answer = next;
    },
    rows: () =>
      within(section)
        .queryAllByTestId('past-alarm-row')
        .map((row) => row.dataset['alarm']),
    reads: () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/history/alarms'),
  };
}

const refetch = () =>
  act(() => {
    focusManager.setFocused(false);
    focusManager.setFocused(true);
  });

afterEach(() => {
  focusManager.setFocused(undefined);
});

describe('alarm history of a device', () => {
  it('UIO-U-121 closed alarms of the last 30 days, paged', async () => {
    const tab = await openTab(({ url }) =>
      url.searchParams.get('cursor') === 'c2'
        ? { items: [past('a3', { ruleName: null })], nextCursor: null }
        : { items: [past('a1', { count: 3 }), past('a2')], nextCursor: 'c2' },
    );
    await waitFor(() => expect(tab.rows()).toEqual(['a1', 'a2']));
    const first = tab.reads()[0]?.url.searchParams;
    expect([first?.get('device'), first?.get('state')]).toEqual(['d1', 'closed']);
    const from = Date.parse(first?.get('from') ?? '');
    expect(Math.abs(Date.now() - 30 * day - from)).toBeLessThan(60_000);
    const row = within(tab.section).getAllByTestId('past-alarm-row')[0] as HTMLElement;
    expect(row.textContent).toContain('Door forced');
    expect(plain(row.textContent)).toContain('×3');

    fireEvent.click(within(tab.section).getByTestId('past-alarms-more'));

    // The next page has the same range, or its cursor would be refused; a rule that is gone leaves its key.
    await waitFor(() => expect(tab.rows()).toEqual(['a1', 'a2', 'a3']));
    const second = tab.reads()[1]?.url.searchParams;
    expect([second?.get('from'), second?.get('to')]).toEqual([first?.get('from'), first?.get('to')]);
    expect(within(tab.section).getAllByTestId('past-alarm-row')[2]?.textContent).toContain('door-forced');
    expect(within(tab.section).queryByTestId('past-alarms-more')).toBeNull();
  });

  it('UIO-U-122 the details of an alarm the server has forgotten come from the history', async () => {
    const tab = await openTab(() => ({ items: [past('a1')], nextCursor: null }), {
      'GET /api/v1/history/alarms/{id}': () => ({
        alarm: past('a1'),
        timeline: [
          {
            time: '2026-12-01T10:00:00.000Z',
            recordId: 'r1',
            kind: 'alarm.raised',
            actorUser: null,
            body: { state: 'active', priority: 150, count: 1 },
          },
          {
            time: '2026-12-01T10:01:00.000Z',
            recordId: 'r2',
            kind: 'alarm.acknowledged',
            actorUser: 'user-1',
            actorUserName: 'Sara',
            body: { state: 'acknowledged', priority: 150, count: 1 },
          },
        ],
      }),
    });

    fireEvent.click(await within(tab.section).findByTestId('past-alarm-open'));

    const details = await screen.findByTestId('alarm-details');
    await waitFor(() => expect(within(details).getByTestId('details-title').textContent).toContain('Door forced'));
    expect(within(details).getByTestId('details-state').textContent).toBe('Closed');
    const entries = within(details).getAllByTestId('timeline-entry');
    expect(entries).toHaveLength(2);
    expect(entries[1]?.textContent).toContain('Sara');
    // Nothing can be done to it, and its history is complete as it is.
    expect(within(details).queryByRole('toolbar')).toBeNull();
    const read = tab.h.server.requests.find((r) => r.url.pathname === '/api/v1/history/alarms/a1');
    expect(read?.url.searchParams.get('raisedAt')).toBe('2026-12-01T10:00:00.000Z');
  });

  it('UIO-U-123 an alarm that closes on the page appears once the history has it', async () => {
    const tab = await openTab(() => ({ items: [], nextCursor: null }));
    await within(tab.section).findByText('No alarm closed in the last 30 days');
    const open = alarm({ id: 'a9', device: 'd1' });
    tab.snapshot([open, alarm({ id: 'other', device: 'd2' })]);
    await waitFor(() =>
      expect(within(screen.getByTestId('device-alarms')).getByTestId('alarm-row').dataset['alarm']).toBe('a9'),
    );
    const before = tab.reads().length;

    act(() => tab.h.live.emitDelta('alarms', { ...open, state: 'closed', removed: true }, 2));

    // The first read is too early.
    await waitFor(() => expect(tab.reads().length).toBeGreaterThan(before));
    expect(tab.rows()).toEqual([]);
    tab.now(() => ({ items: [past('a9')], nextCursor: null }));
    await waitFor(() => expect(tab.rows()).toEqual(['a9']), { timeout: 5000 });
  });

  it('UIO-U-112 the refused history of a device leaves the screen', async () => {
    const tab = await openTab(() => ({ items: [past('a1')], nextCursor: 'c2' }));
    await waitFor(() => expect(tab.rows()).toEqual(['a1']));

    tab.now(() => problem(403, 'common.forbidden'));
    refetch();

    await waitFor(() => expect(tab.rows()).toEqual([]));
    expect(within(tab.section).getByRole('alert')).not.toBeNull();
    expect(within(tab.section).queryByText('No alarm closed in the last 30 days')).toBeNull();
    expect(within(tab.section).queryByTestId('past-alarms-more')).toBeNull();
  });

  it('UIO-U-113 a server fault keeps the history of a device, marked stale', async () => {
    const tab = await openTab(() => ({ items: [past('a1')], nextCursor: null }));
    await waitFor(() => expect(tab.rows()).toEqual(['a1']));

    tab.now(() => problem(503, 'http.503'));
    refetch();

    await within(tab.section).findByTestId('stale-note');
    expect(tab.rows()).toEqual(['a1']);
  });

  it('LIC-U-127 a restricted site shows the alarm history from the date it still gives, and says so', async () => {
    const oldest = new Date(Date.now() - 7 * day).toISOString();
    await openTab((call) =>
      Date.parse(call.url.searchParams.get('from') ?? '') < Date.parse(oldest)
        ? problem(403, 'licensing.restricted.history', { args: { from: oldest } })
        : { items: [past('p1')], nextCursor: null },
    );

    expect(await screen.findByTestId('past-alarm-row')).toBeTruthy();
    // The site's zone is UTC here: the note names the very date the server gave.
    const since = new Intl.DateTimeFormat('en', { dateStyle: 'short', timeStyle: 'medium', timeZone: 'UTC' }).format(
      new Date(oldest),
    );
    expect(plain(screen.getByRole('note').textContent)).toContain(`only alarms since ${since} are shown`);
  });
});
