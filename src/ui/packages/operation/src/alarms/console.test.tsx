import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import { device, loc } from '../test-support/fixtures.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { alarmsExtension } from './extension.tsx';
import { compareAlarms, type AlarmItem } from './model.ts';
import { alarm } from './test-utils.ts';

const base: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({
    items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B')],
    nextCursor: null,
  }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices/{id}': ({ params }) =>
    device(params['id'] ?? '', params['id'] === 'd2' ? 'Lobby camera' : 'Front door'),
  'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
  'POST /api/v1/alarms/{id}/acknowledge': () => new Response(null, { status: 204 }),
  'POST /api/v1/alarms/acknowledge': ({ body }) => ({
    results: ((body as { ids: string[] }).ids ?? []).map((id) => ({ id, ok: true, error: null })),
  }),
};

async function openConsole(routes: Record<string, Handler> = {}, options: { culture?: 'en' | 'ar' } = {}) {
  const h = await renderOperation({
    signedIn: true,
    extensions: [alarmsExtension],
    initialEntries: ['/explore'],
    routes: { ...base, ...routes },
    ...(options.culture === undefined ? {} : { culture: options.culture }),
  });
  await screen.findByTestId('alarm-console');
  await waitFor(() => expect(h.live.subscriptions.get('alarms')?.filter).toEqual({}));
  return h;
}

/** Interpolated values are wrapped in bidi isolates (U+2068/U+2069). */
const openFilters = () => fireEvent.click(screen.getByTestId('alarm-filter-open'));
const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const rows = () => screen.queryAllByTestId('alarm-row').map((r) => r.dataset['alarm']);
const counter = (key: string) =>
  within(screen.getByTestId(`alarm-counter-${key}`)).getByTestId('alarm-counter-value').textContent;
const snapshot = (h: Awaited<ReturnType<typeof openConsole>>, items: AlarmItem[]) =>
  act(() => h.live.emitSnapshot('alarms', items, 1));

describe('alarm console', () => {
  it('UIO-U-031 alarm console snapshot and deltas from alarms topic', async () => {
    const h = await openConsole();
    const a = alarm({ id: 'a', priority: 50, band: 'critical' });
    const b = alarm({ id: 'b', priority: 300, band: 'medium' });
    snapshot(h, [a, b]);
    await waitFor(() => expect(rows()).toEqual(['a', 'b']));
    act(() => h.live.emitDelta('alarms', alarm({ id: 'c', priority: 10, band: 'critical' }), 2));
    await waitFor(() => expect(rows()).toEqual(['c', 'a', 'b']));
    act(() => h.live.emitDelta('alarms', { ...a, state: 'acknowledged' }, 3));
    act(() => h.live.emitDelta('alarms', { ...b, removed: true }, 4));
    await waitFor(() => expect(rows()).toEqual(['c', 'a']));
    expect(screen.getAllByTestId('alarm-row')[1]?.dataset['state']).toBe('acknowledged');
  });

  it('HLT-U-085 the category filter shows translated names, no raw key', async () => {
    await openConsole();
    openFilters();
    const options = within(screen.getByTestId('alarm-filter-category')).getAllByRole('option');
    expect(options.map((option) => option.textContent)).toEqual([
      'Any category',
      'Device',
      'Health',
      'System',
      'Operator',
    ]);
    expectNoUntranslatedText(screen.getByTestId('alarm-console'));
  });

  it('UIO-U-032 default sort: unacknowledged, priority, time', async () => {
    const items = [
      alarm({ id: 'ack-urgent', priority: 1, band: 'critical', state: 'acknowledged' }),
      alarm({ id: 'low-old', priority: 700, band: 'low', raisedAt: '2026-12-09T08:00:00Z' }),
      alarm({ id: 'low-new', priority: 700, band: 'low', raisedAt: '2026-12-09T09:00:00Z' }),
      alarm({ id: 'high', priority: 120 }),
      alarm({ id: 'resolved-unack', priority: 900, band: 'info', state: 'activeResolved' }),
    ];
    expect([...items].sort(compareAlarms).map((a) => a.id)).toEqual([
      'high',
      'low-new',
      'low-old',
      'resolved-unack',
      'ack-urgent',
    ]);
    const h = await openConsole();
    snapshot(h, items);
    await waitFor(() => expect(rows()).toEqual(['high', 'low-new', 'low-old', 'resolved-unack', 'ack-urgent']));
  });

  it('UIO-U-033 counters bar values and click-to-filter', async () => {
    const h = await openConsole();
    snapshot(h, [
      alarm({ id: 'c1', priority: 20, band: 'critical' }),
      alarm({ id: 'h1', priority: 150, band: 'high', state: 'acknowledged', ownerUser: 'user-1' }),
      alarm({ id: 'h2', priority: 160, band: 'high' }),
    ]);
    await waitFor(() => expect(counter('active')).toBe('3'));
    expect(counter('unacknowledged')).toBe('2');
    expect(counter('mine')).toBe('1');
    expect(counter('band-critical')).toBe('1');
    expect(counter('band-high')).toBe('2');
    fireEvent.click(screen.getByTestId('alarm-counter-unacknowledged'));
    expect(rows()).toEqual(['c1', 'h2']);
    fireEvent.click(screen.getByTestId('alarm-counter-mine'));
    expect(rows()).toEqual(['h1']);
    fireEvent.click(screen.getByTestId('alarm-counter-band-high'));
    expect(rows()).toEqual(['h2', 'h1']);
    fireEvent.click(screen.getByTestId('alarm-counter-band-high'));
    expect(rows()).toHaveLength(3);
  });

  it('UIO-U-034 filters update the subscription', async () => {
    const h = await openConsole();
    openFilters();
    fireEvent.change(screen.getByTestId('alarm-filter-minPriority'), { target: { value: '100' } });
    fireEvent.change(screen.getByTestId('alarm-filter-maxPriority'), { target: { value: '299' } });
    fireEvent.change(screen.getByTestId('alarm-filter-state'), { target: { value: 'active' } });
    fireEvent.change(screen.getByTestId('alarm-filter-location'), { target: { value: 'loc-a, loc-b' } });
    fireEvent.change(screen.getByTestId('alarm-filter-category'), { target: { value: 'device' } });
    fireEvent.click(screen.getByTestId('alarm-filter-unassigned'));
    fireEvent.click(screen.getByTestId('alarm-filter-apply'));
    await waitFor(() =>
      expect(h.live.subscriptions.get('alarms')?.filter).toEqual({
        minPriority: 100,
        maxPriority: 299,
        states: ['active'],
        locationsSubtree: ['loc-a', 'loc-b'],
        categories: ['device'],
        unassigned: true,
      }),
    );
    act(() => h.live.emitSnapshot('alarms', [alarm({ id: 'f1' })], 1));
    await waitFor(() => expect(rows()).toEqual(['f1']));
    openFilters();
    fireEvent.click(screen.getByTestId('alarm-filter-reset'));
    // Back to the shared unfiltered subscription.
    await waitFor(() => expect(h.live.subscriptions.get('alarms')?.filter).toEqual({}));
    expect(h.live.open.filter((s) => s.topic === 'alarms')).toHaveLength(1);
  });

  it('UIO-U-035 saved filter presets', async () => {
    const h = await openConsole();
    openFilters();
    fireEvent.change(screen.getByTestId('alarm-filter-minPriority'), { target: { value: '1' } });
    fireEvent.change(screen.getByTestId('alarm-filter-maxPriority'), { target: { value: '99' } });
    fireEvent.change(screen.getByTestId('alarm-preset-name'), { target: { value: 'Critical only' } });
    fireEvent.click(screen.getByTestId('alarm-preset-save'));
    expect(JSON.parse(h.storage.get('wp.user-1.alarms.presets') ?? '[]')).toEqual([
      { name: 'Critical only', filters: { minPriority: 1, maxPriority: 99 } },
    ]);
    fireEvent.click(screen.getByTestId('alarm-filter-reset'));
    await waitFor(() => expect(h.live.subscriptions.get('alarms')?.filter).toEqual({}));
    fireEvent.change(screen.getByTestId('alarm-preset'), { target: { value: 'Critical only' } });
    await waitFor(() =>
      expect(h.live.subscriptions.get('alarms')?.filter).toEqual({ minPriority: 1, maxPriority: 99 }),
    );
    expect((screen.getByTestId('alarm-filter-maxPriority') as HTMLInputElement).value).toBe('99');
  });

  it('UIO-U-182 an alarm that waits has the ground of its priority and its button, an accepted one neither', async () => {
    const h = await openConsole();
    const a = alarm({ id: 'a', band: 'critical', priority: 50 });
    snapshot(h, [a, alarm({ id: 'b', band: 'high', priority: 150 })]);
    await waitFor(() => expect(rows()).toEqual(['a', 'b']));
    expect(screen.getByText('2 alarms are waiting')).toBeTruthy();
    const row = (id: string) =>
      screen.getAllByTestId('alarm-row').find((element) => element.dataset['alarm'] === id) as HTMLElement;
    expect(row('a').className).toContain('bg-wp-prio-critical-bg');
    expect(row('b').className).toContain('bg-wp-prio-high-bg');
    expect(within(row('a')).getByTestId('alarm-ack')).toBeTruthy();

    act(() => h.live.emitDelta('alarms', { ...a, state: 'acknowledged' }, 2));
    await waitFor(() => expect(row('a').dataset['state']).toBe('acknowledged'));
    expect(row('a').className).not.toContain('bg-wp-prio');
    expect(within(row('a')).queryByTestId('alarm-ack')).toBeNull();
    expect(screen.getByText('1 alarm is waiting')).toBeTruthy();
  });

  it('UIO-U-183 the filter button says how many filters are set', async () => {
    await openConsole();
    expect(screen.getByTestId('alarm-filter-open').textContent).toBe('Filter');
    openFilters();
    fireEvent.change(screen.getByTestId('alarm-filter-state'), { target: { value: 'active' } });
    fireEvent.click(screen.getByTestId('alarm-filter-mine'));
    fireEvent.click(screen.getByTestId('alarm-filter-apply'));
    await waitFor(() => expect(screen.getByTestId('alarm-filter-open').textContent).toBe('Filter2'));
  });

  it('UIO-U-184 the head counts every alarm that waits and says how many the filters hide', async () => {
    const h = await openConsole();
    snapshot(h, [
      alarm({ id: 'a' }),
      alarm({ id: 'b' }),
      alarm({ id: 'c' }),
      alarm({ id: 'd', state: 'acknowledged' }),
    ]);
    expect(await screen.findByText('3 alarms are waiting')).toBeTruthy();

    // The counters above the list hide as well.
    fireEvent.click(screen.getByTestId('alarm-counter-mine'));
    expect(screen.getByText('3 alarms are waiting, 3 of them hidden by the filter')).toBeTruthy();
    fireEvent.click(screen.getByTestId('alarm-counter-mine'));
    expect(screen.getByText('3 alarms are waiting')).toBeTruthy();

    openFilters();
    fireEvent.change(screen.getByTestId('alarm-filter-state'), { target: { value: 'active' } });
    fireEvent.click(screen.getByTestId('alarm-filter-apply'));
    await waitFor(() => expect(h.live.subscriptions.get('alarms')?.filter).toEqual({ states: ['active'] }));
    // Until the filtered list is there, nobody knows what it hides.
    expect(screen.getByText('3 alarms are waiting')).toBeTruthy();
    snapshot(h, [alarm({ id: 'b' })]);
    await waitFor(() => expect(rows()).toEqual(['b']));
    expect(screen.getByText('3 alarms are waiting, 2 of them hidden by the filter')).toBeTruthy();
  });

  it('UIO-U-036 acknowledge row action calls API and reflects server state', async () => {
    const h = await openConsole();
    const a = alarm({ id: 'a1' });
    snapshot(h, [a]);
    fireEvent.click(await screen.findByTestId('alarm-ack'));
    await waitFor(() =>
      expect(
        h.server.requests.some((r) => r.method === 'POST' && r.url.pathname === '/api/v1/alarms/a1/acknowledge'),
      ).toBe(true),
    );
    expect(await screen.findByText('Alarm acknowledged')).toBeTruthy();
    // The row keeps the server's state until the topic says otherwise.
    expect(screen.getByTestId('alarm-row').dataset['state']).toBe('active');
    act(() => h.live.emitDelta('alarms', { ...a, state: 'acknowledged', acknowledgedBy: 'user-1' }, 2));
    await waitFor(() => expect(screen.getByTestId('alarm-row').dataset['state']).toBe('acknowledged'));
    expect(screen.queryByTestId('alarm-ack')).toBeNull();
  });

  it('UIO-U-037 acknowledge selection', async () => {
    const h = await openConsole();
    snapshot(h, [
      alarm({ id: 's1', priority: 10, band: 'critical' }),
      alarm({ id: 's2' }),
      alarm({ id: 's3', priority: 500, band: 'medium' }),
    ]);
    const boxes = await screen.findAllByRole('checkbox', { name: /^Select/ });
    fireEvent.click(boxes[0] as HTMLElement);
    fireEvent.click(boxes[2] as HTMLElement);
    expect(screen.getByTestId('alarm-ack-selected').textContent).toContain('(2)');
    fireEvent.click(screen.getByTestId('alarm-ack-selected'));
    await waitFor(() => {
      const call = h.server.requests.find(
        (r) => r.method === 'POST' && r.url.pathname === '/api/v1/alarms/acknowledge',
      );
      expect(call?.body).toEqual({ ids: ['s1', 's3'] });
    });
    expect(await screen.findByText('2 alarms acknowledged')).toBeTruthy();
    await waitFor(() => expect(screen.getByTestId('alarm-ack-selected').textContent).toContain('(0)'));
  });

  it('UIO-U-038 "acknowledge next most urgent" keyboard shortcut', async () => {
    const h = await openConsole();
    snapshot(h, [
      alarm({ id: 'done', priority: 1, band: 'critical', state: 'acknowledged' }),
      alarm({ id: 'medium', priority: 400, band: 'medium' }),
      alarm({ id: 'urgent', priority: 40, band: 'critical' }),
    ]);
    await waitFor(() => expect(rows()).toHaveLength(3));
    fireEvent.keyDown(screen.getByTestId('alarm-list'), { key: 'A' });
    await waitFor(() =>
      expect(
        h.server.requests
          .filter((r) => r.method === 'POST' && r.url.pathname.startsWith('/api/v1/alarms'))
          .map((r) => r.url.pathname),
      ).toEqual(['/api/v1/alarms/urgent/acknowledge']),
    );
  });

  it('UIO-U-039 already acknowledged by other → toast, row updated', async () => {
    const a = alarm({ id: 'a9' });
    const h = await openConsole({
      'POST /api/v1/alarms/{id}/acknowledge': () => problem(409, 'alarms.already_acknowledged'),
      'GET /api/v1/alarms/{id}': () => ({
        alarm: { ...a, state: 'acknowledged', acknowledgedBy: 'u-2', acknowledgedByName: 'Sara' },
        timeline: [],
      }),
    });
    snapshot(h, [a]);
    fireEvent.click(await screen.findByTestId('alarm-ack'));
    expect(await screen.findByText((text) => plain(text) === 'Already acknowledged by Sara')).toBeTruthy();
    act(() => h.live.emitDelta('alarms', { ...a, state: 'acknowledged', acknowledgedBy: 'u-2' }, 2));
    await waitFor(() => expect(screen.getByTestId('alarm-row').dataset['state']).toBe('acknowledged'));
  });

  it('UIO-U-043 console renders 10,000 alarms virtualised', async () => {
    const h = await openConsole();
    const many = Array.from({ length: 10_000 }, (_, i) =>
      alarm({ id: `m-${i}`, priority: 1 + (i % 1000), band: 'medium' }),
    );
    snapshot(h, many);
    await waitFor(() => expect(screen.getByTestId('alarm-list').getAttribute('aria-rowcount')).toBe('10001'));
    const rendered = screen.getAllByTestId('alarm-row').length;
    expect(rendered).toBeGreaterThan(0);
    expect(rendered).toBeLessThan(60);
    // A burst of deltas is applied in one batch.
    act(() => {
      for (let i = 0; i < 500; i += 1) {
        h.live.emitDelta('alarms', alarm({ id: `burst-${i}`, priority: 1, band: 'critical' }), 2 + i);
      }
    });
    await waitFor(() => expect(screen.getByTestId('alarm-list').getAttribute('aria-rowcount')).toBe('10501'));
    expect(counter('band-critical')).toBe('500');
  });

  it('UIO-U-044 site time zone marker when different from user time zone', async () => {
    const h = await openConsole({
      'GET /api/v1/site': () => ({
        id: 's',
        name: { default: 'Main' },
        defaultTimezone: 'Pacific/Kiritimati',
        version: 1,
      }),
    });
    snapshot(h, [alarm({ id: 'tz', raisedAt: '2026-12-09T10:00:00Z' })]);
    const marker = await screen.findByTestId('alarm-site-zone');
    expect(plain(marker.getAttribute('title'))).toBe('Site time (Pacific/Kiritimati)');
    // 10:00 UTC is midnight the next day in Kiritimati (UTC+14).
    expect(screen.getByTestId('alarm-time').textContent).toContain('12/10/26, 12:00:00 AM');
  });

  it('UIO-U-044 no marker when the site and user time zones match', async () => {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    const h = await openConsole({
      'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: zone, version: 1 }),
    });
    snapshot(h, [alarm({ id: 'same' })]);
    await screen.findByTestId('alarm-row');
    await waitFor(() => expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/site')).toBe(true));
    expect(screen.queryByTestId('alarm-site-zone')).toBeNull();
  });

  it('UIO-U-062 alarm console RTL layout', async () => {
    const h = await openConsole({}, { culture: 'ar' });
    snapshot(h, [alarm({ id: 'r1', priority: 20, band: 'critical' })]);
    await screen.findByTestId('alarm-row');
    expect(screen.getByTestId('app-shell').getAttribute('dir')).toBe('rtl');
    expect(screen.getByTestId('alarm-console').getAttribute('aria-label')).toBe('وحدة الإنذارات');
    expect(screen.getByTestId('alarm-band').textContent).toBe('حرجة');
    // Rows are positioned with logical properties, so they mirror in RTL.
    const holder = screen.getByTestId('alarm-row').parentElement as HTMLElement;
    expect(holder.style.insetInlineStart).toMatch(/^0(px)?$/);
    expect(holder.style.left).toBe('');
  });

  it('UIO-U-067 federation site column hidden when single site', async () => {
    const h = await openConsole();
    snapshot(h, [alarm({ id: 'x1' }), alarm({ id: 'x2' })]);
    await waitFor(() => expect(rows()).toHaveLength(2));
    expect(screen.queryByTestId('alarm-site-header')).toBeNull();
    expect(screen.queryByTestId('alarm-site')).toBeNull();
  });

  it('UIO-U-131 an alarm the person may not acknowledge says so, and the next most urgent is one they may', async () => {
    const h = await openConsole();
    const urgent = alarm({ id: 'urgent', priority: 10, band: 'critical', mayAcknowledge: false });
    const mine = alarm({ id: 'mine', priority: 300, band: 'medium' });
    snapshot(h, [urgent, mine]);
    await waitFor(() => expect(rows()).toEqual(['urgent', 'mine']));
    const ack = screen.getAllByTestId<HTMLButtonElement>('alarm-ack');
    expect(ack.map((b) => b.disabled)).toEqual([true, false]);
    expect(ack[0]?.title).toBe('You do not have the right to acknowledge this alarm.');

    fireEvent.click(screen.getByTestId('alarm-ack-next'));
    await waitFor(() =>
      expect(h.server.requests.filter((r) => r.method === 'POST').map((r) => r.url.pathname)).toContain(
        '/api/v1/alarms/mine/acknowledge',
      ),
    );

    // Only the refused one is left: neither button does anything, and both say why.
    act(() => h.live.emitDelta('alarms', { ...mine, state: 'acknowledged' }, 2));
    fireEvent.click(within(screen.getAllByTestId('alarm-row')[0] as HTMLElement).getByRole('checkbox'));
    for (const id of ['alarm-ack-next', 'alarm-ack-selected']) {
      const button = screen.getByTestId<HTMLButtonElement>(id);
      await waitFor(() => expect(button.disabled).toBe(true));
      expect(button.title).toBe('You do not have the right to acknowledge any of these alarms.');
    }
  });

  it('UIO-U-132 what is not current says so directly above the list, not in the part that scrolls away', async () => {
    const h = await openConsole();
    act(() => h.liveStatus.set('reconnecting'));
    const note = within(screen.getByTestId('alarm-console')).getByTestId('stale-note');
    expect(note.nextElementSibling).toBe(screen.getByTestId('alarm-list'));
    expect(note.parentElement).toBe(screen.getByTestId('alarm-console'));
  });

  it('UIO-U-185 Enter on a button of a row is for the button, `A` works from there, and the focus stays in the row', async () => {
    const h = await openConsole();
    const user = userEvent.setup();
    snapshot(h, [alarm({ id: 'a', priority: 10 }), alarm({ id: 'b', priority: 20 })]);
    await waitFor(() => expect(rows()).toEqual(['a', 'b']));
    const acknowledged = () =>
      h.server.requests
        .filter((r) => r.url.pathname.endsWith('/acknowledge'))
        .map((r) => r.url.pathname.split('/').at(-2));

    (screen.getAllByTestId('alarm-ack')[1] as HTMLElement).focus();
    await user.keyboard('{Enter}');
    await waitFor(() => expect(acknowledged()).toEqual(['b']));
    expect(screen.queryByTestId('alarm-details')).toBeNull();
    expect(document.activeElement).toBe(screen.getAllByTestId('alarm-row')[1]);

    (screen.getAllByTestId('alarm-open')[1] as HTMLElement).focus();
    await user.keyboard('a');
    await waitFor(() => expect(acknowledged()).toEqual(['b', 'a']));
  });

  it('UIO-U-192 a key that is held down acknowledges one alarm only', async () => {
    const h = await openConsole();
    snapshot(h, [alarm({ id: 'a', priority: 10 }), alarm({ id: 'b', priority: 20 }), alarm({ id: 'c', priority: 30 })]);
    await waitFor(() => expect(rows()).toEqual(['a', 'b', 'c']));
    const acknowledged = () =>
      h.server.requests
        .filter((r) => r.url.pathname.endsWith('/acknowledge'))
        .map((r) => r.url.pathname.split('/').at(-2));
    const list = screen.getByTestId('alarm-list');
    fireEvent.keyDown(list, { key: 'a' });
    await waitFor(() => expect(acknowledged()).toEqual(['a']));
    // The first one is acknowledged now, so the next most urgent is another one.
    snapshot(h, [
      alarm({ id: 'a', priority: 10, state: 'acknowledged', acknowledgedAt: '2026-07-22T10:00:00Z' }),
      alarm({ id: 'b', priority: 20 }),
      alarm({ id: 'c', priority: 30 }),
    ]);
    await waitFor(() => expect(screen.getAllByTestId('alarm-ack')).toHaveLength(2));
    fireEvent.keyDown(list, { key: 'a', repeat: true });
    fireEvent.keyDown(list, { key: 'a', repeat: true });
    fireEvent.keyUp(list, { key: 'a' });
    fireEvent.keyDown(list, { key: 'a' });
    await waitFor(() => expect(acknowledged()).toEqual(['a', 'b']));
  });

  it('UIO-U-193 Enter that is held down presses a button once, also the one that has the focus by then', async () => {
    const h = await openConsole();
    const user = userEvent.setup();
    snapshot(h, [alarm({ id: 'a', priority: 10 }), alarm({ id: 'b', priority: 20 })]);
    await waitFor(() => expect(rows()).toEqual(['a', 'b']));
    (screen.getAllByTestId('alarm-ack')[0] as HTMLElement).focus();
    await user.keyboard('{Enter>3/}');
    await waitFor(() =>
      expect(h.server.requests.filter((r) => r.url.pathname.endsWith('/acknowledge'))).toHaveLength(1),
    );
    // The focus goes to the row after that, where Enter opens the details.
    expect(screen.queryByTestId('alarm-details')).toBeNull();

    // Twice would have closed it again.
    screen.getByTestId('alarm-filter-open').focus();
    await user.keyboard('{Enter>2/}');
    expect(screen.queryByTestId('alarm-filter-category')).not.toBeNull();
  });
});
