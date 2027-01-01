import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fakeServer, json, problem, renderOperation, type FakeServer } from '../commands/test-utils.tsx';
import { EventJournal } from './EventJournal.tsx';
import { decodeEventLiveItem, historyQuery, liveFilter, type JournalEventDto } from './model.ts';

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const now = new Date('2026-12-09T12:00:00Z');
let counter = 0;

function event(overrides: Partial<JournalEventDto> = {}): JournalEventDto {
  counter += 1;
  return {
    id: `e-${counter}`,
    sequence: counter,
    kind: 'openable.forced',
    category: 'device',
    severity: 'warning',
    sourceTime: null,
    receivedTime: `2026-12-09T11:00:${String(counter % 60).padStart(2, '0')}.000Z`,
    source: {
      entityId: 'dev-1',
      isServer: false,
      displayName: 'Main door',
      typeId: 'ac.door',
      locationId: 'loc-2',
      locationNames: ['Site', 'Building A', 'Floor 1'],
      serverId: 'srv-1',
      tagKeys: [],
    },
    origin: 'connection',
    originId: null,
    payload: {},
    title: { key: 'capabilities.openable.events.forced.title', args: { by: { k: 'str', v: 'Ana' } } },
    masked: false,
    personalDataFields: [],
    ...overrides,
  };
}

const plain = (text: string | null | undefined) => (text ?? '').replace(/[⁨⁩]/g, '');
const ids = () => screen.getAllByTestId('event-row').map((r) => r.dataset['event']);

function historyServer(pages: Record<string, { items: JournalEventDto[]; nextCursor: string | null }>): FakeServer {
  const server = fakeServer();
  server.on('GET /api/v1/events', (r) =>
    json(pages[r.url.searchParams.get('cursor') ?? 'first'] ?? { items: [], nextCursor: null }),
  );
  return server;
}

describe('event journal', () => {
  it('UIO-U-086 event journal live mode newest first', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    expect(view.live.subscriptions.get('events')?.filter).toEqual({});
    const older = event({ receivedTime: '2026-12-09T11:00:01Z' });
    const newer = event({ receivedTime: '2026-12-09T11:00:02Z' });
    act(() => view.live.emitSnapshot('events', [older, newer], 1));
    expect(ids()).toEqual([newer.id, older.id]);
    const newest = event({ receivedTime: '2026-12-09T11:00:03Z' });
    act(() => view.live.emitDelta('events', newest, 2));
    // A duplicate of a snapshot event (subscribe/snapshot overlap) is shown once.
    act(() => view.live.emitDelta('events', newer, 3));
    expect(ids()).toEqual([newest.id, newer.id, older.id]);
    expect(decodeEventLiveItem(['x', null, JSON.stringify(newest)])).toEqual(newest);
  });

  it('UIO-U-087 live pause buffers and counts new events', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    const first = event({ receivedTime: '2026-12-09T11:00:01Z' });
    act(() => view.live.emitSnapshot('events', [first], 1));
    fireEvent.click(screen.getByTestId('event-pause'));
    const a = event({ receivedTime: '2026-12-09T11:00:05Z' });
    const b = event({ receivedTime: '2026-12-09T11:00:06Z' });
    act(() => view.live.emitDelta('events', a, 2));
    act(() => view.live.emitDelta('events', b, 3));
    expect(ids()).toEqual([first.id]);
    expect(screen.getByTestId('event-new-count').textContent).toBe('2 new events');
    fireEvent.click(screen.getByTestId('event-pause'));
    expect(ids()).toEqual([b.id, a.id, first.id]);
    expect(screen.queryByTestId('event-new-count')).toBeNull();
  });

  it('UIO-U-088 history mode with time range and cursor paging', async () => {
    const p1 = [event(), event()];
    const p2 = [event()];
    const server = historyServer({ first: { items: p1, nextCursor: 'c2' }, c2: { items: p2, nextCursor: null } });
    const view = await renderOperation(<EventJournal now={() => now} />, { server });
    fireEvent.click(screen.getByRole('radio', { name: 'History' }));
    // No live subscription in history mode.
    await waitFor(() => expect(view.live.subscriptions.get('events')).toBeUndefined());
    await waitFor(() => expect(screen.getAllByTestId('event-row')).toHaveLength(2));
    const first = server.calls('GET', '/api/v1/events')[0]?.url.searchParams;
    expect(first?.get('from')).toBe('2026-12-08T12:00:00.000Z');
    expect(first?.get('to')).toBe('2026-12-09T12:00:00.000Z');
    expect(first?.get('cursor')).toBeNull();
    fireEvent.click(screen.getByTestId('event-load-more'));
    await waitFor(() => expect(screen.getAllByTestId('event-row')).toHaveLength(3));
    expect(server.calls('GET', '/api/v1/events')[1]?.url.searchParams.get('cursor')).toBe('c2');
    expect(screen.queryByTestId('event-load-more')).toBeNull();
  });

  it('UIO-U-089 event filters map to API', async () => {
    expect(
      historyQuery(
        {
          category: ['device'],
          kind: ['openable.*', ' '],
          minSeverity: 'fault',
          location: ['l1', 'l2'],
          person: ' 42 ',
          text: '',
        },
        'F',
        'T',
      ),
    ).toEqual({
      from: 'F',
      to: 'T',
      category: 'device',
      kind: 'openable.*',
      minSeverity: 'fault',
      location: 'l1,l2',
      person: '42',
    });
    expect(liveFilter({ category: ['device'], text: 'x', tag: ['t'], entity: ['d'], minSeverity: 'warning' })).toEqual({
      category: ['device'],
      entity: ['d'],
      minSeverity: 'warning',
    });

    const server = historyServer({});
    const view = await renderOperation(<EventJournal now={() => now} />, { server });
    // Live mode: history-only filters are disabled; the others go into the topic filter.
    expect((screen.getByTestId('event-filter-text') as HTMLInputElement).disabled).toBe(true);
    fireEvent.change(screen.getByTestId('event-filter-category'), { target: { value: 'health' } });
    fireEvent.change(screen.getByTestId('event-filter-kind'), { target: { value: 'openable.*, battery.low' } });
    await waitFor(() =>
      expect(view.live.subscriptions.get('events')?.filter).toEqual({
        category: ['health'],
        kind: ['openable.*', 'battery.low'],
      }),
    );

    fireEvent.click(screen.getByRole('radio', { name: 'History' }));
    fireEvent.change(screen.getByTestId('event-filter-minSeverity'), { target: { value: 'alarm' } });
    fireEvent.change(screen.getByTestId('event-filter-text'), { target: { value: 'forced' } });
    fireEvent.change(screen.getByTestId('event-filter-operator'), { target: { value: 'u-7' } });
    fireEvent.click(screen.getByTestId('event-apply'));
    await waitFor(() => expect(server.calls('GET', '/api/v1/events').length).toBeGreaterThanOrEqual(2));
    const last = server.calls('GET', '/api/v1/events').at(-1)?.url.searchParams;
    expect(last?.get('category')).toBe('health');
    expect(last?.get('kind')).toBe('openable.*,battery.low');
    expect(last?.get('minSeverity')).toBe('alarm');
    expect(last?.get('text')).toBe('forced');
    expect(last?.get('operator')).toBe('u-7');
  });

  it('UIO-U-090 event title translation with payload arguments', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    const known = event();
    const unknown = event({ kind: 'vendor.thing', title: { key: 'packages.x.events.thing.title', args: {} } });
    act(() => view.live.emitSnapshot('events', [known, unknown], 1));
    const titles = screen.getAllByTestId('event-title').map((e) => plain(e.textContent));
    expect(titles).toContain('Door forced by Ana');
    // No text for the key: the event path is shown, never a raw key marker.
    expect(titles).toContain('vendor.thing');
    expect(titles.join()).not.toContain('⟦');
  });

  it('UIO-U-128 a title names the person, or the reference when the name is masked or erased', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    const title = { key: 'capabilities.openable.events.opened.title', args: {} };
    const holderRef = { k: 'str', v: 'H-7' };
    act(() =>
      view.live.emitSnapshot(
        'events',
        [
          event({ title, payload: { holderRef, holderName: 'Ana' }, personalDataFields: ['holderName'] }),
          event({ title, payload: { holderRef, holderName: '•••' }, personalDataFields: ['holderName'], masked: true }),
          event({ title, payload: { holderRef: 'pseudonym:1' } }),
        ],
        1,
      ),
    );
    const titles = screen.getAllByTestId('event-title').map((e) => plain(e.textContent));
    expect(titles.sort()).toEqual(['Opened by Ana', 'Opened by Cardholder #H-7', 'Opened by Cardholder #pseudonym:1']);
  });

  it('UIO-U-211 a title without a value for a field uses the text that does without it', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    const armed = { key: 'capabilities.armable.events.armed.title', args: {} };
    const motion = { key: 'capabilities.video.events.motion.title', args: {} };
    act(() =>
      view.live.emitSnapshot(
        'events',
        [
          event({ title: armed, payload: { mode: { k: 'str', v: 'night' } } }),
          event({ title: armed }),
          // A branch of the text that is not taken may name a field too: the text is then not usable without it.
          event({ title: { ...armed, key: 'capabilities.armable.events.disarmed.title' }, payload: { by: 'Ana' } }),
          // The texts of an older package: no second title, then not even a name.
          event({ title: motion }),
          event({ title: { ...motion, key: 'capabilities.video.events.nameless.title' } }),
        ],
        1,
      ),
    );
    const titles = screen.getAllByTestId('event-title').map((e) => plain(e.textContent));
    expect(titles.sort()).toEqual(['Area armed', 'Area armed (night)', 'Area disarmed', 'Motion', 'Seen by …']);
  });

  it('UIO-U-091 source time vs received time display', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />, { culture: 'en' });
    const e = event({ sourceTime: '2026-12-09T10:59:58Z', receivedTime: '2026-12-09T11:00:03Z' });
    act(() => view.live.emitSnapshot('events', [e], 1));
    const time = screen.getByTestId('event-time');
    expect(time.getAttribute('datetime')).toBe('2026-12-09T10:59:58Z');
    expect(time.textContent).toBe(new Date('2026-12-09T10:59:58Z').toLocaleString('en'));
    expect(plain(time.getAttribute('title'))).toBe(`Received ${new Date('2026-12-09T11:00:03Z').toLocaleString('en')}`);
    // Without a source time the received time is shown.
    act(() => view.live.emitDelta('events', event({ receivedTime: '2026-12-09T11:00:09Z' }), 2));
    expect(screen.getAllByTestId('event-time')[0]?.getAttribute('datetime')).toBe('2026-12-09T11:00:09Z');
  });

  it('UIO-U-092 personal data masked without permission', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    expect(screen.queryByTestId('event-filter-person')).toBeNull();
    const masked = event({
      kind: 'credential.granted',
      masked: true,
      personalDataFields: ['holder'],
      payload: { holder: { k: 'str', v: '•••' }, personRef: { k: 'str', v: '123' }, door: { k: 'str', v: 'A' } },
    });
    const hidden = event({ masked: true, personalDataFields: ['holder'], payload: { holder: { k: 'str', v: '•••' } } });
    act(() => view.live.emitSnapshot('events', [masked, hidden], 1));
    const details = screen.getAllByTestId('event-details').map((d) => plain(d.textContent));
    expect(details).toContain('Cardholder #123 · door: A');
    expect(details).toContain('Personal data hidden');
    expect(details.join()).not.toContain('•••');
    cleanup();

    // With the permission the server sends names unmasked and the person filter is offered.
    const allowed = await renderOperation(<EventJournal now={() => now} canViewPersonalData />);
    expect(screen.getByTestId('event-filter-person')).toBeTruthy();
    act(() =>
      allowed.live.emitSnapshot(
        'events',
        [event({ personalDataFields: ['holder'], payload: { holder: { k: 'str', v: 'Ana Silva' } } })],
        1,
      ),
    );
    expect(plain(screen.getByTestId('event-details').textContent)).toBe('holder: Ana Silva');
  });

  it('UIO-U-093 export starts job and offers download', async () => {
    const server = historyServer({});
    let polls = 0;
    server.on('POST /api/v1/events/export', () => json({ jobId: 'j1', status: 'running', progress: 0 }, 202));
    server.on('GET /api/v1/jobs/:id', () => {
      polls += 1;
      return json({ jobId: 'j1', status: polls === 1 ? 'running' : 'succeeded', progress: polls === 1 ? 40 : 100 });
    });
    server.on(
      'GET /api/v1/events/export/:id/file',
      () => new Response('Time,Event\n', { headers: { 'Content-Type': 'text/csv' } }),
    );
    const created = vi.fn(() => 'blob:events');
    Object.assign(URL, { createObjectURL: created, revokeObjectURL: vi.fn() });
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);

    await renderOperation(<EventJournal now={() => now} canExport />, { server });
    expect(screen.queryByTestId('event-export')).toBeNull(); // live mode has no query to export
    fireEvent.click(screen.getByRole('radio', { name: 'History' }));
    fireEvent.change(screen.getByTestId('event-filter-kind'), { target: { value: 'openable.*' } });
    fireEvent.click(screen.getByTestId('event-export-xlsx'));
    await waitFor(() => expect(server.calls('POST', '/api/v1/events/export')).toHaveLength(1));
    expect(server.calls('POST', '/api/v1/events/export')[0]?.body).toEqual({
      format: 'xlsx',
      query: {
        from: '2026-12-08T12:00:00.000Z',
        to: '2026-12-09T12:00:00.000Z',
        kind: ['openable.*'],
        alarms: false,
        commands: false,
      },
    });
    const download = await screen.findByTestId('event-export-download', {}, { timeout: 4000 });
    fireEvent.click(download);
    await waitFor(() => expect(click).toHaveBeenCalled());
    expect(server.calls('GET', '/api/v1/events/export/j1/file')).toHaveLength(1);
    expect(created).toHaveBeenCalled();
  });

  it('UIO-U-094 operator note creation', async () => {
    const server = fakeServer();
    server.on('POST /api/v1/events/notes', () => json({ id: 'n1' }, 201));
    await renderOperation(<EventJournal now={() => now} device="dev-1" canAddNote />, { server });
    expect(screen.queryByTestId('event-filter-entity')).toBeNull(); // fixed by the device page
    fireEvent.click(screen.getByTestId('event-note-add'));
    expect((screen.getByTestId('event-note-device') as HTMLInputElement).value).toBe('dev-1');
    expect((screen.getByTestId('event-note-save') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByTestId('event-note-text'), { target: { value: '  Checked the lock  ' } });
    fireEvent.change(screen.getByTestId('event-note-location'), { target: { value: 'loc-2' } });
    fireEvent.click(screen.getByTestId('event-note-save'));
    await waitFor(() => expect(server.calls('POST', '/api/v1/events/notes')).toHaveLength(1));
    expect(server.calls('POST', '/api/v1/events/notes')[0]?.body).toEqual({
      text: 'Checked the lock',
      device: 'dev-1',
      location: 'loc-2',
    });
    expect(await screen.findByText('Note added')).toBeTruthy();
  });
});

describe('event journal data that may not be current', () => {
  const openHistory = async () => {
    const server = historyServer({ first: { items: [event(), event()], nextCursor: 'c2' } });
    const view = await renderOperation(<EventJournal now={() => now} />, { server });
    fireEvent.click(screen.getByRole('radio', { name: 'History' }));
    await waitFor(() => expect(screen.getAllByTestId('event-row')).toHaveLength(2));
    return { server, refetch: () => act(() => view.queryClient.invalidateQueries()) };
  };

  it('UIO-U-112 refused event history leaves the screen', async () => {
    const { server, refetch } = await openHistory();

    server.on('GET /api/v1/events', () => problem(403, 'common.forbidden'));
    await refetch();

    await waitFor(() => expect(screen.queryAllByTestId('event-row')).toEqual([]));
    expect(screen.getByRole('alert')).not.toBeNull();
    // A refusal is not an empty history.
    expect(screen.queryByText('No events')).toBeNull();
    expect(screen.queryByTestId('event-load-more')).toBeNull();
  });

  it('UIO-U-113 a server fault keeps the event history, marked stale', async () => {
    const { server, refetch } = await openHistory();
    expect(screen.queryByTestId('stale-note')).toBeNull();

    server.on('GET /api/v1/events', () => problem(503, 'http.503'));
    await refetch();

    await screen.findByTestId('stale-note');
    expect(screen.getAllByTestId('event-row')).toHaveLength(2);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('UIO-U-114 the live event journal is marked stale', async () => {
    const view = await renderOperation(<EventJournal now={() => now} />);
    act(() => view.live.emitSnapshot('events', [event()], 1));
    expect(screen.queryByTestId('stale-note')).toBeNull();

    act(() => view.liveStatus.set('reconnecting'));

    expect(screen.getByTestId('stale-note')).not.toBeNull();
    expect(screen.getAllByTestId('event-row')).toHaveLength(1);
  });
});
